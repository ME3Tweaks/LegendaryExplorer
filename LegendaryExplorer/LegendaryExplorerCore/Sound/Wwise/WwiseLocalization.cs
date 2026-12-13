using System.Collections.Generic;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal.BinaryConverters;

namespace LegendaryExplorerCore.Sound.Wwise;

/// <summary>Indexes external dialogue by line name across packages for one language.</summary>
public sealed class WwiseLocalization
{
    private readonly Dictionary<string, (string Filename, int Offset, int Size)> lines = new();

    /// <summary>Collects the AFC references. The source package can be disposed after this call.</summary>
    public void AddPackage(IMEPackage package)
    {
        foreach (var entry in package.Exports)
        {
            if (entry.ClassName != "WwiseStream" || entry.IsDefaultObject) continue;
            var parts = entry.ObjectNameString.Split(',');
            if (parts.Length != 4) continue;
            var stream = entry.GetBinaryData<WwiseStream>();
            if (!stream.IsPCCStored && stream.DataSize > 0 && stream.DataOffset >= 0)
                lines[parts[3]] = (stream.Filename, stream.DataOffset, stream.DataSize);
        }
    }

    /// <summary>Repoints matching external streams in the selected conversations and returns the number matched.</summary>
    public int Apply(IMEPackage package, IEnumerable<string> conversations)
    {
        var selected = new HashSet<string>(conversations);
        int count = 0;
        foreach (var entry in package.Exports)
        {
            if (entry.ClassName != "WwiseStream" || entry.IsDefaultObject) continue;
            var parts = entry.ObjectNameString.Split(',');
            if (parts.Length != 4 || !selected.Contains(parts[2]) || !lines.TryGetValue(parts[3], out var line)) continue;
            var stream = entry.GetBinaryData<WwiseStream>();
            if (stream.IsPCCStored) continue;
            WwiseAudio.SetAfcReference(entry, stream, line.Filename, line.Offset, line.Size);
            count++;
        }
        return count;
    }
}
