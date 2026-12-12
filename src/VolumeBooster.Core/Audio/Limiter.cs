namespace VolumeBooster.Core.Audio;

/// <summary>
/// Peak limiter with instant attack and exponential release. Output never exceeds <see cref="Ceiling"/>:
/// the envelope is always at or below the gain the current frame needs, so boosted audio is squashed
/// instead of hard-clipping.
/// </summary>
public sealed class Limiter
{
    private readonly int _channels;
    private readonly float _releaseCoefficient;
    private float _envelope = 1f;

    public Limiter(int channels, int sampleRate, float ceiling = 0.95f, double releaseMilliseconds = 150)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(channels, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, 1);
        if (ceiling is <= 0 or > 1) throw new ArgumentOutOfRangeException(nameof(ceiling));

        _channels = channels;
        Ceiling = ceiling;
        _releaseCoefficient = (float)(1 - Math.Exp(-1.0 / (releaseMilliseconds / 1000.0 * sampleRate)));
    }

    public float Ceiling { get; }

    /// <summary>Current gain reduction factor (1 = no reduction).</summary>
    public float Envelope => _envelope;

    public void Process(float[] buffer, int offset, int count)
    {
        int end = offset + count - count % _channels;
        for (int i = offset; i < end; i += _channels)
        {
            float peak = 0;
            for (int c = 0; c < _channels; c++)
            {
                float a = Math.Abs(buffer[i + c]);
                if (a > peak) peak = a;
            }

            float target = peak > Ceiling ? Ceiling / peak : 1f;
            _envelope = target < _envelope ? target : _envelope + (target - _envelope) * _releaseCoefficient;

            for (int c = 0; c < _channels; c++) buffer[i + c] *= _envelope;
        }
    }
}
