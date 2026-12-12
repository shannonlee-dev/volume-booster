using System.Runtime.InteropServices;

namespace VolumeBooster.Core.Interop;

/// <summary>
/// Per-app output device ("Settings > Sound > Volume mixer > Output device") through the
/// undocumented Windows.Media.Internal.AudioPolicyConfig factory (same API as EarTrumpet uses).
/// The setting is persisted by Windows per app, so callers must undo it on exit.
/// The private COM layout is not guaranteed by the process loopback build check.
/// </summary>
public static class AudioPolicy
{
    private const string Prefix = @"\\?\SWD#MMDEVAPI#";
    private const string RenderSuffix = "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";
    private const int FlowRender = 0;
    private const int RoleConsole = 0;
    private const int RoleMultimedia = 1;

    /// <summary>Formats an MMDevice ID the way the policy API stores it.</summary>
    public static string ToPolicyId(string mmDeviceId) => Prefix + mmDeviceId + RenderSuffix;

    public static bool IsRoutedTo(string? policyId, string mmDeviceId) =>
        !string.IsNullOrEmpty(policyId) && policyId.Contains(mmDeviceId, StringComparison.OrdinalIgnoreCase);

    /// <summary>The app's persisted output (policy format), or null when it follows the system default.</summary>
    public static string? Get(uint processId)
    {
        int hr = Factory().GetPersistedDefaultAudioEndpoint(processId, FlowRender, RoleMultimedia, out IntPtr hstring);
        Marshal.ThrowExceptionForHR(hr);
        try
        {
            IntPtr raw = WindowsGetStringRawBuffer(hstring, out uint length);
            var value = length == 0 ? null : Marshal.PtrToStringUni(raw, (int)length);
            return string.IsNullOrEmpty(value) ? null : value;
        }
        finally
        {
            if (hstring != IntPtr.Zero) WindowsDeleteString(hstring);
        }
    }

    /// <summary>Sets the app's output to a policy-format ID, or back to the system default when null.</summary>
    public static void Set(uint processId, string? policyId)
    {
        var factory = Factory();
        IntPtr hstring = IntPtr.Zero;
        try
        {
            if (!string.IsNullOrEmpty(policyId))
                Marshal.ThrowExceptionForHR(WindowsCreateString(policyId, policyId.Length, out hstring));

            Marshal.ThrowExceptionForHR(factory.SetPersistedDefaultAudioEndpoint(processId, FlowRender, RoleConsole, hstring));
            Marshal.ThrowExceptionForHR(factory.SetPersistedDefaultAudioEndpoint(processId, FlowRender, RoleMultimedia, hstring));
        }
        finally
        {
            if (hstring != IntPtr.Zero) WindowsDeleteString(hstring);
        }
    }

    /// <summary>Clears every app's persisted output choice, including ones the user made by hand.</summary>
    public static void ClearAll() => Marshal.ThrowExceptionForHR(Factory().ClearAllPersistedApplicationDefaultEndpoints());

    // A process without an audio session may fail Get even on supported builds.
    public static string? CheckAvailability() => WindowsSupport.RoutingIssue(() => Factory());

    private static IAudioPolicyConfigFactory Factory()
    {
        const string className = "Windows.Media.Internal.AudioPolicyConfig";
        Marshal.ThrowExceptionForHR(WindowsCreateString(className, className.Length, out IntPtr classId));
        try
        {
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(classId, typeof(IAudioPolicyConfigFactory).GUID, out IntPtr factory));
            try
            {
                return (IAudioPolicyConfigFactory)Marshal.GetObjectForIUnknown(factory);
            }
            finally
            {
                Marshal.Release(factory);
            }
        }
        finally
        {
            WindowsDeleteString(classId);
        }
    }

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, [MarshalAs(UnmanagedType.LPStruct)] Guid iid, out IntPtr factory);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string sourceString, int length, out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);

    // IInspectable-derived. The first 3 slots are IInspectable, then 19 methods we don't use.
    [ComImport, Guid("ab3d4648-e242-459f-b02f-541c70306324"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioPolicyConfigFactory
    {
        void GetIids();
        void GetRuntimeClassName();
        void GetTrustLevel();
        void Unused01(); void Unused02(); void Unused03(); void Unused04(); void Unused05();
        void Unused06(); void Unused07(); void Unused08(); void Unused09(); void Unused10();
        void Unused11(); void Unused12(); void Unused13(); void Unused14(); void Unused15();
        void Unused16(); void Unused17(); void Unused18(); void Unused19();

        [PreserveSig] int SetPersistedDefaultAudioEndpoint(uint processId, int flow, int role, IntPtr deviceId);
        [PreserveSig] int GetPersistedDefaultAudioEndpoint(uint processId, int flow, int role, out IntPtr deviceId);
        [PreserveSig] int ClearAllPersistedApplicationDefaultEndpoints();
    }
}
