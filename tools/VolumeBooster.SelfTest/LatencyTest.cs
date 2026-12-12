using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using VolumeBooster.Core;

/// <summary>
/// Measures how late the boosted copy plays compared with the app playing directly.
/// The child schedules 997 Hz beeps so they *leave the speaker* at whole 500 ms steps of the
/// system clock (QPC); a loopback capture on the real output timestamps each beep onset with
/// the device's QPC position. onset − scheduled time = output latency.
/// </summary>
static class LatencyTest
{
    private const double BeepHz = 997;
    private const float BeepAmplitude = 0.1f;
    private const long PeriodHns = 5_000_000; // 500 ms in 100 ns units
    private const long BeepHns = 500_000;     // 50 ms

    private static long NowHns() => (long)(Stopwatch.GetTimestamp() * (10_000_000.0 / Stopwatch.Frequency));

    /// <summary>Child mode: beeps aligned to the system clock, on a default-following stream.</summary>
    public static void RunBeeps(int durationMs)
    {
        using var client = VolumeBooster.Core.Interop.ProcessLoopback.ActivateDefaultRender();
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality, 200_000, 0, format, Guid.Empty);
        var render = client.AudioRenderClient;
        int bufferFrames = client.BufferSize;
        long latencyHns = client.StreamLatency; // engine + device latency reported by WASAPI
        client.Start();

