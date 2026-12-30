using System;
using System.Collections.Generic;
using ME3Tweaks.Wwiser.Model.Plugins;

namespace LegendaryExplorerCore.Sound.Wwise.Effects;

/// <summary>
/// Wwise Parametric EQ (plugin 0x00690003) as Mass Effect 2 LE runs it, ported from the game executable so previews sound
/// as in game: up to three biquads in series, then the output level. Mono and stereo only. The game runs a mono biquad
/// four samples at a time and a stereo one two at a time, with coefficients expanded for that; the port keeps both forms
/// because they round differently.
/// </summary>
public sealed class ParametricEqEffect : IWwiseEffect
{
    private readonly int channelCount;
    private readonly List<float[]> coefficients = [];
    private readonly List<float[]> states = [];
    private readonly float outputGain;

    public int TailFrames => 0;

    public ParametricEqEffect(ParametricEqPluginParams p, int sampleRate, int channelCount)
    {
        if (channelCount is < 1 or > 2)
            throw new NotSupportedException("The Parametric EQ port handles mono and stereo.");
        this.channelCount = channelCount;
        foreach (var band in p.Bands)
        {
            if (!band.OnOff)
                continue;
            var (b0, b1, b2, a1, a2) = Design(band.FilterType, band.Frequency, band.Gain, band.QFactor, sampleRate);
            coefficients.Add(channelCount == 1 ? MonoCoefficients(b0, b1, b2, -a1, -a2) : StereoCoefficients(b0, b1, b2, -a1, -a2));
            states.Add(new float[4 * channelCount]);
        }
        outputGain = MathF.Pow(10f, p.OutputLevel * 0.05f);
    }

    /// <summary>Processes one buffer of interleaved samples in place. The game pads buffers to whole groups of four frames.</summary>
    public void Process(Span<float> interleaved)
    {
        // Execute, RVA 0xC1FD80
        if (interleaved.Length % (4 * channelCount) != 0)
            throw new ArgumentException("Buffers must hold whole groups of four frames.", nameof(interleaved));
        for (int i = 0; i < coefficients.Count; i++)
        {
            if (channelCount == 1)
                RunMono(interleaved, coefficients[i], states[i]);
            else
                RunStereo(interleaved, coefficients[i], states[i]);
        }
        if (outputGain != 1f)
            for (int i = 0; i < interleaved.Length; i++)
                interleaved[i] *= outputGain;
    }

    // Four outputs per step from four inputs and the state (x[-1], x[-2], y[-1], y[-2]); c holds eight 4-lane vectors.
    // RoomVerb's tone filters run the same code.
    internal static void RunMono(Span<float> x, float[] c, float[] s)
    {
        float s0 = s[0], s1 = s[1], s2 = s[2], s3 = s[3];
        Span<float> y = stackalloc float[4];
        for (int f = 0; f < x.Length; f += 4)
        {
            float x0 = x[f], x1 = x[f + 1], x2 = x[f + 2], x3 = x[f + 3];
            for (int k = 0; k < 4; k++)
            {
                float v = c[16 + k] * s0 + x[f + k] * c[k];
                v += c[20 + k] * s1;
                v += c[24 + k] * s2;
                v += c[28 + k] * s3;
                v = c[4 + k] * x2 + v;
                v = c[8 + k] * x1 + v;
                y[k] = v + c[12 + k] * x0;
            }
            y.CopyTo(x.Slice(f, 4));
            s0 = x3;
            s1 = x2;
            s2 = y[3];
            s3 = y[2];
        }
        (s[0], s[1], s[2], s[3]) = (s0, s1, s2, s3);
    }

    // Each channel two outputs at a time; c holds six coefficient pairs, s each channel's (x[-1], x[-2], y[-1], y[-2])
    internal static void RunStereo(Span<float> x, float[] c, float[] s)
    {
        for (int ch = 0; ch < 2; ch++)
        {
            float xm1 = s[ch * 4], xm2 = s[ch * 4 + 1], ym1 = s[ch * 4 + 2], ym2 = s[ch * 4 + 3];
            for (int f = ch; f < x.Length; f += 8)
            {
                float p0 = x[f], p1 = x[f + 2], p2 = x[f + 4], p3 = x[f + 6];
                float y0 = p0 * c[2] + p0 * c[0] + c[4] * xm1 + c[6] * xm2 + c[8] * ym1 + c[10] * ym2;
                float y1 = p0 * c[3] + p1 * c[1] + c[5] * xm1 + c[7] * xm2 + c[9] * ym1 + c[11] * ym2;
                float y2 = p2 * c[2] + p2 * c[0] + p1 * c[4] + p0 * c[6] + y1 * c[8] + y0 * c[10];
                float y3 = p2 * c[3] + p3 * c[1] + p1 * c[5] + p0 * c[7] + y1 * c[9] + y0 * c[11];
                (x[f], x[f + 2], x[f + 4], x[f + 6]) = (y0, y1, y2, y3);
                (xm1, xm2, ym1, ym2) = (p3, p2, y3, y2);
            }
            (s[ch * 4], s[ch * 4 + 1], s[ch * 4 + 2], s[ch * 4 + 3]) = (xm1, xm2, ym1, ym2);
        }
    }

