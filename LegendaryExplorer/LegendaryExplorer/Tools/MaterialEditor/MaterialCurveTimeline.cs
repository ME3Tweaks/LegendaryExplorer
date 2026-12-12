using System;
using LegendaryExplorer.Misc;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>
/// A time-varying instance's preview's timeline: how long ago its parameters were activated, which its preview is drawn at (its curves, and its
/// material's other time-based effects). It plays, pauses, and scrubs. It's as long as its longest curve, and grows as it plays on past that
/// </summary>
internal sealed class MaterialCurveTimeline : NotifyPropertyChangedBase
{
    // (so it can be scrubbed when its curves end at once)
    private const float MinimumLength = 1;
    private float position;
    private float curvesLength = MinimumLength;
    private float length = MinimumLength;
    private bool isPlaying = true;

    /// <summary>Seconds since activation</summary>
    public float Position
    {
        get => position;
        set
        {
            value = Math.Max(0, value);
            if (value == position) return;
            // (longer first: a slider showing it would hold it to the old length)
            if (value > length) Length = value;
            position = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PositionText));
        }
    }

    /// <summary>Its end, in seconds: its curves' end, or how far it's played past that since it was last reset</summary>
    public float Length
    {
        get => length;
        private set
        {
            if (SetProperty(ref length, value)) OnPropertyChanged(nameof(LengthText));
        }
    }

    public bool IsPlaying
    {
        get => isPlaying;
        set => SetProperty(ref isPlaying, value);
    }

    /// <summary>Whether its position is being dragged: it holds still, under the pointer, while it is</summary>
    public bool IsScrubbing { get; set; }

    public string PositionText => $"{position:0.00} s";
    public string LengthText => $"{length:0.00} s";

    /// <summary>Sets how long its curves take to play through, which it's at least as long as</summary>
    public void SetCurvesLength(float seconds)
    {
        curvesLength = Math.Max(MinimumLength, seconds);
        Length = Math.Max(curvesLength, position);
    }

    public void Tick(float seconds)
    {
        if (isPlaying && !IsScrubbing) Position += seconds;
    }

    /// <summary>Back to activation, and to its curves' length</summary>
    public void Reset()
    {
        Position = 0;
        Length = curvesLength;
    }
}
