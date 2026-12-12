using System.Text.Json;

namespace VolumeBooster.Core;

/// <summary>
/// Remembers what this program changed outside itself, so the next run can undo it after a crash:
/// which apps it moved to the spare device (Windows persists that per app), and the spare device's
/// mute state before we muted it. Only apps listed here are touched by the cleanup; apps the user
/// routed by hand are left alone. An app stays listed until it is known to be back: Windows can only move an app
/// through one of its live processes, so an app that exited while parked is cleaned up when it next runs.
/// </summary>
public sealed class RoutedLedger
{
    private readonly string? _path;
    private readonly HashSet<string> _keys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _sinks = new(StringComparer.OrdinalIgnoreCase);

    public RoutedLedger(string? path)
    {
        _path = path;
        if (path is null || !File.Exists(path)) return;
        try
        {
            var data = JsonSerializer.Deserialize<LedgerData>(File.ReadAllText(path));
            foreach (var key in data?.Apps ?? []) _keys.Add(key);
            foreach (var sink in data?.Sinks ?? []) _sinks.Add(sink);
            MutedSink = data?.MutedSink;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
        }
    }

    public static string DefaultPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VolumeBooster", "routed.json");

    /// <summary>The spare device we muted and its mute state before that, while we hold it muted.</summary>
    public SinkMuteRecord? MutedSink { get; private set; }

    public bool Contains(string appKey) => _keys.Contains(appKey);

    public IReadOnlyList<string> Apps => _keys.Order().ToList();

    /// <summary>Spare devices listed apps may still be parked on (kept while any app is listed).</summary>
    public IReadOnlyList<string> Sinks => _sinks.Order().ToList();

    public void AddSink(string deviceId)
    {
        if (_sinks.Add(deviceId)) Save();
    }

    public void Add(string appKey)
    {
        if (_keys.Add(appKey)) Save();
    }

    public void Remove(string appKey)
    {
        if (!_keys.Remove(appKey)) return;
        if (_keys.Count == 0) _sinks.Clear();
        Save();
    }

    public void SetMutedSink(SinkMuteRecord? record)
    {
        if (MutedSink == record) return;
        MutedSink = record;
        Save();
    }

    private void Save()
    {
        if (_path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var data = new LedgerData { Apps = _keys.Order().ToArray(), Sinks = _sinks.Order().ToArray(), MutedSink = MutedSink };
            File.WriteAllText(_path, JsonSerializer.Serialize(data));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed class LedgerData
    {
        public string[] Apps { get; set; } = [];
        public string[] Sinks { get; set; } = [];
        public SinkMuteRecord? MutedSink { get; set; }
    }
}

public sealed record SinkMuteRecord(string DeviceId, bool OriginalMute);
