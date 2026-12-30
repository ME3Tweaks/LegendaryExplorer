using System;
using ME3Tweaks.Wwiser.Model.Plugins;

namespace LegendaryExplorerCore.Sound.Wwise.Effects;

/// <summary>
/// Wwise Tremolo (plugin 0x00830003) as Mass Effect 3 LE runs it, ported from the game executable so previews sound as in
/// game. It uses the Flanger's LFO with a waveform running from 0 to 1. Mono and stereo only; the random waveform and
/// random stereo phases are not ported, as for the Flanger.
/// </summary>
public sealed class TremoloEffect : IWwiseEffect
{
    private const float TwoPi = 6.2831855f;

    private readonly AkLfoWaveform waveform;
    private readonly float depth, gain, pwm, increment, smoothIn, smoothBack;
    private readonly bool frozen;
    private readonly float[] phases, smoothed;

    public int TailFrames => 0;

    public TremoloEffect(TremoloPluginParams p, int sampleRate, int channelCount)
    {
        if (channelCount is < 1 or > 2)
            throw new NotSupportedException("The Tremolo preview handles mono and stereo.");
        if ((uint)p.ModWaveform >= (uint)AkLfoWaveform.Random || p.ModPhaseMode == AkLfoPhaseMode.Random && channelCount > 1)
            throw new NotSupportedException("The Tremolo's random LFO is not ported.");

        // Params RVA 0xD85C50, Init 0xD83680; mono and stereo have no center or LFE channel to leave out
        waveform = p.ModWaveform;
        depth = p.ModDepth * 0.01f;
        pwm = p.ModPwm * 0.01f;
        gain = MathF.Pow(10f, p.OutputGain * 0.05f);
        (smoothIn, smoothBack) = FlangerEffect.Smoothing(p.ModFrequency, p.ModSmoothing * 0.01f, sampleRate);
        increment = p.ModFrequency < sampleRate ? p.ModFrequency / sampleRate : 1f;
        if (waveform == AkLfoWaveform.Sine)
            increment *= TwoPi;
        frozen = increment == 0;
        if (!(increment > 1e-8f))
            increment = 1e-8f;
        phases = new float[channelCount];
        smoothed = new float[channelCount];
        for (int c = 0; c < channelCount; c++)
            phases[c] = FlangerEffect.StartPhase(waveform, p.ModPhaseMode, p.ModPhaseOffset, p.ModPhaseSpread, c);
    }

    public void Process(Span<float> interleaved)
    {
        int count = phases.Length;
        if (interleaved.Length % count != 0)
            throw new ArgumentException("Buffers must hold whole frames.", nameof(interleaved));
        for (int c = 0; c < count; c++)
            Channel(interleaved, c, count);
    }

    // RVA 0xD83720, with settings that do not change while playing
    private void Channel(Span<float> io, int c, int stride)
    {
        int frames = io.Length / stride;
        float inc = increment, inverse = 1f / inc, p = phases[c], y = smoothed[c], dry = 1f - depth;
        int i = 0;
        int Segment(float edge) => FlangerEffect.Count((edge - p) * inverse, frames - i);
        // Sine and triangle scale the level by the depth; square and saws build it into the smoothed level
        float Scaled(float level) => (level * depth + dry) * gain;
        float Mixed(float level) => (dry + level) * gain;
        switch (waveform)
        {
            case AkLfoWaveform.Sine:
            {
                // Flanger's sine polynomial, halved
                const float c0 = 9.181827e-05f, c1 = 0.0041531627f, c2 = 0.08332414f, c3 = 0.4999983f;
                const float pi = 3.1415927f, halfPi = 1.5707964f, threeHalfPi = 4.712389f;
                while (i < frames)
                {
                    for (int n = Segment(halfPi); n > 0; n--)
                    {
                        p += inc;
                        float s = p * p;
                        io[i++ * stride + c] *= Scaled((((c1 - s * c0) * s - c2) * s + c3) * p + 0.5f);
                    }
                    for (int n = Segment(pi); n > 0; n--)
                    {
                        p += inc;
                        float t = pi - p, s = t * t;
                        io[i++ * stride + c] *= Scaled((((c1 - s * c0) * s - c2) * s + c3) * t + 0.5f);
                    }
                    for (int n = Segment(threeHalfPi); n > 0; n--)
                    {
                        p += inc;
                        float t = p - pi, s = t * t;
                        io[i++ * stride + c] *= Scaled(0.5f - (((c1 - s * c0) * s - c2) * s + c3) * t);
                    }
                    for (int n = Segment(TwoPi); n > 0; n--)
                    {
                        p += inc;
                        float t = TwoPi - p, s = t * t;
                        io[i++ * stride + c] *= Scaled(0.5f - (((c1 - s * c0) * s - c2) * s + c3) * t);
                    }
                    if (p >= TwoPi)
                        p += -TwoPi;
                }
                break;
            }
            case AkLfoWaveform.Triangle:
                while (i < frames)
                {
                    for (int n = Segment(0.5f); n > 0; n--)
                    {
                        p += inc;
                        y = (p + p) * smoothIn - y * smoothBack;
                        io[i++ * stride + c] *= Scaled(y);
                    }
                    for (int n = Segment(1f); n > 0; n--)
                    {
                        p += inc;
                        y = ((1f - p) + (1f - p)) * smoothIn - y * smoothBack;
                        io[i++ * stride + c] *= Scaled(y);
                    }
                    if (p >= 1f)
                        p += -1f;
                }
                break;
            case AkLfoWaveform.Square:
                while (i < frames)
                {
                    // The game advances the phase in fours as one sum, rounding differently from four steps
                    int n = Segment(pwm);
                    for (int k = n >> 2; k > 0; k--)
                    {
                        for (int j = 0; j < 4; j++)
                            io[i++ * stride + c] *= Mixed(y = smoothIn * depth - y * smoothBack);
                        p = inc * 2f + p + inc + inc;
                    }
                    for (n &= 3; n > 0; n--)
                    {
                        p += inc;
                        io[i++ * stride + c] *= Mixed(y = smoothIn * depth - y * smoothBack);
                    }
                    n = Segment(1f);
                    for (int k = n >> 2; k > 0; k--)
                    {
                        for (int j = 0; j < 4; j++)
                            io[i++ * stride + c] *= Mixed(y = -(y * smoothBack));
                        p = inc * 2f + p + inc + inc;
                    }
                    for (n &= 3; n > 0; n--)
                    {
                        p += inc;
                        io[i++ * stride + c] *= Mixed(y = -(y * smoothBack));
                    }
                    if (p >= 1f)
                        p += -1f;
                }
                break;
            default: // the saws
                bool up = waveform == AkLfoWaveform.SawUp;
                while (i < frames)
                {
                    for (int n = Segment(1f); n > 0; n--)
                    {
                        p += inc;
                        y = (up ? p : 1f - p) * depth * smoothIn - y * smoothBack;
                        io[i++ * stride + c] *= Mixed(y);
                    }
                    if (p >= 1f)
                        p += -1f;
                }
                break;
        }
        if (frozen)
            return;
        phases[c] = p % (waveform == AkLfoWaveform.Sine ? TwoPi : 1f);
        smoothed[c] = y;
    }
}
