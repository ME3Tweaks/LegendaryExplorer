using System;
using System.Collections.Generic;
using ME3Tweaks.Wwiser.Model.Plugins;

namespace LegendaryExplorerCore.Sound.Wwise.Effects;

/// <summary>
/// Wwise RoomVerb (plugin 0x00760003) as the LE games run it, ported from MassEffect2.exe (MassEffect3.exe's build gives
/// identical mono and stereo output) so previews sound as in game: tone filters, early reflections from a pattern table, four diffusion allpasses, then a bank of four-line
/// feedback units with per-line decay filters, DC-blocked and mixed out at the stereo width. Mono and stereo only.
/// </summary>
public sealed partial class RoomVerbEffect : IWwiseEffect
{
    private const int ChunkFrames = 256;
    private const float RandomScale = 0.01f / 4294967296f; // for percentages of a 32-bit random number

    private sealed class DelayLine(uint frames)
    {
        // RVA 0xC2D7D0: at least four frames
        public readonly float[] Data = new float[Math.Max(4u, frames)];
        public int Position;
    }

    private sealed class Allpass(uint frames, float gain)
    {
        public readonly float[] Data = new float[2 * Math.Max(1u, frames)]; // input, output pairs
        public readonly float Gain = gain;
        public int Position;
    }

    private sealed class ToneFilter(float[] coefficients, uint position)
    {
        public readonly float[] Coefficients = coefficients, State = new float[4];
        public readonly uint Position = position; // 1 early reflections, 2 reverb, 3 the input to both
    }

    private sealed class Unit
    {
        public readonly DelayLine[] Lines = new DelayLine[4];
        public readonly float[] Feed = new float[4], Pole = new float[4], State = new float[4];
        public DelayLine Input;
    }

    private readonly int channels;
    private readonly float inputScale, dryGain, reverbGain, erGain, width, widthOther, dcGain;
    private readonly DelayLine preDelay, erDelay;
    private readonly Allpass[] allpasses;
    private readonly List<ToneFilter> filters = [];
    private readonly Unit[] units;
    private readonly float dcPole;
    private readonly float[] dcState = new float[4]; // per output block: scaled previous input, previous output

    // Early reflections, RVA 0xC2CC60: one line, then taps at fixed delays per side
    private readonly float[] erLine;
    private readonly int[] leftTaps, rightTaps;
    private readonly float[] leftGains, rightGains;
    private int erWrite;

    private readonly float[][] blocks = new float[6][]; // input, reverb input, reverb out x2, reflections x2

    public int TailFrames { get; }

    public RoomVerbEffect(RoomVerbPluginParams p, int sampleRate, int channelCount)
    {
        if (channelCount is < 1 or > 2)
            throw new NotSupportedException("The RoomVerb preview handles mono and stereo.");
        if (p.NumReverbUnits > 16 || p.ErPattern >= Patterns.Length)
            throw new NotSupportedException("The RoomVerb preview needs at most 16 reverb units and a known reflection pattern.");
        if (!(p.DecayTime > 0f))
            throw new NotSupportedException("The RoomVerb preview needs a positive decay time.");
        channels = channelCount;
        float rate = sampleRate;
        for (int i = 0; i < blocks.Length; i++) blocks[i] = new float[ChunkFrames];

        // Params, RVA 0xC2C980
        dryGain = MathF.Pow(10f, p.DryLevel * 0.05f);
        erGain = MathF.Pow(10f, p.ErLevel * 0.05f);
        reverbGain = MathF.Pow(10f, p.ReverbLevel * 0.05f - 0.15f);

        // Input mix, RVA 0xC2ECA0: the center level weights a mono input, stereo sums at equal power
        if (channelCount == 1)
        {
            float center = MathF.Pow(10f, p.InputCenterLevel * 0.05f);
            if (1f <= center) center = 1f;
            inputScale = MathF.Sqrt(1f / (center * center + 0f + 0f)) * center;
        }
        else
            inputScale = MathF.Sqrt(1f / (0f + 2f + 0f));

        // Init, RVA 0xC24420
        dcPole = 1f - 6.28318548f / rate * p.DcFilterCutFreq;
        bool reflections = p.EnableEarlyReflections;
        if (p.EnableToneControls)
            AddToneFilters(p, sampleRate, reflections);
        units = CreateUnits(p, sampleRate);
        dcGain = (units.Length > 1 ? 1f / MathF.Sqrt(units.Length) : 1f) * 1.41421354f;

        uint[][] pattern = Patterns[p.ErPattern];
        float roomScale = MathF.Pow(2f, p.RoomSize * 0.01f);
        if (reflections)
        {
            // RVA 0xC2B1E0: the reflections' own delay, up to the pattern's first tap
            float first = Math.Min(roomScale * Bits(pattern[0][0]), roomScale * Bits(pattern[1][0]));
            uint frames = DelayFrames(first * rate * 0.001f);
            if (frames != 0)
                erDelay = new DelayLine(frames);
            (erLine, leftTaps, leftGains, rightTaps, rightGains) = CreateReflections(pattern, roomScale, rate);
        }
        // RVA 0xC2B7B0
        uint pre = DelayFrames(p.ReverbDelay * 0.001f * rate);
        if (pre != 0)
            preDelay = new DelayLine(pre);

        allpasses = CreateAllpasses(p, sampleRate);
        TailFrames = (int)(long)((p.ReverbDelay * 0.001f + p.DecayTime) * rate);

        // Output mix, RVA 0xC26F80: stereo width as a left/right balance at equal power
        width = p.StereoWidth * 0.00162718887f + 0.707105994f;
        float other = 1f - width * width;
        widthOther = 0f < other ? MathF.Sqrt(other) : 0f;
    }

