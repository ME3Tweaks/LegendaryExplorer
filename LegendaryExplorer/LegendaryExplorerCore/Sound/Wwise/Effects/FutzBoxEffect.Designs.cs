using System;

namespace LegendaryExplorerCore.Sound.Wwise.Effects;

// Filter designs, transcribed from the game's so coefficients round to the same floats. Frequencies are clamped to
// 10 Hz–22 kHz at 48 kHz and prewarped.
public sealed partial class FutzBoxEffect
{
    private double Prewarp(double frequency) => Math.Clamp(frequency / sampleRate, MinFrequency, MaxFrequency);

    private Biquad Design(SimFilter f, double tuning)
    {
        double hz = f.Tuned ? f.Frequency * tuning : f.Frequency;
        return f.Kind switch
        {
            SimKind.HighPass1 => HighPass1(hz),
            SimKind.LowPass1 => LowPass1(hz),
            SimKind.HighPass2 => HighPass2(hz, f.A),
            SimKind.LowPass2 => LowPass2(hz, f.A),
            SimKind.LowShelf => LowShelfFilter(hz, 0.85, Math.Pow(f.A, 0.25) * -1.6, -0.0, f.B),
            SimKind.HighShelf => HighShelfFilter(hz, 0.85, Math.Pow(f.A, 0.25) * -1.6, -0.0, f.B),
            _ => PeakFilter(hz, f.A, f.B, 0.05555555555555555)
        };
    }

    // RVA 0xD909A0
    private Biquad HighPass1(double frequency)
    {
        double k = Math.Tan(Prewarp(frequency) * Math.PI);
        double n = 1.0 / (k + 1.0);
        return new Biquad(n, -n, 0, (k - 1.0) * n, 0);
    }

    // RVA 0xD90A30
    private Biquad LowPass1(double frequency)
    {
        double k = Math.Tan(Prewarp(frequency) * Math.PI);
        double n = 1.0 / (k + 1.0);
        return new Biquad(n * k, n * k, 0, (k - 1.0) * n, 0);
    }

    // RVA 0xD90FF0; damping is 1/Q
    private Biquad HighPass2(double frequency, double damping)
    {
        double k = Math.Tan(Prewarp(frequency) * Math.PI), k2 = k * k;
        double n = 1.0 / (k * damping + 1.0 + k2);
        return new Biquad(n, n * -2.0, n, (k2 + k2 - 2.0) * n, (1.0 - k * damping + k2) * n);
    }

    // RVA 0xD910C0
    private Biquad LowPass2(double frequency, double damping)
    {
        double k = Math.Tan(Prewarp(frequency) * Math.PI), k2 = k * k;
        double n = 1.0 / (k * damping + 1.0 + k2);
        return new Biquad(n * k2, (k2 + k2) * n, n * k2, (k2 + k2 - 2.0) * n, (1.0 - k * damping + k2) * n);
    }

    // RVA 0xD90850: first-order high-pass times first-order low-pass
    private Biquad Band(double highPass, double lowPass)
    {
        double inv = 1.0 / sampleRate;
        double kh = Math.Tan(Math.Clamp(inv * highPass, MinFrequency, MaxFrequency) * Math.PI);
        double nh = 1.0 / (kh + 1.0), ph = (kh - 1.0) * nh;
        double kl = Math.Tan(Math.Clamp(inv * lowPass, MinFrequency, MaxFrequency) * Math.PI);
        double nl = 1.0 / (kl + 1.0), pl = (kl - 1.0) * nl;
        double b0 = nl * kl * nh, b2 = -(nl * kl * nh);
        return new Biquad(b0, b0 + b2, b2, pl + ph, pl * ph);
    }

    // RVA 0xD90AC0 (SIM, widen 1/18) and RVA 0xD90CD0 (EQ, widen 1/12)
    private Biquad PeakFilter(double frequency, double q, double gainDb, double widen)
    {
        double fn = Prewarp(frequency);
        double k = Math.Tan(fn * Math.PI), k2 = k * k;
        double bandwidth = 1.0 / q * (k + 1.0);
        double a = Math.Pow(10.0, gainDb * 0.05);
        double w = Math.Abs(gainDb * widen);
        double numBw, denBw, num = 1.0, den = 1.0;
        if (a < 1.0)
        {
            a = 1.0 / a;
            denBw = a * bandwidth;
            numBw = bandwidth;
            den = (fn * denBw + (1.0 - fn)) * w + (1.0 - w);
            if (den <= 1.0)
                den = 1.0;
            if (a <= den)
                den = a;
        }
        else
        {
            numBw = a * bandwidth;
            denBw = bandwidth;
            num = (1.0 - w) + (fn * numBw + (1.0 - fn)) * w;
            if (num <= 1.0)
                num = 1.0;
            if (a <= num)
                num = a;
        }
        double n = 1.0 / (denBw * k + den + k2);
        return new Biquad((numBw * k + num + k2) * n, (k2 + k2 - (num + num)) * n, (num - numBw * k + k2) * n,
            (k2 + k2 - (den + den)) * n, (den - denBw * k + k2) * n);
    }

