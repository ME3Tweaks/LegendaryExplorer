using System;
using ME3Tweaks.Wwiser.Model.Plugins;

namespace LegendaryExplorerCore.Sound.Wwise.Effects;

/// <summary>
/// Wwise Flanger (plugin 0x007D0003) as Mass Effect 3 LE runs it, ported from the game executable so previews sound as in
/// game. Each <see cref="Process"/> call is one audio buffer, and the result depends on where buffers split, as in game.
/// Mono and stereo only. The random waveform and random stereo phases are not ported: they draw on the engine's random
/// numbers, and no LE3 voice uses them.
/// </summary>
public sealed class FlangerEffect : IWwiseEffect
{
    private const float TwoPi = 6.2831855f;
    private const int MinFrames = 32; // the game passes shorter buffers through untouched

    private readonly int delay, mod, length;
    private readonly float feedback, feedforward, dry, wetGain, dryGain;
    private readonly bool lfoOn, frozen;
    private readonly AkLfoWaveform waveform;
    private readonly float depth, pwm, increment, smoothIn, smoothBack;
    private readonly Channel[] channels;
    private float[] lfo = [], dryCopy = [], wet = [];

    /// <summary>Frames of output that follow the input's end: the delay line's length.</summary>
    public int TailFrames { get; }

    public FlangerEffect(FlangerPluginParams p, int sampleRate, int channelCount)
    {
        if (channelCount is < 1 or > 2)
            throw new NotSupportedException("The Flanger port handles mono and stereo.");
        if (p.EnableLfo && ((uint)p.LfoWaveform >= (uint)AkLfoWaveform.Random
                            || p.PhaseMode == AkLfoPhaseMode.Random && channelCount > 1))
            throw new NotSupportedException("The Flanger's random LFO is not ported.");

        // Init, RVA 0xD79F80, and its delay lines, RVA 0xD7C020
        lfoOn = p.EnableLfo;
        depth = lfoOn ? p.ModDepth * 0.01f : 0;
        long samples = (long)(p.DelayTime * 0.001f * sampleRate);
        TailFrames = (int)samples;
        delay = (int)(Math.Max(8u, (uint)samples) + 3 & ~3u);
        mod = (int)(long)(delay * depth) & ~3;
        if ((mod * 8 + 0x100F & ~0xF) >= 0x19000)
            mod = (int)(long)(12288f / delay * delay) & ~3;
        if ((uint)mod >= (uint)delay)
            mod -= 4;
        length = delay * 2 + 1024;
        feedback = p.FeedbackLevel;
        feedforward = p.FeedforwardLevel;
        dry = p.DryLevel;
        // RVA 0xD79900 mixes wet and dry with these
        float outputGain = MathF.Pow(10f, p.OutputLevel * 0.05f), mix = p.WetDryMix * 0.01f;
        wetGain = outputGain * (1f - (1f - mix));
        dryGain = outputGain * (1f - mix);

        channels = new Channel[channelCount];
        for (int c = 0; c < channelCount; c++)
            channels[c] = new Channel { Line = new float[length] };
        if (!lfoOn)
            return;

        // LFO, RVA 0xD7B340
        waveform = p.LfoWaveform;
        pwm = p.LfoPwm * 0.01f;
        (smoothIn, smoothBack) = Smoothing(p.LfoFrequency, p.LfoSmooth * 0.01f, sampleRate);
        increment = p.LfoFrequency < sampleRate ? p.LfoFrequency / sampleRate : 1f;
        if (waveform == AkLfoWaveform.Sine)
            increment *= TwoPi;
        frozen = increment == 0; // the game then repeats its first buffer's LFO
        if (!(increment > 1e-8f))
            increment = 1e-8f;
        for (int c = 0; c < channelCount; c++)
            channels[c].Phase = StartPhase(waveform, p.PhaseMode, p.PhaseOffset, p.PhaseSpread, c);
    }

