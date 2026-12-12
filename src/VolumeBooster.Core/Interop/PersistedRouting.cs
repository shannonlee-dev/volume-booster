using System.Security;
using Microsoft.Win32;

namespace VolumeBooster.Core.Interop;

/// <summary>
/// Where Windows keeps the per-app output choices that <see cref="AudioPolicy"/> sets: one key per
/// executable under HKCU, default value = the exe path, "&lt;flow&gt;_&lt;role&gt;" values = the device.
/// The audio service only reads it when it starts (at boot) and works from memory afterwards, so
/// editing it does not change anything in the current session; it is the only way to undo the
/// routing of an app that has no live process left, so the next boot starts clean.
/// </summary>
public static class PersistedRouting
{
    public const string DefaultRootPath = @"Software\Microsoft\Multimedia\Audio\DefaultEndpoint";

    /// <summary>
    /// Removes the remembered output of the given apps where it points at one of the given devices
    /// (MMDevice IDs). Other apps, and outputs pointing elsewhere (chosen by the user), are kept.
    /// Returns the app keys that had something removed.
    /// </summary>
    public static IReadOnlyList<string> ClearParked(IEnumerable<string> appKeys, IEnumerable<string> deviceIds, string rootPath = DefaultRootPath)
    {
        var keys = appKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var devices = deviceIds.ToList();
        var cleared = new List<string>();
        if (keys.Count == 0 || devices.Count == 0) return cleared;

        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(rootPath, writable: true);
            if (root is null) return cleared;

            foreach (var name in root.GetSubKeyNames())
            {
                try
                {
                    using var entry = root.OpenSubKey(name, writable: true);
                    if (entry?.GetValue("") is not string exePath) continue;
                    string appKey = AppKey.FromProcessName(Path.GetFileNameWithoutExtension(exePath));
                    if (!keys.Contains(appKey)) continue;

                    bool removed = false;
                    foreach (var valueName in entry.GetValueNames())
                    {
                        if (valueName.Length == 0 || valueName.EndsWith("_p", StringComparison.Ordinal)) continue;
                        if (entry.GetValue(valueName) is not string target || !devices.Any(d => AudioPolicy.IsRoutedTo(target, d))) continue;
                        entry.DeleteValue(valueName, throwOnMissingValue: false);
                        entry.DeleteValue(valueName + "_p", throwOnMissingValue: false);
                        removed = true;
                    }
                    if (removed) cleared.Add(appKey);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
                {
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
        {
        }
        return cleared;
    }
}
