using System;
using ME3Tweaks.Wwiser.Model.Plugins;

namespace LegendaryExplorerCore.Sound.Wwise.Effects;

/// <summary>
/// McDSP FutzBox (plugin 0x006E1003) as Mass Effect 3 LE runs it, ported from the game executable so previews sound
/// as in game. Like the game, filters are designed in double, then stored and run in float. The noise generator and the
/// gate are not ported: no LE3 FutzBox enables them.
/// </summary>
public sealed partial class FutzBoxEffect : IWwiseEffect
{
    private const double MinFrequency = 0.00020833333333333335, MaxFrequency = 0.4583333333333333;
    private const double DecayToTail = 6.91; // ln(1000): a pole's 1/(1-r) to its 60 dB time

    private readonly int sampleRate;
    private readonly Channel[] channels;
    private readonly float inputGain, wetGain, dryGain;
    private readonly bool filtersOn, distortionOn, eqOn, simOn, loFiOn;

    private readonly float[] dist; // every channel's distortion state, laid out as the game's (see Distort)
    private readonly float simWet;
    private const float SimDry = 0; // the game keeps a SIM dry level but always sets it to 0
    private readonly int loFiShift;
    private readonly float loFiScale, loFiDownsample;

    /// <summary>Frames of output that follow the input's end: the game's filter, EQ and SIM ring-out.</summary>
    public int TailFrames { get; }

