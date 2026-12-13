using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;

namespace LegendaryExplorerCore.Sound.Wwise;

public class WwiseHelper
{
    /// <summary>Computes the Wwise short ID (FNV-1 over the lowercase ASCII name).</summary>
    public static uint GetId(string name) => Hash(Encoding.ASCII.GetBytes(name.ToLowerInvariant()));

    internal static uint Hash(ReadOnlySpan<byte> data)
    {
        uint hash = 2166136261;
        foreach (byte b in data)
            hash = unchecked(hash * 16777619) ^ b;
        return hash;
    }

    /// <summary>Updates ME3 event durations in milliseconds and matching LE3 voice events in seconds.</summary>
    public static void UpdateReferencedWwiseEventLengths(ExportEntry wwiseStreamExport, float streamLengthInMs)
    {
        if (!wwiseStreamExport.Game.IsGame3()) return;
        var events = wwiseStreamExport.GetEntriesThatReferenceThisOne().Keys.OfType<ExportEntry>()
            .Where(e => e.ClassName == "WwiseEvent" && (e.Game == MEGame.ME3 || MatchesVoice(e, wwiseStreamExport)));
        var originals = new Dictionary<ExportEntry, byte[]>();
        try
        {
            foreach (var entry in events)
            {
                originals.Add(entry, entry.Data);
                entry.WriteProperty(entry.Game == MEGame.ME3
                    ? new FloatProperty(streamLengthInMs, "DurationMilliseconds")
                    : new FloatProperty(streamLengthInMs / 1000, "DurationSeconds"));
            }
        }
        catch
        {
            foreach (var (entry, data) in originals) entry.Data = data;
            throw;
        }
    }

    /// <summary>Refreshes existing duration properties from the linked streams in a Game 3 package.</summary>
    public static void RefreshEventDurations(IMEPackage package)
    {
        if (!package.Game.IsGame3()) return;
        bool milliseconds = package.Game == MEGame.ME3;
        foreach (var entry in package.Exports.Where(e => e.ClassName == "WwiseEvent" && !e.IsDefaultObject))
        {
            var property = entry.GetProperty<FloatProperty>(milliseconds ? "DurationMilliseconds" : "DurationSeconds");
            if (property == null) continue;
            var streams = entry.GetBinaryData<WwiseEvent>().Links[0].WwiseStreams
                .Select(index => package.GetEntry(index)).OfType<ExportEntry>()
                .Where(e => e.ClassName == "WwiseStream").ToList();
            if (streams.Count == 0) continue;
            var selected = streams.Count == 1 ? streams[0] : streams.FirstOrDefault(s => MatchesVoice(entry, s)) ?? streams[0];
            if (selected.GetBinaryData<WwiseStream>().GetAudioInfo()?.GetLength() is not TimeSpan duration || duration <= TimeSpan.Zero)
                continue;
            property.Value = (float)(milliseconds ? duration.TotalMilliseconds : duration.TotalSeconds);
            entry.WriteProperty(property);
        }
    }

    // A bank can link several voice lines to each event. Match the TLK ID and the player's gender.
    private static bool MatchesVoice(ExportEntry entry, ExportEntry stream)
    {
        var voice = entry.ObjectNameString.Split('_');
        if (voice.Length < 2 || !voice[0].Equals("VO", StringComparison.OrdinalIgnoreCase)
            || !int.TryParse(voice[1], out int id) || id == 0) return false;
        var parts = stream.ObjectNameString.Split('_', ',');
        for (int i = parts.Length - 1; i > 0; i--)
        {
            if (!int.TryParse(parts[i], out int streamId)) continue;
            if (id != streamId) return false;
            if (!stream.ObjectNameString.Contains("player_", StringComparison.OrdinalIgnoreCase)) return true;
            return voice.Length > 2 && i + 1 < parts.Length &&
                   voice[2].Equals(parts[i + 1], StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }
}
