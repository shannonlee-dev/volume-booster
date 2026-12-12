// End-to-end check on real hardware.
//   VolumeBooster.SelfTest            run the test (plays a quiet 997 Hz tone for ~15 s)
//   VolumeBooster.SelfTest tone <ms>  child mode: render the tone on a default-following stream
//   VolumeBooster.SelfTest stranded   boosted app exits while parked: ledger, live repair, registry cleanup on shutdown
//   VolumeBooster.SelfTest policy <pid>  show the app's persisted output device
//   VolumeBooster.SelfTest devices [unmute]  list output devices (optionally unmute all)
//   VolumeBooster.SelfTest playtest   check that a plain WasapiOut tone measures at its level
//   VolumeBooster.SelfTest latency [prebuffer backlog trimTo outLatency captureBuffer]  measure added delay (ms)
// Set VB_SWEEP=1 to print a frequency sweep around the tone.
//
// It measures the tone level on the real output's loopback (so other sounds playing at the
// same time barely matter), boosts the tone process through BoostEngine and checks the ratio.

using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using VolumeBooster.Core;
using VolumeBooster.Core.Interop;

if (!WindowsSupport.SupportsProcessLoopback(Environment.OSVersion.Version.Build))
{
    Console.Error.WriteLine(WindowsSupport.Requirement);
    return 1;
}

const double ToneHz = 997; // off the musical grid, so background music leaks in less
const float ToneAmplitude = 0.02f;

if (args is ["tone", var msText])
{
    RunTone(int.Parse(msText));
    return 0;
}

if (args is ["beeps", var beepMs])
{
    LatencyTest.RunBeeps(int.Parse(beepMs));
    return 0;
}

if (args is ["capture-latency"]) return LatencyTest.RunCaptureOnly();

if (args is ["stranded"]) return StrandedTest.Run();

if (args is ["latency", ..])
{
    // latency [prebufferMs maxBacklogMs trimToMs outputLatencyMs captureBufferMs]
    var n = args.Skip(1).Select(int.Parse).ToArray();
    var tuning = n.Length == 5 ? new BoostTuning(n[0], n[1], n[2], n[3], n[4]) : BoostTuning.Default;
    return LatencyTest.Run(tuning);
}

if (args is ["policy-check"])
{
    string? issue = AudioPolicy.CheckAvailability();
    Console.WriteLine(issue ?? "Windows audio policy interface available.");
    return issue is null ? 0 : 1;
}

if (args is ["policy", var pidText])
{
    Console.WriteLine($"pid {pidText}: '{AudioPolicy.Get(uint.Parse(pidText))}'");
    return 0;
}

