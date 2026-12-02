using System;
using System.Linq;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;

namespace LegendaryExplorer.Tools.LevelEditor.Scene3D;

/// <summary>
/// A time-varying instance's parameter that plays a curve (a ...ParameterValueOverTime with keys): its value at a time since it was activated, as
/// FMaterialInstanceTimeVaryingResource evaluates it. <typeparamref name="T"/> is float, or Vector3 for a color's red, green and blue
/// </summary>
internal sealed class TimeVaryingParameter<T>
{
    public string Name { get; }
    private readonly InterpCurve<T> curve;
    private readonly float cycleTime;
    private readonly float offsetTime;
    private readonly bool loop;
    private readonly bool normalizeTime;
    private readonly bool offsetFromEnd;

    private TimeVaryingParameter(string name, InterpCurve<T> curve, StructProperty entry)
    {
        Name = name;
        this.curve = curve;
        // (Scalar- and VectorParameterValueOverTime's struct defaults: they override ParameterValueOverTime's 1)
        cycleTime = entry.GetProp<FloatProperty>("CycleTime")?.Value ?? 0;
        offsetTime = entry.GetProp<FloatProperty>("OffsetTime")?.Value ?? 0;
        loop = entry.GetProp<BoolProperty>("bLoop")?.Value ?? false;
        normalizeTime = entry.GetProp<BoolProperty>("bNormalizeTime")?.Value ?? false;
        offsetFromEnd = entry.GetProp<BoolProperty>("bOffsetFromEnd")?.Value ?? false;
        // (Evaluate's inverse: when it reaches its last key, or a loop's cycle wraps)
        float end = curve.Points.Max(point => point.InVal);
        if (cycleTime > 0 && loop) end = cycleTime;
        else if (cycleTime > 0 && normalizeTime) end *= cycleTime;
        EndTime = Math.Max(0, end + (offsetFromEnd ? -offsetTime : offsetTime));
    }

    /// <summary>
    /// How long after it's activated it has played through: to its last key, or to the end of its first cycle if it loops. 0 if it starts at its end
    /// </summary>
    public float EndTime { get; }

    /// <summary>The parameter <paramref name="entry"/> is, if it plays a curve; otherwise null: its value is used</summary>
    public static TimeVaryingParameter<T> Read(string name, StructProperty entry, MEGame game)
    {
        if (entry.GetProp<StructProperty>("ParameterValueCurve") is not { } curveProperty) return null;
        var curve = InterpCurve<T>.FromStructProperty(curveProperty, game);
        return curve.Points.Count == 0 ? null : new TimeVaryingParameter<T>(name, curve, entry);
    }

    /// <summary>Its value <paramref name="sinceActivated"/> seconds after it was activated</summary>
    public T Evaluate(float sinceActivated)
    {
        // It starts OffsetTime after it's activated, or OffsetTime before the end of the instance's Duration, which only script sets (it's transient)
        float time = sinceActivated - (offsetFromEnd ? -offsetTime : offsetTime);
        if (cycleTime > 0)
        {
            if (loop)
            {
                // (appFmod's: the sign of the time)
                time %= cycleTime;
                if (time < 0) time += cycleTime;
            }
            if (normalizeTime) time /= cycleTime;
        }
        return curve.Eval(time, default);
    }
}
