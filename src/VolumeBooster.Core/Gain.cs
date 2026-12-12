namespace VolumeBooster.Core;

/// <summary>Percent shown in the UI is linear amplitude: 200% doubles the waveform (+6 dB), 400% is +12 dB.</summary>
public static class Gain
{
    public const int MinPercent = 0;
    public const int MaxPercent = 400;

    public static int ClampPercent(int percent) => Math.Clamp(percent, MinPercent, MaxPercent);

    public static float ToLinear(int percent) => ClampPercent(percent) / 100f;

    public static double ToDecibels(int percent) =>
        percent <= 0 ? double.NegativeInfinity : 20 * Math.Log10(ClampPercent(percent) / 100.0);
}