    public FutzBoxEffect(McDspFutzBoxPluginParams p, int sampleRate, int channelCount)
    {
        ArgumentNullException.ThrowIfNull(p);
        if (channelCount < 1)
            throw new ArgumentOutOfRangeException(nameof(channelCount), "Channel count must be at least 1.");
        if (p.NoiseEnable || p.GateEnable)
            throw new NotSupportedException("FutzBox noise generator and gate are not ported.");
        this.sampleRate = sampleRate;
        inputGain = MathF.Pow(10f, p.InputGain * 0.05f);
        float balance = p.Balance * 0.01f;
        dryGain = 1f - balance;
        wetGain = balance * MathF.Pow(10f, p.OutputGain * 0.05f);

        // Stage setups, RVA 0xD8C420
        Biquad[] filters = null, sim = null;
        Biquad eq = default, loFiFilter = default;
        if (filtersOn = p.FiltersEnable)
        {
            // RVA 0xD8D5F0
            double hpfK = Resonance(p.HpfQ), lpfK = Resonance(p.LpfQ);
            Biquad hpf = HighPass2(p.HpfFrequency, hpfK), lpf = LowPass2(p.LpfFrequency, lpfK);
            filters =
            [
                hpf, p.HpfSlope == McDspFutzBoxFilterSlope.Slope24dB ? hpf : Biquad.Identity,
                lpf, p.LpfSlope == McDspFutzBoxFilterSlope.Slope24dB ? lpf : Biquad.Identity
            ];
            float d0 = filters[0].Decay(), d1 = filters[1].Decay(), d2 = filters[2].Decay(), d3 = filters[3].Decay();
            float m = d2 > d0 ? d2 : d0;
            if (m == d1 || m == d3)
                m *= 1.6931472f;
            TailFrames += TailOf(m);
        }
        if (distortionOn = p.DistortionEnable)
        {
            // RVA 0xD8DF60, envelope times RVA 0xD8DBD0
            int mode = p.DistortionMode;
            if ((uint)mode >= DistortionModes.Length)
                throw new ArgumentOutOfRangeException(nameof(p), $"Unknown FutzBox distortion mode {mode}.");
            const double threshold = 0.003981071705534969;
            double amount = p.DistortionAmount, intensity = p.DistortionIntensity;
            double exponent = 1.0 / (amount * 0.09 + 1.0) - 1.0;
            var curve = new float[256];
            for (int i = 0; i < curve.Length; i++)
                curve[i] = (float)Math.Pow(i * 0.00390625 / threshold + 1.0, exponent);

            double a = amount * 0.01, steps = a * 20.0;
            int step = (int)steps;
            double low = DistortionGainSteps[step];
            double shape = Math.Pow((1.0 - threshold) / threshold + 1.0, 1.0 - 1.0 / (a * 9.0 + 1.0));
            double level = ((shape - 1.0) * a + 1.0) * ((DistortionGainSteps[step + 1] - low) * (steps - step) + low);
            double gain = Math.Pow(10.0, Math.Log10(level) + a * DistortionModes[mode].GainDb * 0.05);

            var (lowHz, midHz, highHz, _) = DistortionModes[mode];
            var envelope = LowPass1((((highHz - midHz) * intensity * 0.01 + midHz) - lowHz) * amount * 0.01 + lowHz);
            double root = amount * 0.01;
            if (root > 0)
                root = Math.Sqrt(root);
            var (attackMs, releaseMs) = DistortionTimes(mode, root);
            double release = Smoothing(releaseMs);
            var highPass = HighPass1(20.0);

            dist = new float[DistStride * channelCount];
            for (int c = 0; c < channelCount; c++)
            {
                var s = dist.AsSpan(c * DistStride, DistStride);
                s[DThreshold] = (float)threshold;
                s[3] = 18; // these two are only read from outside the curve
                s[DEnvB0] = envelope.B0;
                s[DEnvB1] = envelope.B1;
                s[DEnvA1] = envelope.A1;
                s[DAttack] = (float)Smoothing(attackMs);
                s[DRelease] = (float)release;
                s[DReleaseSpan] = (float)(Smoothing(0.01) - release);
                s[DHighPass] = highPass.B0;
                s[DHighPass + 1] = highPass.B1;
                s[DHighPass + 2] = highPass.B2;
                s[DHighPass + 3] = highPass.A1;
                s[DHighPass + 4] = highPass.A2;
                s[17] = 1;
                s[DInGain] = 1;
                s[DOne] = 1;
                s[DGain] = (float)gain;
                s[DRectify] = (float)(p.DistortionRectify * -0.02);
                s[DOutGain] = 1;
                s[DWet] = 1;
                curve.CopyTo(s[DCurve..]);
            }
        }
        if (eqOn = p.EqEnable)
        {
            // RVA 0xD8E810
            eq = p.EqFilterType switch
            {
                McDspFutzBoxEqFilterType.HighPass => HighPass2(p.EqFrequency, Resonance(p.EqQ)),
                McDspFutzBoxEqFilterType.Parametric => PeakFilter(p.EqFrequency, (double)p.EqQ * p.EqQ * 0.0009000000000000001 + 1.0,
                    p.EqGain, 0.08333333333333333),
                McDspFutzBoxEqFilterType.LowPass => LowPass2(p.EqFrequency, Resonance(p.EqQ)),
                _ => Biquad.Identity
            };
            TailFrames += TailOf(eq.Decay());
        }
        if (simOn = p.SimEnable)
        {
            // RVA 0xD8FC00, models RVA 0xD91920, makeup gains RVA 0xD9BC40
            if ((uint)p.SimType >= SimModels.Length)
                throw new ArgumentOutOfRangeException(nameof(p), $"Unknown FutzBox SIM type {p.SimType}.");
            var model = SimModels[p.SimType];
            double tuning = p.SimTuning * 0.01;
            sim = new Biquad[model.Filters.Length];
            float m = 0;
            for (int i = 0; i < sim.Length; i++)
            {
                sim[i] = Design(model.Filters[i], tuning);
                float d = sim[i].Decay();
                if (i == 0 || m <= d)
                    m = d;
            }
            TailFrames += TailOf(m);
            simWet = (float)(model.MakeupDb < 0 ? Math.Pow(10.0, model.MakeupDb * 0.05) : 1.0);
        }
        if (loFiOn = p.LoFiEnable)
        {
            // RVA 0xD90370
            if ((uint)p.LoFiBitDepth >= LoFiBits.Length)
                throw new ArgumentOutOfRangeException(nameof(p), $"Unknown FutzBox Lo-Fi bit depth {p.LoFiBitDepth}.");
            loFiShift = 24 - LoFiBits[(int)p.LoFiBitDepth];
            loFiScale = (float)Math.Pow(2.0, -loFiShift);
            loFiDownsample = sampleRate > 48000 ? p.LoFiDownsample * 2 : p.LoFiDownsample;
            double cut = p.LoFiFilter * 0.01;
            if (cut > 0)
                cut = Math.Sqrt(cut);
            loFiFilter = Band(20.0, 20000.0 - cut * 19000.0);
        }

        channels = new Channel[channelCount];
        for (int c = 0; c < channelCount; c++)
        {
            channels[c] = new Channel
            {
                Index = c,
                Filters = (Biquad[])filters?.Clone(),
                Eq = eq,
                Sim = (Biquad[])sim?.Clone(),
                LoFiFilter = loFiFilter
            };
        }
    }

