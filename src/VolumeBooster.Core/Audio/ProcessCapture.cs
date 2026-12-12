using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using VolumeBooster.Core.Interop;

namespace VolumeBooster.Core.Audio;

/// <summary>
/// Captures everything one process (and its children) renders, on a dedicated MTA thread.
/// The capture is taken after the app's own session volume but before any endpoint volume or
/// mute, so it keeps working while the app plays into the muted spare device.
/// </summary>
public sealed class ProcessCapture : IBoostSource, IDisposable
{
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _started = new();
    private volatile bool _stopRequested;
    private volatile float _targetGain;

    private readonly int _bufferMs;

    public ProcessCapture(uint processId, string appKey, WaveFormat format, float gain, int bufferMs = 100)
    {
        _bufferMs = bufferMs;
        ProcessId = processId;
        AppKey = appKey;
        _targetGain = gain;
        Buffer = new BufferedWaveProvider(format, TimeSpan.FromMilliseconds(500))
        {
            DiscardOnBufferOverflow = true,
            ReadFully = false,
        };

        _thread = new Thread(Run) { IsBackground = true, Name = $"capture:{appKey}:{processId}" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public uint ProcessId { get; }

    public string AppKey { get; }

    public BufferedWaveProvider Buffer { get; }

    public float TargetGain
    {
        get => _targetGain;
        set => _targetGain = value;
    }

    /// <summary>Set when activation or capture failed; the capture has stopped.</summary>
    public Exception? Error { get; private set; }

    public bool IsRunning => _thread.IsAlive;

    /// <summary>Bytes received from the loopback stream (diagnostics).</summary>
    public long CapturedBytes => Interlocked.Read(ref _capturedBytes);

    private long _capturedBytes;

    /// <summary>Packet counters (diagnostics; written by the capture thread only).</summary>
    public long Packets { get; private set; }

    public long SilentPackets { get; private set; }

    public long DiscontinuityPackets { get; private set; }

    /// <summary>Waits until the stream is running (or failed). Returns false on failure/timeout.</summary>
    public bool WaitUntilStarted(int timeoutMs) => _started.Wait(timeoutMs) && Error is null;

    private void Run()
    {
        AudioClient? client = null;
        try
        {
            client = ProcessLoopback.ActivateForProcess(ProcessId);
            client.Initialize(
                AudioClientShareMode.Shared,
                AudioClientStreamFlags.Loopback | AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality,
                _bufferMs * 10_000L, // engine buffer, drained every few ms
                0,
                Buffer.WaveFormat,
                Guid.Empty);

            var capture = client.AudioCaptureClient;
            int blockAlign = Buffer.WaveFormat.BlockAlign;
            byte[] chunk = new byte[blockAlign * 4800];
            client.Start();
            _started.Set();

            while (!_stopRequested)
            {
                while (capture.GetNextPacketSize() > 0)
                {
                    IntPtr data = capture.GetBuffer(out int frames, out var flags);
                    int bytes = frames * blockAlign;
                    if (chunk.Length < bytes) chunk = new byte[bytes];

                    Packets++;
                    if ((flags & AudioClientBufferFlags.DataDiscontinuity) != 0) DiscontinuityPackets++;
                    if ((flags & AudioClientBufferFlags.Silent) != 0) { SilentPackets++; Array.Clear(chunk, 0, bytes); }
                    else Marshal.Copy(data, chunk, 0, bytes);

                    capture.ReleaseBuffer(frames);
                    Buffer.AddSamples(chunk, 0, bytes);
                    Interlocked.Add(ref _capturedBytes, bytes);
                }
                Thread.Sleep(3);
            }

            client.Stop();
        }
        catch (Exception e)
        {
            Error = e;
        }
        finally
        {
            client?.Dispose();
            _started.Set();
        }
    }

    public void Dispose()
    {
        _stopRequested = true;
        if (_thread.IsAlive) _thread.Join(2000);
    }
}
