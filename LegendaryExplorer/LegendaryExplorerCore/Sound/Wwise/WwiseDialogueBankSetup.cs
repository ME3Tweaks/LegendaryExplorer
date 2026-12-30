using System;
using System.Collections.Generic;
using System.Linq;
using LegendaryExplorerCore.Packages;
using ME3Tweaks.Wwiser;
using ME3Tweaks.Wwiser.Model.Hierarchy;
using ME3Tweaks.Wwiser.Model.Hierarchy.Enums;

namespace LegendaryExplorerCore.Sound.Wwise;

/// <summary>A new English bank's initial routes. Additional speakers and delivery types can be added later.</summary>
public sealed class WwiseDialogueBankSetup
{
    public MEGame Game { get; }
    public string Name { get; }
    public IReadOnlyList<uint> Roots { get; }
    public IReadOnlyList<WwiseDialogueRoute> Speakers { get; }
    public string ExportPath => Game == MEGame.LE2 ? $"{Name}_S.{Name}" : $"{Name}_D.Audio.{Name}";

    public WwiseDialogueBankSetup(MEGame game, string name, bool conversation, bool ambient,
        bool npcs, bool shepard, IEnumerable<string> npcTags = null)
    {
        Game = WwisePackageSync.MediaGame(game);
        Name = name?.Trim();
        if (string.IsNullOrEmpty(Name) || Name.IndexOfAny([',', '.', '/', '\\', ':']) >= 0 || Name.Any(char.IsWhiteSpace))
            throw new ArgumentException("Enter a bank name without spaces, commas or path separators.");
        if (!conversation && !ambient) throw new ArgumentException("Select Conversation, Ambient or both.");
        if (!npcs && !shepard) throw new ArgumentException("Select NPCs, Shepard or both.");

        List<string> tags = npcs && npcTags != null
            ? npcTags.Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : [];
        if (tags.Any(t => t.ToLowerInvariant() is "player" or "player_m" or "player_f"))
            throw new ArgumentException("Use the Shepard checkbox for player dialogue.");
        if (shepard) tags.AddRange(["player_m", "player_f"]);

        var roots = new List<uint>();
        var speakers = new List<WwiseDialogueRoute>();
        foreach (bool isAmbient in new[] { false, true })
        {
            if (!(isAmbient ? ambient : conversation)) continue;
            if (npcs) roots.Add(WwiseDialogueRoute.Root(Game, isAmbient, false));
            if (shepard) roots.Add(WwiseDialogueRoute.Root(Game, isAmbient, true));
            foreach (string tag in tags) speakers.Add(new WwiseDialogueRoute(Game, isAmbient, tag));
        }
        Roots = roots.Distinct().ToList(); // LE2 shares the player and NPC root.
        Speakers = speakers;
    }

    internal Dictionary<WwiseHircKey, string> MixerLabels(WwiseBank bank)
    {
        var mixers = bank.HIRC.Items.Select(item => item.Item).OfType<ActorMixer>().ToDictionary(m => m.Id);
        var labels = Roots.ToDictionary(id => new WwiseHircKey(id, WwiseHircNamespace.AudioNode), WwiseDialogueRoute.RootLabel);
        foreach (var route in Speakers)
            route.LabelMixers(labels, mixers[route.SpeakerId].Children.ChildrenValues.Single());
        return labels;
    }

    /// <summary>Build off the UI thread, before making any changes to the destination package.</summary>
    public WwiseBank Build()
    {
        var bank = WwiseBankFactory.CreateEmptyBank(Name);
        WwiseDialogueRoute.ConfigureEmptyBank(bank);
        var used = WwiseBankOperations.ReservedDialogueIds(bank);
        used.UnionWith(Roots);
        used.UnionWith(Speakers.Select(r => r.SpeakerId));
        var mixers = Roots.ToHashSet();
        // LE2 has both roots in one donor. LE3 has one donor for each pair of roots.
        WwiseBank donor = null;
        foreach (uint id in Roots)
        {
            if (WwiseBankOperations.FindItem(donor, id, HircType.ActorMixer) == null)
                donor = WwiseDialogueRoute.LoadRootDonor(Game, id);
            WwiseDialogueRoute.EnsureRoot(bank, donor, used, id);
        }
        foreach (var route in Speakers)
        {
            route.EnsureLeaf(bank, route.LoadDonor(mixers), used);
            mixers.Add(route.SpeakerId);
        }
        return bank;
    }
}
