using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using ME3Tweaks.Wwiser.Model.Hierarchy;
using ME3Tweaks.Wwiser.Model.Hierarchy.Enums;
using Action = ME3Tweaks.Wwiser.Model.Hierarchy.Action;

namespace LegendaryExplorerCore.Sound.Wwise;

/// <summary>
/// Synchronizes Unreal Engine WwiseBank, WwiseEvent, and WwiseStream exports in LE2/LE3 packages.
/// </summary>
public static class WwisePackageSync
{
    public static bool IsSupportedGame(MEGame game) => game is MEGame.LE2 or MEGame.LE3 or MEGame.LMP;

    /// <summary>The game whose media format a package uses: LMP packages carry LE3 media.</summary>
    public static MEGame MediaGame(MEGame game) => game == MEGame.LMP ? MEGame.LE3 : game;

    /// <summary>
    /// Checks that WEM bytes are a complete recording in the package's media format and returns them ready to store.
    /// </summary>
    public static byte[] PrepareMedia(MEGame game, byte[] encodedWem) =>
        WwiseMedia.PrepareReplacement(MediaGame(game), encodedWem, out _);

    /// <summary>
    /// Creates a brand new empty LE2/LE3 v134 WwiseBank export inside the package, linked to SFXWwise_Init.Init.
    /// </summary>
    public static ExportEntry CreateNewBankExport(IMEPackage package, string bankName, string parentPackageName = null)
    {
        if (!IsSupportedGame(package.Game))
            throw new NotSupportedException($"Creating WwiseBank exports is only supported for LE2/LE3 (got {package.Game}).");
        if (string.IsNullOrWhiteSpace(bankName))
            throw new ArgumentException("Bank name cannot be empty.", nameof(bankName));

        string containerName = string.IsNullOrWhiteSpace(parentPackageName) ? bankName : parentPackageName;
        IEntry parent = package.FindEntry(containerName) ?? ExportCreator.CreatePackageExport(package, containerName);

        var bankExport = ExportCreator.CreateExport(package, bankName, "WwiseBank", parent, indexed: false);
        var wwiserBank = WwiseBankFactory.CreateEmptyBank(bankName);

        var props = new PropertyCollection
        {
            new ObjectProperty(GetOrCreateInitBankReference(package), "Parent"),
            new IntProperty(unchecked((int)wwiserBank.BKHD.SoundBankId), "Id")
        };

        var bin = new WwiseBank
        {
            Unk1 = package.Game.IsGame2() ? 1u : 0u,
            Unk2 = package.Game.IsGame2() ? 1u : 0u,
            Bank = wwiserBank
        };
        bankExport.WritePropertiesAndBinary(props, bin);
        return bankExport;
    }

    /// <summary>
    /// Finds all WwiseEvent exports in the package that match a given HIRC event ID (by Id property, binary WwiseEventID, or FNV-1 of name).
    /// </summary>
    public static List<ExportEntry> FindWwiseEventExports(IMEPackage package, uint eventId)
    {
        var matches = new List<ExportEntry>();
        foreach (var exp in package.Exports)
        {
            if (exp.ClassName != "WwiseEvent" || exp.IsDefaultObject) continue;
            uint propId = unchecked((uint)(exp.GetProperty<IntProperty>("Id")?.Value ?? 0));
            uint nameHash = WwiseHelper.GetId(exp.ObjectName.Instanced);
            if (propId == eventId || nameHash == eventId)
            {
                matches.Add(exp);
                continue;
            }
            if (package.Game.IsGame2())
            {
                try
                {
                    if (exp.GetBinaryData<WwiseEvent>().WwiseEventID == eventId)
                        matches.Add(exp);
                }
                catch { /* ignore malformed */ }
            }
        }
        return matches;
    }

    /// <summary>
    /// Finds the WwiseStream export matching a given Wwise SourceId in the package.
    /// </summary>
    public static ExportEntry FindWwiseStreamExport(IMEPackage package, uint sourceId)
    {
        foreach (var exp in package.Exports)
        {
            if (exp.ClassName != "WwiseStream" || exp.IsDefaultObject) continue;
            uint propId = unchecked((uint)(exp.GetProperty<IntProperty>("Id")?.Value ?? 0));
            if (propId == sourceId) return exp;
        }
        return null;
    }

