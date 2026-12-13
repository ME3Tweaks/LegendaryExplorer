# Editing LE1 audio with LegendaryExplorerCore

Use the `LegendaryExplorerCore.Sound.ISACT` namespace after initializing Core. Build for Windows x64 and deploy the full build or publish output. Core includes the native Ogg and Vorbis libraries and uses the bundled `exec/vgmstream` decoder for embedded XMA. The ISACT SDK and the desktop application are unnecessary.

## Export a recording

Given a `SoundNodeWave` export named `wave`, get the recordings and select the one to export. Embedded recordings are returned in bank order. Streaming events and queues follow the references in the package.

```csharp
var recordings = ISACTAudio.GetSamples(wave);
var recording = recordings[0];
ISACTWave.Export(recording, outputPath);
```

Pass `gameRoot` to choose the ME1 folder containing BioGame or `isbPath` to choose a specific ISB. Core checks external sample identities and offsets against the package. For a caller-owned stream, use `ISACTWave.Write(recording, stream)`.

## Replace a recording

Use the ISACT resource index from the recording's `indx` chunk. List positions and package export indices can differ from this value.

```csharp
int index = ((IntBankChunk)recording.GetChunk("indx")).Value;
string name = recording.TitleInfo.Value;
```

For an embedded recording, update the export in memory and save the package when ready.

```csharp
ISACTAudio.ReplaceEmbeddedSample(wave, index, replacementWav, expectedSampleName: name);
```

For an external recording, close the affected packages first. Supply the paths of all packages that hold streaming metadata for this ISB. Core stages the bank and package updates together and rolls back if publication fails. Omitting the paths leaves package metadata unchanged.

```csharp
await ISACTBankBuilder.ReplaceFinalBankSampleFromWave(
    isbPath, index, replacementWav, isbPath,
    expectedSampleName: name, packagePaths: affectedPackages);
```

## Build and extend banks

Build and replacement accept mono or stereo PCM (8, 16, 24 or 32 bit) and IEEE float (32 or 64 bit) WAVs. Conversion to signed PCM16 preserves rate and channel count. Use `ISACTWave.Normalize(inputPath, outputPath)` to save a converted copy. Replacements encode to Vorbis, including replacements of XMA recordings.

```csharp
var files = await ISACTBankBuilder.BuildFinalBanksFromWavFolder(
    wavFolder, outputFolder, "mus_example",
    authoringMode: ISACTBankBuilder.AuthoringMode.Music,
    createLoopingMusicQueue: true);

await ISACTBankBuilder.AppendFinalBanksFromWavFolder(
    files.ICBPath, files.ISBPath, extraTracksFolder, outputFolder,
    authoringMode: ISACTBankBuilder.AuthoringMode.Music,
    musicQueueName: "mus_example");
```

Core selects a sole loop automatically. For multiple loops, choose a name from `ISACTBankBuilder.GetLoopingMusicQueues(icb)`. New tracks go at the end of the loop, before any outro. Existing recordings retain their encoded bytes.

To update a package after adding events, use `ISACTHelper.GenerateSoundNodeWaveStreamingDataCS(export, icbPath, isbPath)` with the updated pair and save the package. Refreshing only sample offsets preserves the old content bank and will omit the new events.
