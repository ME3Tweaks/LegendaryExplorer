using System;
using ME3Tweaks.Wwiser.Model.Plugins;

namespace LegendaryExplorerCore.Sound.Wwise.Effects;

/// <summary>
/// McDSP ML1 (plugin 0x00671003) as Mass Effect 3 LE runs it, ported from the game executable so previews sound as in
/// game: a look-ahead peak limiter whose gain is held, smoothed, averaged and shaped through a 600-point knee curve,
/// applied to the input delayed by the look-ahead. Stereo channels share one gain. Mono and stereo only.
/// </summary>
public sealed class McDspMl1Effect : IWwiseEffect
{
    private const float InputScale = 0.251188636f; // -12 dB
    private const int CurvePoints = 600;

    private readonly int channelCount, lookahead, holdFrames, window;
    private readonly float outputGain, holdStep, fallStep, attack, release, average;
    private readonly float[] curve = new float[CurvePoints];
    private readonly float[] delayLeft, delayRight, peaks, smoothing;
    private int position, smoothPosition, hold;
    private float peak, slope, envelope, gain;

    public int TailFrames => lookahead;

    public McDspMl1Effect(McDspMl1PluginParams p, int sampleRate, int channelCount)
    {
        if (channelCount is < 1 or > 2)
            throw new NotSupportedException("The ML1 port handles mono and stereo.");
        this.channelCount = channelCount;

        // Parameters, RVA 0xD866D0: out-of-range values fall back to defaults
        float threshold = p.Threshold is < -36f or > 0f ? 0f : p.Threshold;
        float ceiling = p.Ceiling is < -36f or > 0f ? 0f : p.Ceiling;
        float knee = p.Knee is < 0f or > 100f ? 0f : p.Knee;
        float releaseMs = p.Release is < 1f or > 5000f ? 10f : p.Release;
        uint mode = (uint)p.Mode > 5 ? 0 : (uint)p.Mode;

        // Mono update RVA 0xD86F20, stereo 0xD87B60; all in double
        double rate = (uint)sampleRate;
        double drive = threshold, curveDb = ceiling - 12.0;
        if (curveDb <= -36.0)
            curveDb = -36.0;
        if (curveDb < 0.0)
            drive += -0.01;
        outputGain = (float)Math.Pow(10.0, drive * 0.05);
        BuildCurve(curveDb, knee);

        int peakFrames = (int)((double)0.00085f * rate), averageFrames = (int)((double)0.000325f * rate);
        lookahead = averageFrames + peakFrames;
        holdFrames = lookahead + 1;
        window = averageFrames;
        holdStep = (float)Inverse(peakFrames);
        double modeFall = ModeFall[mode];
        fallStep = (float)Rate(Math.Min(releaseMs, modeFall) + 0.0, rate);
        attack = (float)Rate(ModeAttack[mode], rate);
        double tail = releaseMs - modeFall;
        release = (float)Rate((tail <= 0.0 ? 0.0 : tail) + ModeRelease[mode], rate);
        average = 1f / averageFrames;

        delayLeft = new float[lookahead];
        delayRight = channelCount == 2 ? new float[lookahead] : null;
        peaks = channelCount == 2 ? new float[lookahead] : delayLeft;
        smoothing = new float[window];
    }

    private static readonly double[] ModeFall = [3, 4, 5, 6, 10, 15];
    private static readonly double[] ModeAttack = [50, 40, 30, 20, 10, 5];
    private static readonly double[] ModeRelease = [800, 600, 400, 200, 100, 50];

    // RVA 0xD8B780: 1/x capped at 1, and 1 for 0
    private static double Inverse(double x) => x == 0.0 ? 1.0 : 1.0 / x < 1.0 ? 1.0 / x : 1.0;

    // RVA 0xD8B740: per-frame step for a time in ms
    private static double Rate(double ms, double rate) => Inverse(ms * 0.001 * rate);

