using System;
using System.Collections.Generic;
using ME3Tweaks.Wwiser.Model.Plugins;

namespace LegendaryExplorerCore.Sound.Wwise.Effects;

/// <summary>
/// Wwise Guitar Distortion (plugin 0x007E0003) as Mass Effect 3 LE runs it, ported from the game executable so previews
/// sound as in game: a three-band EQ, a waveshaper, a rectifier and another three-band EQ, then mixed with the dry
/// signal at the output level and DC-blocked. Mono and stereo only.
/// </summary>
public sealed class GuitarDistortionEffect : IWwiseEffect
{
    private readonly int channelCount;
    private readonly List<(float[] Coefficients, float[] State)> preEq, postEq;
    private readonly AkGuitarDistortionType distortion;
    private readonly float inputGain, outputGain;
    private readonly float fuzzScale, fuzzInverse, fuzzBias;
    private readonly int rectifyMode;
    private readonly float rectifyFloor, rectifyFold;
    private readonly float wetGain, dryGain, dcPole;
    private readonly float[] dcState;
    private float[] dry = [];

    public int TailFrames => 0;

    public GuitarDistortionEffect(GuitarDistortionPluginParams p, int sampleRate, int channelCount)
    {
        // Init, RVA 0xD7CF30; parameters, RVA 0xD7D940
        if (channelCount is < 1 or > 2)
            throw new NotSupportedException("The Guitar Distortion port handles mono and stereo.");
        this.channelCount = channelCount;
        preEq = Bands(p.PreEq, sampleRate, channelCount);
        postEq = Bands(p.PostEq, sampleRate, channelCount);

        // Distortion setup, RVA 0xD7FEC0
        distortion = p.DistortionType;
        float drive = MathF.Pow(25f, p.Drive * 0.01f) * 4f - 3f;
        inputGain = distortion == AkGuitarDistortionType.Overdrive ? (p.Tone * Bits(0x3B5A740D) + Bits(0x3F2AAAAA)) * drive : drive;
        float makeup = p.Drive * -0.01f;
        outputGain = makeup >= -37f ? ParametricEqEffect.FastPow10(makeup) : 0f;
        if (distortion == AkGuitarDistortionType.Fuzz)
        {
            // RVA 0xD7ED70: about 4 * 2^(0.03 tone)
            fuzzScale = p.Tone * 0.03f >= -39f ? ParametricEqEffect.FastExp2(p.Tone * 251658.234375f + 1082130432f) : 0f;
            float knee = fuzzScale * -0.2f >= -37f ? ParametricEqEffect.FastExp2(fuzzScale * -0.2f * 12102203f + 1065353216f) : 0f;
            fuzzInverse = 1f / fuzzScale;
            fuzzBias = -0.2f / (1f - knee);
        }

        // Rectifier setup, RVA 0xD801F0: up to 50% raises the floor towards 0, past it folds the negative half up
        float rectification = p.Rectification;
        rectifyMode = rectification == 0f ? 0 : rectification > 50f ? 2 : 1;
        rectifyFloor = (50f - (rectification >= 50f ? 50f : rectification)) * -0.02f;
        rectifyFold = (rectification - 50f) * 0.02f;

        float level = MathF.Pow(10f, p.OutputLevel * 0.05f);
        float dryShare = (100f - p.WetDryMix) * 0.01f;
        wetGain = level * (1f - dryShare);
        dryGain = level * dryShare;
        dcPole = 1f - Bits(0x437B53D2) / sampleRate; // 1 - 2 pi 40 / rate
        dcState = new float[2 * channelCount];
    }

    // RVA 0xD7D120: every band is designed, the enabled ones run
    private static List<(float[], float[])> Bands(GuitarDistortionBandParams[] bands, int sampleRate, int channelCount)
    {
        var list = new List<(float[], float[])>();
        foreach (var band in bands)
        {
            if (!band.OnOff)
                continue;
            if ((uint)band.FilterType >= ParametricEqEffect.DesignTypes.Length)
                throw new NotSupportedException($"Unknown Guitar Distortion filter type {band.FilterType}.");
            var (b0, b1, b2, a1, a2) = ParametricEqEffect.Design(ParametricEqEffect.DesignTypes[(uint)band.FilterType],
                band.Frequency, band.Gain, band.QFactor, sampleRate);
            list.Add((channelCount == 1 ? ParametricEqEffect.MonoCoefficients(b0, b1, b2, -a1, -a2)
                : ParametricEqEffect.StereoCoefficients(b0, b1, b2, -a1, -a2), new float[4 * channelCount]));
        }
        return list;
    }