    // Coefficient expansion, RVA 0xC1F280; A1 and A2 are the negated feedback coefficients
    internal static float[] MonoCoefficients(float b0, float b1, float b2, float A1, float A2)
    {
        float a1b0 = A1 * b0, a1a1 = A1 * A1, a1a2 = A1 * A2, a2b1 = A2 * b1, a2b2 = A2 * b2;
        float c1 = a1b0 + b1;
        float c2 = c1 * A1 + b2 + A2 * b0;
        float c3 = c2 * A1 + a1a2 * b0 + a2b1;
        float d1 = A1 * b1 + b2;
        float d2 = d1 * A1 + a2b1;
        float d3 = (d2 + a2b1) * A1 + a2b2;
        float e1 = A1 * b2, e2 = e1 * A1 + a2b2, e3 = ((b2 + b2) * A2 + e1 * A1) * A1;
        float a2a2 = A2 * A2, a1a2a1 = a1a2 * A1;
        return
        [
            b0, b0, b0, b0, // x[k]
            0, 0, 0, c1, // x[2]
            0, 0, c1, c2, // x[1]
            0, c1, c2, c3, // x[0]
            b1, d1, d2, d3, // x[-1]
            b2, e1, e2, e3, // x[-2]
            A1, a1a1 + A2, (A2 + A2 + a1a1) * A1, ((A2 * 3f + a1a1) * A1) * A1 + a2a2, // y[-1]
            A2, a1a2, a1a2a1 + a2a2, ((A2 + A2) * A2 + a1a2a1) * A1 // y[-2]
        ];
    }

    internal static float[] StereoCoefficients(float b0, float b1, float b2, float A1, float A2) =>
    [
        0, b0, // x[n] of the pair
        b0, A1 * b0 + b1, // its first sample
        b1, A1 * b1 + b2, // x[-1]
        b2, A1 * b2, // x[-2]
        A1, A1 * A1 + A2, // y[-1]
        A2, A1 * A2 // y[-2]
    ];

    // The filter design's own numbering of its filter types, which RoomVerb and Guitar Distortion pass straight through
    internal static readonly AkParametricEqFilterType[] DesignTypes =
    [
        AkParametricEqFilterType.LowShelf, AkParametricEqFilterType.PeakingEQ, AkParametricEqFilterType.HighShelf,
        AkParametricEqFilterType.LowPass, AkParametricEqFilterType.HighPass, AkParametricEqFilterType.BandPass, AkParametricEqFilterType.Notch
    ];

