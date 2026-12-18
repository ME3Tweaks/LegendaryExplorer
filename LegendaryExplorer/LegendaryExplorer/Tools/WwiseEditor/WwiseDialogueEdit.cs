using System;
using System.Collections.Generic;
using System.Linq;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Sound.Wwise;
using ME3Tweaks.Wwiser;
using ME3Tweaks.Wwiser.Model.Hierarchy;
using ME3Tweaks.Wwiser.Model.Hierarchy.Enums;

namespace LegendaryExplorer.Tools.WwiseEditor;

public enum DialogueTakes { Shared, Both, Male, Female }

internal static class DialogueTakeExtensions
{
    internal static string Sexes(this DialogueTakes takes) => takes switch
    {
        DialogueTakes.Male => "m",
        DialogueTakes.Female => "f",
        DialogueTakes.Both or DialogueTakes.Shared => "mf",
        _ => throw new ArgumentOutOfRangeException(nameof(takes))
    };
}

/// <summary>Prepare both paths before touching the draft. One undo step owns the HIRC and package edits.</summary>
internal sealed class WwiseDialogueEdit
{
    public PendingPackageChange Change { get; }
    private readonly List<Path> paths = [];
    private readonly HashSet<uint> used;
    private readonly int tlk;
    private readonly uint bus;
    private readonly System.Action<WwiseBank, ME3Tweaks.Wwiser.Model.ParameterNode.NodeBaseParameters> applyEffect;
    private sealed record Path(char Sex, WwiseDialogueRoute Route, WwiseBank Donor, uint Template, uint Source, uint Size, float? Gain);

    public WwiseDialogueEdit(WwiseBank draft, WwiseExportIndex exports, MEGame game, string bankName,
        int tlk, string npcTag, bool ambient, DialogueTakes takes, byte[] male, byte[] female,
        string afc, float? volume = null, uint bus = 0, uint maleTemplate = 0, uint femaleTemplate = 0,
        WwiseDialogueEffect effect = null)
    {
        if (draft.BKHD.BankGeneratorVersion != 134 || tlk <= 0)
            throw new ArgumentException("Dialogue requires a v134 bank and a positive TLK ID.");
        if (npcTag == null && takes == DialogueTakes.Shared)
            throw new ArgumentException("Select separate Shepard takes or a single sex.");
        if (npcTag?.ToLowerInvariant() is "player_m" or "player_f" or "player")
            throw new ArgumentException("Select Shepard for player dialogue.");
        if (effect != null && !effect.IsSupportedBy(game))
            throw new ArgumentException($"{game} does not support all plugins in {effect.Name}.");
        this.tlk = tlk;
        this.bus = bus;
        if (volume.HasValue && !float.IsFinite(volume.Value)) throw new ArgumentOutOfRangeException(nameof(volume));
        used = WwiseBankOperations.ReservedDialogueIds(draft);
        used.UnionWith(exports.StreamIds);
        used.UnionWith(exports.EventIds);
        var existing = (draft.HIRC?.Items ?? []).Select(c => c.Item).OfType<ActorMixer>().Select(a => a.Id).ToHashSet();
        var streams = new List<PendingWwiseStream>();
        var events = new List<PendingWwiseEvent>();
        foreach (char sex in takes.Sexes())
        {
            string name = $"VO_{tlk}_{sex}_Play";
            uint id = WwiseHelper.GetId(name);
            if (exports.EventIds.Contains(id) || WwiseBankOperations.FindItem(draft, id, HircType.Event) != null)
                throw new InvalidOperationException($"{name} already exists. Choose another TLK ID.");
            used.Add(id);
            var route = new WwiseDialogueRoute(game, ambient, npcTag ?? $"player_{sex}");
            used.Add(route.RootId);
            used.Add(route.SpeakerId);
            var donor = route.LoadDonor(existing);
            existing.Add(route.RootId);
            existing.Add(route.SpeakerId);
            bool shared = takes == DialogueTakes.Shared && sex == 'f';
            uint template = sex == 'm' ? maleTemplate : femaleTemplate;
            if (!shared)
            {
                byte[] wem = (sex == 'm' ? male : female) ?? throw new ArgumentException("Missing audio for this take.");
                uint source = WwiseBankFactory.GenerateUniqueId(used);
                streams.Add(new(source, route.StreamName(bankName, tlk, sex), wem, afc, Dialogue: true));
            }
            var stream = streams[^1];
            uint size = shared ? paths[0].Size : WwiseMedia.DialogueMediaSize(stream.Wem);
            float? gain = volume;
            if (gain == null && template == 0) gain = game == MEGame.LE2 ? -6 : -12;
            paths.Add(new(sex, route, donor, template, stream.Id, size, gain));
            float? duration = game == MEGame.LE3 ? (float)WwiseMedia.GetAudioInfo(stream.Wem).GetLength().TotalSeconds : null;
            events.Add(new(id, name, duration, Localised: true));
        }
        applyEffect = effect?.Prepare();
        Change = new PendingPackageChange($"Add dialogue line {tlk}") { Streams = streams, Events = events };
    }

    public void Apply(WwiseBank bank)
    {
        bank.HIRC ??= new() { Items = [] };
        if (bank.HIRC.Items.Count == 0) WwiseDialogueRoute.ConfigureEmptyBank(bank);
        var existing = bank.HIRC.Items.Select(WwiseBankOperations.GetHircKey).ToHashSet();
        foreach (var path in paths)
        {
            uint parent = path.Route.EnsureLeaf(bank, path.Donor, used, path.Template);
            path.Route.LabelMixers(Change.NewNodeLabels, parent);
            var nodes = WwiseBankOperations.AddDialoguePath(bank, used, tlk, path.Sex, path.Source, path.Size, parent,
                path.Template, bus, path.Gain);
            // Apply on each Sound, so an existing speaker's other lines keep their own treatment.
            applyEffect?.Invoke(bank, ((Sound)nodes.Sound.Item).NodeBaseParameters);
            string line = $"{path.Route.Voice} · {tlk}_{path.Sex}";
            Change.NewNodeLabels[WwiseBankOperations.GetHircKey(nodes.Action)] = $"Play · {line}";
            Change.NewNodeLabels[WwiseBankOperations.GetHircKey(nodes.Sound)] = line;
        }
        // A reused branch may already have a custom label, or the user may have cleared it.
        foreach (var key in existing) Change.NewNodeLabels.Remove(key);
    }
}