        var clock = Stopwatch.StartNew();
        double phase = 0;
        while (clock.ElapsedMilliseconds < durationMs)
        {
            int padding = client.CurrentPadding;
            int free = bufferFrames - padding;
            if (free > 0)
            {
                // Each new frame leaves the speaker after what's queued plus the stream latency.
                long firstPlayHns = NowHns() + padding * 10_000_000L / 48000 + latencyHns;
                var samples = new float[free * 2];
                for (int i = 0; i < free; i++)
                {
                    long t = firstPlayHns + i * 10_000_000L / 48000;
                    float v = t % PeriodHns < BeepHns ? (float)(BeepAmplitude * Math.Sin(phase)) : 0f;
                    phase += 2 * Math.PI * BeepHz / 48000;
                    samples[2 * i] = v;
                    samples[2 * i + 1] = v;
                }
                Marshal.Copy(samples, 0, render.GetBuffer(free), samples.Length);
                render.ReleaseBuffer(free, AudioClientBufferFlags.None);
            }
            Thread.Sleep(2);
        }
        client.Stop();
    }

    public static int Run(BoostTuning tuning)
    {
        var child = Process.Start(new ProcessStartInfo("dotnet", $"\"{typeof(LatencyTest).Assembly.Location}\" beeps 30000") { UseShellExecute = false })!;
        string ledgerPath = Path.Combine(Path.GetTempPath(), $"vb-latency-ledger-{Environment.ProcessId}.json");
        BoostEngine? engine = null;
        try
        {
            Thread.Sleep(1500);
            var direct = MeasureOnsets(4000);
            Console.WriteLine($"direct : {Describe(direct)}");

            var settings = new BoostSettings();
            settings.Apps[AppKey.FromProcessName(child.ProcessName)] = new AppBoost { Enabled = true, Percent = 100 };
            if (Environment.GetEnvironmentVariable("VB_SINK") is { Length: > 0 } sinkName)
                settings.SinkDeviceId = new MMDeviceEnumerator().EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                    .First(d => d.FriendlyName.Contains(sinkName, StringComparison.OrdinalIgnoreCase)).ID;
            EngineSnapshot? last = null;
            engine = new BoostEngine(settings, new RoutedLedger(ledgerPath), TimeSpan.FromMilliseconds(250), tuning);
            engine.Updated += s => last = s;
            engine.Start();
            Thread.Sleep(2500);

            int window = int.TryParse(Environment.GetEnvironmentVariable("VB_LAT_MS"), out var w) ? w : 6000;
            long underrunsBefore = Underruns(last);
            var boosted = MeasureOnsets(window);
            Thread.Sleep(300);
            Console.WriteLine($"         underruns during {window / 1000.0:F0}s measurement: {Underruns(last) - underrunsBefore}");
            Console.WriteLine($"boosted: {Describe(boosted)}   tuning={tuning}");
            Console.WriteLine($"         sink={last?.Sink?.Name} {last?.Diagnostics}");
            if (direct.Count > 0 && boosted.Count > 0)
                Console.WriteLine($"ADDED LATENCY: median {Median(boosted) - Median(direct):F1} ms, worst {boosted.Max() - Median(direct):F1} ms");
            return 0;
        }
        finally
        {
            engine?.Dispose();
            try { VolumeBooster.Core.Interop.AudioPolicy.Set((uint)child.Id, null); } catch { }
            if (!child.HasExited) child.Kill();
            File.Delete(ledgerPath);
        }
    }

    /// <summary>Process loopback alone (no rerouting): when is a beep stamped vs when does it arrive?</summary>
    public static int RunCaptureOnly()
    {
        var child = Process.Start(new ProcessStartInfo("dotnet", $"\"{typeof(LatencyTest).Assembly.Location}\" beeps 20000") { UseShellExecute = false })!;
        try
        {
            Thread.Sleep(1500);
            foreach (bool useEvent in new[] { false, true })
            {
                var format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
                using var client = VolumeBooster.Core.Interop.ProcessLoopback.ActivateForProcess((uint)child.Id);
                var flags = AudioClientStreamFlags.Loopback | AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality;
                if (useEvent) flags |= AudioClientStreamFlags.EventCallback;
                client.Initialize(AudioClientShareMode.Shared, flags, 200_000, 0, format, Guid.Empty);
                using var ready = new AutoResetEvent(false);
                if (useEvent) client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle());
                var capture = client.AudioCaptureClient;
                var stamped = new List<double>();
                var arrived = new List<double>();
                var packetFrames = new List<int>();
                long lastLoud = long.MinValue;
                client.Start();
                var clock = Stopwatch.StartNew();
                while (clock.ElapsedMilliseconds < 5000)
                {
                    if (useEvent) ready.WaitOne(100); else Thread.Sleep(2);
                    while (capture.GetNextPacketSize() > 0)
                    {
                        long arrival = NowHns();
                        IntPtr data = capture.GetBuffer(out int frames, out var bf, out _, out long qpc);
                        packetFrames.Add(frames);
                        for (int i = 0; i < frames; i++)
                        {
                            float x = (bf & AudioClientBufferFlags.Silent) != 0 ? 0 : Marshal.PtrToStructure<float>(data + i * 8);
                            if (Math.Abs(x) < BeepAmplitude * 0.5) continue;
                            long t = qpc + i * 10_000_000L / 48000;
                            if (t - lastLoud > 2_000_000)
                            {
                                double late = (t % PeriodHns) / 10_000.0; if (late > 400) late -= 500;
                                double lateArrive = ((arrival - (t - (t % PeriodHns))) ) / 10_000.0; if (lateArrive > 400) lateArrive -= 500;
                                stamped.Add(late);
                                arrived.Add(lateArrive);
                            }
                            lastLoud = t;
                        }
                        capture.ReleaseBuffer(frames);
                    }
                }
                client.Stop();
                Console.WriteLine($"{(useEvent ? "event" : "poll "),-5}: beep stamped at {Describe(stamped)} | arrived at {Describe(arrived)} | packet frames median {packetFrames.Order().ElementAt(packetFrames.Count / 2)}  (speaker schedule = 0 ms)");
            }
            return 0;
        }
        finally
        {
            if (!child.HasExited) child.Kill();
        }
    }

    private static long Underruns(EngineSnapshot? snapshot) =>
        snapshot is null ? 0 : long.Parse(System.Text.RegularExpressions.Regex.Match(snapshot.Diagnostics, @"underruns=(\d+)").Groups[1].Value is { Length: > 0 } v ? v : "0");

    private static string Describe(List<double> ms) =>
        ms.Count == 0 ? "no beeps detected" : $"{ms.Count} beeps, median {Median(ms):F1} ms, min {ms.Min():F1}, max {ms.Max():F1}";

    private static double Median(List<double> values)
    {
        var sorted = values.Order().ToList();
        return sorted[sorted.Count / 2];
    }

    /// <summary>Beep onset delays (ms after their scheduled 500 ms step) seen on the real output.</summary>
    private static List<double> MeasureOnsets(int durationMs)
    {
        var device = new MMDeviceEnumerator().GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        var client = device.AudioClient;
        var mix = client.MixFormat;
        client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.Loopback, 200_000, 0, mix, Guid.Empty);
        var capture = client.AudioCaptureClient;
        int channels = mix.Channels, rate = mix.SampleRate;

        // Band-pass around the beep so other sounds playing don't trigger onsets (RBJ biquad, Q=8).
        double w0 = 2 * Math.PI * BeepHz / rate, alpha = Math.Sin(w0) / (2 * 8), a0 = 1 + alpha;
        double b0 = alpha / a0, b2 = -alpha / a0, a1 = -2 * Math.Cos(w0) / a0, a2 = (1 - alpha) / a0;
        double x1 = 0, x2 = 0, y1 = 0, y2 = 0, env = 0;
        long lastLoudHns = long.MinValue;
        var onsets = new List<double>();

        client.Start();
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < durationMs)
        {
            while (capture.GetNextPacketSize() > 0)
            {
                IntPtr data = capture.GetBuffer(out int frames, out var flags, out _, out long qpcHns);
                for (int i = 0; i < frames; i++)
                {
                    float x = (flags & AudioClientBufferFlags.Silent) != 0 ? 0 : Marshal.PtrToStructure<float>(data + i * channels * 4);
                    double y = b0 * x + b2 * x2 - a1 * y1 - a2 * y2;
                    x2 = x1; x1 = x; y2 = y1; y1 = y;
                    env = Math.Max(Math.Abs(y), env * 0.995);
                    if (env < BeepAmplitude * 0.4) continue;

                    long t = qpcHns + i * 10_000_000L / rate;
                    if (t - lastLoudHns > 2_000_000) // first loud sample after 200 ms of quiet = onset
                    {
                        double late = (t % PeriodHns) / 10_000.0;
                        if (late > 400) late -= 500; // early arrivals wrap around
                        onsets.Add(late);
                    }
                    lastLoudHns = t;
                }
                capture.ReleaseBuffer(frames);
            }
            Thread.Sleep(2);
        }
        client.Stop();
        client.Dispose();
        return onsets;
    }
}
