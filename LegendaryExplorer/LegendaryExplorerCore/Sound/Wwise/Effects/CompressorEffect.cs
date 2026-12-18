using System;
using ME3Tweaks.Wwiser.Model.Plugins;

namespace LegendaryExplorerCore.Sound.Wwise.Effects;

/// <summary>
/// Wwise Compressor (plugin 0x006C0003) as Mass Effect 2 LE runs it, ported from the game executable so previews sound
/// as in game: an RMS detector, a dB estimate from the float's bits, attack and release smoothing of the gain reduction,
/// then the output gain. With channel link on, one detector runs on the channels' mean power. Mono and stereo only.
/// </summary>
public sealed class CompressorEffect : IWwiseEffect
{
    private readonly int channelCount;
    private readonly bool linked;
    private readonly float threshold, slope, attack, release, rms, outputGain;
    private readonly float[] reduction, power;

    public int TailFrames => 0;

    public CompressorEffect(CompressorPluginParams p, int sampleRate, int channelCount)
    {
        if (channelCount is < 1 or > 2)
            throw new NotSupportedException("The Compressor port handles mono and stereo.");
        this.channelCount = channelCount;
        // Init, RVA 0xBF77E0, and SetParamsBlock, RVA 0xBF82E0
        float rate = sampleRate;
        attack = MathF.Exp(-2.2f / (Floor(p.Attack) * rate));
        release = MathF.Exp(-2.2f / (Floor(p.Release) * rate));
        rms = MathF.Exp(BitConverter.UInt32BitsToSingle(0xC22C43EA) / rate);
        threshold = p.Threshold;
        slope = 1f / p.Ratio - 1f;
        outputGain = MathF.Pow(10f, p.OutputGain * 0.05f);
        linked = p.ChannelLink && channelCount != 1;
        reduction = new float[linked ? 1 : channelCount];
        power = new float[reduction.Length];
    }

    private static float Floor(float seconds) => seconds > 0.001f ? seconds : 0.001f;

    /// <summary>Processes one buffer of interleaved samples in place.</summary>
    public void Process(Span<float> interleaved)
    {
        if (interleaved.Length % channelCount != 0)
            throw new ArgumentException("Buffers must hold whole frames.", nameof(interleaved));
        if (linked)
        {
            // RVA 0xBF7C10
            float meanScale = 1f / channelCount;
            for (int f = 0; f < interleaved.Length; f += channelCount)
            {
                float sum = 0f;
                for (int c = 0; c < channelCount; c++)
                    sum += interleaved[f + c] * interleaved[f + c];
                float level = sum * meanScale + Epsilon;
                power[0] = (power[0] - level) * rms + level;
                float m = Mantissa(power[0], out float octaves);
                float db = Bits(0x41394C8A) / ((m + 1f) * (m + 1f) * (m + 1f)) * (m * m * m - 1f) + octaves;
                float gain = Gain(db, ref reduction[0]);
                for (int c = 0; c < channelCount; c++)
                    interleaved[f + c] = gain * interleaved[f + c];
            }
        }
        else
        {
            // RVA 0xBF7940
            for (int c = 0; c < channelCount; c++)
            {
                for (int f = c; f < interleaved.Length; f += channelCount)
                {
                    float x = interleaved[f], level = x * x + Epsilon;
                    power[c] = (power[c] - level) * rms + level;
                    float m = Mantissa(power[c], out float octaves);
                    float db = (m * m * m - 1f) * Bits(0x3F943D3B) / ((m + 1f) * (m + 1f) * (m + 1f)) * 10f + octaves;
                    interleaved[f] = x * Gain(db, ref reduction[c]);
                }
            }
        }
        if (outputGain != 1f)
            for (int i = 0; i < interleaved.Length; i++)
                interleaved[i] *= outputGain;
    }

    private static readonly float Epsilon = Bits(0x15F79688);

    // Splits the power into a mantissa in [1, 2) and its exponent as dB, 3.0103 dB an octave
    private static float Mantissa(float power, out float octaves)
    {
        int bits = BitConverter.SingleToInt32Bits(power);
        octaves = ((bits >> 23 & 0xFF) - 127f) * Bits(0x4040A8C1);
        return BitConverter.Int32BitsToSingle((bits & 0x7FFFFF) + 0x3F800000);
    }

    // Smooths the dB over threshold, attacking while it rises, and turns the reduction into a linear gain
    private float Gain(float db, ref float reduction)
    {
        float over = db - threshold;
        if (!(over > 0f))
            over = 0f;
        float coefficient = over - reduction >= 0f ? attack : release;
        reduction = (reduction - over) * coefficient + over;
        float gainDb = reduction * slope * 0.05f;
        return gainDb >= -37f ? ParametricEqEffect.FastPow10(gainDb) : 0f;
    }

    private static float Bits(uint bits) => BitConverter.UInt32BitsToSingle(bits);
}
