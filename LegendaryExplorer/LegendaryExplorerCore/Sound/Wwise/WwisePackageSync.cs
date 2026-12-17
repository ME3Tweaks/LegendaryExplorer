using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using ME3Tweaks.Wwiser.Model.Action;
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
    /// Use the serialized pairing when present. An explicit zero unlinks the export, even if its
    /// original name still hashes to an event in the bank. Older exports may only have a name.
    /// </summary>
    public static uint GetEventId(ExportEntry entry)
    {
        if (entry.Game.IsGame2())
        {
            try
            {
                return entry.GetBinaryData<WwiseEvent>().WwiseEventID;
            }
            catch { /* Fall back to the property or name for incomplete exports. */ }
        }
        return entry.GetProperty<IntProperty>("Id") is { } prop
            ? unchecked((uint)prop.Value)
            : WwiseHelper.GetId(entry.ObjectName.Instanced);
    }

    public static List<ExportEntry> FindWwiseEventExports(IMEPackage package, uint eventId)
    {
        if (eventId == 0) return [];
        return package.Exports.Where(exp => exp.ClassName == "WwiseEvent" && !exp.IsDefaultObject &&
            GetEventId(exp) == eventId).ToList();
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
    /// <remarks>Shipping Stop events link the streams they stop. <paramref name="playedOnly"/> leaves those out.</remarks>
    public static HashSet<uint> CollectReachableStreamIds(ME3Tweaks.Wwiser.WwiseBank bank, uint eventId, bool playedOnly = false)
    {
        var streamIds = new HashSet<uint>();
        foreach (var item in ReachableAudioNodes(bank, eventId, playedOnly))
        {
            foreach (var src in WwiseBankOperations.GetMediaSources(item))
            {
                if (!WwiseBankOperations.IsSourcePlugin(src) &&
                    src.StreamType.Value != StreamType.StreamTypeInner.DataBnk && src.MediaInformation.SourceId != 0)
                    streamIds.Add(src.MediaInformation.SourceId);
            }
        }
        return streamIds;
    }

    // Event, Action, Bus and audio objects can all have the same numeric ID.
    private static IEnumerable<HircItem> ReachableAudioNodes(ME3Tweaks.Wwiser.WwiseBank bank, uint eventId, bool playedOnly)
    {
        if (bank?.HIRC == null) yield break;
        var items = new Dictionary<WwiseHircKey, HircItem>();
        foreach (var container in bank.HIRC.Items)
            items.TryAdd(WwiseBankOperations.GetHircKey(container), container.Item);

        var visited = new HashSet<WwiseHircKey>();
        var stack = new Stack<WwiseHircKey>();
        stack.Push(new(eventId, WwiseHircNamespace.Event));
        while (stack.TryPop(out var key))
        {
            if (!visited.Add(key) || !items.TryGetValue(key, out var item)) continue;

            switch (item)
            {
                case Event ev:
                    foreach (uint aid in ev.ActionIds) stack.Push(new(aid, WwiseHircNamespace.Action));
                    break;
                case Action act:
                    if (playedOnly && act.Type.Value is ActionTypeValue.Stop or ActionTypeValue.Pause or ActionTypeValue.Resume) break;
                    if (act.TargetId != 0) stack.Push(new(act.TargetId, WwiseBankOperations.ActionTargetNamespace(act)));
                    break;
                default:
                    yield return item;
                    var children = WwiseBankOperations.GetChildrenList(item);
                    if (children != null)
                        foreach (uint cid in children) stack.Push(new(cid, WwiseHircNamespace.AudioNode));
                    break;
            }
        }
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
        float? durationSeconds = null,
        bool? isLocalised = null)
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

        WriteWwiseEventExport(eventExport, bankExport, eventId, linkedStreams, durationSeconds, isLocalised);
        return eventExport;
    }

    /// <summary>Update a specific export, even when several exports share a name or event ID.</summary>
    public static void WriteWwiseEventExport(ExportEntry eventExport, ExportEntry bankExport, uint eventId,
        IEnumerable<IEntry> linkedStreams, float? durationSeconds, bool? isLocalised = null)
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
                new ObjectProperty(bankExport?.UIndex ?? 0, "Bank"))
            { Name = "Relationships" });
            props.AddOrReplaceProp(new IntProperty(unchecked((int)eventId), "Id"));

            if (durationSeconds is > 0)
            {
                props.AddOrReplaceProp(new FloatProperty(durationSeconds.Value, "DurationSeconds"));
            }
            else if (eventId == 0 || durationSeconds == 0)
            {
                props.RemoveNamedProperty("DurationSeconds");
            }
        }
        else // LE2
        {
            var references = new ArrayProperty<StructProperty>("References");
            var platProps = new PropertyCollection();
            var relProps = new PropertyCollection
            {
                new ArrayProperty<ObjectProperty>(streamList.Select(x => new ObjectProperty(x.UIndex)), "Streams"),
                new ObjectProperty(bankExport?.UIndex ?? 0, "Bank")
            };
            platProps.Add(new StructProperty("WwiseRelationships", relProps, "Relationships"));
            platProps.Add(new IntProperty(1, "Platform"));
            references.Add(new StructProperty("WwisePlatformRelationships", platProps));
            props.AddOrReplaceProp(references);
        }

        if (isLocalised.HasValue)
        {
            props.AddOrReplaceProp(new BoolProperty(isLocalised.Value, "IsLocalised"));
        }

        eventExport.WritePropertiesAndBinary(props, bin);
    }

    /// <summary>
    /// Returns the preferred parent package for localized dialogue WwiseStreams under <paramref name="bankExport"/>:
    /// uses an existing "&lt;BankParent&gt;.Int" sub-package in LE3 conversation files, otherwise falls back to <paramref name="bankExport"/>'s parent.
    /// </summary>
    public static IEntry FindDialogueStreamParent(IMEPackage package, ExportEntry bankExport)
    {
        var parent = bankExport?.Parent;
        if (package != null && parent != null && package.Game.IsGame3())
        {
            var intPkg = package.FindExport($"{parent.InstancedFullPath}.Int");
            if (intPkg != null && intPkg.ClassName == "Package")
                return intPkg;
        }
        return parent;
    }

    /// <summary>The export name a stream gets: dots and spaces aren't usable in an object path.</summary>
    public static string GetStreamExportName(string streamName, uint sourceId) =>
        string.IsNullOrWhiteSpace(streamName) ? $"WwiseStream_{sourceId}" : streamName.Replace('.', '_').Replace(' ', '_');

    /// <summary>Compare only the prefetched range, even for a multi-minute AFC track.</summary>
    public static WwiseValidationIssue CheckPrefetchStream(uint id, byte[] prefix, long size,
        ExportEntry export, byte[] pending = null)
    {
        WwiseValidationIssue Error(string detail) => new(WwiseValidationSeverity.Error, $"Prefetch 0x{id:X8}: {detail}", id);
        byte[] bytes = pending;
        if (pending == null)
        {
            if (export == null) return null; // external reference
            var stream = export.GetBinaryData<WwiseStream>();
            if (stream.DataSize != size) return Error($"WwiseStream size {stream.DataSize} differs from declared WEM size {size}.");
            if (stream.IsPCCStored) bytes = stream.EmbeddedData;
            else
            {
                string path = stream.GetPathToAFC();
                if (string.IsNullOrEmpty(path))
                    return new(WwiseValidationSeverity.Info, $"Cannot verify prefetch 0x{id:X8} without {stream.Filename}.afc.", id);
                if (stream.DataOffset < 0 || stream.DataOffset + size > new FileInfo(path).Length)
                    return Error("WwiseStream extends outside its AFC.");
                bytes = WwiseAudio.ReadAfc(path, stream.DataOffset, prefix.Length);
            }
        }
        if (pending != null && pending.Length != size) return Error("Pending recording has a different length.");
        return bytes.AsSpan().StartsWith(prefix) ? null : Error("Bank bytes do not match the beginning of the WwiseStream.");
    }

    /// <summary>The IDs of every stream that has a prefetch in one of the package's banks.</summary>
    internal static HashSet<uint> PrefetchedStreamIds(IMEPackage package)
    {
        var ids = new HashSet<uint>();
        if (!IsSupportedGame(package.Game)) return ids;
        foreach (var entry in package.Exports)
            if (entry.ClassName == "WwiseBank" && !entry.IsDefaultObject && ReadCurrentBank(entry) is { } bank)
                ids.UnionWith(WwiseBankOperations.PrefetchIds(bank));
        return ids;
    }

    /// <summary>Returns null for empty banks and the unused v38 banks in LE2.</summary>
    private static ME3Tweaks.Wwiser.WwiseBank ReadCurrentBank(ExportEntry entry)
    {
        var bank = entry.GetBinaryData<WwiseBank>();
        return bank.BnkFile.Length >= 12 && BitConverter.ToUInt32(bank.BnkFile, 8) == 134 ? bank.Bank : null;
    }

    /// <summary>
    /// Throws when a bank other than <paramref name="pairedBank"/> holds a prefetch of this stream, which replacing
    /// the stream would leave out of step.
    /// </summary>
    public static void GuardStandaloneStreamEdit(ExportEntry stream, ExportEntry pairedBank = null)
    {
        if (!IsSupportedGame(stream.Game)) return;
        uint id = unchecked((uint)(stream.GetProperty<IntProperty>("Id")?.Value ?? 0));
        if (id == 0) return;
        byte[] key = BitConverter.GetBytes(id);
        foreach (var entry in stream.FileRef.Exports)
        {
            if (entry == pairedBank || entry.ClassName != "WwiseBank" || entry.IsDefaultObject ||
                entry.DataReadOnly.IndexOf(key) < 0) continue;
            if (WwiseBankOperations.IsPrefetch(ReadCurrentBank(entry), id))
                throw new InvalidOperationException($"Stream 0x{id:X8} also has a prefetch in {entry.ObjectName.Instanced}. " +
                    (pairedBank == null ? "Replace the pair in the Wwise Bank Editor."
                        : "Replacing it here would break that bank. Import the audio as a new stream instead."));
        }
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
        string afcName = null,
        IEntry parentOverride = null, WwiseBankWriteBatch batch = null)
    {
        if (!IsSupportedGame(package.Game))
            throw new NotSupportedException($"WwiseStream creation is only supported for LE2/LE3 (got {package.Game}).");

        byte[] media = PrepareMedia(package.Game, encodedWem);
        string safeName = GetStreamExportName(streamName, sourceId);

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
        if (package.Game == MEGame.LE2 && bankExport != null)
            props.AddOrReplaceProp(new NameProperty(bankExport.ObjectName.Instanced, "BankName"));

        if (!string.IsNullOrWhiteSpace(afcName))
        {
            (afcPath, string cleanAfcName, offset) = AppendMediaToAfc(package, afcName, media, batch);

            props.AddOrReplaceProp(new NameProperty(cleanAfcName, "Filename"));
            if (package.Game == MEGame.LE2 && bankExport == null)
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
            var streamExport = ExportCreator.CreateExport(package, safeName, "WwiseStream", parentOverride ?? bankExport?.Parent, indexed: true);
            streamExport.WritePropertiesAndBinary(props, ws);
            return streamExport;
        }
        catch
        {
            if (batch == null) TruncateAfcRollback(afcPath, offset);
            throw;
        }
    }

    /// <summary>
    /// Replaces the audio payload of an existing WwiseStream export in place (preserving its SourceId),
    /// storing the replacement either in an external AFC beside the package or embedded inside the PCC.
    /// </summary>
    public static void ReplaceWwiseStreamAudio(ExportEntry streamExport, byte[] encodedWem, string afcName = null)
    {
        ArgumentNullException.ThrowIfNull(streamExport);
        GuardStandaloneStreamEdit(streamExport);
        WriteStreamAudio(streamExport, encodedWem, afcName, null);
    }

    internal static void WriteStreamAudio(ExportEntry streamExport, byte[] encodedWem, string afcName, WwiseBankWriteBatch batch)
    {
        var package = streamExport.FileRef;
        if (!IsSupportedGame(package.Game))
            throw new NotSupportedException($"Replacing WwiseStream audio is only supported for LE2/LE3 (got {package.Game}).");

        byte[] media = PrepareMedia(package.Game, encodedWem);
        var props = streamExport.GetProperties();
        var ws = streamExport.GetBinaryData<WwiseStream>();

        string afcPath = null;
        int offset = 0;
        if (!string.IsNullOrWhiteSpace(afcName))
        {
            (afcPath, string cleanAfcName, offset) = AppendMediaToAfc(package, afcName, media, batch);
            props.AddOrReplaceProp(new NameProperty(cleanAfcName, "Filename"));
            ws.Filename = cleanAfcName;
            ws.BulkDataFlags = 0x1;
            ws.DataOffset = offset;
            ws.DataSize = media.Length;
            ws.EmbeddedData = null;
        }
        else
        {
            props.RemoveNamedProperty("Filename");
            ws.Filename = null;
            ws.BulkDataFlags = 0x0;
            ws.EmbeddedData = media;
            ws.DataSize = media.Length;
            ws.DataOffset = 0;
        }

        try
        {
            streamExport.WritePropertiesAndBinary(props, ws);
        }
        catch
        {
            if (batch == null) TruncateAfcRollback(afcPath, offset);
            throw;
        }
    }

    /// <summary>
    /// Applies a <see cref="WwiseBankReIdResult"/> to the package's WwiseBank, paired WwiseEvent exports,
    /// and paired WwiseStream exports so all Unreal Engine exports stay 100% synchronized with the re-ID'd bank.
    /// When <paramref name="reIdedBank"/> has been re-ID'd again since, <paramref name="laterReIds"/> holds those
    /// re-IDs in order, so events and streams can still be found in it.
    /// </summary>
    public static (int EventsUpdated, int StreamsUpdated) ApplyBankReIdToPackage(
        IMEPackage package,
        ExportEntry bankExport,
        ME3Tweaks.Wwiser.WwiseBank reIdedBank,
        WwiseBankReIdResult reIdResult,
        string newBankName = null,
        IReadOnlyDictionary<uint, string> renamedEventNamesByOldId = null,
        IReadOnlyDictionary<uint, string> renamedStreamNamesByOldId = null,
        IReadOnlyList<WwiseBankReIdResult> laterReIds = null)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(bankExport);
        ArgumentNullException.ThrowIfNull(reIdResult);
        laterReIds ??= [];

        // 1. Rename bank export & update its Id property if requested
        if (!string.IsNullOrWhiteSpace(newBankName))
        {
            string cleanBankName = newBankName.Trim();
            if (!bankExport.ObjectName.Instanced.Equals(cleanBankName, StringComparison.Ordinal))
                bankExport.ObjectName = new NameReference(cleanBankName);
        }
        if (bankExport.GetProperty<IntProperty>("Id") != null)
        {
            bankExport.WriteProperty(new IntProperty(unchecked((int)reIdResult.NewBankId), "Id"));
        }

        // 2. Update paired WwiseStream exports (Id property + binary Id + LE2 BankName + optional rename)
        int streamsUpdated = 0;
        var streamByBankId = new Dictionary<uint, ExportEntry>();
        foreach (var exp in package.Exports)
        {
            if (exp.ClassName != "WwiseStream" || exp.IsDefaultObject) continue;
            uint oldId = unchecked((uint)(exp.GetProperty<IntProperty>("Id")?.Value ?? 0));
            if (oldId == 0) continue;

            if (reIdResult.StreamSourceIdMap.TryGetValue(oldId, out uint newId))
            {
                var props = exp.GetProperties();
                props.AddOrReplaceProp(new IntProperty(unchecked((int)newId), "Id"));
                if (package.Game == MEGame.LE2 && !string.IsNullOrWhiteSpace(newBankName) && props.ContainsNamedProp("BankName"))
                {
                    props.AddOrReplaceProp(new NameProperty(newBankName.Trim(), "BankName"));
                }
                var ws = exp.GetBinaryData<WwiseStream>();
                ws.Id = unchecked((int)newId);
                exp.WritePropertiesAndBinary(props, ws);

                if (renamedStreamNamesByOldId != null &&
                    renamedStreamNamesByOldId.TryGetValue(oldId, out string newStreamName) &&
                    !string.IsNullOrWhiteSpace(newStreamName))
                {
                    exp.ObjectName = new NameReference(newStreamName.Trim());
                }

                streamByBankId.TryAdd(WwiseBankReIdResult.MapStreamSourceId(newId, laterReIds), exp);
                streamsUpdated++;
            }
            else
            {
                streamByBankId.TryAdd(WwiseBankReIdResult.MapStreamSourceId(oldId, laterReIds), exp);
            }
        }

        // 3. Update paired WwiseEvent exports (Id property + binary WwiseEventID + Relationships/Links + optional rename)
        int eventsUpdated = 0;
        foreach (var exp in package.Exports)
        {
            if (exp.ClassName != "WwiseEvent" || exp.IsDefaultObject) continue;

            uint matchedOldId = GetEventId(exp);
            if (matchedOldId == 0 || !reIdResult.HircIdMap.TryGetValue(matchedOldId, out uint newEventId))
                continue;

            // Only touch WwiseEvents linked to this bank (or with no bank link yet) so unrelated banks aren't affected
            var existingBankRef = GetLinkedBankExport(exp);
            if (existingBankRef != null && existingBankRef != bankExport)
                continue;

            if (renamedEventNamesByOldId != null &&
                renamedEventNamesByOldId.TryGetValue(matchedOldId, out string newEvName) &&
                !string.IsNullOrWhiteSpace(newEvName))
            {
                exp.ObjectName = new NameReference(newEvName.Trim());
            }

            uint bankEventId = WwiseBankReIdResult.MapHircId(newEventId, laterReIds);
            var streamIds = reIdedBank != null ? CollectReachableStreamIds(reIdedBank, bankEventId) : [];
            var linkedStreams = streamIds.Where(streamByBankId.ContainsKey).Select(id => streamByBankId[id]).ToList();
            float? dur = reIdedBank != null ? EstimateEventDurationSeconds(reIdedBank, bankEventId, streamByBankId) : null;
            WriteWwiseEventExport(exp, bankExport, newEventId, linkedStreams, dur);
            eventsUpdated++;
        }

        return (eventsUpdated, streamsUpdated);
    }

    public static ExportEntry GetLinkedBankExport(ExportEntry eventExport)
    {
        var pkg = eventExport.FileRef;
        if (pkg.Game.IsGame3())
        {
            var rel = eventExport.GetProperty<StructProperty>("Relationships");
            var bankProp = rel?.GetProp<ObjectProperty>("Bank");
            return bankProp != null && bankProp.Value > 0 ? pkg.GetUExport(bankProp.Value) : null;
        }
        else if (pkg.Game.IsGame2())
        {
            var refs = eventExport.GetProperty<ArrayProperty<StructProperty>>("References");
            var firstRel = refs?.FirstOrDefault()?.GetProp<StructProperty>("Relationships");
            var bankProp = firstRel?.GetProp<ObjectProperty>("Bank");
            return bankProp != null && bankProp.Value > 0 ? pkg.GetUExport(bankProp.Value) : null;
        }
        return null;
    }

    internal static List<IEntry> GetLinkedStreams(ExportEntry eventExport)
    {
        var package = eventExport.FileRef;
        var links = package.Game.IsGame3()
            ? eventExport.GetBinaryData<WwiseEvent>().Links.SelectMany(l => l.WwiseStreams)
            : (eventExport.GetProperty<ArrayProperty<StructProperty>>("References") ?? Enumerable.Empty<StructProperty>())
                .SelectMany(r => r.GetProp<StructProperty>("Relationships")?.GetProp<ArrayProperty<ObjectProperty>>("Streams")
                    ?? Enumerable.Empty<ObjectProperty>()).Select(link => link.Value);
        return links.Select(package.GetEntry).Where(e => e != null).ToList();
    }

    private static (string AfcPath, string CleanAfcName, int Offset) AppendMediaToAfc(IMEPackage package, string afcName, byte[] media, WwiseBankWriteBatch batch)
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
        string afcPath = Path.Combine(afcDir, cleanAfcName + ".afc");

        bool exists = File.Exists(afcPath);
        if (!exists)
        {
            // A new AFC named like an existing one would hide that AFC's recordings from every stream that
            // still points into it, so start from a full copy, as WwiseAudio.ReplaceStream does.
            string shared = WwiseStream.FindAfc(package, cleanAfcName);
            if (!string.IsNullOrEmpty(shared))
                WwiseAudio.CopySharedAfc(shared, afcPath, media.Length);
        }

        int offset;
        using (var fs = new FileStream(afcPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read))
        {
            if (fs.Length + media.Length > int.MaxValue)
                throw new IOException("WwiseStream AFC offsets are limited to 2 GB.");
            offset = (int)fs.Length;
            fs.Position = offset;
            try
            {
                fs.Write(media);
                fs.Flush();
            }
            catch
            {
                fs.SetLength(offset);
                if (!exists) batch?.RecordAppend(afcPath, false, offset, 0);
                throw;
            }
            batch?.RecordAppend(afcPath, exists, offset, media.Length);
        }
        return (afcPath, cleanAfcName, offset);
    }

    private static void TruncateAfcRollback(string afcPath, int offset)
    {
        if (afcPath != null && File.Exists(afcPath))
        {
            using var fs = new FileStream(afcPath, FileMode.Open, FileAccess.Write, FileShare.Read);
            fs.SetLength(offset);
        }
    }

    /// <summary>
    /// Updates stream references and durations on all existing WwiseEvent exports in the package linked to this bank.
    /// Returns the number of WwiseEvent exports updated.
    /// </summary>
    /// <param name="affectedStreamIds">When given, only updates the bank's own events that play one of these streams,
    /// and keeps their existing links. Shipping events often link streams that the bank doesn't lead to.</param>
    public static int SyncExistingEventExportsForBank(IMEPackage package, ExportEntry bankExport, ME3Tweaks.Wwiser.WwiseBank bank,
        ISet<uint> affectedStreamIds = null)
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

            var streamIds = CollectReachableStreamIds(bank, ev.Id, playedOnly: affectedStreamIds != null);
            if (affectedStreamIds != null)
            {
                streamIds.IntersectWith(affectedStreamIds);
                if (streamIds.Count == 0) continue;
            }
            var streamExports = streamIds.Where(streamById.ContainsKey).Select(id => streamById[id]).ToList<IEntry>();

            // Estimate max duration from embedded or linked stream media
            float? maxDurationSec = EstimateEventDurationSeconds(bank, ev.Id, streamById);

            foreach (var evExp in eventExports)
            {
                var links = streamExports;
                if (affectedStreamIds != null)
                {
                    if (GetLinkedBankExport(evExp) != bankExport) continue;
                    links = GetLinkedStreams(evExp);
                    // LE2 events have no duration to update.
                    if (package.Game == MEGame.LE2 && streamExports.All(links.Contains)) continue;
                    links.AddRange(streamExports); // Duplicates are dropped when written.
                }
                WriteWwiseEventExport(evExp, bankExport, ev.Id, links, maxDurationSec);
                updated++;
            }
        }
        return updated;
    }

    /// <summary>
    /// The length of the longest audio an event plays, 0 if a Sound loops forever, or null if unknown.
    /// Nearly all shipping events that play an endless loop have no duration.
    /// </summary>
    public static float? EstimateEventDurationSeconds(ME3Tweaks.Wwiser.WwiseBank bank, uint eventId, IReadOnlyDictionary<uint, ExportEntry> streamById = null)
    {
        if (bank?.HIRC == null) return null;
        var embeddedById = bank.EmbeddedFiles.GroupBy(f => f.Id).ToDictionary(g => g.Key, g => g.First().Data);
        double maxSec = 0;

        foreach (var item in ReachableAudioNodes(bank, eventId, playedOnly: true))
        {
            if (item is ME3Tweaks.Wwiser.Model.Hierarchy.Sound sound && WwiseBankOperations.IsLoopingIndefinitely(sound)) return 0;
            if (item is MusicSegment seg && seg.Duration > 0)
                maxSec = Math.Max(maxSec, seg.Duration / 1000.0);

            foreach (var src in WwiseBankOperations.GetMediaSources(item))
            {
                uint sid = src.MediaInformation.SourceId;
                if (sid == 0 || WwiseBankOperations.IsSourcePlugin(src)) continue;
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
