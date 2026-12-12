using System.Diagnostics;
using VolumeBooster.Core;
using VolumeBooster.Core.Interop;

/// <summary>
/// A boosted app that exits while it is parked on the spare device. Windows can only move an app
/// back through one of its live processes, so the exit leaves the exe parked for the next run
/// (the "no sound after reboot until Volume Booster starts" bug). Checks that:
///   1. the ledger keeps remembering the app after the failed restore,
///   2. the next process of the app is moved back while the engine runs,
///   3. on shutdown, an app with no live process left is cleared from the registry,
///      which Windows reads at the next boot.
/// </summary>
static class StrandedTest
{
    public static int Run()
    {
        var failures = new List<string>();
        string ledgerPath = Path.Combine(Path.GetTempPath(), $"vb-stranded-ledger-{Environment.ProcessId}.json");
        var children = new List<Process>();
        BoostEngine? engine = null;
        EngineSnapshot? last = null;
        string key = "dotnet";

        Process StartTone()
        {
            var p = Process.Start(new ProcessStartInfo("dotnet", $"\"{typeof(StrandedTest).Assembly.Location}\" tone 30000") { UseShellExecute = false })!;
            children.Add(p);
            return p;
        }

        bool WaitFor(Func<bool> condition, int timeoutMs)
        {
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < timeoutMs)
            {
                if (condition()) return true;
                Thread.Sleep(100);
            }
            return condition();
        }

        string? sinkId = null;
        try
        {
            // --- 1. boosted app exits while parked -----------------------------------------
            var settings = new BoostSettings();
            settings.Apps[key] = new AppBoost { Enabled = true, Percent = 200 };
            var ledger = new RoutedLedger(ledgerPath);
            engine = new BoostEngine(settings, ledger, TimeSpan.FromMilliseconds(250));
            engine.Updated += s => last = s;

            var first = StartTone();
            Thread.Sleep(1500);
            engine.Start();
            if (!WaitFor(() => last?.Apps.Any(a => a.Key == key && a.IsBoosting) == true, 8000))
                failures.Add($"tone was never boosted: {last?.Error ?? last?.Apps.FirstOrDefault(a => a.Key == key)?.Error}");
            sinkId = last?.Sink?.Id;
            Console.WriteLine($"boosting on spare device {last?.Sink?.Name}; routing {AudioPolicy.Get((uint)first.Id)}");

            first.Kill();
            first.WaitForExit();
            WaitFor(() => last?.Apps.Any(a => a.Key == key && a.IsBoosting) != true, 5000);
            Thread.Sleep(1000);

            bool remembered = new RoutedLedger(ledgerPath).Contains(key);
            Console.WriteLine($"1. after the app exited while parked: ledger remembers it = {remembered}");
            if (!remembered) failures.Add("ledger forgot an app whose routing could not be restored (process had exited)");

            // --- 2. next process is moved back while the engine runs -------------------------
            settings.Apps[key].Enabled = false;
            engine.Apply(settings);
            var second = StartTone();
            bool movedBack = WaitFor(() => SafeGet(second) is null, 8000);
            Console.WriteLine($"2. new process while engine runs: routing='{SafeGet(second)}'");
            if (!movedBack) failures.Add("new process of the parked app was not moved back");
            second.Kill();
            second.WaitForExit();

            // --- 3. shutdown with the app parked and no live process ---------------------------
            settings.Apps[key].Enabled = true;
            engine.Apply(settings);
            var third = StartTone();
            if (!WaitFor(() => last?.Apps.Any(a => a.Key == key && a.IsBoosting) == true, 8000)) failures.Add("tone was not boosted again");
            third.Kill();
            third.WaitForExit();
            WaitFor(() => last?.Apps.Any(a => a.Key == key && a.IsBoosting) != true, 5000);

            engine.Dispose();
            foreach (var line in engine.RecentLog.Where(l => l.Contains("cleared"))) Console.WriteLine($"   log: {line}");
            engine = null;
            var parkedInRegistry = RegistryParked(key, sinkId);
            Console.WriteLine($"3. after shutdown, registry entries still parked: [{string.Join(", ", parkedInRegistry)}]");
            if (parkedInRegistry.Count > 0) failures.Add("registry still parks the app on the spare device after shutdown (next boot would be silent)");
        }
        finally
        {
            engine?.Dispose();
            // Windows' in-memory copy may still park dotnet.exe; move it back through a live process.
            var cleanup = StartTone();
            Thread.Sleep(1500);
            try { AudioPolicy.Set((uint)cleanup.Id, null); } catch { }
            foreach (var p in children) { try { if (!p.HasExited) p.Kill(); } catch { } }
            File.Delete(ledgerPath);
        }

        Console.WriteLine(failures.Count == 0 ? "PASS" : "FAIL:\n  " + string.Join("\n  ", failures));
        return failures.Count == 0 ? 0 : 1;
    }

    private static string? SafeGet(Process p)
    {
        try { return AudioPolicy.Get((uint)p.Id); } catch { return "(error)"; }
    }

    private static List<string> RegistryParked(string appKey, string? sinkId)
    {
        var parked = new List<string>();
        if (sinkId is null) return parked;
        using var root = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(PersistedRoutingPath);
        if (root is null) return parked;
        foreach (var name in root.GetSubKeyNames())
        {
            using var entry = root.OpenSubKey(name);
            if (entry?.GetValue("") is not string exe) continue;
            if (!string.Equals(Path.GetFileNameWithoutExtension(exe), appKey, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var value in entry.GetValueNames())
                if (entry.GetValue(value) is string target && AudioPolicy.IsRoutedTo(target, sinkId)) parked.Add($"{name}\\{value}");
        }
        return parked;
    }

    private const string PersistedRoutingPath = @"Software\Microsoft\Multimedia\Audio\DefaultEndpoint";
}