    // RVA 0xC2B800, then the designs at 0xC22F60, 0xC234E0 and 0xC23A60: Parametric EQ biquads in its four-sample form.
    // A filter on the reflections gets one copy per side.
    private void AddToneFilters(RoomVerbPluginParams p, int sampleRate, bool reflections)
    {
        var bands = new (AkRoomVerbFilterInsertType Position, AkRoomVerbFilterCurveType Curve, float Gain, float Freq, float Q)[]
        {
            (p.Filter1Pos, p.Filter1Curve, p.Filter1Gain, p.Filter1Freq, p.Filter1Q),
            (p.Filter2Pos, p.Filter2Curve, p.Filter2Gain, p.Filter2Freq, p.Filter2Q),
            (p.Filter3Pos, p.Filter3Curve, p.Filter3Gain, p.Filter3Freq, p.Filter3Q)
        };
        foreach (var band in bands)
        {
            uint position = (uint)band.Position;
            if (position == 0 || position > 3 || (position == 1 && !reflections))
                continue;
            if ((uint)band.Curve >= ParametricEqEffect.DesignTypes.Length)
                throw new NotSupportedException($"Unknown RoomVerb filter curve {band.Curve}.");
            var (b0, b1, b2, a1, a2) = ParametricEqEffect.Design(ParametricEqEffect.DesignTypes[(uint)band.Curve], band.Freq, band.Gain, band.Q, sampleRate);
            filters.Add(new ToneFilter(ParametricEqEffect.MonoCoefficients(b0, b1, b2, -a1, -a2), position));
            if (position == 1)
                filters.Add(new ToneFilter(ParametricEqEffect.MonoCoefficients(b0, b1, b2, -a1, -a2), position));
        }
    }

    private static uint NextRandom(ref uint seed) => seed = seed * 0xBB38435u + 0x3619636Bu;

    // Diffusion, RVA 0xC22930 for the delays (random spread, each shorter by a scale), then prime lengths and gains that
    // open up one allpass after another as diffusion rises
    private static Allpass[] CreateAllpasses(RoomVerbPluginParams p, int sampleRate)
    {
        var ms = new float[4];
        float delay = p.DiffusionDelayMax;
        uint seed = 0x2EE007;
        for (int i = 0; i < 4; i++)
        {
            float next = delay * p.DiffusionDelayScalePerc * 0.01f;
            ms[i] = p.DiffusionDelayRdmPerc * RandomScale * delay * NextRandom(ref seed) + delay;
            delay = next;
        }
        Array.Sort(ms);
        uint[] frames = OddPrimes(ms, sampleRate);
        var result = new Allpass[4];
        for (int i = 0; i < 4; i++)
        {
            float gain = p.Diffusion * 0.0247211996f - (3 - i) * 0.618030012f;
            gain = gain > 0f ? gain : 0f;
            if (gain >= 0.618030012f) gain = 0.618030012f;
            result[i] = new Allpass(frames[i], gain);
        }
        return result;
    }