    /// <summary>Processes one buffer of interleaved samples in place. The game pads buffers to whole groups of four frames.</summary>
    public void Process(Span<float> interleaved)
    {
        // Execute, RVA 0xD7CC10
        int frames = interleaved.Length / channelCount;
        if (frames * channelCount != interleaved.Length || frames % 4 != 0)
            throw new ArgumentException("Buffers must hold whole groups of four frames.", nameof(interleaved));
        if (frames < 32)
            return; // the game leaves short buffers untouched
        if (dry.Length < interleaved.Length)
            dry = new float[interleaved.Length];
        interleaved.CopyTo(dry);

        RunEq(interleaved, preEq);
        for (int ch = 0; ch < channelCount; ch++)
        {
            Distort(interleaved, ch);
            Rectify(interleaved, ch);
        }
        RunEq(interleaved, postEq);

        for (int ch = 0; ch < channelCount; ch++)
        {
            // Mix, RVA 0xCA83E0, then the DC blocker, RVA 0xCA66A0
            float previousIn = dcState[2 * ch], previousOut = dcState[2 * ch + 1];
            for (int i = ch; i < interleaved.Length; i += channelCount)
            {
                float x = dry[i] * dryGain + interleaved[i] * wetGain;
                previousOut = (x - previousIn) + previousOut * dcPole;
                previousIn = x;
                interleaved[i] = previousOut;
            }
            dcState[2 * ch] = previousIn;
            dcState[2 * ch + 1] = previousOut;
        }
    }

    private void RunEq(Span<float> interleaved, List<(float[] Coefficients, float[] State)> bands)
    {
        foreach (var (c, s) in bands)
        {
            if (channelCount == 1)
                ParametricEqEffect.RunMono(interleaved, c, s);
            else
                ParametricEqEffect.RunStereo(interleaved, c, s);
        }
    }

    private void Distort(Span<float> x, int ch)
    {
        // RVA 0xD7E990. The game ramps its gains from the last buffer's values, which never change here.
        for (int i = ch; i < x.Length; i += channelCount)
        {
            float v = inputGain * x[i], y;
            switch (distortion)
            {
                case AkGuitarDistortionType.Overdrive:
                {
                    // RVA 0xD7FA40: soft clip, linear to 1/3, quadratic to 2/3
                    float a = MathF.Abs(v);
                    y = 1f;
                    if (a <= Bits(0x3F2AAAAA))
                    {
                        float t = 2f - a * 3f;
                        y = (3f - t * t) * Bits(0x3EAAAAAA);
                    }
                    if (a <= Bits(0x3EAAAAAA))
                        y = a + a;
                    if (v <= 0f)
                        y = -y;
                    break;
                }
                case AkGuitarDistortionType.Heavy:
                {
                    // RVA 0xD7F4F0: 1 - e^-|v|, sign inverted
                    float a = MathF.Abs(v);
                    float e = a <= 37f ? ParametricEqEffect.FastExp2(1065353216f - a * 12102203f) : 0f;
                    y = -0f <= v ? e - 1f : 1f - e;
                    break;
                }
                case AkGuitarDistortionType.Fuzz:
                {
                    // RVA 0xD7ED70: t / (1 - e^-kt) around v = -0.2, clamped
                    if (v != -0.2f)
                    {
                        float t = v - -0.2f;
                        y = t * fuzzScale <= 37f ? t / (1f - ParametricEqEffect.FastExp2(1065353216f - t * fuzzScale * 12102203f)) : t;
                    }
                    else
                    {
                        y = fuzzInverse;
                    }
                    y = fuzzBias + y;
                    y = y < 1f ? y <= -1f ? -1f : y : 1f;
                    break;
                }
                case AkGuitarDistortionType.Clip:
                    // RVA 0xD7EB00
                    y = v < 1f ? v <= -1f ? -1f : v : 1f;
                    break;
                default:
                    return;
            }
            x[i] = y * outputGain;
        }
    }

    private void Rectify(Span<float> x, int ch)
    {
        // RVA 0xD7FFD0. The game's ramp adds +0 to the floor after each sample, which turns a -0 floor into +0.
        if (rectifyMode == 0)
            return;
        float floor = rectifyFloor, later = rectifyFloor == 0f ? 0f : rectifyFloor;
        for (int i = ch; i < x.Length; i += channelCount)
        {
            float v = x[i], y = v <= floor ? floor : v;
            if (rectifyMode == 2 && v <= 0f)
                y -= v * rectifyFold;
            x[i] = y;
            floor = later;
        }
    }

    private static float Bits(uint bits) => BitConverter.UInt32BitsToSingle(bits);
}