    // RVA 0xD91560 through RVA 0xD90F60
    private Biquad LowShelfFilter(double frequency, double mix, double qBoost, double qCut, double gainDb)
    {
        double a = Math.Pow(10.0, gainDb * 0.05);
        double fn = Prewarp(frequency) * Math.PI;
        double t1 = Math.Tan(fn), t2 = Math.Tan(fn * 1.0);
        double numK2, denK2, numK, denK, numLevel, denLevel;
        if (gainDb > 0)
        {
            numK2 = t2 * t2;
            denK2 = t1 * t1;
            numK = t2;
            denK = t1;
            numLevel = a;
            denLevel = 1.0;
        }
        else
        {
            numK2 = t1 * t1;
            denK2 = t2 * t2;
            numK = t1;
            denK = t2;
            numLevel = 1.0;
            double r = 1.0 / Math.Sqrt(a);
            denLevel = r * r;
        }
        double b = Math.Pow(10.0, gainDb * 0.05);
        double w = Math.Sqrt(Math.Abs(gainDb * 0.05555555555555555));
        double numQ, denQ, numScale, denScale, numTarget, denTarget;
        if (gainDb > 0)
        {
            numQ = qBoost;
            denQ = qCut;
            numScale = Math.Sqrt(b);
            denScale = 1.0;
            numTarget = b;
            denTarget = 1.0;
        }
        else
        {
            numQ = qCut;
            denQ = qBoost;
            numScale = 1.0;
            denScale = 1.0 / Math.Sqrt(b);
            numTarget = 1.0;
            denTarget = denScale * denScale;
        }
        double dryMix = 1.0 - mix;
        double t = ((numQ * 0.5 * w + Math.Sqrt(2.0)) * mix * numScale + dryMix) * numK;
        double level = numLevel - numLevel * mix + numTarget * mix;
        double b0 = t + mix + level * numK2, b1 = (numK2 + numK2) * level - (mix + mix), b2 = mix - t + level * numK2;
        double u = ((denQ * 0.5 * w + Math.Sqrt(2.0)) * mix * denScale + dryMix) * denK;
        double levelD = denLevel - denLevel * mix + denTarget * mix;
        double a0 = u + mix + levelD * denK2, a1 = (denK2 + denK2) * levelD - (mix + mix), a2 = mix - u + levelD * denK2;
        double n = 1.0 / a0;
        return new Biquad(b0 * n, b1 * n, b2 * n, a1 * n, a2 * n);
    }

    // RVA 0xD911B0 through RVA 0xD90EE0
    private Biquad HighShelfFilter(double frequency, double mix, double qBoost, double qCut, double gainDb)
    {
        double fn = Prewarp(frequency);
        double a = Math.Pow(10.0, gainDb * 0.05);
        double t = Math.Tan(Math.PI / 2 - fn * Math.PI), t2 = t * t;
        double numLevel, denLevel = 1.0;
        if (gainDb > 0)
        {
            numLevel = a;
        }
        else
        {
            numLevel = 1.0;
            double r = 1.0 / Math.Sqrt(a);
            denLevel = r * r;
        }
        double b = Math.Pow(10.0, gainDb * 0.05);
        double w = Math.Sqrt(Math.Abs(gainDb * 0.05555555555555555));
        double numQ, denQ, numScale, denScale = 1.0, numTarget, denTarget;
        if (gainDb > 0)
        {
            denQ = qCut;
            numQ = qBoost;
            numScale = Math.Sqrt(b);
            denTarget = 1.0;
            numTarget = b;
        }
        else
        {
            numScale = 1.0;
            denQ = qBoost;
            numTarget = 1.0;
            denScale = 1.0 / Math.Sqrt(b);
            numQ = qCut;
            denTarget = denScale * denScale;
        }
        double m = Math.Max((1.0 - fn) * mix, 0.015);
        double dryMix = 1.0 - m;
        double u = ((w * numQ * 0.5 + Math.Sqrt(2.0)) * m * numScale + dryMix) * t;
        double level = numLevel - m * numLevel + m * numTarget;
        double b0 = u + m + level * t2, b1 = m + m - (t2 + t2) * level, b2 = m - u + level * t2;
        double levelD = denLevel - m * denLevel + m * denTarget;
        double v = ((w * denQ * 0.5 + Math.Sqrt(2.0)) * m * denScale + dryMix) * t;
        double a0 = v + m + levelD * t2, a1 = m + m - (t2 + t2) * levelD, a2 = m - v + levelD * t2;
        double n = 1.0 / a0;
        return new Biquad(b0 * n, b1 * n, b2 * n, a1 * n, a2 * n);
    }
}