    // Reverb units, RVA 0xC2B450
    private static Unit[] CreateUnits(RoomVerbPluginParams p, int sampleRate)
    {
        int count = (int)p.NumReverbUnits, lines = count * 4;
        float rate = sampleRate;

        // RVA 0xC22B40: line delays spread between two lengths set by density and room shape, randomized, sorted
        var ms = new float[lines];
        float longest = (p.DensityDelayMax - p.DensityDelayMin) * 0.01f * p.Density + p.DensityDelayMin;
        float shortest = ((p.RoomShapeMax - p.RoomShapeMin) * 0.01f * p.RoomShape + p.RoomShapeMin) * longest;
        longest = longest - shortest + longest;
        float range = longest - shortest, step = 1f / (lines - 1);
        uint seed = 0x6B4CC7;
        for (int i = 0; i < lines; i++)
        {
            float delay = i * range * step + shortest;
            ms[i] = p.DensityDelayRdmPerc * RandomScale * delay * NextRandom(ref seed) + delay;
        }
        Array.Sort(ms);
        uint[] frames = OddPrimes(ms, sampleRate);

        var result = new Unit[count];
        float inputDelay = p.ReverbUnitInputDelay / count, inputSpread = p.ReverbUnitInputDelayRdmPerc * RandomScale * inputDelay;
        seed = 0x1BC0F99;
        for (int u = 0; u < count; u++)
        {
            var unit = result[u] = new Unit();
            // Each unit takes every count-th length
            uint[] lengths = [frames[u], frames[count + u], frames[2 * count + u], frames[3 * count + u]];
            // RVA 0xC2DBF0: the lines and their decay filters
            float damping = DampingFactor(p.DecayTime, p.HfDamping, lengths[3], sampleRate);
            for (int k = 0; k < 4; k++)
            {
                unit.Lines[k] = new DelayLine(lengths[k]);
                (unit.Feed[k], unit.Pole[k]) = DecayFilter(p.DecayTime, damping, sampleRate, lengths[k]);
            }
            float delay = NextRandom(ref seed) * inputSpread + inputDelay;
            unit.Input = new DelayLine(DelayFrames(delay * 0.001f * rate));
        }
        return result;
    }

    // RVA 0xC2DB50, for a unit's longest line
    private static float DampingFactor(float decayTime, float hfDamping, uint frames, int sampleRate)
    {
        double hf = hfDamping;
        double damping = 1.0 - hf * hf;
        double a = Math.Log10(Math.Pow(10.0, frames * -3.0 / ((double)decayTime * sampleRate))) * 0.5756462732485116;
        if (a * damping > 1.0)
            damping = 1.0 / a;
        return (float)Math.Sqrt(1.0 - damping);
    }

    // RVA 0xC2DA90: a one-pole lowpass whose gain decays the line by 60 dB over the decay time
    private static (float Feed, float Pole) DecayFilter(float decayTime, float damping, int sampleRate, uint frames)
    {
        double gain = Math.Pow(10.0, frames * -3.0 / ((double)decayTime * sampleRate));
        double k = damping;
        double pole = Math.Log10(gain) * 0.5756462732485116 * (1.0 - k * k);
        pole = pole < 0.999 ? pole : 0.999;
        return ((float)((1.0 - pole) * gain), (float)pole);
    }

    // RVA 0xC22DF0: milliseconds to frames, then the next odd prime, never equal to the previous one
    private static uint[] OddPrimes(float[] ms, int sampleRate)
    {
        var result = new uint[ms.Length];
        for (int i = 0; i < ms.Length; i++)
        {
            uint v = DelayFrames(ms[i] * 0.001f * sampleRate);
            if ((v & 1) == 0) v++;
            int limit = (int)Math.Sqrt(v) + 1;
        retry:
            for (uint d = 3; (int)d < limit; d += 2)
            {
                if (v % d == 0)
                {
                    v += 2;
                    goto retry;
                }
            }
            if (i == 0 ? v == 0 : v == result[i - 1])
            {
                v = i == 0 ? 2 : v + 2;
                goto retry;
            }
            result[i] = v;
        }
        return result;
    }

