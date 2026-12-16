using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BinarySerialization;
using ME3Tweaks.Wwiser;
using ME3Tweaks.Wwiser.Model;
using Action = ME3Tweaks.Wwiser.Model.Hierarchy.Action;

namespace LegendaryExplorerCore.Sound.Wwise;

/// <summary>
/// A detached, reusable copy of selected HIRC objects in bank order. Only the source keys are
/// needed for the rest of the bank, so neither its media nor its package have to stay open.
/// </summary>
public sealed class WwiseHircSelection
{
    private readonly byte[] hierarchy;
    private readonly BankSerializationContext context;
    private readonly uint bankId;
    private readonly ILookup<uint, WwiseHircNamespace> sourceNamespaces;

    public int Count { get; }

    public WwiseHircSelection(WwiseBank source, IEnumerable<WwiseHircKey> keys)
    {
        var selected = keys.ToHashSet();
        var items = source.HIRC?.Items ?? [];
        var chunk = new HierarchyChunk { Items = items.Where(i => selected.Contains(WwiseBankOperations.GetHircKey(i))).ToList() };
        Count = chunk.Items.Count;
        if (Count == 0 || Count != selected.Count)
            throw new ArgumentException("Select existing HIRC objects to copy.", nameof(keys));

        sourceNamespaces = WwiseBankOperations.IndexHircNamespaces(items);
        context = BankSerializationContext.FromBank(source);
        bankId = source.BKHD.SoundBankId;
        using var stream = new MemoryStream();
        new BinarySerializer().Serialize(stream, chunk, context);
        hierarchy = stream.ToArray();
    }

    /// <summary>Appends fresh copies and returns their new keys indexed by the originals.</summary>
    public IReadOnlyDictionary<WwiseHircKey, WwiseHircKey> Paste(WwiseBank destination, IEnumerable<uint> reservedIds = null)
    {
        if (BankSerializationContext.FromBank(destination) != context)
            throw new InvalidOperationException("The copied nodes and destination bank use different Wwise formats.");

        using var stream = new MemoryStream(hierarchy, writable: false);
        var items = new BinarySerializer().Deserialize<HierarchyChunk>(stream, context).Items;
        var used = sourceNamespaces.Select(group => group.Key).ToHashSet();
        used.UnionWith(destination.HIRC?.Items.Select(i => i.Item.Id) ?? []);
        used.UnionWith(destination.EmbeddedFiles.Select(f => f.Id));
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

        destination.HIRC ??= new HierarchyChunk { Items = [] };
        destination.HIRC.Items.AddRange(items);
        return copies;
    }
}
