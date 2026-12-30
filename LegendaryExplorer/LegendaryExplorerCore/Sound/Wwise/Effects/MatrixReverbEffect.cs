using System;
using ME3Tweaks.Wwiser.Model.Plugins;

namespace LegendaryExplorerCore.Sound.Wwise.Effects;

/// <summary>
/// Wwise Matrix Reverb (plugin 0x00730003) as Mass Effect 3 LE runs it, ported from the game executable so previews sound
/// as in game: a feedback delay network of 4 to 16 lines, mixed by a Householder reflection and rotated a line each sample.
/// Mono and stereo only. Like the game, decay gains are designed in double, then stored and run in float.
/// </summary>
public sealed class MatrixReverbEffect : IWwiseEffect
{
    // Delay times in ms for the default delay-lengths mode, RVA 0x1500660
    private static readonly uint[] DefaultTimes =
    [
        0x4159EB85, 0x417A8F5C, 0x418C28F6, 0x419828F6, 0x41A6A3D7, 0x41B4CCCD, 0x41C06666, 0x41C63D71,
        0x41CCCCCD, 0x41D0B852, 0x41D46666, 0x41D747AE, 0x41E051EC, 0x41E8B852, 0x41EF3333, 0x41F6E148
    ];

    private readonly int channelCount;
    private readonly float[][] lines;
    private readonly int[] positions;
    private readonly float[] gains, coefficients, states, feed;
    private readonly float feedbackScale, dcPole, toneGain, toneZero, dryGain, wetGain;
    private readonly float[] preDelay;
    private int preDelayPos;
    private float dcIn, dcOut, toneIn;

    /// <summary>Frames of output that follow the input's end: the game counts the reverb time, not the pre-delay.</summary>
    public int TailFrames { get; }

    public MatrixReverbEffect(MatrixReverbPluginParams p, int sampleRate, int channelCount)
    {
        if (channelCount is < 1 or > 2)
            throw new NotSupportedException("The Matrix Reverb port handles mono and stereo.");
        int n = (int)p.NumberOfDelays;
        if (n is not (4 or 8 or 12 or 16))
            throw new NotSupportedException("The game's Matrix Reverb runs 4, 8, 12 or 16 delays.");
        this.channelCount = channelCount;
        float rate = sampleRate;

        // Init, RVA 0xC736D0, and setup, RVA 0xC73760
        dryGain = MathF.Pow(10f, p.DryLevel * 0.05f);
        wetGain = MathF.Pow(10f, p.WetLevel * 0.05f);
        dcPole = 1f - 62.831856f / rate;
        TailFrames = (int)(long)(rate * p.ReverbTime);
        int preDelayFrames = (int)(long)(rate * p.PreDelay);
        preDelay = new float[preDelayFrames];

        var lengths = new uint[n];
        for (int i = 0; i < n; i++)
        {
            float ms = p.DelayLengthsMode == AkMatrixReverbDelayMode.Custom ? p.CustomDelayTimes[i] : BitConverter.UInt32BitsToSingle(DefaultTimes[i]);
            uint length = (uint)(long)(ms * 0.001f * rate);
            if ((length & 1) == 0)
                length++;
            // Step to a prime by odd divisors below the first length's square root
            int bound = (int)Math.Sqrt(length) + 1;
            for (int d = 3; d < bound; d += 2)
            {
                if (length % (uint)d == 0)
                {
                    length += 2;
                    d = 1;
                }
            }
            lengths[i] = length;
        }
        Array.Sort(lengths);
        lines = new float[n][];
        for (int i = 0; i < n; i++)
            lines[i] = new float[lengths[i]];
        positions = new int[n];

        // Decay and tone, from Execute, RVA 0xC73300
        double inverseRate = 1.0 / sampleRate, rt = p.ReverbTime, inverseHf = 1.0 / p.HfRatio;
        double hfLimit = 1.0 - 1.0 / (inverseHf * inverseHf);
        double lastLog = Math.Log10(Math.Pow(0.001, lengths[n - 1] * inverseRate / rt)) * 0.5756462732485115;
        if (lastLog * hfLimit > 1.0)
            hfLimit = 1.0 / lastLog;
        gains = new float[n];
        coefficients = new float[n];
        for (int i = 0; i < n; i++)
        {
            double decay = Math.Pow(0.001, lengths[i] * inverseRate / rt);
            double c = Math.Log10(decay) * 0.5756462732485115 * hfLimit;
            gains[i] = (float)((1.0 - c) * decay);
            coefficients[i] = (float)c;
        }
        double k = (1.0 - inverseHf) / (inverseHf + 1.0), b0 = 1.0 / (1.0 - k);
        toneGain = (float)b0;
        toneZero = (float)-(b0 * k);
        feedbackScale = -2f / n;
        states = new float[n];
        feed = new float[n];
    }

    /// <summary>Processes one buffer of interleaved samples in place.</summary>
    public void Process(Span<float> interleaved)
    {
        // RVA 0xC79CD0 and its siblings, one per delay count and speaker layout
        if (interleaved.Length % channelCount != 0)
            throw new ArgumentException("Buffers must hold whole frames.", nameof(interleaved));
        int n = states.Length, frames = interleaved.Length / channelCount;
        bool stereo = channelCount == 2;
        for (int f = 0; f < frames; f++)
        {
            for (int i = 0; i < n; i++)
                states[i] = lines[i][positions[i]] * gains[i] + coefficients[i] * states[i];

            // Sums run over groups of 4 lines, then across the 4 lanes; outputs weigh lanes +-+- (left) and ++-- (right)
            float s0 = states[0], s1 = states[1], s2 = states[2], s3 = states[3];
            float l0 = s0, l1 = -s1, l2 = s2, l3 = -s3, r0 = s0, r1 = s1, r2 = -s2, r3 = -s3;
            for (int i = 4; i < n; i += 4)
            {
                float t0 = states[i], t1 = states[i + 1], t2 = states[i + 2], t3 = states[i + 3];
                l0 += t0; l1 += -t1; l2 += t2; l3 += -t3;
                r0 += t0; r1 += t1; r2 += -t2; r3 += -t3;
                s0 += t0; s1 += t1; s2 += t2; s3 += t3;
            }
            float total = (s0 + s2 + (s1 + s3)) * feedbackScale;

            float x;
            if (stereo)
            {
                float left = interleaved[f * 2], right = interleaved[f * 2 + 1];
                interleaved[f * 2] = left * dryGain + (l0 + l2 + (l1 + l3)) * wetGain;
                interleaved[f * 2 + 1] = right * dryGain + (r0 + r2 + (r1 + r3)) * wetGain;
                x = left + right;
            }
            else
            {
                x = interleaved[f];
                interleaved[f] = x * dryGain + (l0 + l2 + (l1 + l3)) * wetGain;
            }

            for (int i = 0; i < n; i++)
                feed[i] = total + states[i];

            // DC blocker, pre-delay, then a one-zero tone filter into every line
            float y = dcPole * dcOut + x - dcIn;
            dcIn = x;
            dcOut = y;
            if (preDelay.Length != 0)
            {
                (preDelay[preDelayPos], y) = (y, preDelay[preDelayPos]);
                if (++preDelayPos == preDelay.Length)
                    preDelayPos = 0;
            }
            float tone = toneGain * y + toneZero * toneIn;
            toneIn = y;

            for (int i = 0; i < n; i++)
            {
                var line = lines[i];
                line[positions[i]] = tone + feed[(i + 1) % n];
                if (++positions[i] == line.Length)
                    positions[i] = 0;
            }
        }
    }
}
