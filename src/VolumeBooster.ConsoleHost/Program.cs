using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using VolumeBooster.Core;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);
if (!WindowsSupport.SupportsProcessLoopback(Environment.OSVersion.Version.Build))
{
    // Preserve one reply per request so the parent can display the reason.
    string reply = JsonSerializer.Serialize(new { Error = WindowsSupport.Requirement });
    while (Console.ReadLine() is not null) Console.WriteLine(reply);
    return;
}

using var devices = new MMDeviceEnumerator();
using var local = new OutputMeter();
using var cable = new OutputMeter();
Mutex? instance = null;
List<AppLevel> sessions = [];
List<BrowserRoute> chrome = [];
string[]? receivers = null;
long refresh = 0;
BoostEngine? engine = null;
EngineSnapshot? snapshot = null;
string? error = null;
try
{
    // Only emit a reply to a poll. A closed stdin is also the parent-death signal.
    while (Console.ReadLine() is string line)
    {
        var request = JsonSerializer.Deserialize<Request>(line)!;
        local.Select(devices, request.Local);
        cable.Select(devices, request.Cable);
        if (request.Changes.Length > 0 || Environment.TickCount64 >= refresh)
        {
            chrome.Clear();
            sessions = SessionMixer.Scan(devices, request.HostKey, request.Changes, chrome);
            receivers = SessionMixer.Receivers(devices);
            refresh = Environment.TickCount64 + 450;
        }
        if (request.Settings is not null)
        {
            if (engine is null)
            {
                instance ??= new Mutex(false, "VolumeBooster.SingleInstance");
                bool acquired;
                try { acquired = instance.WaitOne(0); }
                catch (AbandonedMutexException) { acquired = true; }
                if (acquired)
                {
                    error = null;
                    engine = new BoostEngine(request.Settings, new RoutedLedger(RoutedLedger.DefaultPath))
                    {
                        ConsoleHostKey = request.HostKey
                    };
                    engine.Updated += state => Volatile.Write(ref snapshot, state);
                    engine.Start();
                }
                else error = "Volume Booster 트레이 앱을 종료한 후 다시 연결하세요.";
            }
            else engine.Apply(request.Settings);
        }
        var state = Volatile.Read(ref snapshot);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Local = local.Db(), Cable = cable.Db(), Error = error ?? state?.Error,
            state?.Apps, state?.Sink, state?.Output, state?.SinkCandidates, Sessions = request.Mixer ? sessions : null,
            Chrome = chrome, Receivers = receivers
        }));
    }
}
finally
{
    engine?.Dispose();
    if (engine != null) instance!.ReleaseMutex();
    instance?.Dispose();
}

record Request(string? Local, string? Cable, string HostKey, BoostSettings? Settings, bool Mixer, SessionChange[] Changes);

// Keep energy only. A three-second sliding window includes silence when WASAPI idles.
sealed class OutputMeter : IDisposable
{
    private string? id;
    private WasapiLoopbackCapture? capture;
    private MMDevice? device;
    private readonly Queue<(long Time, double Energy)> blocks = new();
    private double sum;
    private int samplesPerSecond;
    private long started;
    private volatile bool fault;

    public void Select(MMDeviceEnumerator devices, string? next)
    {
        long now = Environment.TickCount64;
        if (next == id && (!fault || now - started < 3000)) return;
        Dispose();
        id = next;
        started = now;
        fault = false;
        if (next is null) return;
        try
        {
            device = devices.GetDevice(next);
            capture = new WasapiLoopbackCapture(device);
            var format = capture.WaveFormat;
            if (format.BitsPerSample != 32 || format.Encoding != WaveFormatEncoding.IeeeFloat)
                throw new NotSupportedException();
            samplesPerSecond = format.SampleRate * format.Channels;
            capture.DataAvailable += OnAudio;
            capture.RecordingStopped += OnStop;
            capture.StartRecording();
        }
        catch (Exception) { fault = true; Dispose(); }
    }

    private void OnStop(object? sender, StoppedEventArgs args)
    {
        if (sender == capture) fault = true;
    }

    private void OnAudio(object? sender, WaveInEventArgs args)
    {
        double energy = 0;
        foreach (float sample in MemoryMarshal.Cast<byte, float>(args.Buffer.AsSpan(0, args.BytesRecorded)))
            energy += (double)sample * sample;
        if (!double.IsFinite(energy)) return;
        lock (blocks)
        {
            if (sender != capture) return;
            sum += energy;
            blocks.Enqueue((Environment.TickCount64, energy));
        }
    }

    public double? Db()
    {
        if (fault || capture is null) return null;
        long now = Environment.TickCount64;
        lock (blocks)
        {
            while (blocks.TryPeek(out var block) && now - block.Time >= 3000)
                sum -= blocks.Dequeue().Energy;
            if (blocks.Count == 0) sum = 0;
            double seconds = Math.Clamp((now - started) / 1000.0, 0.1, 3);
            return Math.Round(10 * Math.Log10(Math.Max(1e-10, sum / (seconds * samplesPerSecond))), 1);
        }
    }

    public void Dispose()
    {
        if (capture != null)
        {
            capture.DataAvailable -= OnAudio;
            capture.RecordingStopped -= OnStop;
            capture.Dispose();
            capture = null;
        }
        device?.Dispose();
        device = null;
        lock (blocks) { blocks.Clear(); sum = 0; }
    }
}
