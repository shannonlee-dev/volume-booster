namespace VolumeBooster.Core;

public sealed record DeviceInfo(string Id, string Name);

/// <summary>
/// Picks the spare output device that boosted apps are moved to. Their original sound goes there
/// (muted), while the boosted copy plays on the real output.
/// </summary>
public static class SinkSelector
{
    private static readonly string[] PreferredNameHints = ["Digital Output", "SPDIF", "S/PDIF", "디지털 출력"];

    public static IReadOnlyList<DeviceInfo> Candidates(IEnumerable<DeviceInfo> activeRenderDevices, string outputDeviceId) =>
        activeRenderDevices.Where(d => !string.Equals(d.Id, outputDeviceId, StringComparison.OrdinalIgnoreCase)).ToList();

    public static DeviceInfo? Choose(IEnumerable<DeviceInfo> activeRenderDevices, string outputDeviceId, string? preferredId)
    {
        var candidates = Candidates(activeRenderDevices, outputDeviceId);
        if (preferredId is not null)
        {
            var preferred = candidates.FirstOrDefault(d => string.Equals(d.Id, preferredId, StringComparison.OrdinalIgnoreCase));
            if (preferred is not null) return preferred;
        }

        return candidates.FirstOrDefault(d => PreferredNameHints.Any(h => d.Name.Contains(h, StringComparison.OrdinalIgnoreCase)))
            ?? candidates.FirstOrDefault();
    }
}

// A console shares the PC with a live virtual microphone. Never send playback
// to a virtual cable, or substitute a different device for a missing selection.
public static class ConsoleRouting
{
    public static bool Physical(DeviceInfo device) =>
        !device.Name.Contains("CABLE", StringComparison.OrdinalIgnoreCase)
        && !device.Name.Contains("Virtual", StringComparison.OrdinalIgnoreCase)
        && !device.Name.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase);

    public static DeviceInfo? Choose(IEnumerable<DeviceInfo> devices, DeviceInfo output, string? preferred)
    {
        if (!Physical(output)) return null;
        var candidates = SinkSelector.Candidates(devices.Where(Physical), output.Id);
        if (preferred is not null) return candidates.FirstOrDefault(d => d.Id == preferred);
        return candidates.FirstOrDefault(d => new[] { "Digital Output", "SPDIF", "S/PDIF", "디지털 출력" }
            .Any(h => d.Name.Contains(h, StringComparison.OrdinalIgnoreCase)));
    }
}
