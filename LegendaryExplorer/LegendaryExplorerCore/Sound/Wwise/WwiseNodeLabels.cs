using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;

namespace LegendaryExplorerCore.Sound.Wwise;

/// <summary>Editor metadata on one UE export. No label is written into the SoundBank payload.</summary>
public static class WwiseNodeLabels
{
    public const string PropertyName = "LEXWwiseNodeLabels";
    internal const string StructName = "LEXWwiseNodeLabel";

    public static ImmutableDictionary<WwiseHircKey, string> Read(ExportEntry export)
    {
        var labels = ImmutableDictionary.CreateBuilder<WwiseHircKey, string>();
        var rows = export.GetProperty<ArrayProperty<StructProperty>>(PropertyName);
        if (rows == null) return labels.ToImmutable();
        foreach (var row in rows)
        {
            string label = row.GetProp<StrProperty>("Label")?.Value;
            if (row.GetProp<IntProperty>("ID") is { } id && !string.IsNullOrWhiteSpace(label) &&
                Enum.TryParse<WwiseHircNamespace>(row.GetProp<StrProperty>("Namespace")?.Value, out var ns))
                labels[new WwiseHircKey(unchecked((uint)id.Value), ns)] = label;
        }
        return labels.ToImmutable();
    }

    public static void Set(PropertyCollection properties, IReadOnlyDictionary<WwiseHircKey, string> labels)
    {
        if (labels.Count == 0)
        {
            properties.RemoveNamedProperty(PropertyName);
            return;
        }

        var rows = new ArrayProperty<StructProperty>(PropertyName) { Reference = StructName };
        foreach (var (key, label) in labels.OrderBy(p => p.Key.Id).ThenBy(p => p.Key.Namespace))
        {
            rows.Add(new StructProperty(StructName, new PropertyCollection
            {
                new IntProperty(unchecked((int)key.Id), "ID"),
                new StrProperty(label, "Label"),
                new StrProperty(key.Namespace.ToString(), "Namespace")
            }));
        }
        properties.AddOrReplaceProp(rows);
    }
}