    // RVA 0xD7BC80, shared with the Tremolo: the second channel is offset by the spread unless phases go front to rear
    internal static float StartPhase(AkLfoWaveform waveform, AkLfoPhaseMode mode, float offset, float spread, int channel)
    {
        float period = waveform == AkLfoWaveform.Sine ? TwoPi : 1f;
        float degrees = channel == 1 && mode != AkLfoPhaseMode.FrontRear ? spread + offset : offset;
        float phase = period * degrees * 0.0027777778f;
        if (waveform == AkLfoWaveform.Triangle)
            phase += 0.25f;
        else if (waveform == AkLfoWaveform.SawUp)
            phase += 0.5f;
        if (!(phase >= 0))
            phase += period;
        if (phase >= period)
            phase -= period;
        return phase % period;
    }

    // RVA 0xD79790, shared with the Tremolo: a one-pole smoother on the LFO, off at 0
    internal static (float In, float Back) Smoothing(float frequency, float smooth, int sampleRate)
    {
        if (smooth == 0)
            return (1, 0);
        double rate = sampleRate, half = rate * 0.5;
        double c = Math.Exp(-(Math.Log(half / Math.Min(frequency, rate)) * smooth)) * half / rate * 6.283185307179586;
        double t = 2.0 - Math.Cos(c);
        float a = (float)(Math.Sqrt(t * t - 1.0) - t);
        return (a + 1f, a);
    }

    /// <summary>Processes one buffer of interleaved samples in place.</summary>
    public void Process(Span<float> interleaved)
    {
        int count = channels.Length;
        if (interleaved.Length % count != 0)
            throw new ArgumentException("Buffers must hold whole frames.", nameof(interleaved));
        int frames = interleaved.Length / count;
        if (frames < MinFrames)
            return;
        if (dryCopy.Length < frames)
        {
            dryCopy = new float[frames];
            lfo = new float[frames];
            wet = new float[frames];
        }
        // Execute, RVA 0xD79900
        for (int c = 0; c < count; c++)
        {
            var ch = channels[c];
            var io = wet.AsSpan(0, frames);
            for (int i = 0; i < frames; i++)
                io[i] = interleaved[i * count + c];
            io.CopyTo(dryCopy);
            if (lfoOn)
            {
                Oscillate(ch, lfo.AsSpan(0, frames));
                Modulated(ch, io, lfo);
            }
            else
            {
                Fixed(ch, io);
            }
            // RVA 0xCA83E0
            for (int i = 0; i < frames; i++)
                interleaved[i * count + c] = dryCopy[i] * dryGain + io[i] * wetGain;
        }
    }

    // RVA 0xD7C110 without an LFO
    private void Fixed(Channel ch, Span<float> io)
    {
        float[] buf = ch.Line;
        int pos = ch.Pos;
        for (int i = 0; i < io.Length; i++)
        {
            float x = buf[(pos + length - delay) % length];
            float w = x * feedback + io[i];
            buf[pos] = w;
            io[i] = w * dry + x * feedforward;
            pos = (pos + 1) % length;
        }
        ch.Pos = pos;
    }

    // RVA 0xD7C2E0. The game reads the line at a fractional index whose whole part it adds unwrapped one sample at a time
    // and wrapped in runs of 8, which round differently, so the runs are taken exactly where the game takes them.
    private void Modulated(Channel ch, Span<float> io, float[] lfo)
    {
        float[] buf = ch.Line;
        uint b = (uint)length, m = (uint)mod, back = b - (uint)delay, last = b - m - 1, pos = (uint)ch.Pos;
        float modF = m;
        int k = 0, remaining = io.Length;
        uint read = (back + pos) % b;
        while (true)
        {
            uint run = Math.Min(Math.Min(last - read, b - pos - 1), (uint)remaining);
            while (remaining != 0 && !(read < last && read >= m && pos != b - 1 && run >= 8))
            {
                uint unwrapped = back + pos;
                float index = modF * lfo[k] + unwrapped;
                uint i0 = (uint)(long)index;
                float frac = index - i0;
                float x = (1f - frac) * buf[i0 % b] + frac * buf[(i0 + 1) % b];
                float w = x * feedback + io[k];
                buf[pos] = w;
                pos = (pos + 1) % b;
                read = (unwrapped + 1) % b;
                io[k] = w * dry + x * feedforward;
                k++;
                remaining--;
                run = Math.Min(Math.Min(last - read, b - pos - 1), (uint)remaining);
            }
            read = (back + pos) % b;
            run = Math.Min(Math.Min(last - read, b - pos - 1), (uint)remaining) & ~7u;
            remaining -= (int)run;
            for (; run > 0; run--)
            {
                float index = modF * lfo[k] + read;
                uint i0 = (uint)(long)index;
                float frac = index - i0;
                float x = (1f - frac) * buf[i0] + frac * buf[i0 + 1];
                float w = x * feedback + io[k];
                buf[pos++] = w;
                io[k] = w * dry + x * feedforward;
                read++;
                k++;
            }
            if (remaining == 0)
                break;
        }
        ch.Pos = (int)pos;
    }