    // RVA 0xC2CC60: tap delays scale with the room size, counted from the first tap, in whole groups of four frames.
    // A tap at the same delay as the one before it is dropped.
    private static (float[], int[], float[], int[], float[]) CreateReflections(uint[][] pattern, float roomScale, float rate)
    {
        uint[] left = pattern[0], right = pattern[1];
        float first = Math.Min(Bits(left[0]), Bits(right[0])) * roomScale;
        float last = Math.Max(Bits(left[^2]), Bits(right[^2]));
        float rawLength = (last * roomScale - first) * 0.001f * rate;
        if (!(rawLength >= 0f) || rawLength >= 0x10000)
            throw new NotSupportedException("The RoomVerb room size makes the reflections too long.");
        uint length = (uint)(long)rawLength;
        if (length < 4) length = 4;
        length &= 0xFFFC;

        (int[], float[]) Taps(uint[] pairs)
        {
            var taps = new List<int>();
            var gains = new List<float>();
            uint previous = uint.MaxValue;
            for (int i = 0; i < pairs.Length; i += 2)
            {
                uint delay = (uint)(long)((roomScale * Bits(pairs[i]) - first) * 0.001f * rate) & ~3u;
                if (delay >= length) delay = length - 4;
                if (delay != previous)
                {
                    taps.Add(delay == 0 ? 0 : (int)(length - delay)); // the read position, behind the write position
                    gains.Add(Bits(pairs[i + 1]));
                }
                previous = delay;
            }
            return (taps.ToArray(), gains.ToArray());
        }
        var (leftTaps, leftGains) = Taps(left);
        var (rightTaps, rightGains) = Taps(right);
        return (new float[length], leftTaps, leftGains, rightTaps, rightGains);
    }

    private static uint DelayFrames(float frames)
    {
        if (!(frames >= 0f && frames <= 0x100000))
            throw new NotSupportedException("The RoomVerb delay settings are out of range.");
        return (uint)(long)frames;
    }

    private static float Bits(uint bits) => BitConverter.UInt32BitsToSingle(bits);

    /// <summary>Processes one buffer of interleaved samples in place. The game pads buffers to whole groups of four frames.</summary>
    public void Process(Span<float> interleaved)
    {
        int frames = interleaved.Length / channels;
        if (frames * channels != interleaved.Length || frames % 4 != 0)
            throw new ArgumentException("Buffers must hold whole groups of 4 frames.", nameof(interleaved));
        // Execute, RVA 0xC24120, in chunks of 256 frames (RVA 0xC26F80); settings do not change while playing
        for (int start = 0; start < frames; start += ChunkFrames)
            ProcessChunk(interleaved, start, Math.Min(ChunkFrames, frames - start));
    }