    /// <summary>
    /// Collects all streaming SourceIds reachable from a given HIRC Event inside a bank.
    /// </summary>
    public static HashSet<uint> CollectReachableStreamIds(ME3Tweaks.Wwiser.WwiseBank bank, uint eventId)
    {
        var streamIds = new HashSet<uint>();
        if (bank?.HIRC == null) return streamIds;

        var byId = bank.HIRC.Items.GroupBy(i => i.Item.Id).ToDictionary(g => g.Key, g => g.First().Item);
        var visited = new HashSet<uint>();
        var stack = new Stack<uint>();
        stack.Push(eventId);

        while (stack.Count > 0)
        {
            uint cur = stack.Pop();
            if (!visited.Add(cur) || !byId.TryGetValue(cur, out var item)) continue;

            switch (item)
            {
                case Event ev:
                    foreach (uint aid in ev.ActionIds) stack.Push(aid);
                    break;
                case Action act:
                    if (act.TargetId != 0) stack.Push(act.TargetId);
                    break;
                default:
                    foreach (var src in WwiseBankOperations.GetMediaSources(item))
                    {
                        if (src.StreamType.Value != StreamType.StreamTypeInner.DataBnk && src.MediaInformation.SourceId != 0)
                            streamIds.Add(src.MediaInformation.SourceId);
                    }
                    var children = WwiseBankOperations.GetChildrenList(item);
                    if (children != null)
                        foreach (uint cid in children) stack.Push(cid);
                    break;
            }
        }

        return streamIds;
    }

    /// <summary>
    /// Creates or updates a paired Unreal Engine WwiseEvent export in the package for an LE2/LE3 HIRC Event.
    /// </summary>
    public static ExportEntry CreateOrUpdateWwiseEventExport(
        IMEPackage package,
        ExportEntry bankExport,
        string eventName,
        uint eventId,
        IEnumerable<ExportEntry> linkedStreams = null,
        float? durationSeconds = null)
    {
        if (!IsSupportedGame(package.Game))
            throw new NotSupportedException($"WwiseEvent creation is only supported for LE2/LE3 (got {package.Game}).");
        if (string.IsNullOrWhiteSpace(eventName))
            throw new ArgumentException("Event name cannot be empty.", nameof(eventName));

        var parent = bankExport?.Parent;
        string targetPath = parent != null ? $"{parent.InstancedFullPath}.{eventName}" : eventName;
        var atPath = package.FindExport(targetPath);
        if (atPath != null && atPath.ClassName != "WwiseEvent")
            throw new InvalidOperationException($"{targetPath} already exists as a {atPath.ClassName}, not a WwiseEvent.");
        var eventExport = atPath
                          ?? FindWwiseEventExports(package, eventId).FirstOrDefault()
                          ?? ExportCreator.CreateExport(package, eventName, "WwiseEvent", parent, indexed: false);

        WriteWwiseEventExport(eventExport, bankExport, eventId, linkedStreams, durationSeconds);
        return eventExport;
    }

    private static void WriteWwiseEventExport(ExportEntry eventExport, ExportEntry bankExport, uint eventId,
        IEnumerable<ExportEntry> linkedStreams, float? durationSeconds)
    {
        var package = eventExport.FileRef;
        var streamList = (linkedStreams ?? []).Where(e => e != null).Distinct().ToList();
        var props = eventExport.GetProperties();
        var bin = new WwiseEvent
        {
            WwiseEventID = eventId,
            Links = [new WwiseEvent.WwiseEventLink { WwiseStreams = streamList.Select(s => s.UIndex).ToList() }]
        };

        if (package.Game.IsGame3())
        {
            props.AddOrReplaceProp(new StructProperty("WwiseRelationships", false,
                new ObjectProperty(bankExport, "Bank"))
            { Name = "Relationships" });
            props.AddOrReplaceProp(new IntProperty(unchecked((int)eventId), "Id"));

            if (durationSeconds is > 0)
            {
                props.AddOrReplaceProp(new FloatProperty(durationSeconds.Value, "DurationSeconds"));
            }
        }
        else // LE2
        {
            var references = new ArrayProperty<StructProperty>("References");
            var platProps = new PropertyCollection();
            var relProps = new PropertyCollection
            {
                new ArrayProperty<ObjectProperty>(streamList.Select(x => new ObjectProperty(x.UIndex)), "Streams"),
                new ObjectProperty(bankExport, "Bank")
            };
            platProps.Add(new StructProperty("WwiseRelationships", relProps, "Relationships"));
            platProps.Add(new IntProperty(1, "Platform"));
            references.Add(new StructProperty("WwisePlatformRelationships", platProps));
            props.AddOrReplaceProp(references);
        }

        eventExport.WritePropertiesAndBinary(props, bin);
    }

