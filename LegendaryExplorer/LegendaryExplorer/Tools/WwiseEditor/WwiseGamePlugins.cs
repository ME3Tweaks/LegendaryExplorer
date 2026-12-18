using System.Collections.Generic;
using System.Linq;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Sound.Wwise;
using ME3Tweaks.Wwiser.Model.Plugins;

namespace LegendaryExplorer.Tools.WwiseEditor
{
    /// <summary>
    /// The source and effect plugins each game's sound engine registers, from the plugin tables in MassEffect2.exe
    /// (RVA 0x1669E28) and MassEffect3.exe (RVA 0x17B4AF8, 0x17BCCC8). The game cannot create any other.
    /// Codecs are not listed: PCM and ADPCM are built into the engine and both games register Vorbis.
    /// </summary>
    public static class WwiseGamePlugins
    {
        private static readonly HashSet<uint> LE2 =
        [
            0x00690003, 0x006A0003, 0x006C0003, 0x006D0003, 0x006E0003, 0x00730003, 0x00760003, // EQ, Delay, Compressor, Expander, Peak Limiter, Matrix Reverb, RoomVerb
            0x00640002, 0x00650002, 0x00660002, // Sine, Silence, Tone Generator
        ];

        private static readonly HashSet<uint> LE3 =
        [
            ..LE2,
            0x00740003, 0x007D0003, 0x007E0003, 0x007F0003, 0x00810003, 0x00830003, // SoundSeed Impact, Flanger, Guitar Distortion, Convolution Reverb, Meter, Tremolo
            0x00671003, 0x006E1003, // McDSP ML1, FutzBox
            0x00770002, 0x00780002, // SoundSeed Air Wind, Woosh
        ];

        /// <summary>Whether the game can run this plugin. Codecs, and plugins of games without a table, are allowed.</summary>
        public static bool IsRegistered(MEGame game, uint pluginId) => (pluginId & 0xF) == 1 ||
            WwisePackageSync.MediaGame(game) switch
            {
                MEGame.LE2 => LE2.Contains(pluginId),
                MEGame.LE3 => LE3.Contains(pluginId),
                _ => true
            };

        /// <summary>The plugins of <paramref name="known"/> that the game can run.</summary>
        public static IReadOnlyList<PluginDescriptor> ForGame(MEGame game, IReadOnlyList<PluginDescriptor> known) =>
            known.Where(d => IsRegistered(game, d.PluginId)).ToList();
    }
}