    // RVA 0xD8B520: gain over the smoothed level, capped at the curve's top
    private void BuildCurve(double curveDb, double knee)
    {
        double step = 1.0 / (CurvePoints - 1);
        double shape = (1.0 - Math.Pow(knee * 0.01, 0.0005)) * 10000.0 + 2.0;
        double top = Math.Pow(10.0, curveDb * -0.05);
        double floor = Math.Pow(10.0, curveDb * 0.025);
        for (int i = 0; i < CurvePoints; i++)
        {
            double t = i * step, v = top;
            if (t > 0.0)
            {
                double r = 1.0 - Math.Sqrt(Math.Sqrt(1.0 - t));
                double a = Math.Pow(r, 1.0 / shape - 1.0) + floor, b = Math.Pow(r, -0.9999);
                v = a < b ? a : b;
            }
            v = v > 1.0 ? v : 1.0;
            curve[i] = (float)(v < top ? v : top);
        }
    }

    /// <summary>Processes one buffer of interleaved samples in place.</summary>
    public void Process(Span<float> interleaved)
    {
        // Mono RVA 0xD86940, stereo 0xD87460
        if (interleaved.Length % channelCount != 0)
            throw new ArgumentException("Buffers must hold whole frames.", nameof(interleaved));
        for (int f = 0; f < interleaved.Length; f += channelCount)
        {
            float left = Clip(interleaved[f] * InputScale), delayedLeft = delayLeft[position], delayedRight = 0f, delayed, level;
            delayLeft[position] = left;
            if (channelCount == 1)
            {
                delayed = delayedLeft;
                level = MathF.Abs(left);
            }
            else
            {
                float right = Clip(interleaved[f + 1] * InputScale);
                delayedRight = delayRight[position];
                delayRight[position] = right;
                delayed = MathF.Abs(delayedLeft) > MathF.Abs(delayedRight) ? delayedLeft : delayedRight;
                peaks[position] = MathF.Abs(right) > MathF.Abs(left) ? right : left;
                level = Max(MathF.Abs(left), MathF.Abs(right));
            }
            position = position + 1 < lookahead ? position + 1 : 0;

            float highest = 0f;
            foreach (float x in peaks)
                if (MathF.Abs(x) > MathF.Abs(highest))
                    highest = x;
            highest = MathF.Abs(highest);

            float a = Min(level, 1f);
            if (!(1f > a))
                a = 1f;
            bool rise = MathF.Abs(a) > MathF.Abs(peak);
            peak = MathF.Abs(rise ? a : peak);
            int count = rise ? holdFrames : hold;
            float d = peak - gain;
            if (MathF.Abs(slope) > MathF.Abs(d))
                d = slope;
            hold = Math.Max(count - 1, 0);
            float stepRate = hold > 0 ? holdStep : 0f, fallRate = hold > 0 ? 0f : fallStep;
            float g = d * stepRate + gain + (highest - gain) * fallRate;
            if (!(peak > MathF.Abs(g)))
                g = peak;
            slope = hold > 0 ? d : 0f;
            if (MathF.Abs(delayed) > MathF.Abs(g))
                g = delayed;
            gain = MathF.Abs(g);
            peak = MathF.Abs(MathF.Abs(delayed) > gain ? delayed : peak);

            envelope = (highest - envelope) * (MathF.Abs(envelope) >= highest ? release : attack) + envelope;
            gain = Max(envelope, gain);
            if (hold <= 0)
                peak = gain;

            smoothing[smoothPosition] = gain;
            smoothPosition = smoothPosition + 1 < window ? smoothPosition + 1 : 0;
            float sum = 0f;
            int k = 0;
            for (; k + 4 <= window; k += 4)
                sum += (smoothing[k] + smoothing[k + 1] + smoothing[k + 2] + smoothing[k + 3]) * average;
            for (; k < window; k++)
                sum += smoothing[k] * average;

            float t = (sum + sum) - sum * sum;
            float u = ((t + t) - t * t) * 599f;
            int i = (int)u;
            float next = i + 1 < CurvePoints ? curve[i + 1] : curve[i]; // the game reads past the curve only at its last point
            float v = (next - curve[i]) * (u - i) + curve[i];
            interleaved[f] = delayedLeft * v * outputGain;
            if (channelCount == 2)
                interleaved[f + 1] = delayedRight * v * outputGain;
        }
    }

    private static float Clip(float x) => Max(Min(x, 1f), -1f);

    // MINSS and MAXSS: the second operand unless the comparison holds
    private static float Min(float a, float b) => a < b ? a : b;
    private static float Max(float a, float b) => a > b ? a : b;
}