    // RVA 0xD7A4C0: runs the LFO through its waveform's segments, counting each segment's samples up front
    private void Oscillate(Channel ch, Span<float> output)
    {
        float inc = increment, inverse = 1f / inc, p = ch.Phase, y = ch.Smoothed;
        int i = 0, frames = output.Length;
        int Segment(float edge) => Count((edge - p) * inverse, frames - i);
        switch (waveform)
        {
            case AkLfoWaveform.Sine:
            {
                const float c0 = 0.00018363654f, c1 = 0.008306325f, c2 = 0.16664828f, c3 = 0.9999966f;
                const float pi = 3.1415927f, halfPi = 1.5707964f, threeHalfPi = 4.712389f;
                while (i < frames)
                {
                    for (int n = Segment(halfPi); n > 0; n--)
                    {
                        p += inc;
                        float s = p * p;
                        output[i++] = (((c1 - s * c0) * s - c2) * s + c3) * p * depth;
                    }
                    for (int n = Segment(pi); n > 0; n--)
                    {
                        p += inc;
                        float t = pi - p, s = t * t;
                        output[i++] = (((c1 - s * c0) * s - c2) * s + c3) * t * depth;
                    }
                    for (int n = Segment(threeHalfPi); n > 0; n--)
                    {
                        p += inc;
                        float t = p - pi, s = t * t;
                        output[i++] = ((c2 - (c1 - s * c0) * s) * s - c3) * t * depth;
                    }
                    for (int n = Segment(TwoPi); n > 0; n--)
                    {
                        p += inc;
                        float t = TwoPi - p, s = t * t;
                        output[i++] = ((c2 - (c1 - s * c0) * s) * s - c3) * t * depth;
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
                        float back = y * smoothBack;
                        p += inc;
                        y = (p * 4f - 1f) * smoothIn - back;
                        output[i++] = y * depth;
                    }
                    for (int n = Segment(1f); n > 0; n--)
                    {
                        float back = y * smoothBack;
                        p += inc;
                        y = ((1f - p) * 4f - 1f) * smoothIn - back;
                        output[i++] = y * depth;
                    }
                    if (p >= 1f)
                        p += -1f;
                }
                break;
            case AkLfoWaveform.Square:
                while (i < frames)
                {
                    for (int n = Segment(pwm); n > 0; n--)
                    {
                        float back = y * smoothBack;
                        p += inc;
                        output[i++] = y = smoothIn * depth - back;
                    }
                    for (int n = Segment(1f); n > 0; n--)
                    {
                        float back = y * smoothBack;
                        p += inc;
                        output[i++] = y = -(smoothIn * depth) - back;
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
                        float back = y * smoothBack;
                        p += inc;
                        float raw = up ? p + p - 1f : 1f - (p + p);
                        output[i++] = y = raw * depth * smoothIn - back;
                    }
                    if (p >= 1f)
                        p += -1f;
                }
                break;
        }
        if (frozen)
            return;
        ch.Phase = p % (waveform == AkLfoWaveform.Sine ? TwoPi : 1f);
        ch.Smoothed = y;
    }

    // A segment's length: the game rounds up in float, then clamps to what is left of the buffer
    internal static int Count(float x, int left)
    {
        int t = Truncate(x);
        if (t != int.MinValue && t != x)
            x = float.IsNegative(x) ? t : t + 1;
        int n = Truncate(x);
        return n < 0 ? 0 : Math.Min(n, left);
    }

    // CVTTSS2SI: out-of-range and NaN give int.MinValue (C# casts saturate instead)
    private static int Truncate(float x) => x is >= -2147483648f and < 2147483648f ? (int)x : int.MinValue;

    private sealed class Channel
    {
        public float[] Line;
        public int Pos;
        public float Phase, Smoothed;
    }
}
