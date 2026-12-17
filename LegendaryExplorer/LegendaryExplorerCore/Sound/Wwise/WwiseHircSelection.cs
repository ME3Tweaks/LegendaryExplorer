using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BinarySerialization;
using ME3Tweaks.Wwiser;
using ME3Tweaks.Wwiser.Model;
using ME3Tweaks.Wwiser.Model.Hierarchy;
using ME3Tweaks.Wwiser.Model.Hierarchy.Enums;
using Action = ME3Tweaks.Wwiser.Model.Hierarchy.Action;

namespace LegendaryExplorerCore.Sound.Wwise;

/// <summary>
/// A detached, reusable copy of selected HIRC objects in bank order. Only the source keys are
/// needed for the rest of the bank, so its package does not have to stay open. Prefetched sources
/// keep their part of the recording, because a bank is invalid without it.
/// </summary>
public sealed class WwiseHircSelection
{
    private readonly byte[] hierarchy;
    private readonly BankSerializationContext context;
    private readonly uint bankId;
    private readonly WwiseBankOperations.HircRegistry sourceNamespaces;
    private readonly Dictionary<uint, byte[]> prefetches;

    public int Count { get; }

    public WwiseHircSelection(WwiseBank source, IEnumerable<WwiseHircKey> keys)
    {
        var selected = keys.ToHashSet();
        var items = source.HIRC?.Items ?? [];
        var chunk = new HierarchyChunk { Items = items.Where(i => selected.Contains(WwiseBankOperations.GetHircKey(i))).ToList() };
        Count = chunk.Items.Count;
        if (Count == 0 || Count != selected.Count)
            throw new ArgumentException("Select existing HIRC objects to copy.", nameof(keys));

        sourceNamespaces = new WwiseBankOperations.HircRegistry(items);
        context = BankSerializationContext.FromBank(source);
        bankId = source.BKHD.SoundBankId;
        var prefetchIds = PrefetchSources(chunk.Items).Select(s => s.MediaInformation.SourceId).ToHashSet();
        prefetches = source.EmbeddedFiles.Where(f => prefetchIds.Contains(f.Id)).DistinctBy(f => f.Id)
            .ToDictionary(f => f.Id, f => f.Data);
        using var stream = new MemoryStream();
        new BinarySerializer().Serialize(stream, chunk, context);
        hierarchy = stream.ToArray();
    }

    private static IEnumerable<BankSourceData> PrefetchSources(IEnumerable<HircItemContainer> items) =>
        items.SelectMany(i => WwiseBankOperations.GetMediaSources(i.Item)).Where(s => !WwiseBankOperations.IsSourcePlugin(s) &&
            s.StreamType.Value == StreamType.StreamTypeInner.PrefetchStreaming);

    /// <summary>Appends fresh copies and returns their new keys indexed by the originals.</summary>
    public IReadOnlyDictionary<WwiseHircKey, WwiseHircKey> Paste(WwiseBank destination, IEnumerable<uint> reservedIds = null)
    {
        if (BankSerializationContext.FromBank(destination) != context)
            throw new InvalidOperationException("The copied nodes and destination bank use different Wwise formats.");

        using var stream = new MemoryStream(hierarchy, writable: false);
        var items = new BinarySerializer().Deserialize<HierarchyChunk>(stream, context).Items;
        var used = sourceNamespaces.Ids.ToHashSet();
        used.UnionWith(destination.HIRC?.Items.Select(i => i.Item.Id) ?? []);
        used.UnionWith(destination.EmbeddedFiles.Select(f => f.Id));
        used.UnionWith(prefetches.Keys);
        if (reservedIds != null) used.UnionWith(reservedIds);
        var copies = items.Select(WwiseBankOperations.GetHircKey).ToDictionary(key => key,
            key => key with { Id = WwiseBankFactory.GenerateUniqueId(used) });

        // Only source-local links reach this callback. Disconnect those outside the selection.
        uint? Resolve(WwiseHircKey key) => copies.TryGetValue(key, out var copy) ? copy.Id : null;

        foreach (var container in items)
        {
            var item = container.Item;
            item.Id = copies[WwiseBankOperations.GetHircKey(container)].Id;
            WwiseBankOperations.RewriteReferences(item, sourceNamespaces, Resolve);
            if (item is Action { BankData: { } data } && data.BankId == bankId)
                data.BankId = destination.BKHD.SoundBankId;
        }

        foreach (var sources in PrefetchSources(items).GroupBy(s => s.MediaInformation.SourceId).ToList())
        {
            uint id = sources.Key;
            var type = StreamType.StreamTypeInner.PrefetchStreaming;
            var media = destination.EmbeddedFiles.FirstOrDefault(f => f.Id == id);
            if (media == null)
            {
                if (!prefetches.TryGetValue(id, out byte[] prefix)) continue;
                media = new EmbeddedFile { Id = id, Data = prefix };
                destination.EmbeddedFiles.Add(media);
            }
            else if (!WwiseBankOperations.IsPrefetch(destination, id) && !WwiseMedia.IsPreload(media.Data))
                type = StreamType.StreamTypeInner.DataBnk; // The whole recording is already here.
            foreach (var source in sources)
            {
                source.StreamType.Value = type;
                source.MediaInformation.InMemoryMediaSize = (uint)media.Data.Length;
            }
        }

        destination.HIRC ??= new HierarchyChunk { Items = [] };
        destination.HIRC.Items.AddRange(items);
        return copies;
    }
}
