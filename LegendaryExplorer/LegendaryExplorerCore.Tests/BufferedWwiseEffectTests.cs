using System;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using LegendaryExplorerCore.Sound.Wwise.Effects;
using ME3Tweaks.Wwiser.Model.Plugins;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LegendaryExplorerCore.Tests;

/// <summary>
/// The effect ports against the games' own plugins: Flanger, Matrix Reverb, Meter, Tremolo, Guitar Distortion, ML1 and
/// RoomVerb against Mass Effect 3 LE's, and Parametric EQ, Compressor, Expander, Delay, Peak Limiter and RoomVerb against Mass
/// Effect 2 LE's. The expected hashes and tails are the game executable's output for the same input, settings and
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

    [TestMethod]
    public void LinkedExpander_MatchesGame() => AssertMatchesGame(48000, 1, new ExpanderPluginParams
    {
        Threshold = -20, Ratio = 10, Attack = 0.001f, Release = 0.5f, OutputGain = 6
    }, 0, 0x2280768293408447UL);

    [TestMethod]
    public void SplitExpanderStereo_MatchesGame() => AssertMatchesGame(44100, 2, new ExpanderPluginParams
    {
        Threshold = -25, Ratio = 4, Attack = 0.01f, Release = 0.1f, ChannelLink = false
    }, 0, 0x4CE143264771616BUL);

    [TestMethod]
    public void InstantExpanderStereo_MatchesGame() => AssertMatchesGame(24000, 2, new ExpanderPluginParams
    {
        Threshold = -10, Ratio = 2, Attack = 0, Release = 0, OutputGain = -3
    }, 0, 0x936A10F0F6DDC39AUL);

    [TestMethod]
    public void FeedbackDelay_MatchesGame() => AssertMatchesGame(48000, 1, new DelayPluginParams
    {
        DelayTime = 0.123f, Feedback = 40, WetDryMix = 50, OutputLevel = -3, FeedbackEnabled = true
    }, 44509, 0x034B8A3655FA05C2UL);

    [TestMethod]
    public void SingleEchoDelayStereo_MatchesGame() => AssertMatchesGame(44100, 2, new DelayPluginParams
    {
        DelayTime = 0.05f, Feedback = 60, WetDryMix = 30
    }, 2208, 0xB8857B73450EA64BUL);

    [TestMethod]
    public void MonoPeakLimiter_MatchesGame() => AssertMatchesGame(48000, 1, new PeakLimiterPluginParams
    {
        Threshold = -18, Ratio = 10, LookAhead = 0.005f, Release = 0.1f, OutputLevel = 2
    }, 240, 0x595F862AB43C7C77UL);

    [TestMethod]
    public void SplitPeakLimiterStereo_MatchesGame() => AssertMatchesGame(44100, 2, new PeakLimiterPluginParams
    {
        Threshold = -12, Ratio = 4, LookAhead = 0.01f, Release = 0.3f, ChannelLink = false
    }, 441, 0x5B72C63424080857UL);

    [TestMethod]
    public void Meter_PassesAudioThrough() => AssertMatchesGame(48000, 1, new MeterPluginParams
    {
        Release = 0.1f, Min = -48, Hold = 0.5f, Mode = AkMeterMode.Rms
    }, 0, 0x38E5DEF1A2B2A538UL);

    [TestMethod]
    public void SmoothedTriangleTremolo_MatchesGame() => AssertMatchesGame(48000, 1, new TremoloPluginParams
    {
        ModDepth = 80, ModFrequency = 6.5f, ModWaveform = AkLfoWaveform.Triangle, ModSmoothing = 20, OutputGain = -2,
        ProcessCenter = true
    }, 0, 0x83767EE653982D4EUL);

    [TestMethod]
    public void SpreadSquareTremoloStereo_MatchesGame() => AssertMatchesGame(44100, 2, new TremoloPluginParams
    {
        ModFrequency = 3, ModWaveform = AkLfoWaveform.Square, ModPwm = 30, ModPhaseOffset = 45, ModPhaseSpread = 90
    }, 0, 0xC1EBAA2019177975UL);

    [TestMethod]
    public void MonoRoomVerb_MatchesGame() => AssertMatchesGame(48000, 1, new RoomVerbPluginParams
    {
        DecayTime = 1.2f, HfDamping = 2.5f, Diffusion = 100, StereoWidth = 180, Density = 60, RoomShape = 100, NumReverbUnits = 8,
        ReverbDelay = 20, EnableEarlyReflections = true, ErLevel = -12, ReverbLevel = -12, ErFrontBackDelay = 10
    }, 58560, 0x1F2130B44AC7655DUL);

    [TestMethod]
    public void ToneFilteredRoomVerbStereo_MatchesGame() => AssertMatchesGame(44100, 2, new RoomVerbPluginParams
    {
        DecayTime = 0.6f, HfDamping = 4, Diffusion = 50, StereoWidth = 90, ErPattern = 13, RoomSize = 30, Density = 35,
        RoomShape = 80, NumReverbUnits = 4, ReverbDelay = 5, EnableEarlyReflections = true, DryLevel = -3, ErLevel = -6,
        ReverbLevel = -9, ErFrontBackDelay = 10, EnableToneControls = true,
        Filter1Pos = AkRoomVerbFilterInsertType.ErAndReverb, Filter1Curve = AkRoomVerbFilterCurveType.LowShelf, Filter1Gain = -6,
        Filter1Freq = 250, Filter1Q = 1,
        Filter2Pos = AkRoomVerbFilterInsertType.ReverbOnly, Filter2Curve = AkRoomVerbFilterCurveType.Peaking, Filter2Gain = 4,
        Filter2Freq = 1500, Filter2Q = 2
    }, 26680, 0xECA374A35FD7EB9EUL);

    [TestMethod]
    public void OverdriveWithEq_MatchesGame() => AssertMatchesGame(48000, 1, new GuitarDistortionPluginParams
    {
        DistortionType = AkGuitarDistortionType.Overdrive, Drive = 60, Tone = 40, OutputLevel = -3, WetDryMix = 80,
        PreEq = [new() { FilterType = AkGuitarDistortionFilterType.HighPass, Frequency = 120, QFactor = 0.7f, OnOff = true }, new(), new()],
        PostEq = [new() { FilterType = AkGuitarDistortionFilterType.LowPass, Frequency = 5000, QFactor = 0.7f, OnOff = true }, new(), new()]
    }, 0, 0xDF660336ECDA5452UL);

    [TestMethod]
    public void RectifiedFuzzStereo_MatchesGame() => AssertMatchesGame(44100, 2, new GuitarDistortionPluginParams
    {
        DistortionType = AkGuitarDistortionType.Fuzz, Drive = 80, Tone = 70, Rectification = 75,
        PostEq = [new() { FilterType = AkGuitarDistortionFilterType.PeakingEQ, Gain = 6, Frequency = 2000, QFactor = 2, OnOff = true }, new(), new()]
    }, 0, 0xD98EDAFE3BFD0E59UL);

    [TestMethod]
    public void SmartMl1_MatchesGame() => AssertMatchesGame(48000, 1, new McDspMl1PluginParams
    {
        Threshold = -6, Ceiling = -1, Knee = 50, Release = 100, Mode = McDspMl1Mode.Smart
    }, 55, 0xDB4BCB62CF9CDE68UL);

    [TestMethod]
    public void LoudMl1Stereo_MatchesGame() => AssertMatchesGame(44100, 2, new McDspMl1PluginParams
    {
        Threshold = -12, Ceiling = -3, Knee = 20, Release = 10, Mode = McDspMl1Mode.Loud
    }, 51, 0x8081BC4E62B67988UL);

    [TestMethod]
    public void RoomVerb_RejectsInvalidDelaysAndDecayTime()
    {
        Assert.ThrowsExactly<NotSupportedException>(() => IWwiseEffect.Create(new RoomVerbPluginParams { ReverbDelay = -1 }, 48000, 1));
        Assert.ThrowsExactly<NotSupportedException>(() => IWwiseEffect.Create(new RoomVerbPluginParams { DensityDelayMin = -10, Density = 0 }, 48000, 1));
        Assert.ThrowsExactly<NotSupportedException>(() => IWwiseEffect.Create(new RoomVerbPluginParams { DiffusionDelayMax = -5 }, 48000, 1));
        Assert.ThrowsExactly<NotSupportedException>(() => IWwiseEffect.Create(new RoomVerbPluginParams { ReverbUnitInputDelay = -1 }, 48000, 1));
        Assert.ThrowsExactly<NotSupportedException>(() => IWwiseEffect.Create(new RoomVerbPluginParams { DecayTime = 0 }, 48000, 1));
    }

    [TestMethod]
    public void Delay_RejectsDegenerateDelayTimes()
    {
        Assert.ThrowsExactly<NotSupportedException>(() => IWwiseEffect.Create(new DelayPluginParams { DelayTime = 1e9f }, 48000, 1));
        Assert.ThrowsExactly<NotSupportedException>(() => IWwiseEffect.Create(new DelayPluginParams { DelayTime = float.PositiveInfinity }, 48000, 1));
        Assert.ThrowsExactly<NotSupportedException>(() => IWwiseEffect.Create(new DelayPluginParams { DelayTime = float.NaN }, 48000, 1));
        Assert.ThrowsExactly<NotSupportedException>(() => IWwiseEffect.Create(new DelayPluginParams { DelayTime = 0 }, 48000, 1));
        Assert.IsNotNull(IWwiseEffect.Create(new DelayPluginParams { DelayTime = 10 }, 48000, 2));
    }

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
        // Without a tail only the input's frames are compared
        int frames = tail == 0 ? Frames : buffers * BufferFrames;
        Assert.AreEqual(hash, XxHash64.HashToUInt64(MemoryMarshal.AsBytes(samples.AsSpan(0, frames * channels))));
    }
}
