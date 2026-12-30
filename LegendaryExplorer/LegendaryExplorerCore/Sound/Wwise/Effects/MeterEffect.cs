using System;
using ME3Tweaks.Wwiser.Model.Plugins;

namespace LegendaryExplorerCore.Sound.Wwise.Effects;

/// <summary>
/// Wwise Meter (plugin 0x00810003). MassEffect3.exe's Execute (RVA 0xD80B60) only measures the signal for a game
/// parameter; the audio passes unchanged. The game keeps the voice alive with silence while the reading falls,
/// which a preview leaves out.
/// </summary>
public sealed class MeterEffect : IWwiseEffect
{
    public int TailFrames => 0;

    public MeterEffect(MeterPluginParams p, int sampleRate, int channelCount) { }

    public void Process(Span<float> interleaved) { }
}