    // Filter design, RVA 0xC1F6B0. Shelves and peaks get their gain from a fast 10^x approximation, and most designs use
    // the sine and cosine of the statically linked vector sinf. RoomVerb's tone filters share it.
    internal static (float B0, float B1, float B2, float A1, float A2) Design(AkParametricEqFilterType type, float frequency,
        float gain, float q, int sampleRate)
    {
        float rate = sampleRate, limit = rate * 0.45f;
        if (limit < frequency)
            frequency = limit;
        float a0 = 1f, b0, b1 = 0f, b2, a1, a2;
        switch (type)
        {
            case AkParametricEqFilterType.LowPass:
            {
                float k = 1f / MathF.Tan(frequency * MathF.PI / rate), k2 = k * k, root2k = k * Sqrt2;
                b0 = 1f / (k2 + 1f + root2k);
                b1 = b0 + b0;
                b2 = b0;
                a1 = (1f - k2) * b1;
                a2 = (k2 + 1f - root2k) * b0;
                break;
            }
            case AkParametricEqFilterType.HighPass:
            {
                float t = MathF.Tan(frequency * MathF.PI / rate), t2 = t * t, root2t = t * Sqrt2;
                b0 = 1f / (t2 + 1f + root2t);
                b1 = b0 * -2f;
                b2 = b0;
                a1 = (1f - t2) * b1;
                a2 = (t2 + 1f - root2t) * b0;
                break;
            }
            case AkParametricEqFilterType.BandPass:
            {
                var (sin, cos) = SinCos(frequency * Tau / rate);
                float alpha = sin * (0.5f / q);
                b0 = alpha;
                b2 = -alpha;
                a1 = cos * -2f;
                a2 = 1f - alpha;
                a0 = alpha + 1f;
                break;
            }
            case AkParametricEqFilterType.Notch:
            {
                var (sin, cos) = SinCos(frequency * Tau / rate);
                float alpha = sin * (0.5f / q);
                b0 = 1f;
                b1 = cos * -2f;
                b2 = 1f;
                a1 = b1;
                a2 = 1f - alpha;
                a0 = alpha + 1f;
                break;
            }
            case AkParametricEqFilterType.LowShelf:
            {
                float a = ShelfGain(gain);
                var (sin, cos) = SinCos(frequency * Tau / rate);
                float s = MathF.Sqrt(a) * sin * Sqrt2;
                float down = a + 1f - (a - 1f) * cos, up = (a - 1f) * cos + (a + 1f);
                b0 = (down + s) * a;
                b1 = (a - 1f - (a + 1f) * cos) * (a + a);
                b2 = (down - s) * a;
                a1 = (a - 1f) * -2f - ((a + 1f) * cos + (a + 1f) * cos);
                a2 = up - s;
                a0 = up + s;
                break;
            }
            case AkParametricEqFilterType.HighShelf:
            {
                float a = ShelfGain(gain);
                var (sin, cos) = SinCos(frequency * Tau / rate);
                float s = MathF.Sqrt(a) * sin * Sqrt2;
                float up = (a - 1f) * cos + (a + 1f), down = a + 1f - (a - 1f) * cos, minus = a - 1f - (a + 1f) * cos;
                b0 = (up + s) * a;
                b1 = ((a + 1f) * cos + (a - 1f)) * a * -2f;
                b2 = (up - s) * a;
                a1 = minus + minus;
                a2 = down - s;
                a0 = down + s;
                break;
            }
            case AkParametricEqFilterType.PeakingEQ:
            {
                float w = frequency * Tau / rate, cos = MathF.Cos(w), a = ShelfGain(gain);
                float alpha = MathF.Sin(w) * (0.5f / q), alphaA = alpha * a, alphaOverA = alpha / a;
                b0 = alphaA + 1f;
                b1 = cos * -2f;
                b2 = 1f - alphaA;
                a1 = b1;
                a2 = 1f - alphaOverA;
                a0 = alphaOverA + 1f;
                break;
            }
            default:
                throw new NotSupportedException($"Unknown Parametric EQ filter type {type}.");
        }
        float inv = 1f / a0;
        return (inv * b0, inv * b1, inv * b2, inv * a1, inv * a2);
    }

    private const float Sqrt2 = 1.41421354f, Tau = 6.28318548f;

    // 10^(dB/40), or 0 below -1480 dB
    private static float ShelfGain(float gainDb)
    {
        float x = gainDb * 0.025f;
        return x < -37f ? 0f : FastPow10(x);
    }

    // 10^x from the float's bit pattern: 2^(x log2 10) split into exponent and a quadratic for the mantissa
    internal static float FastPow10(float x) => FastExp2(x * 27866352f + 1065353216f);

    // 2^y from y already scaled to a float's bit pattern (y * 2^23 + 127 * 2^23)
    internal static float FastExp2(float bits)
    {
        int i = (int)(long)bits;
        float m = BitConverter.Int32BitsToSingle((i & 0x7FFFFF) + 0x3F800000);
        return ((m * Bits(0x3EA67F46) + Bits(0x3CAA70DE)) * m + Bits(0x3F272DDB)) * BitConverter.Int32BitsToSingle(i & unchecked((int)0xFF800000));
    }

    // The executable's sincosf, RVA 0xF16910: tiny angles by Taylor, else sin(x) and sin(|x| + pi/2) from its vector sinf
    private static (float Sin, float Cos) SinCos(float x)
    {
        float ax = MathF.Abs(x);
        if (ax < 0.0001220703125f)
            return (x, 1f - ax * ax * 0.5f);
        return (VectorSin(x), VectorSin(ax + 1.57079637f));
    }

    // RVA 0xF170C0, its path for |x| <= 10000: reduce by a four-part pi, then an odd polynomial
    private static float VectorSin(float x)
    {
        if (!(MathF.Abs(x) <= 10000f))
            throw new NotSupportedException("Angle outside the vector sinf's fast path.");
        int n = (int)MathF.Round(x * Bits(0x3EA2F983));
        float nf = n;
        float r = x - Bits(0x40490000) * nf - Bits(0x3A7DA000) * nf - Bits(0x34222000) * nf;
        float r1 = r - Bits(0x2CB4611A) * nf, r2 = r * r;
        float p = ((Bits(0x362F0519) * r2 + Bits(0xB94FBAF1)) * r2 + Bits(0x3C088773)) * r2 + Bits(0xBE2AAAA5);
        float result = p * r2 * r1 + r1;
        return BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(result) ^ (n << 31));
    }

    private static float Bits(uint bits) => BitConverter.UInt32BitsToSingle(bits);
}
