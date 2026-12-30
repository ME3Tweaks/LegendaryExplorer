using System;
using NAudio.Wave;

namespace LegendaryExplorer.UnrealExtensions;

/// <summary>Prepares decoded audio for NAudio's outputs, which only accept mono or stereo.</summary>
internal static class PlaybackSamples
{
    internal static ISampleProvider ToPlaybackSamples(this IWaveProvider source)
    {
        var samples = source.ToSampleProvider();
        return samples.WaveFormat.Channels == 6 ? new SurroundDownmix(samples) : samples;
    }

    /// <summary>Folds 5.1 in WAV speaker order (FL, FR, C, LFE, SL, SR) to stereo.</summary>
    private sealed class SurroundDownmix(ISampleProvider source) : ISampleProvider
    {
        // The center and surrounds are 3 dB down. Scaling by the total weight prevents clipping. LFE is omitted.
        private const float Minus3dB = 0.70710678f;
        private const float Front = 1 / (1 + 2 * Minus3dB);
        private const float Other = Minus3dB * Front;
        private float[] surround = [];

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 2);

        public int Read(float[] buffer, int offset, int count)
        {
            int needed = count / 2 * 6;
            if (surround.Length < needed) surround = new float[needed];
            int frames = source.Read(surround, 0, needed) / 6;
            for (int i = 0; i < frames; i++)
            {
                var frame = surround.AsSpan(i * 6, 6);
                buffer[offset++] = Front * frame[0] + Other * (frame[2] + frame[4]);
                buffer[offset++] = Front * frame[1] + Other * (frame[2] + frame[5]);
            }
            return frames * 2;
        }
    }
}
