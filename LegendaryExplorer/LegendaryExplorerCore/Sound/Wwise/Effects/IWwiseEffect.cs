using System;
using ME3Tweaks.Wwiser.Model.Plugins;

namespace LegendaryExplorerCore.Sound.Wwise.Effects;

/// <summary>One of the LE games' effect plugins, ported so previews sound as in game.</summary>
public interface IWwiseEffect
{
    /// <summary>Frames of output that follow the input's end.</summary>
    int TailFrames { get; }

    /// <summary>Processes one audio buffer of interleaved samples in place.</summary>
    void Process(Span<float> interleaved);

    /// <summary>The port of the plugin these settings belong to.</summary>
    static IWwiseEffect Create(IPluginParams settings, int sampleRate, int channelCount)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings switch
        {
            McDspFutzBoxPluginParams p => new FutzBoxEffect(p, sampleRate, channelCount),
            FlangerPluginParams p => new FlangerEffect(p, sampleRate, channelCount),
            MatrixReverbPluginParams p => new MatrixReverbEffect(p, sampleRate, channelCount),
            ParametricEqPluginParams p => new ParametricEqEffect(p, sampleRate, channelCount),
            CompressorPluginParams p => new CompressorEffect(p, sampleRate, channelCount),
            PeakLimiterPluginParams p => new PeakLimiterEffect(p, sampleRate, channelCount),
            _ => throw new NotSupportedException($"{settings.GetType().Name} has no port.")
        };
    }
}
