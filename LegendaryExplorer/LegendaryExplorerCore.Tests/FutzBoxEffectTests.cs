using System;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using LegendaryExplorerCore.Sound.Wwise.Effects;
using ME3Tweaks.Wwiser.Model.Plugins;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LegendaryExplorerCore.Tests;

/// <summary>
/// FutzBoxEffect against Mass Effect 3 LE's own FutzBox: the expected hashes and tails are the game executable's output
/// for the same input and settings, which the port reproduces bit for bit.
/// </summary>
[TestClass]
public class FutzBoxEffectTests
{
    private const int Frames = 9600;

    [TestMethod]
    public void Radio_MatchesGame() => AssertMatchesGame(48000, 1, new McDspFutzBoxPluginParams
    {
        FiltersEnable = true, HpfSlope = McDspFutzBoxFilterSlope.Slope24dB, HpfFrequency = 300, LpfFrequency = 3400, LpfQ = 30,
        EqEnable = true, EqFilterType = McDspFutzBoxEqFilterType.Parametric, EqFrequency = 1800, EqQ = 40, EqGain = 6,
        SimEnable = true, SimType = 40, SimTuning = 100,
        LoFiEnable = true, LoFiBitDepth = McDspFutzBoxLoFiBitDepth.Bits11, LoFiDownsample = 3, LoFiFilter = 25,
        Balance = 90, OutputGain = 2
    }, 2431, 0xD6200B451BE14EACUL);

    // Its envelope filter rings below zero, so the game reads state beside the distortion curve
    [TestMethod]
    public void RingingDistortion_MatchesGame() => AssertMatchesGame(48000, 1, new McDspFutzBoxPluginParams
    {
        FiltersEnable = false, EqEnable = false,
        DistortionEnable = true, DistortionMode = 1, DistortionAmount = 100, DistortionIntensity = 100, DistortionRectify = 50,
        InputGain = 3, Balance = 100
    }, 0, 0xC9088D9298834DD1UL);

    [TestMethod]
    public void AllStagesStereo_MatchesGame() => AssertMatchesGame(44100, 2, new McDspFutzBoxPluginParams
    {
        FiltersEnable = true, HpfSlope = McDspFutzBoxFilterSlope.Slope24dB, HpfFrequency = 250, LpfFrequency = 4000,
        DistortionEnable = true, DistortionMode = 3, DistortionAmount = 55, DistortionIntensity = 30,
        EqEnable = true, EqGain = 6, EqQ = 50,
        SimEnable = true, SimType = 77, SimTuning = 90,
        LoFiEnable = true, LoFiBitDepth = McDspFutzBoxLoFiBitDepth.Bits10, LoFiDownsample = 3, LoFiFilter = 40,
        Balance = 80
    }, 2538, 0xFB9F15DADA86719AUL);

    [TestMethod]
    public void BlockSplit_MatchesOneCall()
    {
        var p = new McDspFutzBoxPluginParams { DistortionEnable = true, DistortionAmount = 60, SimEnable = true, SimType = 12 };
        var whole = Signal(Frames, 2);
        var split = (float[])whole.Clone();
        new FutzBoxEffect(p, 48000, 2).Process(whole);
        var fx = new FutzBoxEffect(p, 48000, 2);
        fx.Process(split.AsSpan(0, 1000));
        fx.Process(split.AsSpan(1000));
        CollectionAssert.AreEqual(whole, split);
    }

    private static void AssertMatchesGame(int rate, int channels, McDspFutzBoxPluginParams p, int tail, ulong hash)
    {
        var fx = new FutzBoxEffect(p, rate, channels);
        Assert.AreEqual(tail, fx.TailFrames);
        var samples = new float[(Frames + tail) * channels];
        Signal(Frames, channels).CopyTo(samples, 0);
        fx.Process(samples);
        Assert.AreEqual(hash, XxHash64.HashToUInt64(MemoryMarshal.AsBytes(samples.AsSpan())));
    }

    // Impulse, loud and quiet noise, a square wave, then silence; arithmetic only, so it is the same everywhere
    internal static float[] Signal(int frames, int channels)
    {
        var s = new float[frames * channels];
        for (int c = 0; c < channels; c++)
        {
            uint seed = 12345u + (uint)c * 777u;
            for (int i = 0; i < frames; i++)
            {
                float v = i switch
                {
                    0 => 0.9f,
                    >= 2400 and < 4800 => 0.8f * Noise(ref seed),
                    >= 4800 and < 6000 => 0.05f * Noise(ref seed),
                    >= 6000 and < 8400 => i / 54 % 2 == 0 ? 0.5f : -0.5f,
                    _ => 0f
                };
                s[i * channels + c] = c == 0 ? v : v * 0.6f;
            }
        }
        return s;
    }

    private static float Noise(ref uint seed)
    {
        seed = seed * 1664525u + 1013904223u;
        return (seed >> 8) / 8388608f - 1f;
    }
}
