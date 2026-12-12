using System.Text.Json;

namespace VolumeBooster.Core;

public sealed class AppBoost
{
    public bool Enabled { get; set; }
    public int Percent { get; set; } = 150;
}

public sealed class BoostSettings
{
    /// <summary>MMDevice ID of the spare output that boosted apps are moved to. Null = pick automatically.</summary>
    public string? SinkDeviceId { get; set; }

    /// <summary>Boost every app that has no per-app boost turned on.</summary>
    public bool BoostAllApps { get; set; }

    public int AllAppsPercent { get; set; } = 150;

    /// <summary>Keyed by <see cref="AppKey"/> (lower-case process name).</summary>
    public Dictionary<string, AppBoost> Apps { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public AppBoost GetOrAddApp(string key)
    {
        if (!Apps.TryGetValue(key, out var app))
        {
            app = new AppBoost();
            Apps[key] = app;
        }
        return app;
    }

    public BoostSettings Clone() => new()
    {
        SinkDeviceId = SinkDeviceId,
        BoostAllApps = BoostAllApps,
        AllAppsPercent = AllAppsPercent,
        Apps = Apps.ToDictionary(
            kv => kv.Key,
            kv => new AppBoost { Enabled = kv.Value.Enabled, Percent = kv.Value.Percent },
            StringComparer.OrdinalIgnoreCase),
    };
}

public static class AppKey
{
    public static string FromProcessName(string processName) => processName.Trim().ToLowerInvariant();
}

public static class BoostPlanner
{
    /// <summary>Gain percent the app should get, or null when it should be left alone (not rerouted).</summary>
    public static int? EffectivePercent(BoostSettings settings, string appKey)
    {
        if (settings.Apps.TryGetValue(appKey, out var app) && app.Enabled) return Gain.ClampPercent(app.Percent);
        if (settings.BoostAllApps) return Gain.ClampPercent(settings.AllAppsPercent);
        return null;
    }
}

public static class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static string DefaultPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VolumeBooster", "settings.json");

    public static BoostSettings Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return new BoostSettings();
            var loaded = JsonSerializer.Deserialize<BoostSettings>(File.ReadAllText(path), Options) ?? new BoostSettings();
            // Rebuild with a case-insensitive comparer and sane ranges; JSON can't carry the comparer.
            loaded.Apps = loaded.Apps.ToDictionary(
                kv => AppKey.FromProcessName(kv.Key),
                kv => new AppBoost { Enabled = kv.Value.Enabled, Percent = Gain.ClampPercent(kv.Value.Percent) },
                StringComparer.OrdinalIgnoreCase);
            loaded.AllAppsPercent = Gain.ClampPercent(loaded.AllAppsPercent);
            return loaded;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return new BoostSettings();
        }
    }

    public static void Save(string path, BoostSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, Options));
        File.Move(temp, path, overwrite: true);
    }
}
