using NAudio.CoreAudioApi;
using NAudio.Wave;
using VolumeBooster.Core.Audio;
using VolumeBooster.Core.Interop;

namespace VolumeBooster.Core;

public sealed record AppState(string Key, string DisplayName, bool IsPlaying, int? EffectivePercent, bool IsBoosting, string? Error);

/// <summary>
/// Buffer sizes that trade latency against dropouts. Defaults were measured on real hardware
/// (SelfTest "latency"): ~66–70 ms added delay with no underruns in 15 s; a 10–12 ms prebuffer
/// started dropping out. The mixer grows a source's prebuffer by itself after underruns.
/// </summary>
public sealed record BoostTuning(int PrebufferMs = 15, int MaxBacklogMs = 60, int TrimToMs = 25, int OutputLatencyMs = 20, int CaptureBufferMs = 100)
{
    public static BoostTuning Default { get; } = new();
}

public sealed record EngineSnapshot(
    IReadOnlyList<AppState> Apps,
    DeviceInfo? Output,
    DeviceInfo? Sink,
    IReadOnlyList<DeviceInfo> SinkCandidates,
    string? Error,
    string Diagnostics = "");

/// <summary>
/// Boosts chosen apps above 100%:
/// app → moved to a muted spare output → captured per process → gain + limiter → real output.
/// All audio/COM work runs on one MTA thread. Settings come in through <see cref="Apply"/>;
/// state goes out through <see cref="Updated"/> (raised on the engine thread).
/// </summary>
public sealed class BoostEngine : IDisposable
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private readonly RoutedLedger _ledger;
    private readonly object _settingsGate = new();
    private readonly Dictionary<uint, Routed> _routed = [];
    private readonly Dictionary<uint, DateTime> _retryAfter = [];
    private readonly Dictionary<string, string> _appErrors = new(StringComparer.OrdinalIgnoreCase);
    private BoostSettings _settings;
    private bool _clearAllRequested;
    private volatile bool _stopRequested;

    private MMDeviceEnumerator? _enumerator;
    private AudioAppScanner? _scanner;
    private DeviceInfo? _output;
    private DeviceInfo? _sink;
    private MMDevice? _sinkDevice;
    private bool? _sinkOriginalMute;
    private BoostMixer? _mixer;
    private WasapiOut? _player;
    private volatile bool _playerFailed;
    private string? _playerError;
    private readonly List<string> _log = [];

    private void Log(string message)
    {
        lock (_log)
        {
            _log.Add($"{DateTime.Now:HH:mm:ss.fff} {message}");
            if (_log.Count > 20) _log.RemoveAt(0);
        }
    }

    public IReadOnlyList<string> RecentLog
    {
        get { lock (_log) return _log.ToList(); }
    }

    public BoostEngine(BoostSettings settings, RoutedLedger ledger, TimeSpan? tickInterval = null, BoostTuning? tuning = null)
    {
        _settings = settings.Clone();
        _ledger = ledger;
        TickInterval = tickInterval ?? TimeSpan.FromSeconds(1);
        Tuning = tuning ?? BoostTuning.Default;
        _thread = new Thread(Run) { IsBackground = true, Name = "boost-engine" };
        _thread.SetApartmentState(ApartmentState.MTA);
    }

    public TimeSpan TickInterval { get; }

    public BoostTuning Tuning { get; }

    private static readonly string OwnAppKey = AppKey.FromProcessName(System.Diagnostics.Process.GetCurrentProcess().ProcessName);

    // Set by the console host only. Its own microphone path must not be redirected.
    public string? ConsoleHostKey { get; init; }

    public event Action<EngineSnapshot>? Updated;

    public void Start() => _thread.Start();

    public void Apply(BoostSettings settings)
    {
        lock (_settingsGate) _settings = settings.Clone();
        _wake.Set();
    }

    /// <summary>Also clears per-app output choices Windows remembers for every app (last-resort reset).</summary>
    public void RequestClearAllAppRouting()
    {
        lock (_settingsGate) _clearAllRequested = true;
        _wake.Set();
    }

    private void Run()
    {
        if (AudioPolicy.CheckAvailability() is { } issue)
        {
            Publish([], issue);
            return;
        }

        _enumerator = new MMDeviceEnumerator();
        _scanner = new AudioAppScanner();
        try
        {
            while (!_stopRequested)
            {
                try
                {
                    Tick();
                }
                catch (Exception e)
                {
                    Publish([], $"내부 오류: {e.Message}");
                }
                _wake.WaitOne(TickInterval);
            }
        }
        finally
        {
            TearDown();
            ReleaseLeftovers();
            _enumerator.Dispose();
        }
    }

    private void Tick()
    {
        BoostSettings settings;
        bool clearAll;
        lock (_settingsGate)
        {
            settings = _settings;
            clearAll = _clearAllRequested;
            _clearAllRequested = false;
        }

        if (clearAll)
        {
            TearDown();
            AudioPolicy.ClearAll();
        }

        var devices = _enumerator!.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).ToList();
        var infos = devices.Select(d => new DeviceInfo(d.ID, d.FriendlyName)).ToList();

        MMDevice defaultDevice;
        try
        {
            defaultDevice = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            TearDown();
            Publish([], "출력 장치가 없습니다.");
            return;
        }

        var output = new DeviceInfo(defaultDevice.ID, defaultDevice.FriendlyName);
        var sink = ConsoleHostKey is null
            ? SinkSelector.Choose(infos, output.Id, settings.SinkDeviceId)
            : ConsoleRouting.Choose(infos, output, settings.SinkDeviceId);

        if (_output?.Id != output.Id || _sink?.Id != sink?.Id || _playerFailed)
        {
            Log($"rebuild: output {_output?.Name} -> {output.Name}, sink {_sink?.Name} -> {sink?.Name}, playerFailed={_playerFailed} {_playerError}; devices: {string.Join(" | ", infos.Select(i => i.Name))}");
            TearDown();
            _output = output;
            _sink = sink;
            _sinkDevice = sink is null ? null : devices.First(d => d.ID == sink.Id);
            _playerFailed = false;
            int rate = defaultDevice.AudioClient.MixFormat.SampleRate;
            _mixer = new BoostMixer(rate, 2, Tuning.PrebufferMs, Tuning.MaxBacklogMs, Tuning.TrimToMs);
        }

        var apps = _scanner!.Scan(devices);
        var candidates = SinkSelector.Candidates(infos, output.Id);

        if (ConsoleHostKey is not null)
        {
            apps.RemoveAll(a => a.Key == ConsoleHostKey || a.Key == "speaking_recorder");
            candidates = candidates.Where(ConsoleRouting.Physical).ToList();
        }
        if (sink is null)
        {
            Publish(ToStates(apps, settings), "실제 기본 출력과 별도의 사용하지 않는 우회 장치가 필요합니다.", candidates);
            return;
        }

        ReleaseStaleSinkMute(devices);
        ReleaseStaleRouting(apps, settings, sink);
        Reconcile(apps, settings, defaultDevice);
        Publish(ToStates(apps, settings), null, candidates);
    }

    /// <summary>Moves back apps a previous run left on the spare device (e.g. after a crash).</summary>
    private void ReleaseStaleRouting(List<AudioApp> apps, BoostSettings settings, DeviceInfo sink)
    {
        foreach (var app in apps)
        {
            if (!_ledger.Contains(app.Key) || BoostPlanner.EffectivePercent(settings, app.Key) is not null) continue;
            if (app.ProcessIds.Any(_routed.ContainsKey)) continue;

            bool anyFailed = false;
            foreach (var pid in app.ProcessIds)
            {
                try
                {
                    if (IsParked(AudioPolicy.Get(pid), sink.Id)) AudioPolicy.Set(pid, null);
                }
                catch (Exception)
                {
                    anyFailed = true;
                }
            }
            if (!anyFailed) _ledger.Remove(app.Key);
        }
    }

    private void Reconcile(List<AudioApp> apps, BoostSettings settings, MMDevice outputDevice)
    {
        var wanted = new Dictionary<uint, (string Key, int Percent)>();
        foreach (var app in apps)
        {
            // Routing is stored per executable; routing our own exe would move our output too.
            if (app.Key == OwnAppKey) continue;
            if (BoostPlanner.EffectivePercent(settings, app.Key) is not int percent) continue;
            foreach (var pid in app.ProcessIds) wanted[pid] = (app.Key, percent);
        }

        // Stop what is no longer wanted, or whose capture died.
        foreach (var (pid, routed) in _routed.ToList())
        {
            bool dead = routed.Capture.Error is not null || !routed.Capture.IsRunning;
            if (!wanted.ContainsKey(pid) || dead)
            {
                if (dead)
                {
                    _appErrors[routed.Key] = routed.Capture.Error?.Message ?? "캡처가 중단되었습니다.";
                    _retryAfter[pid] = DateTime.UtcNow + RetryDelay;
                }
                Unroute(pid);
            }
        }

        // Start what is newly wanted.
        foreach (var (pid, (key, percent)) in wanted)
        {
            if (_routed.TryGetValue(pid, out var existing))
            {
                existing.Capture.TargetGain = Gain.ToLinear(percent);
                continue;
            }
            if (_retryAfter.TryGetValue(pid, out var until) && DateTime.UtcNow < until) continue;
            Route(pid, key, percent);
        }

        foreach (var pid in _retryAfter.Keys.Where(pid => !wanted.ContainsKey(pid)).ToList()) _retryAfter.Remove(pid);
        foreach (var key in _appErrors.Keys.Where(k => !wanted.Values.Any(w => w.Key == k)).ToList()) _appErrors.Remove(key);

        UpdateOutput(outputDevice);
    }

    private void Route(uint pid, string key, int percent)
    {
        var capture = new ProcessCapture(pid, key, _mixer!.WaveFormat, Gain.ToLinear(percent), Tuning.CaptureBufferMs);
        if (!capture.WaitUntilStarted(5000))
        {
            _appErrors[key] = capture.Error?.Message ?? "캡처를 시작하지 못했습니다.";
            _retryAfter[pid] = DateTime.UtcNow + RetryDelay;
            capture.Dispose();
            return;
        }

        string? original;
        try
        {
            original = AudioPolicy.Get(pid);
            if (AudioPolicy.IsRoutedTo(original, _sink!.Id)) original = null; // leftover from a crash
            _ledger.AddSink(_sink.Id);
            _ledger.Add(key);
            MuteSink();
            AudioPolicy.Set(pid, AudioPolicy.ToPolicyId(_sink.Id));
        }
        catch (Exception e)
        {
            _appErrors[key] = $"출력 장치를 바꾸지 못했습니다: {e.Message}";
            _retryAfter[pid] = DateTime.UtcNow + RetryDelay;
            capture.Dispose();
            if (!_routed.Values.Any(r => r.Key == key)) _ledger.Remove(key);
            return;
        }

        _mixer.Add(capture);
        _routed[pid] = new Routed(key, capture, original);
        _appErrors.Remove(key);
    }

    private void Unroute(uint pid)
    {
        if (!_routed.Remove(pid, out var routed)) return;

        bool movedBack;
        try
        {
            AudioPolicy.Set(pid, routed.OriginalPolicyId);
            movedBack = true;
        }
        catch (Exception)
        {
            // The process already exited. Windows keeps the whole exe parked on the spare device
            // until one of its live processes is moved back, so it must stay in the ledger:
            // ReleaseStaleRouting fixes it when it plays again, ReleaseLeftovers on exit.
            movedBack = false;
        }

        // Let the app's stream move back before its boosted copy disappears.
        _mixer?.Remove(routed.Capture);
        routed.Capture.Dispose();

        if (movedBack && !_routed.Values.Any(r => r.Key == routed.Key)) _ledger.Remove(routed.Key);
        if (_routed.Count == 0) RestoreSink();
    }

    private void UpdateOutput(MMDevice outputDevice)
    {
        if (_routed.Count > 0 && _player is null)
        {
            var player = new WasapiOut(outputDevice, AudioClientShareMode.Shared, true, Tuning.OutputLatencyMs);
            player.PlaybackStopped += (_, e) =>
            {
                if (e.Exception is not null)
                {
                    _playerError = e.Exception.ToString();
                    _playerFailed = true;
                }
                _wake.Set();
            };
            player.Init(_mixer!.ToWaveProvider());
            player.Play();
            _player = player;
        }
        else if (_routed.Count == 0 && _player is not null)
        {
            StopPlayer();
        }
    }

    private void StopPlayer()
    {
        if (_player is null) return;
        try
        {
            _player.Stop();
        }
        catch (Exception)
        {
        }
        _player.Dispose();
        _player = null;
    }

    /// <summary>A previous run muted a spare device and never unmuted it (crash): restore it.</summary>
    private void ReleaseStaleSinkMute(List<MMDevice> devices)
    {
        if (_sinkOriginalMute is not null || _ledger.MutedSink is not { } stale) return;
        var device = devices.FirstOrDefault(d => d.ID == stale.DeviceId);
        if (device is null) return; // unplugged; try again when it's back
        try
        {
            device.AudioEndpointVolume.Mute = stale.OriginalMute;
            _ledger.SetMutedSink(null);
        }
        catch (Exception)
        {
        }
    }

    private void MuteSink()
    {
        if (_sinkDevice is null || _sinkOriginalMute is not null) return;
        try
        {
            bool original = _sinkDevice.AudioEndpointVolume.Mute;
            if (_ledger.MutedSink is { } leftover && leftover.DeviceId == _sinkDevice.ID) original = leftover.OriginalMute;
            _ledger.SetMutedSink(new SinkMuteRecord(_sinkDevice.ID, original)); // record before touching it
            _sinkOriginalMute = original;
            _sinkDevice.AudioEndpointVolume.Mute = true;
        }
        catch (Exception)
        {
            _sinkOriginalMute = null;
        }
    }

    private void RestoreSink()
    {
        if (_sinkDevice is null || _sinkOriginalMute is not bool original) return;
        try
        {
            _sinkDevice.AudioEndpointVolume.Mute = original;
            _ledger.SetMutedSink(null);
        }
        catch (Exception)
        {
        }
        _sinkOriginalMute = null;
    }

    private bool IsParked(string? policyId, string? currentSinkId) =>
        (currentSinkId is not null && AudioPolicy.IsRoutedTo(policyId, currentSinkId))
        || _ledger.Sinks.Any(s => AudioPolicy.IsRoutedTo(policyId, s));

    /// <summary>
    /// On exit: apps still in the ledger exited while parked (or never played again). Move back the
    /// ones that have a live process; for the rest, clear Windows' remembered choice in the registry
    /// so they play normally after the next boot even if this program is not started. They stay in
    /// the ledger, because until then the audio service keeps the old choice in memory.
    /// </summary>
    private void ReleaseLeftovers()
    {
        foreach (var key in _ledger.Apps)
        {
            if (key == OwnAppKey) continue;
            if (MoveBackLiveProcess(key)) _ledger.Remove(key);
        }

        var cleared = PersistedRouting.ClearParked(_ledger.Apps, _ledger.Sinks);
        if (cleared.Count > 0) Log($"cleared remembered routing of exited apps: {string.Join(", ", cleared)}");
    }

    /// <summary>True when the app is known to be back on its normal output.</summary>
    private bool MoveBackLiveProcess(string appKey)
    {
        System.Diagnostics.Process[] processes;
        try
        {
            processes = System.Diagnostics.Process.GetProcessesByName(appKey);
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        bool back = false;
        foreach (var process in processes)
        {
            using (process)
            {
                if (back) continue;
                try
                {
                    uint pid = (uint)process.Id;
                    if (IsParked(AudioPolicy.Get(pid), null)) AudioPolicy.Set(pid, null);
                    back = true;
                }
                catch (Exception)
                {
                    // Exited meanwhile, or a process Windows won't take (e.g. no audio): try the next.
                }
            }
        }
        return back;
    }

    private void TearDown()
    {
        foreach (var pid in _routed.Keys.ToList()) Unroute(pid);
        StopPlayer();
        RestoreSink();
        _output = null;
        _sink = null;
        _sinkDevice = null;
        _mixer = null;
    }

    private List<AppState> ToStates(List<AudioApp> apps, BoostSettings settings) =>
        apps.Select(a => new AppState(
                a.Key,
                a.DisplayName,
                a.IsPlaying,
                BoostPlanner.EffectivePercent(settings, a.Key),
                a.ProcessIds.Any(_routed.ContainsKey),
                _appErrors.GetValueOrDefault(a.Key)))
            .ToList();

    private void Publish(IReadOnlyList<AppState> apps, string? error, IReadOnlyList<DeviceInfo>? candidates = null) =>
        Updated?.Invoke(new EngineSnapshot(apps, _output, _sink, candidates ?? [], error, Diagnostics()));

    private string Diagnostics()
    {
        var text = DiagnosticsText();
        _mixer?.ResetRecentPeaks();
        return text;
    }

    private string DiagnosticsText() =>
        $"mixer read={_mixer?.SamplesRead} underruns={_mixer?.Underruns} prebufferMs=[{string.Join(",", _mixer?.PrebufferMs ?? [])}] peak={_mixer?.PeakOut:F3} recentIn={_mixer?.RecentPeakIn:F4} recentOut={_mixer?.RecentPeakOut:F4} zeroIn={_mixer?.ZeroIn}/{_mixer?.TotalIn} notPrimed={_mixer?.NotPrimedReads} fmt={_mixer?.WaveFormat} outFmt={_player?.OutputWaveFormat} player={_player?.PlaybackState} " +
        string.Join(" ", _routed.Select(r => $"[{r.Key}:{r.Value.Key} cap={r.Value.Capture.CapturedBytes} pk={r.Value.Capture.Packets} silent={r.Value.Capture.SilentPackets} disc={r.Value.Capture.DiscontinuityPackets} buf={r.Value.Capture.Buffer.BufferedBytes}]"));

    /// <summary>Stops boosting and moves every app back. Safe to call more than once, from any thread.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _stopRequested = true;
        _wake.Set();
        if (_thread.IsAlive) _thread.Join(5000);
    }

    private int _disposed;

    private sealed record Routed(string Key, ProcessCapture Capture, string? OriginalPolicyId);
}