    /// <summary>
    /// Creates a new WwiseStream export in the package from WEM audio bytes, stored either in an AFC beside the package or embedded in the PCC.
    /// </summary>
    public static ExportEntry CreateWwiseStreamExport(
        IMEPackage package,
        ExportEntry bankExport,
        string streamName,
        uint sourceId,
        byte[] encodedWem,
        string afcName = null)
    {
        if (!IsSupportedGame(package.Game))
            throw new NotSupportedException($"WwiseStream creation is only supported for LE2/LE3 (got {package.Game}).");

        byte[] media = PrepareMedia(package.Game, encodedWem);
        string safeName = string.IsNullOrWhiteSpace(streamName) ? $"WwiseStream_{sourceId}" : streamName.Replace('.', '_').Replace(' ', '_');

        var props = new PropertyCollection
        {
            new IntProperty(unchecked((int)sourceId), "Id")
        };

        var ws = new WwiseStream
        {
            Id = unchecked((int)sourceId),
            Unk1 = package.Game.IsGame2() ? 1u : 0u,
            Unk2 = package.Game.IsGame2() ? 1u : 0u
        };

        string afcPath = null;
        int offset = 0;
        if (!string.IsNullOrWhiteSpace(afcName))
        {
            if (string.IsNullOrEmpty(package.FilePath))
                throw new InvalidOperationException("Save the package to disk before writing streams to an AFC beside it.");
            string cleanAfcName = Path.GetFileName(afcName.Trim());
            if (cleanAfcName.EndsWith(".afc", StringComparison.OrdinalIgnoreCase))
                cleanAfcName = cleanAfcName[..^4];
            if (string.IsNullOrWhiteSpace(cleanAfcName))
                throw new ArgumentException("Invalid AFC name.", nameof(afcName));
            string afcDir = Path.IsPathRooted(afcName)
                ? Path.GetDirectoryName(afcName)
                : Path.GetDirectoryName(Path.GetFullPath(package.FilePath));
            afcPath = Path.Combine(afcDir, cleanAfcName + ".afc");

            if (!File.Exists(afcPath))
            {
                // A new AFC named like an existing one would hide that AFC's recordings from every stream that
                // still points into it, so start from a full copy, as WwiseAudio.ReplaceStream does.
                string shared = WwiseStream.FindAfc(package, cleanAfcName);
                if (!string.IsNullOrEmpty(shared))
                    WwiseAudio.CopySharedAfc(shared, afcPath, media.Length);
            }

            using (var fs = new FileStream(afcPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read))
            {
                if (fs.Length + media.Length > int.MaxValue)
                    throw new IOException("WwiseStream AFC offsets are limited to 2 GB.");
                offset = (int)fs.Length;
                fs.Position = offset;
                fs.Write(media);
                fs.Flush();
            }

            props.AddOrReplaceProp(new NameProperty(cleanAfcName, "Filename"));
            if (package.Game == MEGame.LE2)
                props.AddOrReplaceProp(new NameProperty(cleanAfcName, "BankName"));

            ws.Filename = cleanAfcName;
            ws.BulkDataFlags = 0x1; // Stored externally, uncompressed
            ws.DataOffset = offset;
            ws.DataSize = media.Length;
            ws.EmbeddedData = null;
        }
        else
        {
            // Store directly inside the PCC export
            ws.Filename = null;
            ws.BulkDataFlags = 0x0;
            ws.EmbeddedData = media;
            ws.DataSize = media.Length;
        }

        try
        {
            var streamExport = ExportCreator.CreateExport(package, safeName, "WwiseStream", bankExport?.Parent, indexed: true);
            streamExport.WritePropertiesAndBinary(props, ws);
            return streamExport;
        }
        catch
        {
            if (afcPath != null)
            {
                using var fs = new FileStream(afcPath, FileMode.Open, FileAccess.Write, FileShare.Read);
                fs.SetLength(offset);
            }
            throw;
        }
    }

