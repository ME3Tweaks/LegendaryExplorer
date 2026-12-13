using System;
using System.IO;
using System.Runtime.InteropServices;

namespace LegendaryExplorerCore.Sound;

/// <summary>Reads interleaved PCM16 at a fixed output rate, keeping only the current input window.</summary>
internal sealed class PcmResampler
{
    private const int PhaseCount = 512;
    private readonly WaveSource source;
    private readonly Stream input;
    private readonly int rate, radius, inputFrames;
    private readonly short[] buffer;
    private readonly float[][] kernels;
    private int bufferStart, buffered, outputFrame;

    public int FrameCount { get; }

    public PcmResampler(WaveSource source, Stream input, int rate)
    {
        this.source = source;
        this.input = input;
        this.rate = rate;
        inputFrames = source.Length / (2 * source.Channels);
        FrameCount = checked((int)Math.Max(1, ((long)inputFrames * rate + source.Rate / 2) / source.Rate));
        if (source.Rate == rate) return;

        // Widen the filter when downsampling to suppress frequencies above the new Nyquist limit.
        if (source.Rate > 384000) throw new NotSupportedException("WAV sample rates above 384 kHz are unsupported.");
        double cutoff = Math.Min(1.0, (double)rate / source.Rate) * 0.94;
        radius = (int)Math.Ceiling(24 / cutoff);
        buffer = new short[(8192 + 2 * radius) * source.Channels];
        kernels = new float[PhaseCount + 1][];
        for (int phase = 0; phase <= PhaseCount; phase++)
        {
            // Blackman-windowed sinc, normalized for unity gain at each fractional offset.
            var kernel = kernels[phase] = new float[2 * radius];
            double sum = 0;
            for (int i = 0; i < kernel.Length; i++)
            {
                double x = i - radius + 1 - (double)phase / PhaseCount;
                double angle = Math.PI * x / radius;
                double window = 0.42 + 0.5 * Math.Cos(angle) + 0.08 * Math.Cos(2 * angle);
                double value = x == 0 ? cutoff : Math.Sin(Math.PI * cutoff * x) / (Math.PI * x);
                sum += kernel[i] = (float)(value * window);
            }
            for (int i = 0; i < kernel.Length; i++) kernel[i] /= (float)sum;
        }
    }

    public void Read(Span<byte> destination)
    {
        if (rate == source.Rate)
        {
            source.ReadPcm(input, destination);
            return;
        }

        var pcm = MemoryMarshal.Cast<byte, short>(destination);
        int channels = source.Channels;
        for (int i = 0; i < pcm.Length; i += channels, outputFrame++)
        {
            // Compute the phase from the absolute frame to avoid accumulating rounding error.
            long position = (long)outputFrame * source.Rate;
            int center = (int)(position / rate);
            var kernel = kernels[((position % rate) * PhaseCount + rate / 2) / rate];
            int start = center - radius + 1;
            if (center + radius >= bufferStart + buffered && bufferStart + buffered < inputFrames)
                Refill(Math.Max(0, start));

            int first = Math.Max(0, -start);
            int end = Math.Min(kernel.Length, inputFrames - start);
            for (int ch = 0; ch < channels; ch++)
            {
                float value = 0;
                int sample = (start + first - bufferStart) * channels + ch;
                for (int tap = first; tap < end; tap++, sample += channels)
                    value += buffer[sample] * kernel[tap];
                pcm[i + ch] = (short)Math.Clamp(MathF.Round(value), short.MinValue, short.MaxValue);
            }
        }
    }

    private void Refill(int start)
    {
        int channels = source.Channels;
        int keep = bufferStart + buffered - start;
        buffer.AsSpan((start - bufferStart) * channels, keep * channels).CopyTo(buffer);
        bufferStart = start;
        buffered = Math.Min(buffer.Length / channels, inputFrames - start);
        source.ReadPcm(input, MemoryMarshal.AsBytes(buffer.AsSpan(keep * channels, (buffered - keep) * channels)));
    }
}
