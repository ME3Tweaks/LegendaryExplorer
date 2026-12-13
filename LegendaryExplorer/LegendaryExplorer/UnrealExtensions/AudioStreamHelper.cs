using NAudio.Vorbis;
using NAudio.Wave;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using LegendaryExplorerCore.Audio;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Sound.ISACT;
using LegendaryExplorerCore.Unreal.BinaryConverters;

namespace LegendaryExplorer.UnrealExtensions
{
    /// <summary>
    /// Helper class for audio stuff
    /// </summary>
    public class AudioStreamHelper
    {
        /// <summary>
        /// Gets a playable stream of data from the ISB Entry. The result may be a <see cref="OggWaveStream"/>, which is the Ogg file - this may need converted for use!
        /// </summary>
        /// <param name="bankEntry">ISBankEntry to get stream from</param>
        /// <param name="game">What game this entry is for - is used for external ISB lookup</param>
        /// <returns></returns>
        public static MemoryStream GetWaveStreamFromISBEntry(ISACTListBankChunk bankEntry, bool forceReturnWaveData = false, string isbName = null, MEGame game = MEGame.Unknown)
        {
            //string outPath = Path.Combine(path, currentFileName);
            MemoryStream waveStream;
            byte[] sampleData = bankEntry.SampleData;
            if (sampleData == null && bankEntry.SampleOffset != null && isbName != null && game != MEGame.Unknown)
            {
                string path = ISACTAudio.FindSampleBank(isbName, game);
                bankEntry = ISACTAudio.ReadExternalSamples([bankEntry], isbName, path).Single();
                sampleData = bankEntry.SampleData;
            }

            if (sampleData == null)
            {
                Debug.WriteLine("Sample data could not be loaded");
                return null;
            }

            if (CanWritePcm16(bankEntry) &&
                (forceReturnWaveData || bankEntry.CompressionInfo.CurrentFormat != CompressionInfoBankChunk.ISACTCompressionFormat.OGGVORBIS))
            {
                waveStream = new MemoryStream();
                ISACTWave.Write(bankEntry, waveStream);
                waveStream.Position = 0;
                return waveStream;
            }
            switch (bankEntry.CompressionInfo.CurrentFormat)
            {
                case CompressionInfoBankChunk.ISACTCompressionFormat.PCM:
                    {
                        var ms = new MemoryStream(sampleData);
                        var raw = new RawSourceWaveStream(ms,
                            new WaveFormat((int)bankEntry.SampleInfo.SamplesPerSecond, bankEntry.SampleInfo.BitsPerSample,
                                bankEntry.ChannelCount));
                        waveStream = new MemoryStream();
                        WaveFileWriter.WriteWavFileToStream(waveStream, raw);
                        return waveStream;
                    }

                // These require external conversion
                case CompressionInfoBankChunk.ISACTCompressionFormat.IMA4ADPCM:
                case CompressionInfoBankChunk.ISACTCompressionFormat.MSMP3:
                case CompressionInfoBankChunk.ISACTCompressionFormat.MSADPCM:
                case CompressionInfoBankChunk.ISACTCompressionFormat.MSPCMBIG:
                    //Xbox IMA, Sony MSF (PS3)
                    //Use VGM Stream
                    byte[] fakeData = bankEntry.GenerateFakeSampleISB(sampleData);
                    return ISACTWave.DecodeBankSample(fakeData);

                // This code is played directly

                case CompressionInfoBankChunk.ISACTCompressionFormat.OGGVORBIS:
                    {
                        if (!forceReturnWaveData)
                            return new OggWaveStream(sampleData);

                        using var vorbis = new VorbisWaveReader(new MemoryStream(sampleData));
                        waveStream = new MemoryStream();
                        WaveFileWriter.WriteWavFileToStream(waveStream, vorbis.ToSampleProvider().ToWaveProvider16());
                        waveStream.Position = 0;
                        return waveStream;
                    }
                default:
                    //Debug.WriteLine("Unsupported codec for getting wave: " + bankEntry.CodecID);
                    return null; //other codecs currently unsupported
            }
        }

        private static bool CanWritePcm16(ISACTListBankChunk sample) =>
            sample.SampleInfo is { BitsPerSample: 16 } && sample.ChannelCount is 1 or 2 &&
            sample.CompressionInfo.CurrentFormat is CompressionInfoBankChunk.ISACTCompressionFormat.PCM
                or CompressionInfoBankChunk.ISACTCompressionFormat.OGGVORBIS
                or CompressionInfoBankChunk.ISACTCompressionFormat.XMA;

        public static void ExportISACTWave(ISACTListBankChunk entry, string path)
        {
            if (CanWritePcm16(entry))
            {
                ISACTWave.Export(entry, path);
                return;
            }
            // Other Game 1 platforms use codecs handled by the desktop vgmstream fallback.
            using var wave = GetWaveStreamFromISBEntry(entry, forceReturnWaveData: true)
                ?? throw new InvalidDataException($"Could not decode {entry.TitleInfo.Value}.");
            using var file = File.Create(path);
            wave.WriteTo(file);
        }

        public static string GetHircObjTypeString(byte b) => GetHircObjTypeString((HIRCType)b);

        public static string GetHircObjTypeString(HIRCType ht) =>
            ht switch
            {
                HIRCType.SoundSXFSoundVoice => "Sound SFX/Sound Voice",
                HIRCType.EventAction => "Event Action",
                HIRCType.Event => "Event",
                HIRCType.RandomOrSequenceContainer => "Random Container or Sequence Container",
                HIRCType.ActorMixer => "Actor-Mixer",
                HIRCType.MusicSegment => "Music Segment",
                HIRCType.MusicTrack => "Music Track",
                HIRCType.MusicSwitchContainer => "Music Switch Container",
                HIRCType.MusicPlaylistContainer => "Music Playlist Container",
                HIRCType.Attenuation => "Attenuation",
                HIRCType.Effect => "Effect",
                HIRCType.AuxiliaryBus => "Auxiliary Bus",
                HIRCType.Settings => "Settings",
                HIRCType.SwitchContainer => "Switch Container",
                HIRCType.AudioBus => "Audio Bus",
                HIRCType.BlendContainer => "Blend Container",
                HIRCType.DialogueEvent => "Dialogue Event",
                HIRCType.MotionBus => "Motion Bus",
                HIRCType.MotionFX => "Motion FX",
                _ => "UNKNOWN HIRCOBJECT TYPE!"
            };

        public static string GetEventActionTypeString(WwiseBankParsed.EventActionType actionType) => actionType.ToString();
    }
}
