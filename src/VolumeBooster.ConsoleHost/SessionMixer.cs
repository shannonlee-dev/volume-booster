using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

record BrowserRoute(string Output, float Peak, bool Muted);
record SessionChange(string Key, int? Percent, bool? Mute);
record AppLevel(string Key, string Name, int Percent, bool Muted, bool Playing, string Output);

static class SessionMixer
{
    // A process can own multiple sessions, including one per device.
    public static List<AppLevel> Scan(MMDeviceEnumerator devices, string host, SessionChange[] changes,
                                      List<BrowserRoute> chrome)
    {
        var found = new Dictionary<string, AppLevel>();
        foreach (var endpoint in devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using var device = endpoint;
            try
            {
                var manager = endpoint.AudioSessionManager;
                manager.RefreshSessions();
                var sessions = manager.Sessions;
                for (int i = 0; i < sessions.Count; i++)
                {
                    try
                    {
                        using var session = sessions[i];
                        if (session.State == AudioSessionState.AudioSessionStateExpired) continue;
                        string name = "시스템 소리", key = "@system";
                        if (!session.IsSystemSoundsSession)
                        {
                            if (session.GetProcessID == 0 || session.GetProcessID == Environment.ProcessId)
                                continue;
                            using var proc = Process.GetProcessById((int)session.GetProcessID);
                            name = proc.ProcessName;
                            key = name.ToLowerInvariant();
                            if (key == host || key == "speaking_recorder") continue;
                        }
                        var volume = session.SimpleAudioVolume;
                        foreach (var change in changes)
                        {
                            if (change.Key != key) continue;
                            if (change.Percent is int value) volume.Volume = Math.Clamp(value, 0, 100) / 100f;
                            if (change.Mute is bool muted) volume.Mute = muted;
                        }
                        bool active = session.State == AudioSessionState.AudioSessionStateActive;
                        if (key == "chrome" && active)
                        {
                            float peak = 0;
                            try { peak = session.AudioMeterInformation.MasterPeakValue; }
                            catch (System.Runtime.InteropServices.COMException) { }
                            chrome.Add(new(endpoint.FriendlyName, peak, volume.Mute || volume.Volume <= 0));
                        }
                        if (found.TryGetValue(key, out var old) && !active && old.Playing) continue;
                        found[key] = new(key, name, (int)Math.Round(volume.Volume * 100), volume.Mute,
                                         active, endpoint.FriendlyName);
                    }
                    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
                        or System.Runtime.InteropServices.COMException or System.ComponentModel.Win32Exception)
                    { /* session exited */ }
                }
            }
            catch (System.Runtime.InteropServices.COMException) { /* endpoint removed */ }
        }
        return found.Values.OrderBy(v => v.Name).ToList();
    }

    // Active capture sessions on CABLE Output, not apps merely configured to use it.
    public static string[]? Receivers(MMDeviceEnumerator devices)
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var endpoint in devices.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                using var device = endpoint;
                if (!device.FriendlyName.StartsWith("CABLE Output", StringComparison.OrdinalIgnoreCase))
                    continue;
                var manager = device.AudioSessionManager;
                manager.RefreshSessions();
                var sessions = manager.Sessions;
                for (int i = 0; i < sessions.Count; i++)
                {
                    using var session = sessions[i];
                    if (session.State != AudioSessionState.AudioSessionStateActive) continue;
                    try
                    {
                        using var proc = Process.GetProcessById((int)session.GetProcessID);
                        names.Add(proc.ProcessName);
                    }
                    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
                        or System.ComponentModel.Win32Exception)
                    {
                        names.Add("이름 확인 불가");
                    }
                }
            }
            return names.ToArray();
        }
        catch (System.Runtime.InteropServices.COMException) { return null; }
    }
}
