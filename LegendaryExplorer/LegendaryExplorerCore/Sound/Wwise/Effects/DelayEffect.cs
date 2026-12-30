using System;
using ME3Tweaks.Wwiser.Model.Plugins;

namespace LegendaryExplorerCore.Sound.Wwise.Effects;

/// <summary>
/// Wwise Delay (plugin 0x006A0003) as the LE games run it, ported from MassEffect2.exe (the same code is in
/// MassEffect3.exe at RVA + 0x79000) so previews sound as in game.
/// </summary>
public sealed class DelayEffect : IWwiseEffect
{
    // Wwise's authoring maximum. The game has no limit: a far longer line just fails its allocation.
    private const float MaxDelayTime = 10f;

    private readonly int channels, length;
    private readonly float feedback, wet, dry, gain;
    private readonly float[][] lines;
    private int position;

    public int TailFrames { get; }

    public DelayEffect(DelayPluginParams p, int sampleRate, int channelCount)
    {
        if (channelCount is < 1 or > 2)
            throw new NotSupportedException("The Delay preview handles mono and stereo.");
        channels = channelCount;
        if (!(p.DelayTime <= MaxDelayTime))
            throw new NotSupportedException($"The Delay preview handles delay times up to {MaxDelayTime} seconds.");
        // Params 0xBF8840, setup 0xBF8970: the line is rounded up to whole groups of 4 frames
        length = ((int)(long)(sampleRate * p.DelayTime) + 3) & ~3;
        if (length <= 0)
            throw new NotSupportedException("The Delay preview needs a delay time of at least one sample.");
        feedback = p.FeedbackEnabled ? p.Feedback * 0.01f : 0f;
        wet = p.WetDryMix * 0.01f;
        dry = 1f - wet;
        gain = MathF.Pow(10f, p.OutputLevel * 0.05f);
        lines = new float[channels][];
        for (int c = 0; c < channels; c++) lines[c] = new float[length];

        // Tail 0xBF8900: one line length, or until the feedback has decayed by 60 dB
        float scale = 1f;
        if (p.FeedbackEnabled && feedback != 0f)
        {
            float db = MathF.Log10(feedback) * 20f;
            scale = db < -0.6f ? -60f / db : 100f;
        }
        TailFrames = p.FeedbackEnabled && feedback != 0f ? (int)(long)(length * scale) : length;
    }

    public void Process(Span<float> interleaved)
    {
        int frames = interleaved.Length / channels;
        if (frames * channels != interleaved.Length || frames % 4 != 0)
            throw new ArgumentException("Buffers must hold whole groups of 4 frames.", nameof(interleaved));

        // Execute 0xBF8A80, with settings that do not change while playing
        int end = position;
        for (int c = 0; c < channels; c++)
        {
            var line = lines[c];
            int pos = position;
            for (int f = 0; f < frames; f++)
            {
                ref float x = ref interleaved[f * channels + c];
                float delayed = line[pos];
                float input = x;
                x = (input * dry + delayed * wet) * gain;
                line[pos] = delayed * feedback + input;
                if (++pos == length) pos = 0;
            }
            end = pos;
        }
        position = end;
    }
}