    /// <summary>Processes interleaved frames in place, continuing from the previous call.</summary>
    public void Process(Span<float> interleaved)
    {
        int count = channels.Length;
        if (interleaved.Length % count != 0)
            throw new ArgumentException("Buffers must hold whole frames.", nameof(interleaved));
        for (int c = 0; c < count; c++)
        {
            var ch = channels[c];
            for (int i = c; i < interleaved.Length; i += count)
                interleaved[i] = ProcessSample(ch, interleaved[i]);
        }
    }

    // Execute, RVA 0xD8B9E0: input gain, dry copy, stages in order, then wet/dry mix (RVA 0xD905D0)
    private float ProcessSample(Channel ch, float x)
    {
        if (inputGain != 1f)
            x *= inputGain;
        float dry = x;
        if (filtersOn)
            foreach (ref var f in ch.Filters.AsSpan())
                x = f.Process(x);
        if (distortionOn)
            x = Distort(ch.Index, x);
        if (eqOn)
            x = ch.Eq.Process(x);
        if (simOn)
        {
            float y = x;
            foreach (ref var f in ch.Sim.AsSpan())
                y = f.Process(y);
            x = y * simWet + x * SimDry;
        }
        if (loFiOn)
            x = LoFi(ch, x);
        return dry * dryGain + x * wetGain;
    }

    // Float indices into a channel's distortion state, which the game keeps in one zeroed block of 0x498-byte channels
    private const int DistStride = 294, DThreshold = 2, DEnvB0 = 4, DEnvB1 = 5, DEnvA1 = 6, DAttack = 7, DRelease = 8,
        DReleaseSpan = 9, DRectifyBelow = 11, DHighPass = 12, DInGain = 20, DInput = 21, DEnvelopeIn = 22, DEnvelope = 23,
        DOne = 24, DFollower = 25, DGain = 27, DRectify = 28, DHighPassState = 29, DOutGain = 35, DWet = 36, DDry = 37,
        DCurve = 38;

    // RVA 0xD8D950. An envelope filter above a quarter of the sample rate can ring outside the 256-entry curve; the game
    // then reads the neighbouring state, so this keeps it in the same layout. Outside the block reads zero.
    private float Distort(int channel, float x)
    {
        float[] s = dist;
        int b = channel * DistStride;
        x = s[b + DInGain] * x;
        s[b + DInput] = x;
        float previous = s[b + DEnvelopeIn];
        float e = MathF.Max(MathF.Min(MathF.Abs(x), 1f) - s[b + DThreshold], 0f);
        s[b + DEnvelopeIn] = e;
        float env = (previous * s[b + DEnvB1] + s[b + DEnvB0] * e) * 0.5f - s[b + DEnvA1] * s[b + DEnvelope];
        s[b + DEnvelope] = env;

        float position = env * 255f;
        int index = b + DCurve + (int)position;
        float frac = position - MathF.Floor(position);
        float delta = frac * At(index + 1) - (frac - s[b + DOne]) * At(index) - s[b + DFollower];
        float rate = delta < 0f ? s[b + DRelease] : s[b + DAttack];
        float follower = (env * s[b + DReleaseSpan] + rate) * delta + s[b + DFollower];
        s[b + DFollower] = follower;

        float v = follower * x * s[b + DGain];
        float rectify = s[b + DRectifyBelow] > v ? s[b + DRectify] : 0f;
        v = MathF.Max(MathF.Min((rectify + 1f) * v, 1f), -1f);
        int h = b + DHighPass, z = b + DHighPassState;
        float x1 = s[z], x2 = s[z + 1], y1 = s[z + 2], y2 = s[z + 3];
        float y = v * s[h] + x1 * s[h + 1] + x2 * s[h + 2] - y1 * s[h + 3] - y2 * s[h + 4];
        s[z] = v;
        s[z + 1] = x1;
        s[z + 2] = y;
        s[z + 3] = y1;
        return x * s[b + DDry] + s[b + DWet] * (y * s[b + DOutGain]);

        float At(int i) => (uint)i < (uint)s.Length ? s[i] : 0f;
    }

