using System;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using LegendaryExplorerCore.Sound.Wwise.Effects;
using ME3Tweaks.Wwiser.Model.Plugins;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LegendaryExplorerCore.Tests;

/// <summary>
/// The Flanger and Matrix Reverb ports against Mass Effect 3 LE's own plugins, and the Parametric EQ and Compressor against
/// Mass Effect 2 LE's: the expected hashes and tails are the game executable's output for the same input, settings and
/// 1024-frame buffers, which the ports reproduce bit for bit.
/// </summary>
[TestClass]
public class BufferedWwiseEffectTests
{
    private const int Frames = 9600, BufferFrames = 1024;

    [TestMethod]
    public void SlowSineFlanger_MatchesGame() => AssertMatchesGame(48000, 1, new FlangerPluginParams
    {
        DelayTime = 10, LfoFrequency = 0.1f, PhaseOffset = 90, ProcessCenter = true
    }, 480, 0x7281CA58425AD711UL);

    [TestMethod]
    public void SmoothedTriangleFlangerStereo_MatchesGame() => AssertMatchesGame(44100, 2, new FlangerPluginParams
    {
        DelayTime = 3.5f, DryLevel = 0.8f, FeedforwardLevel = 0.7f, FeedbackLevel = 0.6f, ModDepth = 90, LfoFrequency = 6.5f,
        LfoWaveform = AkLfoWaveform.Triangle, LfoSmooth = 40, PhaseOffset = 30, PhaseMode = AkLfoPhaseMode.Circular,
        PhaseSpread = 120, OutputLevel = -2, WetDryMix = 70
    }, 154, 0x3AADA63EE99E908AUL);

    [TestMethod]
    public void FixedDelayFlanger_MatchesGame() => AssertMatchesGame(48000, 1, new FlangerPluginParams
    {
        DelayTime = 7, FeedforwardLevel = 0.5f, FeedbackLevel = -0.7f, LfoFrequency = 1, OutputLevel = 3, WetDryMix = 100,
        EnableLfo = false
    }, 336, 0x681265264A89D12CUL);

    [TestMethod]
    public void SixteenDelayReverb_MatchesGame() => AssertMatchesGame(48000, 1, new MatrixReverbPluginParams
    {
        ReverbTime = 0.2f, HfRatio = 3, NumberOfDelays = 16, WetLevel = -15, ProcessLfe = true
    }, 9600, 0xB646573559BAD9F1UL);

    [TestMethod]
    public void PreDelayedReverbStereo_MatchesGame() => AssertMatchesGame(44100, 2, new MatrixReverbPluginParams
    {
        ReverbTime = 0.4f, HfRatio = 6, NumberOfDelays = 8, WetLevel = -24, PreDelay = 0.05f
    }, 17640, 0x43615B7D4F06AE77UL);

    [TestMethod]
    public void CustomDelayReverb_MatchesGame() => AssertMatchesGame(48000, 1, new MatrixReverbPluginParams
    {
        ReverbTime = 0.3f, HfRatio = 1.5f, NumberOfDelays = 12, DryLevel = -6, WetLevel = -3, PreDelay = 0.01f,
        DelayLengthsMode = AkMatrixReverbDelayMode.Custom,
        CustomDelayTimes = [3.1f, 47.5f, 11, 23.3f, 9.9f, 31, 17.7f, 5.5f, 13.2f, 29.4f, 7.7f, 19.9f]
    }, 14400, 0xF138EB1DF047528AUL);

    [TestMethod]
    public void RadioBandEq_MatchesGame() => AssertMatchesGame(48000, 1, new ParametricEqPluginParams
    {
        Bands =
        [
            new() { FilterType = AkParametricEqFilterType.HighPass, Frequency = 300, QFactor = 0.7f, OnOff = true },
            new() { FilterType = AkParametricEqFilterType.LowPass, Frequency = 3400, QFactor = 0.7f, OnOff = true },
            new() { FilterType = AkParametricEqFilterType.PeakingEQ, Gain = 6, Frequency = 1500, QFactor = 2, OnOff = true }
        ],
        OutputLevel = 3
    }, 0, 0x9B82646A7DB714BFUL);

    [TestMethod]
    public void ShelvesAndNotchEqStereo_MatchesGame() => AssertMatchesGame(44100, 2, new ParametricEqPluginParams
    {
        Bands =
        [
            new() { FilterType = AkParametricEqFilterType.LowShelf, Gain = -6, Frequency = 200, OnOff = true },
            new() { FilterType = AkParametricEqFilterType.HighShelf, Gain = 4, Frequency = 6000, OnOff = true },
            new() { FilterType = AkParametricEqFilterType.Notch, Frequency = 1000, QFactor = 4, OnOff = true }
        ],
        OutputLevel = -2
    }, 0, 0x7EE2C2FC588BFF5EUL);

    [TestMethod]
    public void BandPassEqWithBandOff_MatchesGame() => AssertMatchesGame(48000, 1, new ParametricEqPluginParams
    {
        Bands =
        [
            new() { FilterType = AkParametricEqFilterType.BandPass, Frequency = 1200, QFactor = 1.5f, OnOff = true },
            new() { FilterType = AkParametricEqFilterType.PeakingEQ, Gain = 12, Frequency = 3000, QFactor = 2 },
            new() { FilterType = AkParametricEqFilterType.LowShelf, Gain = -3, Frequency = 100, OnOff = true }
        ]
    }, 0, 0xF064CA35468D704FUL);

    [TestMethod]
    public void MonoCompressor_MatchesGame() => AssertMatchesGame(48000, 1, new CompressorPluginParams
    {
        Threshold = -20, Ratio = 4, Attack = 0.005f, Release = 0.1f, OutputGain = 3
    }, 0, 0x4F04A2E16A7F4DB8UL);

    [TestMethod]
    public void LinkedCompressorStereo_MatchesGame() => AssertMatchesGame(44100, 2, new CompressorPluginParams
    {
        Threshold = -24, Ratio = 8, Attack = 0.002f, Release = 0.25f, OutputGain = 6
    }, 0, 0x077EAE6430BA4870UL);

    [TestMethod]
    public void SplitCompressorStereo_MatchesGame() => AssertMatchesGame(48000, 2, new CompressorPluginParams
    {
        Threshold = -15, Ratio = 3, Attack = 0.02f, Release = 0.05f, ChannelLink = false
    }, 0, 0xCC2A29E8C07A45C9UL);

    // Runs buffers as the game does: the last one padded with silence, then whole silent buffers until the tail has played
    private static void AssertMatchesGame(int rate, int channels, IPluginParams p, int tail, ulong hash)
    {
        var fx = IWwiseEffect.Create(p, rate, channels);
        Assert.AreEqual(tail, fx.TailFrames);
        int buffers = (Frames + BufferFrames - 1) / BufferFrames;
        for (int left = tail - (buffers * BufferFrames - Frames); left > 0; left -= BufferFrames)
            buffers++;
        var samples = new float[buffers * BufferFrames * channels];
        FutzBoxEffectTests.Signal(Frames, channels).CopyTo(samples, 0);
        for (int b = 0; b < buffers; b++)
            fx.Process(samples.AsSpan(b * BufferFrames * channels, BufferFrames * channels));
        // Without a tail the game hands back only the last buffer's valid frames
        int frames = tail == 0 ? Frames : buffers * BufferFrames;
        Assert.AreEqual(hash, XxHash64.HashToUInt64(MemoryMarshal.AsBytes(samples.AsSpan(0, frames * channels))));
    }
}
