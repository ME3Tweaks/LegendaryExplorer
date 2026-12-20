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
using EObjectFlags = LegendaryExplorerCore.Unreal.UnrealFlags.EObjectFlags;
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

    // ForcedExport follows the outer package. These are separate UObject flags used by the cooked games.
    internal static ExportEntry CreateAudioExport(IMEPackage package, string name, string className, IEntry parent,
        bool localised, bool indexed = false)
    {
        var export = ExportCreator.CreateExport(package, name, className, parent, indexed: indexed);
        if (!IsSupportedGame(package.Game)) return export;

        export.ObjectFlags |= EObjectFlags.Public;
        if (localised) export.ObjectFlags |= EObjectFlags.LocalizedResource;
        if (className == "WwiseEvent" || (className == "WwiseBank" && package.Game.IsGame3()))
            export.ObjectFlags |= EObjectFlags.Standalone;
        return export;
    }

    /// <summary>
    /// Checks that WEM bytes are a complete recording in the package's media format and returns them ready to store.
    /// </summary>
    public static byte[] PrepareMedia(MEGame game, byte[] encodedWem) =>
        WwiseMedia.PrepareReplacement(MediaGame(game), encodedWem, out _);

    /// <summary>
    /// Creates a brand new empty LE2/LE3 v134 WwiseBank export inside the package, linked to SFXWwise_Init.Init.
    /// </summary>
    public static ExportEntry CreateNewBankExport(IMEPackage package, string bankName, string parentPackageName = null, bool dialogue = false)
    {
        var bank = WwiseBankFactory.CreateEmptyBank(bankName);
        if (dialogue) WwiseDialogueRoute.ConfigureEmptyBank(bank);
        return CreateBankExport(package, bankName, parentPackageName, dialogue, bank);
    }

    public static ExportEntry CreateDialogueBankExport(IMEPackage package, WwiseDialogueBankSetup setup, ME3Tweaks.Wwiser.WwiseBank bank)
    {
        if (setup.Game != MediaGame(package.Game) || bank.BKHD.SoundBankId != WwiseHelper.GetId(setup.Name))
            throw new ArgumentException("The prepared dialogue bank does not match this package or bank name.");
        return CreateBankExport(package, setup.Name, null, true, bank, setup.MixerLabels(bank));
    }

    private static ExportEntry CreateBankExport(IMEPackage package, string bankName, string parentPackageName,
        bool dialogue, ME3Tweaks.Wwiser.WwiseBank wwiserBank, IReadOnlyDictionary<WwiseHircKey, string> labels = null)
    {
        if (!IsSupportedGame(package.Game))
            throw new NotSupportedException($"Creating WwiseBank exports is only supported for LE2/LE3 (got {package.Game}).");
        if (string.IsNullOrWhiteSpace(bankName))
            throw new ArgumentException("Bank name cannot be empty.", nameof(bankName));

        string containerName = string.IsNullOrWhiteSpace(parentPackageName) ? bankName : parentPackageName;
        if (dialogue)
        {
            if (bankName.IndexOfAny([',', '.', '/', '\\', ':']) >= 0 || bankName.Any(char.IsWhiteSpace))
                throw new ArgumentException("Use a dialogue bank name without spaces, commas or path separators.");
            containerName = bankName + (package.Game.IsGame3() ? "_D" : "_S");
        }
        IEntry parent = package.FindEntry(containerName) ?? ExportCreator.CreatePackageExport(package, containerName);

        if (dialogue && (parent is not ExportEntry || parent.ClassName != "Package"))
            throw new InvalidOperationException($"{containerName} must be a local package.");
        if (dialogue && package.Game.IsGame3())
            parent = ExportCreator.CreatePackageExport(package, "Audio", parent);
        if (dialogue && package.FindEntry($"{parent.InstancedFullPath}.{bankName}") != null)
            throw new InvalidOperationException("A bank with this name already exists.");
        var bankExport = CreateAudioExport(package, bankName, "WwiseBank", parent, dialogue);

        var props = new PropertyCollection
        {
            new ObjectProperty(GetOrCreateInitBankReference(package), "Parent"),
            new IntProperty(unchecked((int)wwiserBank.BKHD.SoundBankId), "Id")
        };

        if (dialogue) props.Add(new BoolProperty(true, "IsLocalised"));
        if (labels != null) WwiseNodeLabels.Set(props, labels);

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
        return StreamIds(ReachableAudioNodes(IndexItems(bank), eventId, playedOnly));
    }

    private static HashSet<uint> StreamIds(IEnumerable<HircItem> nodes)
    {
        var streamIds = new HashSet<uint>();
        foreach (var item in nodes)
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
    private static Dictionary<WwiseHircKey, HircItem> IndexItems(ME3Tweaks.Wwiser.WwiseBank bank)
    {
        if (bank?.HIRC == null) return [];
        var items = new Dictionary<WwiseHircKey, HircItem>();
        foreach (var container in bank.HIRC.Items)
            items.TryAdd(WwiseBankOperations.GetHircKey(container), container.Item);
        return items;
    }

    private static IEnumerable<HircItem> ReachableAudioNodes(Dictionary<WwiseHircKey, HircItem> items, uint eventId, bool playedOnly)
    {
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

        var eventExport = ResolveEventExport(package, bankExport, eventName, eventId)
                          ?? CreateAudioExport(package, eventName, "WwiseEvent", bankExport?.Parent, isLocalised == true);

        WriteWwiseEventExport(eventExport, bankExport, eventId, linkedStreams, durationSeconds, isLocalised);
        return eventExport;
    }

    /// <summary>Resolve a pairing without creating it. A matching ID in another bank is never a fallback.</summary>
    public static ExportEntry ResolveEventExport(IMEPackage package, ExportEntry bank, string name, uint id)
    {
        string path = bank?.Parent is { } parent ? $"{parent.InstancedFullPath}.{name}" : name;
        var target = package.FindExport(path);
        if (target != null && (target.ClassName != "WwiseEvent" || target.IsDefaultObject))
            throw new InvalidOperationException($"{path} already exists as a {target.ClassName}. Choose another event name.");
        if (target == null)
        {
            var matches = FindWwiseEventExports(package, id);
            target = matches.FirstOrDefault(e => CanPairEvent(e, bank, allowUnpaired: false))
                     ?? matches.FirstOrDefault(e => CanPairEvent(e, bank)) ?? matches.FirstOrDefault();
        }
        if (target != null && !CanPairEvent(target, bank))
            throw new InvalidOperationException($"WwiseEvent '{target.InstancedFullPath}' already belongs to another bank. Choose a different event name or ID.");
        return target;
    }

    /// <summary>Imported banks (negative indices) and every LE2 platform relationship count as owners.</summary>
    public static bool CanPairEvent(ExportEntry entry, ExportEntry bank, bool allowUnpaired = true)
    {
        if (bank != null && bank.FileRef != entry.FileRef) return false;
        int? owner = GetEventBankIndex(entry);
        return owner == 0 ? allowUnpaired : bank != null && owner == bank.UIndex;
    }

    /// <summary>Zero means unpaired. A null result means different platforms name different banks.</summary>
    public static int? GetEventBankIndex(ExportEntry entry)
    {
        int owner = 0;
        foreach (int index in LinkedBankIndices(entry))
        {
            if (index == 0) continue;
            if (owner != 0 && index != owner) return null;
            owner = index;
        }
        return owner;
    }

    private static IEnumerable<int> LinkedBankIndices(ExportEntry entry)
    {
        if (entry.Game.IsGame3())
            yield return entry.GetProperty<StructProperty>("Relationships")?.GetProp<ObjectProperty>("Bank")?.Value ?? 0;
        else if (entry.GetProperty<ArrayProperty<StructProperty>>("References") is { } references)
            foreach (var reference in references)
                yield return reference.GetProp<StructProperty>("Relationships")?.GetProp<ObjectProperty>("Bank")?.Value ?? 0;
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
            if (isLocalised.Value) eventExport.ObjectFlags |= EObjectFlags.LocalizedResource;
            else eventExport.ObjectFlags &= ~EObjectFlags.LocalizedResource;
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

    /// <summary>Create the LE3 language package only when applying the pending changes.</summary>
    public static IEntry GetOrCreateDialogueStreamParent(ExportEntry bank)
    {
        if (!bank.Game.IsGame3()) return bank.Parent;
        var package = bank.FileRef;
        if (bank.Parent == null) throw new InvalidOperationException("The dialogue bank needs a parent package.");
        var entry = package.FindEntry($"{bank.Parent.InstancedFullPath}.Int");
        if (entry != null && (entry is not ExportEntry || entry.ClassName != "Package"))
            throw new InvalidOperationException($"Cannot create the language package at {entry.InstancedFullPath}.");
        return entry ?? ExportCreator.CreatePackageExport(package, "Int", bank.Parent);
    }

    private static bool IsDialogueEvent(ExportEntry export) =>
        export.ObjectNameString.StartsWith("VO_", StringComparison.OrdinalIgnoreCase) &&
        (export.ObjectNameString.EndsWith("_m_Play", StringComparison.OrdinalIgnoreCase) ||
         export.ObjectNameString.EndsWith("_f_Play", StringComparison.OrdinalIgnoreCase));

    /// <summary>Extend VO relationship arrays in place. Duration stays specific to the Event's own Play target.</summary>
    public static void SyncDialogueStreams(ExportEntry bank, ME3Tweaks.Wwiser.WwiseBank draft, ISet<ExportEntry> added)
    {
        // Add Dialogue can also turn an ordinary bank into a localized one.
        bank.ObjectFlags |= EObjectFlags.LocalizedResource;
        bank.WriteProperty(new BoolProperty(true, "IsLocalised"));
        var package = bank.FileRef;
        var events = draft.HIRC.Items.Where(i => i.Item is Event).Select(i => i.Item.Id).ToHashSet();
        var ids = StreamIds(draft.HIRC.Items.Select(i => i.Item));
        var parent = FindDialogueStreamParent(package, bank);
        var streams = package.Exports.Where(e => e.ClassName == "WwiseStream" && !e.IsDefaultObject)
            .Select(e => (Export: e, Id: unchecked((uint)(e.GetProperty<IntProperty>("Id")?.Value ?? 0))))
            .Where(s => ids.Contains(s.Id)).GroupBy(s => s.Id)
            .Select(g => g.FirstOrDefault(s => s.Export.Parent == parent).Export ?? (g.Count() == 1 ? g.First().Export : null))
            .Where(e => e != null).Select(e => e.UIndex).ToList();

        var voiceEvents = package.Exports.Where(e => e.ClassName == "WwiseEvent" && !e.IsDefaultObject &&
            IsDialogueEvent(e) && CanPairEvent(e, bank, allowUnpaired: false) && events.Contains(GetEventId(e))).ToList();
        // Preserve the original order on existing Events and give each new Event the same complete list.
        var example = voiceEvents.FirstOrDefault(e => !added.Contains(e));
        if (example != null)
            streams = GetLinkedStreams(example).Select(e => e.UIndex).Intersect(streams).Union(streams).ToList();

        foreach (var ev in voiceEvents)
        {
            if (added.Contains(ev))
            {
                WriteWwiseEventExport(ev, bank, GetEventId(ev), streams.Select(package.GetEntry), null);
            }
            else if (package.Game.IsGame3())
            {
                var binary = ev.GetBinaryData<WwiseEvent>();
                var links = binary.Links[0].WwiseStreams;
                var additions = streams.Except(links).ToList();
                if (additions.Count == 0) continue;
                links.AddRange(additions);
                ev.WriteBinary(binary);
            }
            else
            {
                var refs = ev.GetProperty<ArrayProperty<StructProperty>>("References");
                bool changed = false;
                foreach (var reference in refs)
                {
                    var rel = reference.GetProp<StructProperty>("Relationships");
                    if (rel?.GetProp<ObjectProperty>("Bank")?.Value != bank.UIndex ||
                        reference.GetProp<IntProperty>("Platform")?.Value != 1) continue;
                    var links = rel.GetProp<ArrayProperty<ObjectProperty>>("Streams");
                    if (links == null)
                    {
                        links = new ArrayProperty<ObjectProperty>("Streams");
                        rel.Properties.Add(links);
                    }
                    foreach (int index in streams.Except(links.Select(s => s.Value)).ToList())
                    {
                        links.Add(new ObjectProperty(index));
                        changed = true;
                    }
                }
                if (changed) ev.WriteProperty(refs);
            }
        }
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
        IEntry parentOverride = null, WwiseBankWriteBatch batch = null) =>
        CreateWwiseStreamExport(package, bankExport, streamName, sourceId, encodedWem,
            bankExport?.GetProperty<BoolProperty>("IsLocalised")?.Value == true, afcName, parentOverride, batch);

    /// <summary>Specify localization per stream when adding dialogue to an existing bank or mixing VO and SFX.</summary>
    public static ExportEntry CreateWwiseStreamExport(IMEPackage package, ExportEntry bankExport, string streamName,
        uint sourceId, byte[] encodedWem, bool isLocalised, string afcName = null,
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
            var streamExport = CreateAudioExport(package, safeName, "WwiseStream", parentOverride ?? bankExport?.Parent, isLocalised, indexed: true);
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
            if (!CanPairEvent(exp, bankExport)) continue;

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
        return eventExport.FileRef.GetEntry(GetEventBankIndex(eventExport) ?? 0) as ExportEntry;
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

    private sealed class EventAudio(Dictionary<WwiseHircKey, HircItem> items, uint id)
    {
        public readonly HashSet<uint> Streams = StreamIds(ReachableAudioNodes(items, id, playedOnly: false));
        public readonly List<HircItem> Played = ReachableAudioNodes(items, id, playedOnly: true).ToList();
        public HashSet<uint> PlayedStreams => StreamIds(Played);
        public HashSet<uint> Embedded => Played.SelectMany(WwiseBankOperations.GetMediaSources)
            .Where(s => !WwiseBankOperations.IsSourcePlugin(s) && s.StreamType.Value == StreamType.StreamTypeInner.DataBnk)
            .Select(s => s.MediaInformation.SourceId).ToHashSet();
        public bool Loops => Played.OfType<ME3Tweaks.Wwiser.Model.Hierarchy.Sound>().Any(WwiseBankOperations.IsLoopingIndefinitely);
        public double SegmentDuration => Played.OfType<MusicSegment>().Select(s => s.Duration).DefaultIfEmpty().Max();
    }

    /// <summary>Reconcile changed audio without claiming unpaired events or dropping unrelated shipping links.</summary>
    public static void SyncChangedEventAudio(ExportEntry bank, ME3Tweaks.Wwiser.WwiseBank before,
        ME3Tweaks.Wwiser.WwiseBank after, ISet<uint> writtenStreams)
    {
        var oldItems = IndexItems(before);
        var newItems = IndexItems(after);
        var oldMedia = before.EmbeddedFiles.GroupBy(f => f.Id).ToDictionary(g => g.Key, g => g.First().Data);
        var media = after.EmbeddedFiles.ToDictionary(f => f.Id, f => f.Data);
        var changedMedia = media.Where(f => !oldMedia.TryGetValue(f.Key, out var data) ||
            !f.Value.AsSpan().SequenceEqual(data)).Select(f => f.Key).ToHashSet();
        changedMedia.UnionWith(oldMedia.Keys.Except(media.Keys));
        var package = bank.FileRef;
        var streams = package.Exports.Where(e => e.ClassName == "WwiseStream" && !e.IsDefaultObject)
            .GroupBy(StreamId).ToDictionary(g => g.Key, g => g.First());
        static uint StreamId(ExportEntry e) => unchecked((uint)(e.GetProperty<IntProperty>("Id")?.Value ?? 0));

        foreach (var group in package.Exports.Where(e => e.ClassName == "WwiseEvent" && !e.IsDefaultObject &&
                     CanPairEvent(e, bank, allowUnpaired: false)).GroupBy(GetEventId))
        {
            uint id = group.Key;
            if (id == 0 || !newItems.ContainsKey(new(id, WwiseHircNamespace.Event))) continue;
            var old = new EventAudio(oldItems, id);
            var current = new EventAudio(newItems, id);
            var played = current.PlayedStreams;
            var embedded = current.Embedded;
            if (old.Streams.SetEquals(current.Streams) && old.PlayedStreams.SetEquals(played) &&
                old.Embedded.SetEquals(embedded) && old.Loops == current.Loops &&
                old.SegmentDuration == current.SegmentDuration && !played.Overlaps(writtenStreams) &&
                !embedded.Overlaps(changedMedia)) continue;

            float? duration = package.Game.IsGame3() ? EstimateDuration(current.Played, media, streams) : null;
            if (played.Count == 0 && embedded.Count == 0 && current.SegmentDuration == 0)
                duration = 0;
            foreach (var export in group)
            {
                var links = GetLinkedStreams(export);
                var linkedIds = links.OfType<ExportEntry>().Select(StreamId).ToHashSet();
                // Stop-only exports can intentionally have no stream links. Preserve that convention.
                var required = linkedIds.Overlaps(old.Streams) ? current.Streams : played;
                links.RemoveAll(e => e is ExportEntry stream && old.Streams.Contains(StreamId(stream)) &&
                    !current.Streams.Contains(StreamId(stream)));
                foreach (uint sid in required)
                    if (!linkedIds.Contains(sid) && streams.TryGetValue(sid, out var stream)) links.Add(stream);
                WriteWwiseEventExport(export, bank, id, links, duration);
            }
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
            var eventExports = FindWwiseEventExports(package, ev.Id)
                .Where(e => CanPairEvent(e, bankExport, allowUnpaired: affectedStreamIds == null)).ToList();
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
                if (affectedStreamIds != null || IsDialogueEvent(evExp))
                {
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
        return EstimateDuration(ReachableAudioNodes(IndexItems(bank), eventId, playedOnly: true), embeddedById, streamById);
    }

    private static float? EstimateDuration(IEnumerable<HircItem> played, Dictionary<uint, byte[]> embeddedById,
        IReadOnlyDictionary<uint, ExportEntry> streamById)
    {
        double maxSec = 0;

        foreach (var item in played)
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
