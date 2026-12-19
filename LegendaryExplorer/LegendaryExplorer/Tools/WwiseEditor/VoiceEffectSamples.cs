using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LegendaryExplorerCore.Sound.Wwise;
using LegendaryExplorerCore.Sound.Wwise.Effects;
using ME3Tweaks.Wwiser.Model.Plugins;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace LegendaryExplorer.Tools.WwiseEditor;

/// <summary>Plays audio through a dialogue effect chain as the game runs a voice's insert effects.</summary>
internal static class VoiceEffectSamples
{
    // Wwise resamples voices to its pipeline rate, 48 kHz by default, before their insert effects
    private const int PipelineRate = 48000;
    private static readonly Dictionary<WwiseDialogueEffect, Task<IReadOnlyList<IPluginParams>>> Loaded = new();

    /// <summary>Reads a preset's settings from the installed game once per session. Call on the UI thread.</summary>
    internal static async Task<IReadOnlyList<IPluginParams>> LoadAsync(WwiseDialogueEffect preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        if (!Loaded.TryGetValue(preset, out var loading))
            Loaded[preset] = loading = Task.Run(preset.LoadPreviewSettings);
        try
        {
            return await loading;
        }
        catch
        {
            if (Loaded.TryGetValue(preset, out var current) && current == loading)
                Loaded.Remove(preset); // the installation may be configured later
            throw;
        }
    }

    internal static ISampleProvider WithVoiceEffect(this ISampleProvider source, IReadOnlyList<IPluginParams> chain,
        Action<IPluginParams, Exception> onUnsupported = null)
    {
        int channels = source.WaveFormat.Channels;
        var effects = new List<IWwiseEffect>(chain.Count);
        foreach (var p in chain)
        {
            try
            {
                effects.Add(IWwiseEffect.Create(p, PipelineRate, channels));
            }
            catch (Exception ex) when (onUnsupported != null && ex is NotSupportedException or ArgumentOutOfRangeException)
            {
                onUnsupported(p, ex);
            }
        }
        if (effects.Count == 0)
            return source;
        if (source.WaveFormat.SampleRate != PipelineRate)
            source = new WdlResamplingSampleProvider(source, PipelineRate);
        return new Effected(source, effects.ToArray());
    }

    private sealed class Effected : ISampleProvider
    {
        // Wwise's voice buffer. Effects run a buffer at a time, and some ports' output depends on where buffers split.
        private const int BufferFrames = 1024;
        private readonly ISampleProvider source;
        private readonly IWwiseEffect[] effects;
        private readonly int tailFrames;
        private readonly float[] block;
        private int blockPos, tailLeft;

        public WaveFormat WaveFormat => source.WaveFormat;

        public Effected(ISampleProvider source, IWwiseEffect[] effects)
        {
            this.source = source;
            this.effects = effects;
            tailFrames = effects.Sum(e => e.TailFrames);
            block = new float[BufferFrames * source.WaveFormat.Channels];
            blockPos = block.Length;
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int written = 0;
            while (written < count)
            {
                if (blockPos == block.Length && !NextBlock())
                    break;
                int n = Math.Min(count - written, block.Length - blockPos);
                // Not Array.Copy: NAudio's SampleToWaveProvider passes a byte[] typed as float[], which it rejects
                block.AsSpan(blockPos, n).CopyTo(buffer.AsSpan(offset + written, n));
                blockPos += n;
                written += n;
            }
            return written;
        }

        private bool NextBlock()
        {
            int read = 0;
            for (int r; read < block.Length && (r = source.Read(block, read, block.Length - read)) > 0;)
                read += r;
            if (read > 0)
            {
                // Like the game, pad the last buffer with silence; the effects ring out from its end, even after a seek back
                Array.Clear(block, read, block.Length - read);
                tailLeft = tailFrames - (block.Length - read) / WaveFormat.Channels;
            }
            else if (tailLeft > 0)
            {
                Array.Clear(block);
                tailLeft -= BufferFrames;
            }
            else
            {
                return false;
            }
            foreach (var effect in effects)
                effect.Process(block);
            blockPos = 0;
            return true;
        }
    }
}