if (args is ["devices"] or ["devices", "unmute"])
{
    foreach (var d in new MMDeviceEnumerator().EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
    {
        if (args.Length == 2 && d.AudioEndpointVolume.Mute) d.AudioEndpointVolume.Mute = false;
        Console.WriteLine($"{d.FriendlyName}: vol={d.AudioEndpointVolume.MasterVolumeLevelScalar:F2} mute={d.AudioEndpointVolume.Mute}");
    }
    return 0;
}

if (args is ["playtest"])
{
    using var meter0 = new ToneMeter(ToneHz);
    var dev = new MMDeviceEnumerator().GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
    Console.WriteLine($"device mix format: {dev.AudioClient.MixFormat} ch={dev.AudioClient.MixFormat.Channels}");
    foreach (var (name, sync, lat) in new[] { ("event 30ms", true, 30), ("poll 100ms", false, 100) })
    {
        var gen = new NAudio.Wave.SampleProviders.SignalGenerator(48000, 2) { Frequency = ToneHz, Gain = 0.04, Type = NAudio.Wave.SampleProviders.SignalGeneratorType.Sin };
        using var outDev = new WasapiOut(dev, AudioClientShareMode.Shared, sync, lat);
        outDev.Init(gen.ToWaveProvider());
        outDev.Play();
        Thread.Sleep(800);
        Console.WriteLine($"{name}: played 0.04 -> measured {meter0.Measure(1000):F5}  outFmt={outDev.OutputWaveFormat}");
        outDev.Stop();
    }
    return 0;
}

var failures = new List<string>();
// The tone must come from a different executable: Windows stores per-app routing per exe,
// so routing a copy of ourselves would also move this process's output. "dotnet <dll>" runs
// the same code under dotnet.exe.
using var meter = new ToneMeter(ToneHz);
Thread.Sleep(300);
double floor = meter.Measure(1000);
Console.WriteLine($"background at {ToneHz} Hz before the tone: {floor:F5}");
meter.Floor = floor;
var child = Process.Start(new ProcessStartInfo("dotnet", $"\"{typeof(ToneMeter).Assembly.Location}\" tone 20000") { UseShellExecute = false })!;
string ledgerPath = Path.Combine(Path.GetTempPath(), $"vb-selftest-ledger-{Environment.ProcessId}.json");
BoostEngine? engine = null;
var lastSnapshot = default(EngineSnapshot);

try
{
    Thread.Sleep(1500);

    double baseline = meter.Measure(1000);
    Console.WriteLine($"baseline (100%, not boosted): {baseline:F5}");
    if (baseline < 0.001) failures.Add("tone not audible on the output loopback before boosting");

    var settings = new BoostSettings();
    string key = AppKey.FromProcessName(child.ProcessName);
    settings.Apps[key] = new AppBoost { Enabled = true, Percent = 200 };

    engine = new BoostEngine(settings, new RoutedLedger(ledgerPath), TimeSpan.FromMilliseconds(250));
    engine.Updated += s => lastSnapshot = s;
    engine.Start();

    foreach (var percent in new[] { 200, 400, 50 })
    {
        settings.Apps[key].Percent = percent;
        engine.Apply(settings);
        Thread.Sleep(2000);
        double level = meter.Measure(1000);
        double ratio = level / baseline;
        double expected = percent / 100.0;
        var app = lastSnapshot?.Apps.FirstOrDefault(a => a.Key == key);
        Console.WriteLine($"{percent,3}%: level {level:F5}  ratio {ratio:F2} (expected {expected:F2})  boosting={app?.IsBoosting} sink={lastSnapshot?.Sink?.Name} err={app?.Error ?? lastSnapshot?.Error}");
        Console.WriteLine($"      diag: {lastSnapshot?.Diagnostics}");
        if (Math.Abs(ratio - expected) > expected * 0.2) failures.Add($"{percent}%: ratio {ratio:F2}, expected {expected:F2}");
    }

    foreach (var line in engine.RecentLog.TakeLast(5)) Console.WriteLine($"  log: {line}");
    string? routedWhileBoosting = AudioPolicy.Get((uint)child.Id);
    Console.WriteLine($"routing while boosted: {routedWhileBoosting}");
    if (routedWhileBoosting is null) failures.Add("app was not moved to the spare device");

    engine.Dispose();
    engine = null;
    Thread.Sleep(1500);

    double after = meter.Measure(1000);
    string? routedAfter = AudioPolicy.Get((uint)child.Id);
    Console.WriteLine($"after stop: level {after:F5}  ratio {after / baseline:F2} (expected 1.00)  routing='{routedAfter}'");
    if (Math.Abs(after / baseline - 1) > 0.2) failures.Add($"after stop: ratio {after / baseline:F2}, expected 1.00");
    if (routedAfter is not null) failures.Add("app still routed after stop");
}
finally
{
    engine?.Dispose();
    try { AudioPolicy.Set((uint)child.Id, null); } catch { }
    if (!child.HasExited) child.Kill();
    File.Delete(ledgerPath);
}

Console.WriteLine(failures.Count == 0 ? "PASS" : "FAIL:\n  " + string.Join("\n  ", failures));
return failures.Count == 0 ? 0 : 1;

static void RunTone(int durationMs)
{
    using var client = ProcessLoopback.ActivateDefaultRender();
    var format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
    client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality, 1_000_000, 0, format, Guid.Empty);
    var render = client.AudioRenderClient;
    int bufferFrames = client.BufferSize;
    client.Start();

    double phase = 0;
    var clock = Stopwatch.StartNew();
    while (clock.ElapsedMilliseconds < durationMs)
    {
        int free = bufferFrames - client.CurrentPadding;
        if (free > 0)
        {
            IntPtr data = render.GetBuffer(free);
            var samples = new float[free * 2];
            for (int i = 0; i < free; i++)
            {
                float v = (float)(ToneAmplitude * Math.Sin(phase));
                phase += 2 * Math.PI * ToneHz / 48000;
                samples[2 * i] = v;
                samples[2 * i + 1] = v;
            }
            Marshal.Copy(samples, 0, data, samples.Length);
            render.ReleaseBuffer(free, AudioClientBufferFlags.None);
        }
        Thread.Sleep(10);
    }
    client.Stop();
}

