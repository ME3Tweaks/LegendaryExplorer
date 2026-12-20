# Editing Wwise audio with LegendaryExplorerCore

Initialize Core and import `LegendaryExplorerCore.Sound.Wwise`, `LegendaryExplorerCore.Packages` and `LegendaryExplorerCore.Unreal.BinaryConverters`. The examples use exports from an open package. Save the package yourself after editing it.

Raw extraction, metadata, encoded replacement, localization and AFC operations run without the desktop application or a Wwise installation. WAV and Ogg export use the Windows tools deployed with Core under `exec/vgmstream` and `exec/Wwise`. Keep those folders with the assembly. LE2 and LE3 use the bundled Windows x64 Vorbis libraries for WAV encoding. Original ME3 requires WwiseCLI.exe 2010.3.3.3773 for encoding. ME2 supports extraction only.

## Read a stream or bank

```csharp
var stream = streamExport.GetBinaryData<WwiseStream>();
byte[] media = stream.ReadRaw(); // Or pass a path to override AFC discovery.
File.WriteAllBytes("clip.wem", media);
WwiseAudio.ExportWave(media, "clip.wav");
using var ogg = WwiseAudio.DecodeOgg(media, streamExport.Game);

var bank = bankExport.GetBinaryData<WwiseBank>().Bank;
foreach (var file in bank?.EmbeddedFiles ?? [])
{
    if (WwiseMedia.IsRiff(file.Data))
        WwiseAudio.ExportWave(file.Data, $"clip_{file.Id:X8}.wav");
}
```

Use `WwiseAudio.DecodeWave(media)` for an in-memory WAV or `WwiseMedia.GetAudioInfo(media)` for duration and format. A preloaded bank entry contains only the start of a recording. Decoding adjusts a copy of its header for playback. Read the corresponding full stream for the rest of the audio.

Ogg export preserves the compressed packets for mono and stereo. Wwise and standard Vorbis use different speaker orders for 5.1. For six channels, Core decodes the recording, reorders the speakers and re-encodes at Vorbis quality 8. Use raw WEM extraction to retain the original compressed data, or WAV export to avoid another lossy encode.

## Encode and replace audio

For LE2 and LE3, keep `ogg.dll`, `vorbis.dll` and `vorbisenc.dll` beside Core. Supply a mono, stereo or 5.1 WAV containing PCM (8, 16, 24 or 32 bits) or IEEE float (32 or 64 bits). The encoder resamples to 16000, 22050, 24000, 32000, 36000, 44100 or 48000 Hz and writes a complete Wwise Vorbis WEM with a seek table for longer clips. It preserves the channel count. It does not copy WAV loop or cue metadata.

```csharp
byte[] encoded = await WwiseConversion.EncodeAsync(streamExport.Game, "new.wav", 32000);
WwiseAudio.ReplaceStream(streamExport, encoded, destinationAfc: "MyMod", updateReferencedEvents: true);
WwiseAudio.ReplaceEmbedded(bankExport, mediaId, File.ReadAllBytes("replacement.wem"));
```

Use game-compatible encoded input. Embedded streams stay embedded. External writes append immediately, leaving existing AFC bytes intact. A new AFC name creates the file beside the package. You can also pass a full AFC path. Omitting the destination appends to the resolved source AFC, which may be in the game installation. The package stores only the AFC name, so deploy that file with the edited package.

When creating a local AFC with the same name as an existing shared source, Core first copies the complete source to preserve offsets for untouched recordings. Allow enough disk space for the copy and replacements. To store only the new recordings, pass a distinct AFC name to `ReplaceStream`.

Event updates use seconds for matching LE3 voice events and milliseconds for ME3 events. LE2 leaves event durations alone. Bank replacement changes only the selected embedded recording. It does not replace a separate streamed recording with the same ID. Use `WwiseAudio.ReplaceHierarchy` to commit a sequence of edited HIRC objects. Legacy LE2 banks (version 38) are read-only. Playback and extraction remain available.

Use `WwiseBankSerializer.Serialize(bank, stream)` for standalone banks. Package writes and the editor's BNK export use this same serializer. In v134, containers resolve their children during loading, events resolve their actions, and buses look up their parent bus. The serializer places local dependencies first and preserves a valid input order. Child lists, playlists, event action lists and the live draft keep their original order. A cycle in the required dependencies stops the write. Editor history and cloning use the underlying Wwiser parser to preserve intermediate edits.

## Batch operations

- `WwiseConversion.ConvertAsync(game, inputPath, sampleRate)` converts one WAV or a folder of WAVs. It returns the output path and defaults to a sibling or child folder named `Converted`.
- `WwiseAudio.ReplaceStreamsFromFolder(package, folder)` matches WEM filenames to the full stream name including the instance suffix. For example, `LineA.wem` and `LineA_1.wem` target separate streams. Embedded recordings stay embedded. External recordings append to their individual AFCs beside the package, preserving numbered filenames. Deploy these AFCs with the package.
- `WwiseAfc.Scan(path)` enumerates complete recordings with offsets, sizes and metadata. Call `ReadRaw()` on each result. For Vorbis recordings, pass `CodebookGame` to `DecodeOgg`. If it is `MEGame.Unknown`, supply the source game explicitly. LE2 and LE3 share codebooks.
- `WwiseAfc.RelocateBankStreams(bankExport, destinationPath)` replaces the destination AFC with the bank's external recordings and updates local stream references. Shared ranges are copied once.
- `WwiseLocalization.AddPackage` indexes localized lines for one language. Call `Apply` with a target package and conversation names to repoint matching streams.
- `WwiseHelper.RefreshEventDurations(package)` refreshes existing Game 3 durations. `WwiseHelper.GetId(name)` calculates a Wwise short ID.

For original ME3 pass the CLI path as the second argument to `EncodeAsync` or `ConvertAsync`. The desktop experiment that exports a bank to an authoring project still requires Wwise 2019.1.6.7110.

## Encoder compatibility

The encoder uses Vorbis quality 4 with an 18 kHz lowpass. The setup packet must match a known profile before Core substitutes the Wwise codebook indices. This check prevents a different libvorbis build from silently producing incompatible media. The audio tests compare allocation sizes, setup hashes and block sizes against Wwise 7110 and verify playback with the bundled decoders.

Set `WWISECLI_7110` to the executable path to also compare the packed setup bytes against a local reference conversion.
