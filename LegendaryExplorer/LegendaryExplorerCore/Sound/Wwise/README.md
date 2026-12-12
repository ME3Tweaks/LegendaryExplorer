# Editing Wwise audio with LegendaryExplorerCore

Initialize Core and import `LegendaryExplorerCore.Sound.Wwise`, `LegendaryExplorerCore.Packages` and `LegendaryExplorerCore.Unreal.BinaryConverters`. The examples use exports from an open package. Save the package yourself after editing it.

Raw extraction, metadata, encoded replacement, localization and AFC operations run without the desktop application or a Wwise installation. WAV and Ogg export use the Windows tools deployed with Core under `exec/vgmstream` and `exec/Wwise`. Keep those folders with the assembly. Encoding WAV input requires an installed WwiseCLI.exe, version 2019.1.6.7110 for LE2 and LE3 or 2010.3.3.3773 for ME3. ME2 supports extraction only.

## Read a stream or bank

```csharp
var stream = streamExport.GetBinaryData<WwiseStream>();
byte[] media = stream.ReadRaw(); // Or pass a path to override AFC discovery.
File.WriteAllBytes("clip.wem", media);
WwiseAudio.ExportWave(media, "clip.wav");
using var ogg = WwiseAudio.DecodeOgg(media, streamExport.Game);

var bank = bankExport.GetBinaryData<WwiseBankParsed>();
foreach (var (id, data) in bank.EmbeddedFiles)
{
    if (WwiseMedia.IsRiff(data))
        WwiseAudio.ExportWave(data, $"clip_{id:X8}.wav");
}
```

Use `WwiseAudio.DecodeWave(media)` for an in-memory WAV or `WwiseMedia.GetAudioInfo(media)` for duration and format. A preloaded bank entry contains only the start of a recording. Decoding adjusts a copy of its header for playback. Read the corresponding full stream for the rest of the audio.

## Replace audio

```csharp
byte[] encoded = await WwiseConversion.EncodeAsync(streamExport.Game, cliPath, "new.wav", 32000);
WwiseAudio.ReplaceStream(streamExport, encoded, destinationAfc: "MyMod", updateReferencedEvents: true);
WwiseAudio.ReplaceEmbedded(bankExport, mediaId, File.ReadAllBytes("replacement.wem"));
```

Use game-compatible encoded input. Embedded streams stay embedded. External writes append immediately, leaving existing AFC bytes intact. A new AFC name creates the file beside the package. You can also pass a full AFC path. Omitting the destination appends to the resolved source AFC, which may be in the game installation. The package stores only the AFC name, so deploy that file with the edited package.

Event updates use seconds for matching LE3 voice events and milliseconds for ME3 events. LE2 leaves event durations alone. Bank replacement changes only the selected embedded recording. It does not replace a separate streamed recording with the same ID. Use `WwiseAudio.ReplaceHierarchy` to commit a sequence of edited HIRC objects.

## Batch operations

- `WwiseConversion.ConvertAsync(game, cliPath, inputPath, sampleRate)` converts one WAV or a folder of WAVs. It returns the output path and defaults to a sibling or child folder named `Converted`.
- `WwiseAfc.Scan(path)` enumerates recordings with offsets, sizes and metadata. Call `ReadRaw()` on each result.
- `WwiseAfc.RelocateBankStreams(bankExport, destinationPath)` replaces the destination AFC with the bank's external recordings and updates local stream references. Shared ranges are copied once.
- `WwiseLocalization.AddPackage` indexes localized lines for one language. Call `Apply` with a target package and conversation names to repoint matching streams.
- `WwiseHelper.RefreshEventDurations(package)` refreshes existing Game 3 durations. `WwiseHelper.GetId(name)` calculates a Wwise short ID.

Set `WWISECLI_7110` to the full executable path to run the optional encoder integration test.