    private void ProcessChunk(Span<float> io, int start, int n)
    {
        Span<float> input = blocks[0].AsSpan(0, n), reverb = blocks[1].AsSpan(0, n), outA = blocks[2].AsSpan(0, n),
            outB = blocks[3].AsSpan(0, n), erLeft = blocks[4].AsSpan(0, n), erRight = blocks[5].AsSpan(0, n);

        // RVA 0xC2BC00: input mix, then the filters on the input to both
        for (int i = 0; i < n; i++)
        {
            int f = (start + i) * channels;
            float sum = io[f] * inputScale + 0f;
            input[i] = channels == 1 ? sum : io[f + 1] * inputScale + sum;
        }
        RunFilters(3, input, default);

        if (preDelay is null)
            input.CopyTo(reverb);
        else
            Delay(preDelay, input, reverb);
        if (erDelay is not null)
            Delay(erDelay, input, input);
        if (erLine is not null)
        {
            Reflections(input, erLeft, erRight);
            RunFilters(1, erLeft, erRight);
        }

        // RVA 0xC2D4A0
        foreach (var allpass in allpasses)
        {
            float[] data = allpass.Data;
            int length = data.Length / 2;
            for (int i = 0; i < n; i++)
            {
                int k = 2 * allpass.Position;
                float x = reverb[i], old = data[k];
                data[k] = x;
                float y = (x - data[k + 1]) * allpass.Gain + old;
                data[k + 1] = y;
                reverb[i] = y;
                if (++allpass.Position == length) allpass.Position = 0;
            }
        }
        RunFilters(2, reverb, default);

        // Each unit's input runs through its own delay after the previous unit's; outputs alternate between two blocks
        outA.Clear();
        outB.Clear();
        for (int u = 0; u < units.Length; u++)
        {
            Delay(units[u].Input, reverb, reverb);
            RunUnit(units[u], reverb, u % 2 == 0 ? outA : outB);
        }
        // RVA 0xC2D6A0: DC blockers carrying the unit-count normalization
        DcBlock(outA, 0);
        DcBlock(outB, 2);

        // RVA 0xC2EF30 per channel: dry plus both reverb blocks, then plus both reflection blocks
        float reverbA = reverbGain * width, reverbB = reverbGain * widthOther, erA = erGain * width, erB = erGain * widthOther;
        if (channels == 1)
        {
            reverbA = reverbB = reverbGain * 0.707105994f;
            erA = erB = erGain * 0.707105994f;
        }
        for (int c = 0; c < channels; c++)
        {
            // The right channel swaps the blocks' gains
            float revFirst = c == 0 ? reverbA : reverbB, revSecond = c == 0 ? reverbB : reverbA;
            float erFirst = c == 0 ? erA : erB, erSecond = c == 0 ? erB : erA;
            for (int i = 0; i < n; i++)
            {
                ref float x = ref io[(start + i) * channels + c];
                x = outA[i] * revFirst + x * dryGain + outB[i] * revSecond;
                if (erLine is not null)
                    x = erLeft[i] * erFirst + x + erRight[i] * erSecond;
            }
        }
    }

    // RVA 0xC2D830 and 0xC2D900 (in place)
    private static void Delay(DelayLine line, ReadOnlySpan<float> input, Span<float> output)
    {
        float[] data = line.Data;
        for (int i = 0; i < input.Length; i++)
        {
            float x = input[i];
            output[i] = data[line.Position];
            data[line.Position] = x;
            if (++line.Position == data.Length) line.Position = 0;
        }
    }

    // A filter on the reflections takes two entries, left then right
    private void RunFilters(uint position, Span<float> block, Span<float> right)
    {
        for (int i = 0; i < filters.Count; i++)
        {
            var filter = filters[i];
            if (filter.Position != position)
                continue;
            ParametricEqEffect.RunMono(block, filter.Coefficients, filter.State);
            if (position == 1)
            {
                i++;
                ParametricEqEffect.RunMono(right, filters[i].Coefficients, filters[i].State);
            }
        }
    }

    // RVA 0xC2CF60: four frames at a time, each written to the line before the taps read
    private void Reflections(ReadOnlySpan<float> input, Span<float> left, Span<float> right)
    {
        int length = erLine.Length;
        for (int f = 0; f < input.Length; f += 4)
        {
            input.Slice(f, 4).CopyTo(erLine.AsSpan(erWrite));
            if ((erWrite += 4) == length) erWrite = 0;
            SumTaps(leftTaps, leftGains, left.Slice(f, 4));
            SumTaps(rightTaps, rightGains, right.Slice(f, 4));
        }

        void SumTaps(int[] taps, float[] gains, Span<float> output)
        {
            float s0 = 0f, s1 = 0f, s2 = 0f, s3 = 0f;
            for (int t = 0; t < taps.Length; t++)
            {
                int k = taps[t];
                float g = gains[t];
                s0 += erLine[k] * g;
                s1 += erLine[k + 1] * g;
                s2 += erLine[k + 2] * g;
                s3 += erLine[k + 3] * g;
                if ((taps[t] = k + 4) == length) taps[t] = 0;
            }
            (output[0], output[1], output[2], output[3]) = (s0, s1, s2, s3);
        }
    }