    /// <summary>
    /// Updates stream references and durations on all existing WwiseEvent exports in the package linked to this bank.
    /// Returns the number of WwiseEvent exports updated.
    /// </summary>
    public static int SyncExistingEventExportsForBank(IMEPackage package, ExportEntry bankExport, ME3Tweaks.Wwiser.WwiseBank bank)
    {
        if (!IsSupportedGame(package.Game) || bank?.HIRC == null) return 0;

        var streamById = new Dictionary<uint, ExportEntry>();
        foreach (var exp in package.Exports)
        {
            if (exp.ClassName != "WwiseStream" || exp.IsDefaultObject) continue;
            uint id = unchecked((uint)(exp.GetProperty<IntProperty>("Id")?.Value ?? 0));
            if (id != 0) streamById.TryAdd(id, exp);
        }

        int updated = 0;
        foreach (var hirc in bank.HIRC.Items)
        {
            if (hirc.Item is not Event ev) continue;
            var eventExports = FindWwiseEventExports(package, ev.Id);
            if (eventExports.Count == 0) continue;

            var streamIds = CollectReachableStreamIds(bank, ev.Id);
            var streamExports = streamIds.Where(streamById.ContainsKey).Select(id => streamById[id]).ToList();

            // Estimate max duration from embedded or linked stream media
            float? maxDurationSec = EstimateEventDurationSeconds(bank, ev.Id, streamById);

            foreach (var evExp in eventExports)
            {
                WriteWwiseEventExport(evExp, bankExport, ev.Id, streamExports, maxDurationSec);
                updated++;
            }
        }
        return updated;
    }

    public static float? EstimateEventDurationSeconds(ME3Tweaks.Wwiser.WwiseBank bank, uint eventId, IReadOnlyDictionary<uint, ExportEntry> streamById = null)
    {
        if (bank?.HIRC == null) return null;
        var embeddedById = bank.EmbeddedFiles.GroupBy(f => f.Id).ToDictionary(g => g.Key, g => g.First().Data);
        var byId = bank.HIRC.Items.GroupBy(i => i.Item.Id).ToDictionary(g => g.Key, g => g.First().Item);
        var visited = new HashSet<uint>();
        var stack = new Stack<uint>();
        stack.Push(eventId);
        double maxSec = 0;

        while (stack.Count > 0)
        {
            uint cur = stack.Pop();
            if (!visited.Add(cur) || !byId.TryGetValue(cur, out var item)) continue;

            if (item is Event ev)
            {
                foreach (uint aid in ev.ActionIds) stack.Push(aid);
            }
            else if (item is Action act && act.TargetId != 0)
            {
                stack.Push(act.TargetId);
            }
            else
            {
                if (item is MusicSegment seg && seg.Duration > 0)
                    maxSec = Math.Max(maxSec, seg.Duration / 1000.0);

                foreach (var src in WwiseBankOperations.GetMediaSources(item))
                {
                    uint sid = src.MediaInformation.SourceId;
                    if (sid == 0) continue;
                    if (src.StreamType.Value == StreamType.StreamTypeInner.DataBnk && embeddedById.TryGetValue(sid, out var wem))
                    {
                        var info = WwiseMedia.GetAudioInfo(wem);
                        if (info != null) maxSec = Math.Max(maxSec, info.GetLength().TotalSeconds);
                    }
                    else if (streamById != null && streamById.TryGetValue(sid, out var streamExp))
                    {
                        try
                        {
                            var info = streamExp.GetBinaryData<WwiseStream>().GetAudioInfo();
                            if (info != null) maxSec = Math.Max(maxSec, info.GetLength().TotalSeconds);
                        }
                        catch { /* ignore missing AFC */ }
                    }
                }

                var children = WwiseBankOperations.GetChildrenList(item);
                if (children != null)
                    foreach (uint cid in children) stack.Push(cid);
            }
        }

        return maxSec > 0 ? (float)maxSec : null;
    }

    private static IEntry GetOrCreateInitBankReference(IMEPackage package)
    {
        var entry = package.FindEntry("SFXWwise_Init.Init");
        if (entry != null) return entry;

        var container = package.FindEntry("SFXWwise_Init");
        if (container == null)
        {
            var pkgImport = new ImportEntry(package, null, "SFXWwise_Init")
            {
                ClassName = "Package",
                PackageFile = "Core"
            };
            package.AddImport(pkgImport);
            container = pkgImport;
        }

        var init = new ImportEntry(package, container, "Init")
        {
            ClassName = "WwiseBank",
            PackageFile = "WwiseAudio"
        };
        package.AddImport(init);
        return init;
    }
}