/// <summary>Loopback of the real output with a Goertzel filter at one frequency.</summary>
sealed class ToneMeter : IDisposable
{
    private readonly WasapiLoopbackCapture _capture;
    private readonly double _frequency;
    private readonly List<float> _window = [];
    private readonly object _gate = new();
    private bool _collecting;

    /// <summary>Background level at the tone frequency, removed from readings (power subtraction).</summary>
    public double Floor { get; set; }

    public ToneMeter(double frequency)
    {
        _frequency = frequency;
        _capture = new WasapiLoopbackCapture();
        _capture.DataAvailable += OnData;
        _capture.StartRecording();
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        int channels = _capture.WaveFormat.Channels;
        lock (_gate)
        {
            if (!_collecting) return;
            for (int i = 0; i + 4 * channels <= e.BytesRecorded; i += 4 * channels)
                _window.Add(BitConverter.ToSingle(e.Buffer, i)); // left channel, mix format is float
        }
    }

    public double Measure(int milliseconds)
    {
        lock (_gate) { _window.Clear(); _collecting = true; }
        Thread.Sleep(milliseconds);
        float[] samples;
        lock (_gate) { _collecting = false; samples = _window.ToArray(); }
        if (samples.Length == 0) return 0;
        if (Environment.GetEnvironmentVariable("VB_SWEEP") == "1")
        {
            double best = 0, bestF = 0;
            for (double f = 400; f <= 480; f += 0.5) { var m = Goertzel(samples, f); if (m > best) { best = m; bestF = f; } }
            double rms = Math.Sqrt(samples.Average(x => (double)x * x));
            Console.WriteLine($"      sweep: peak {best:F5} at {bestF} Hz, rms {rms:F5} (sine rms*1.414={rms * 1.414:F5}), rate {_capture.WaveFormat.SampleRate}");
        }
        // Average over 100 ms windows: measures level, not long-term phase coherence, so a tiny
        // clock difference between the spare device and the output doesn't read as a level drop.
        int window = _capture.WaveFormat.SampleRate / 10;
        var levels = new List<double>();
        for (int start = 0; start + window <= samples.Length; start += window)
            levels.Add(Goertzel(samples[start..(start + window)], _frequency));
        if (Environment.GetEnvironmentVariable("VB_SWEEP") == "1")
            Console.WriteLine($"      1s-coherent {Goertzel(samples, _frequency):F5} vs 100ms-avg {levels.DefaultIfEmpty(0).Average():F5}");
        double level = levels.Count == 0 ? 0 : levels.Average();
        return Math.Sqrt(Math.Max(level * level - Floor * Floor, 0));
    }

    private double Goertzel(float[] samples, double frequency)
    {
        double w = 2 * Math.PI * frequency / _capture.WaveFormat.SampleRate;
        double coeff = 2 * Math.Cos(w), s1 = 0, s2 = 0;
        foreach (var x in samples)
        {
            double s0 = x + coeff * s1 - s2;
            s2 = s1;
            s1 = s0;
        }
        double power = s1 * s1 + s2 * s2 - coeff * s1 * s2;
        return 2 * Math.Sqrt(Math.Max(power, 0)) / samples.Length;
    }

    public void Dispose()
    {
        _capture.StopRecording();
        _capture.Dispose();
    }
}
