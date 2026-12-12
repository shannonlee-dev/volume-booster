using NAudio.Wave;

namespace VolumeBooster.Core.Audio;

/// <summary>Audio arriving from one boosted app.</summary>
public interface IBoostSource
{
    /// <summary>IEEE float audio in the mixer's format.</summary>
    BufferedWaveProvider Buffer { get; }

    /// <summary>Linear gain to apply (1 = unchanged, 4 = 400%).</summary>
    float TargetGain { get; }
}

/// <summary>
/// Sums all boosted apps with their gains and runs the result through a limiter.
/// Each source has a small jitter buffer: it starts playing once its prebuffer is queued and
/// re-primes after an underrun, so capture/playback timing differences don't punch gaps into the
/// sound. The prebuffer starts low for low latency and grows by <see cref="PrebufferStepMs"/> after
/// every underrun (up to <see cref="MaxPrebufferMs"/>), so a busy PC settles on a safer size.
/// The backlog is capped so clock drift between the spare device and the real output cannot grow
/// the delay without bound.
/// </summary>
public sealed class BoostMixer : ISampleProvider
{
    private readonly object _gate = new();
    private readonly List<SourceState> _sources = [];
    private readonly Limiter _limiter;
    private readonly int _maxBacklogBytes;
    private readonly int _trimToBytes;
    private readonly int _prebufferBytes;
    private readonly int _bytesPerMs;

    public const int PrebufferStepMs = 5;
    public const int MaxPrebufferMs = 40;
    private byte[] _bytes = [];
    private float[] _floats = [];

    public BoostMixer(int sampleRate, int channels = 2, int prebufferMs = 15, int maxBacklogMs = 60, int trimToMs = 25)
    {
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        _limiter = new Limiter(channels, sampleRate);
        _maxBacklogBytes = WaveFormat.AverageBytesPerSecond / 1000 * maxBacklogMs;
        _trimToBytes = WaveFormat.AverageBytesPerSecond / 1000 * trimToMs;
        _prebufferBytes = WaveFormat.AverageBytesPerSecond / 1000 * prebufferMs;
        _bytesPerMs = WaveFormat.AverageBytesPerSecond / 1000;
    }

    /// <summary>Times a source ran dry while playing (diagnostics).</summary>
    public long Underruns { get; private set; }

    public WaveFormat WaveFormat { get; }

    public Limiter Limiter => _limiter;

    /// <summary>Samples handed to the output so far, and the loudest one (diagnostics).</summary>
    public long SamplesRead { get; private set; }

    public float PeakOut { get; private set; }

    public float RecentPeakIn { get; private set; }

    public float RecentPeakOut { get; private set; }

    /// <summary>Near-silent input samples, all input samples and reads skipped while priming, since the last reset.</summary>
    public long ZeroIn { get; private set; }

    public long TotalIn { get; private set; }

    public long NotPrimedReads { get; private set; }

    public void ResetRecentPeaks()
    {
        RecentPeakIn = 0;
        RecentPeakOut = 0;
        ZeroIn = 0;
        TotalIn = 0;
        NotPrimedReads = 0;
    }

    public int SourceCount
    {
        get { lock (_gate) return _sources.Count; }
    }

    public void Add(IBoostSource source)
    {
        lock (_gate) _sources.Add(new SourceState(source));
    }

    public void Remove(IBoostSource source)
    {
        lock (_gate) _sources.RemoveAll(s => ReferenceEquals(s.Source, source));
    }

    public int Read(float[] buffer, int offset, int count)
    {
        // Not Array.Clear: NAudio hands us a byte[] reinterpreted as float[] (WaveBuffer), and
        // Array.Clear uses the real element size (1 byte), clearing only a quarter of the block.
        for (int i = offset; i < offset + count; i++) buffer[i] = 0;

        SourceState[] sources;
        lock (_gate) sources = _sources.ToArray();

        int bytesWanted = count * 4;
        if (_bytes.Length < bytesWanted) _bytes = new byte[bytesWanted];
        if (_floats.Length < count) _floats = new float[count];

        foreach (var state in sources)
        {
            var source = state.Source.Buffer;
            if (state.PrebufferBytes == 0) state.PrebufferBytes = _prebufferBytes;
            TrimBacklog(source, state);

            if (!state.Primed)
            {
                if (source.BufferedBytes < Math.Max(state.PrebufferBytes, bytesWanted)) { NotPrimedReads++; continue; }
                state.Primed = true;
            }
            if (source.BufferedBytes < bytesWanted)
            {
                state.Primed = false;
                // The capture delivers in bursts right after it starts; only later underruns mean
                // the prebuffer is too small for this PC.
                if (state.BytesPlayed >= WaveFormat.AverageBytesPerSecond)
                    state.PrebufferBytes = Math.Min(state.PrebufferBytes + PrebufferStepMs * _bytesPerMs, MaxPrebufferMs * _bytesPerMs);
                Underruns++;
            }

            int bytesRead = source.Read(_bytes, 0, bytesWanted);
            state.BytesPlayed += bytesRead;
            int samples = bytesRead / 4;
            System.Buffer.BlockCopy(_bytes, 0, _floats, 0, samples * 4);
            for (int i = 0; i < samples; i++) { RecentPeakIn = Math.Max(RecentPeakIn, Math.Abs(_floats[i])); if (Math.Abs(_floats[i]) < 1e-5f) ZeroIn++; }
            TotalIn += samples;

            // Ramp gain across the block to avoid zipper noise while a slider moves.
            float start = state.CurrentGain;
            float end = state.Source.TargetGain;
            float step = samples > 0 ? (end - start) / samples : 0;
            float g = start;
            for (int i = 0; i < samples; i++)
            {
                g += step;
                buffer[offset + i] += _floats[i] * g;
            }
            state.CurrentGain = end;
        }

        _limiter.Process(buffer, offset, count);
        SamplesRead += count;
        for (int i = offset; i < offset + count; i++) { PeakOut = Math.Max(PeakOut, Math.Abs(buffer[i])); RecentPeakOut = Math.Max(RecentPeakOut, Math.Abs(buffer[i])); }
        return count;
    }

    /// <summary>Current prebuffer of each source in ms (diagnostics).</summary>
    public IReadOnlyList<int> PrebufferMs
    {
        get { lock (_gate) return _sources.Select(s => (s.PrebufferBytes == 0 ? _prebufferBytes : s.PrebufferBytes) / _bytesPerMs).ToList(); }
    }

    private void TrimBacklog(BufferedWaveProvider source, SourceState state)
    {
        // Keep the trim window above a grown prebuffer, or trimming would cause the next underrun.
        int trimTo = Math.Max(_trimToBytes, state.PrebufferBytes + 10 * _bytesPerMs);
        int maxBacklog = Math.Max(_maxBacklogBytes, trimTo + 30 * _bytesPerMs);
        if (source.BufferedBytes <= maxBacklog) return;

        int drop = source.BufferedBytes - trimTo;
        drop -= drop % WaveFormat.BlockAlign;
        var discard = new byte[Math.Min(drop, 64 * 1024)];
        while (drop > 0)
        {
            int read = source.Read(discard, 0, Math.Min(drop, discard.Length));
            if (read == 0) break;
            drop -= read;
        }
    }

    private sealed class SourceState(IBoostSource source)
    {
        public IBoostSource Source { get; } = source;
        public float CurrentGain { get; set; } = source.TargetGain;
        public bool Primed { get; set; }
        public int PrebufferBytes { get; set; }
        public long BytesPlayed { get; set; }
    }
}