    // RVA 0xC2E770: four lines, each through its decay filter, feeding back through a Householder matrix (-1/2 of the sum
    // plus each line's neighbor). The output adds lines 0 and 2 and subtracts 1 and 3. Whole groups of four frames before
    // a line wraps run vectorized, the rest one at a time, and the two round differently.
    private static void RunUnit(Unit unit, ReadOnlySpan<float> input, Span<float> output)
    {
        float[] d0 = unit.Lines[0].Data, d1 = unit.Lines[1].Data, d2 = unit.Lines[2].Data, d3 = unit.Lines[3].Data;
        int p0 = unit.Lines[0].Position, p1 = unit.Lines[1].Position, p2 = unit.Lines[2].Position, p3 = unit.Lines[3].Position;
        float b0 = unit.Feed[0], b1 = unit.Feed[1], b2 = unit.Feed[2], b3 = unit.Feed[3];
        float a0 = unit.Pole[0], a1 = unit.Pole[1], a2 = unit.Pole[2], a3 = unit.Pole[3];
        float s0 = unit.State[0], s1 = unit.State[1], s2 = unit.State[2], s3 = unit.State[3];
        int i = 0, left = input.Length;
        Span<float> l0 = stackalloc float[4], l1 = stackalloc float[4], l2 = stackalloc float[4], l3 = stackalloc float[4];
        while (left != 0)
        {
            int run = Math.Min(Math.Min(Math.Min(Math.Min(left, d0.Length - p0), d1.Length - p1), d2.Length - p2), d3.Length - p3);
            int end = i + (run & ~3);
            for (; i < end; i += 4, p0 += 4, p1 += 4, p2 += 4, p3 += 4)
            {
                for (int j = 0; j < 4; j++)
                {
                    l0[j] = s0 = d0[p0 + j] * b0 + a0 * s0;
                    l1[j] = s1 = d1[p1 + j] * b1 + a1 * s1;
                    l2[j] = s2 = d2[p2 + j] * b2 + a2 * s2;
                    l3[j] = s3 = d3[p3 + j] * b3 + a3 * s3;
                }
                for (int j = 0; j < 4; j++)
                {
                    output[i + j] = l0[j] + l2[j] + output[i + j] - (l1[j] + l3[j]);
                    float feedback = (l0[j] + l1[j] + l2[j] + l3[j]) * -0.5f + input[i + j];
                    d0[p0 + j] = feedback + l1[j];
                    d1[p1 + j] = feedback + l2[j];
                    d2[p2 + j] = feedback + l3[j];
                    d3[p3 + j] = feedback + l0[j];
                }
            }
            for (end = i + (run & 3); i < end; i++, p0++, p1++, p2++, p3++)
            {
                float v0 = s0 = d0[p0] * b0 + a0 * s0, v1 = s1 = d1[p1] * b1 + a1 * s1;
                float v2 = s2 = d2[p2] * b2 + a2 * s2, v3 = s3 = d3[p3] * b3 + a3 * s3;
                output[i] = v0 + v2 + (-v1 + -v3) + output[i];
                float feedback = v0 * -0.5f + v2 * -0.5f + (v1 * -0.5f + v3 * -0.5f);
                float x = input[i];
                d0[p0] = v1 + feedback + x;
                d1[p1] = v2 + feedback + x;
                d2[p2] = v3 + feedback + x;
                d3[p3] = v0 + feedback + x;
            }
            if (p0 == d0.Length) p0 = 0;
            if (p1 == d1.Length) p1 = 0;
            if (p2 == d2.Length) p2 = 0;
            if (p3 == d3.Length) p3 = 0;
            left -= run;
        }
        (unit.Lines[0].Position, unit.Lines[1].Position, unit.Lines[2].Position, unit.Lines[3].Position) = (p0, p1, p2, p3);
        (unit.State[0], unit.State[1], unit.State[2], unit.State[3]) = (s0, s1, s2, s3);
    }

    private void DcBlock(Span<float> block, int state)
    {
        float previous = dcState[state], y = dcState[state + 1];
        for (int i = 0; i < block.Length; i++)
        {
            float x = dcGain * block[i];
            y = x - previous + y * dcPole;
            block[i] = y;
            previous = x;
        }
        (dcState[state], dcState[state + 1]) = (previous, y);
    }
}
