using System;
using LegendaryExplorerCore.Sound.Wwise;

namespace LegendaryExplorer.Audio
{
    /// <summary>Soundpanel display item. Bank media remains unchanged during playback.</summary>
    public class EmbeddedWEMFile
    {
        public uint Id { get; }
        public byte[] WemData { get; }
        public string Name { get; }
        public string DisplayString { get; }

        public EmbeddedWEMFile(byte[] data, string displayString, uint id)
        {
            Id = id;
            WemData = data;
            Name = DisplayString = displayString;
            if (WwiseMedia.IsPreload(data))
            {
                DisplayString += " - Preloading";
                var info = WwiseMedia.GetAudioInfo(data);
                if (info?.GetLength() is TimeSpan length && length != TimeSpan.Zero)
                    DisplayString += $@" ({length:mm\:ss\:fff})";
                if (App.IsDebug && info != null)
                    DisplayString += $" (Size {info.AudioDataSize}) (BitsPerSample {info.BitsPerSample}) (Channels {info.Channels})" +
                                     $" (CodecID {info.CodecID}) (Codec {info.CodecName}) (SampleCount {info.SampleCount}) (SampleRate {info.SampleRate})";
            }
        }
    }
}
