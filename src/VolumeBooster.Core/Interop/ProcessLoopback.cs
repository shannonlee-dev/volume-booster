using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using IAudioClient = NAudio.CoreAudioApi.Interfaces.IAudioClient;

namespace VolumeBooster.Core.Interop;

/// <summary>
/// Opens WASAPI clients through ActivateAudioInterfaceAsync: per-process loopback capture
/// (see WindowsSupport.MinimumBuild) and default-device-following render streams.
/// Call from an MTA thread; the returned client is used on that same thread.
/// </summary>
public static class ProcessLoopback
{
    private const string ProcessLoopbackPath = "VAD\\Process_Loopback";
    /// <summary>DEVINTERFACE_AUDIO_RENDER: a render stream that follows the (per-app) default device.</summary>
    public const string DefaultRenderPath = "{E6327CAD-DCEC-4949-AE8A-991E976A79D2}";

    public static AudioClient ActivateForProcess(uint processId, bool includeProcessTree = true, int timeoutMs = 5000)
    {
        var activation = new ActivationParams
        {
            ActivationType = 1, // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
            TargetProcessId = processId,
            LoopbackMode = includeProcessTree ? 0 : 1,
        };

        IntPtr activationPtr = Marshal.AllocHGlobal(Marshal.SizeOf<ActivationParams>());
        IntPtr propVariantPtr = Marshal.AllocHGlobal(Marshal.SizeOf<PropVariantBlob>());
        try
        {
            Marshal.StructureToPtr(activation, activationPtr, false);
            var blob = new PropVariantBlob
            {
                VarType = 65, // VT_BLOB
                Size = (uint)Marshal.SizeOf<ActivationParams>(),
                Data = activationPtr,
            };
            Marshal.StructureToPtr(blob, propVariantPtr, false);
            return Activate(ProcessLoopbackPath, propVariantPtr, timeoutMs);
        }
        finally
        {
            Marshal.FreeHGlobal(propVariantPtr);
            Marshal.FreeHGlobal(activationPtr);
        }
    }

    public static AudioClient ActivateDefaultRender(int timeoutMs = 5000) => Activate(DefaultRenderPath, IntPtr.Zero, timeoutMs);

    private static AudioClient Activate(string path, IntPtr activationParams, int timeoutMs)
    {
        var handler = new CompletionHandler();
        ActivateAudioInterfaceAsync(path, typeof(IAudioClient).GUID, activationParams, handler, out var operation);
        try
        {
            if (!handler.Completion.Task.Wait(timeoutMs))
                throw new TimeoutException($"Audio interface activation timed out: {path}");
            return new AudioClient((IAudioClient)handler.Completion.Task.Result);
        }
        catch (AggregateException e) when (e.InnerException is not null)
        {
            throw e.InnerException;
        }
        finally
        {
            GC.KeepAlive(operation);
        }
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
    private static extern void ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        void GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
    }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
    }

    /// <summary>Marker so the system may call the handler from any thread.</summary>
    [ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAgileObject;

    private sealed class CompletionHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public TaskCompletionSource<object> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            try
            {
                activateOperation.GetActivateResult(out int hr, out object result);
                if (hr < 0) Completion.TrySetException(Marshal.GetExceptionForHR(hr)!);
                else Completion.TrySetResult(result);
            }
            catch (Exception e)
            {
                Completion.TrySetException(e);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ActivationParams
    {
        public int ActivationType;
        public uint TargetProcessId;
        public int LoopbackMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariantBlob
    {
        public ushort VarType;
        public ushort Reserved1, Reserved2, Reserved3;
        public uint Size;
        public IntPtr Data;
    }
}
