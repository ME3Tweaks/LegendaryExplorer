using System;
using ME3Tweaks.Wwiser.Model.Plugins;

namespace LegendaryExplorerCore.Sound.Wwise.Effects;

/// <summary>Wwise Peak Limiter (0x006E0003) for the LE2 loudspeaker presets. The detector
/// follows the input while the gain is applied to a delayed copy of the signal.</summary>
public sealed class PeakLimiterEffect : IWwiseEffect
{
    private struct Detector
    {
        public float Peak, NextPeak, Reduction;
        public int Remaining;
    }

    private readonly int channels;
    private readonly float threshold, slope, attack, release, outputGain;
    private readonly Detector[] detectors;
    private readonly float[] delay;
    private int position;
    private bool firstBuffer = true;

    public int TailFrames { get; }

    public PeakLimiterEffect(PeakLimiterPluginParams p, int sampleRate, int channelCount)
    {
        if (channelCount is < 1 or > 2)
            throw new NotSupportedException("The Peak Limiter preview handles mono and stereo.");
        channels = channelCount;
        detectors = new Detector[p.ChannelLink ? 1 : channels];
        // LE2 setup, RVA 0xC20E90. The delay also determines how quickly gain falls.
        TailFrames = Math.Max(1, (int)(p.LookAhead * sampleRate));
        delay = new float[checked(TailFrames * channels)];
        attack = MathF.Exp(-4.4f / TailFrames);
        release = MathF.Exp(-2.2f / (p.Release * sampleRate));
        threshold = p.Threshold;
        slope = 0.05f / p.Ratio - 0.05f;
        outputGain = MathF.Pow(10f, p.OutputLevel * 0.05f);
    }

    public void Process(Span<float> interleaved)
    {
        if (interleaved.Length % channels != 0)
            throw new ArgumentException("Buffers must hold whole frames.", nameof(interleaved));
        if (interleaved.IsEmpty) return;

        // LE2 mono/independent channels at RVA 0xC21000, linked channels at 0xC21660.
        // Seed the first peak from the look-ahead window before stepping through the buffer.
        int stride = channels / detectors.Length;
        if (firstBuffer)
        {
            int frames = Math.Min(TailFrames, interleaved.Length / channels);
            for (int c = 0; c < channels; c++)
            {
                ref var detector = ref detectors[c / stride];
                for (int i = 0; i < frames; i++)
                {
                    float level = MathF.Abs(interleaved[i * channels + c]);
                    if (level > detector.Peak || (stride == 1 && level == detector.Peak))
                    {
                        detector.Peak = level;
                        detector.Remaining = frames - i;
                    }
                }
            }
            firstBuffer = false;
        }

        for (int frame = 0; frame < interleaved.Length; frame += channels)
        {
            for (int d = 0; d < detectors.Length; d++)
            {
                ref var detector = ref detectors[d];
                int start = d * stride;
                for (int c = start; c < start + stride; c++)
                    detector.NextPeak = MathF.Max(detector.NextPeak, MathF.Abs(interleaved[frame + c]));
                if (detector.Remaining == 0 || detector.NextPeak > detector.Peak)
                {
                    detector.Peak = detector.NextPeak;
                    detector.NextPeak = 0;
                    detector.Remaining = TailFrames;
                }
                else
                    detector.Remaining--;

                float over = MathF.Max(0, Decibels(detector.Peak) - threshold);
                float coefficient = over >= detector.Reduction ? attack : release;
                detector.Reduction = (detector.Reduction - over) * coefficient + over;
                float exponent = detector.Reduction * slope;
                float gain = exponent < -37f ? 0 : ParametricEqEffect.FastPow10(exponent);
                for (int c = start; c < start + stride; c++)
                {
                    float delayed = delay[position + c];
                    delay[position + c] = interleaved[frame + c];
                    interleaved[frame + c] = delayed * gain * outputGain;
                }
            }
            position += channels;
            if (position == delay.Length) position = 0;
        }
    }

    // The same log approximation as the compressor, for amplitude instead of power.
    private static float Decibels(float peak)
    {
        int bits = BitConverter.SingleToInt32Bits(peak);
        float m = BitConverter.Int32BitsToSingle((bits & 0x7FFFFF) + 0x3F800000);
        float sum = m + 1f;
        return 23.162373f / (sum * sum * sum) * (m * m * m - 1f) + ((bits >> 23) - 127) * 6.0206f;
    }
}