    // RVA 0xD90110
    private float LoFi(Channel ch, float x)
    {
        float q = x * 8388607f * loFiScale;
        q = q <= 0f ? q - 0.5f : q + 0.5f;
        if (ch.LoFiCountdown <= 1f)
        {
            ch.LoFiCountdown = loFiDownsample;
            ch.LoFiHeld = ((int)q << loFiShift) * 1.1920930376163597e-07f;
        }
        else
        {
            ch.LoFiCountdown -= 1f;
        }
        return ch.LoFiFilter.Process(ch.LoFiHeld);
    }

    private static int TailOf(float decay) => (int)(long)(decay * DecayToTail);

    private static double Resonance(float q)
    {
        double r = q * 0.01;
        if (r > 0)
            r = Math.Sqrt(r);
        return 1.414 - r * 1.1312;
    }

    // RVA 0xD8B740
    private double Smoothing(double ms)
    {
        double samples = ms * 0.001 * sampleRate, c = 1.0;
        if (samples != 0)
        {
            c = 1.0 / samples;
            if (1.0 <= c)
                c = 1.0;
        }
        return c;
    }

    private static (double Attack, double Release) DistortionTimes(int mode, double p) => mode switch
    {
        0 => (p * 7.800000000000001 + 4.35, 0.85 - p * 0.5),
        1 => (p * 17.1 + 1.15, 0.25 - p * 0.15),
        2 => (2.35 - p * 0.9500000000000002, 0.35 - p * 0.09999999999999998),
        3 => (0.95 - p * 0.19999999999999996, 0.25 - p * 0.15),
        4 => (8.25 - p * 7.9, 0.25),
        5 => (2.15 - p * 1.9, 0.5 - p * 0.3),
        6 => (0.7 - p * 0.5499999999999999, 0.7 - p * 0.5499999999999999),
        7 => (0.35 - p * 0.24999999999999997, 0.35 - p * 0.24999999999999997),
        8 => (0.25 - p * 0.2, 0.25 - p * 0.2),
        _ => (0.1 - p * 0.09000000000000001, 0.1 - p * 0.09000000000000001)
    };

    // Envelope low-pass range (low, at zero intensity, at full intensity) and gain offset per mode, RVA 0x17BCF40
    private static readonly (double Low, double Mid, double High, double GainDb)[] DistortionModes =
    [
        (100, 150, 17500, -8), (100, 300, 20000, -7), (300, 300, 10000, -6), (150, 300, 12000, -6), (100, 200, 14000, -6),
        (150, 300, 16000, -6), (200, 400, 18000, -6), (100, 1000, 20000, -5), (200, 2000, 20000, -2), (150, 1500, 20000, 0)
    ];

    // RVA 0x17BCF90, indexed by amount/5
    private static readonly double[] DistortionGainSteps =
    [
        1.0, 2.2387, 2.0893, 1.4791, 1.0233, 0.7674, 0.5957, 0.4732, 0.3936, 0.335, 0.2884, 0.2512, 0.2239, 0.1995, 0.1841,
        0.1679, 0.1585, 0.1496, 0.1334, 0.1259, 0.1259, 0.1259
    ];

    // RVA 0x1527810
    private static readonly int[] LoFiBits = [24, 16, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2];

    private sealed class Channel
    {
        public Biquad[] Filters, Sim;
        public int Index;
        public Biquad Eq, LoFiFilter;
        public float LoFiHeld, LoFiCountdown;
    }

    private struct Biquad
    {
        public float B0, B1, B2, A1, A2;
        private float x1, x2, y1, y2;

        public static Biquad Identity => new(1, 0, 0, 0, 0);

        public Biquad(double b0, double b1, double b2, double a1, double a2)
        {
            B0 = (float)b0;
            B1 = (float)b1;
            B2 = (float)b2;
            A1 = (float)a1;
            A2 = (float)a2;
        }

        public float Process(float x)
        {
            float y = B1 * x1 + B0 * x + B2 * x2 - A1 * y1 - A2 * y2;
            x2 = x1;
            x1 = x;
            y2 = y1;
            y1 = y;
            return y;
        }

        /// <summary>1 / (1 - pole radius), RVA 0xD907B0.</summary>
        public readonly float Decay()
        {
            float d = A1 * A1 - A2 * 4f;
            if (d < 0f)
                return 1f / (1f - (float)(Math.Sqrt(A1 * A1 - d) * 0.5));
            float root = MathF.Sqrt(d);
            float r = MathF.Max(MathF.Abs(-A1 - root), MathF.Abs(root - A1));
            return 1f / (1f - r * 0.5f);
        }
    }
}
