using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace VolumeBooster.Core.Audio;

public sealed record AudioSessionInfo(uint ProcessId, string DeviceId, bool IsPlaying);

public sealed record AudioApp(string Key, string DisplayName, IReadOnlyList<AudioSessionInfo> Sessions)
{
    public bool IsPlaying => Sessions.Any(s => s.IsPlaying);

    public IEnumerable<uint> ProcessIds => Sessions.Select(s => s.ProcessId).Distinct();
}

/// <summary>Lists apps that currently own an audio session on any active output device.</summary>
public sealed class AudioAppScanner
{
    private readonly Dictionary<uint, (string Key, string DisplayName)?> _processCache = [];
    private readonly uint _ownProcessId = (uint)Environment.ProcessId;

    public List<AudioApp> Scan(IEnumerable<MMDevice> renderDevices)
    {
        var byKey = new Dictionary<string, (string Display, List<AudioSessionInfo> Sessions)>(StringComparer.OrdinalIgnoreCase);
        var seenPids = new HashSet<uint>();

        foreach (var device in renderDevices)
        {
            SessionCollection sessions;
            try
            {
                var manager = device.AudioSessionManager;
                manager.RefreshSessions();
                sessions = manager.Sessions;
            }
            catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidCastException)
            {
                continue;
            }

            for (int i = 0; i < sessions.Count; i++)
            {
                var session = sessions[i];
                uint pid;
                AudioSessionState state;
                try
                {
                    if (session.IsSystemSoundsSession) continue;
                    pid = session.GetProcessID;
                    state = session.State;
                }
                catch (System.Runtime.InteropServices.COMException)
                {
                    continue;
                }

                if (pid == 0 || pid == _ownProcessId || state == AudioSessionState.AudioSessionStateExpired) continue;

                var process = Describe(pid);
                if (process is null) continue;
                seenPids.Add(pid);

                if (!byKey.TryGetValue(process.Value.Key, out var entry))
                {
                    entry = (process.Value.DisplayName, []);
                    byKey[process.Value.Key] = entry;
                }
                entry.Sessions.Add(new AudioSessionInfo(pid, device.ID, state == AudioSessionState.AudioSessionStateActive));
            }
        }

        foreach (var stale in _processCache.Keys.Where(pid => !seenPids.Contains(pid)).ToList())
            _processCache.Remove(stale);

        return byKey
            .Select(kv => new AudioApp(kv.Key, kv.Value.Display, kv.Value.Sessions))
            .OrderBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private (string Key, string DisplayName)? Describe(uint pid)
    {
        if (_processCache.TryGetValue(pid, out var cached)) return cached;

        (string, string)? result = null;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            string name = process.ProcessName;
            string display = name;
            try
            {
                var description = process.MainModule?.FileVersionInfo.FileDescription;
                if (!string.IsNullOrWhiteSpace(description)) display = description.Trim();
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // Elevated or protected process: keep the process name.
            }
            result = (AppKey.FromProcessName(name), display);
        }
        catch (ArgumentException)
        {
            // Process already exited.
        }

        _processCache[pid] = result;
        return result;
    }
}
