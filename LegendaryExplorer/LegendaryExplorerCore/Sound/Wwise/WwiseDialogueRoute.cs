using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BinarySerialization;
using LegendaryExplorerCore.GameFilesystem;
using LegendaryExplorerCore.Packages;
using ME3Tweaks.Wwiser;
using ME3Tweaks.Wwiser.Model.Hierarchy;
using ME3Tweaks.Wwiser.Model.Hierarchy.Enums;
using WwiserSound = ME3Tweaks.Wwiser.Model.Hierarchy.Sound;
using BankExport = LegendaryExplorerCore.Unreal.BinaryConverters.WwiseBank;
using static LegendaryExplorerCore.Sound.Wwise.WwiseBankOperations;

namespace LegendaryExplorerCore.Sound.Wwise;

/// <summary>A speaker under one of the six English dialogue roots. Only the lookup table ships with LEC.</summary>
public sealed class WwiseDialogueRoute
{
    public const uint English = 684519430;
    // Normalized v134 node parameters with every setting inherited (see the speaker route index).
    private const string Inherited = "p659d36ca56";
    public uint RootId { get; }
    public uint SpeakerId { get; }
    public string Tag { get; }
    public bool IsCustom => preset == null;

    private sealed record Preset(uint Speaker, string Profile, string Bank, string Package);
    private readonly Preset preset;
    private readonly MEGame game;
    private static readonly Lazy<Dictionary<(MEGame Game, uint Root, string Tag), Preset>> Presets = new(ReadPresets);

    private static Dictionary<(MEGame, uint, string), Preset> ReadPresets()
    {
        // Generated, unquoted fields. Keep a single source of truth with Documentation/WwiseDialogue.
        using var reader = new StreamReader(typeof(WwiseDialogueRoute).Assembly.GetManifestResourceStream("Wwise.SpeakerRoutes.csv"));
        var result = new Dictionary<(MEGame, uint, string), Preset>();
        reader.ReadLine();
        while (reader.ReadLine() is string line)
        {
            string[] row = line.Split(',');
            if (row.Length != 13) throw new InvalidDataException("Invalid Wwise speaker route.");
            result.Add((Enum.Parse<MEGame>(row[0]), uint.Parse(row[2]), row[1]),
                new Preset(uint.Parse(row[3]), row[4], row[11], row[12]));
        }
        return result;
    }

    public static void ConfigureEmptyBank(WwiseBank bank)
    {
        bank.BKHD.LanguageIdStringHash = English;
        bank.BKHD.ProjectId = WwiseBankFactory.LEProjectId;
        // The stock v134 voice banks have a 24-byte BKHD payload and no DATA chunk to trigger auto-padding.
        bank.BKHD.Padding.Padding = new byte[4];
    }

    public static uint Root(MEGame game, bool ambient, bool player) => game switch
    {
        MEGame.LE2 => ambient ? 539942571u : 269564642u,
        MEGame.LE3 when player => ambient ? 765808416u : 841563079u,
        MEGame.LE3 => ambient ? 30405860u : 1024529440u,
        _ => throw new NotSupportedException("English dialogue presets require LE2 or LE3.")
    };

    public static string RootLabel(uint id) => id switch
    {
        269564642 => "Conversation · NPC + Shepard root",
        539942571 => "Ambient · NPC + Shepard root",
        1024529440 => "Conversation · NPC root",
        30405860 => "Ambient · NPC root",
        841563079 => "Conversation · Shepard root",
        765808416 => "Ambient · Shepard root",
        _ => throw new ArgumentOutOfRangeException(nameof(id))
    };

    public string Voice => Tag switch
    {
        "player_m" => "Shepard (male)",
        "player_f" => "Shepard (female)",
        _ => Tag
    };

    private const string LocalSuffix = " · Local";
    private static string SpeakerPrefix(bool ambient) => ambient ? "Ambient · " : "Conversation · ";

    public void LabelMixers(IDictionary<WwiseHircKey, string> labels, uint leaf)
    {
        string speaker = SpeakerPrefix(RootId == Root(game, true, Tag is "player_m" or "player_f")) + Voice;
        labels[new(RootId, WwiseHircNamespace.AudioNode)] = RootLabel(RootId);
        labels[new(SpeakerId, WwiseHircNamespace.AudioNode)] = speaker;
        labels[new(leaf, WwiseHircNamespace.AudioNode)] = speaker + LocalSuffix;
    }

    public static IEnumerable<string> NpcTags(MEGame game, bool ambient)
    {
        uint root = Root(game, ambient, false);
        return Presets.Value.Keys.Where(k => k.Game == game && k.Root == root && k.Tag is not ("player_m" or "player_f"))
            .Select(k => k.Tag).Order(StringComparer.Ordinal);
    }

    public static string[] BankNpcTags(MEGame game, bool ambient, ISet<uint> mixers,
        IReadOnlyDictionary<WwiseHircKey, string> labels = null, IEnumerable<string> streamTags = null)
    {
        uint root = Root(game, ambient, false);
        var tags = Presets.Value.Where(p => p.Key.Game == game && p.Key.Root == root &&
            p.Key.Tag is not ("player_m" or "player_f") && mixers.Contains(p.Value.Speaker))
            .Select(p => p.Key.Tag).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // A renamed speaker can still be identified by its local mixer or a dialogue stream.
        // Only accept a candidate if the bank contains its speaker ID for this delivery.
        void AddCustomTag(string candidate, uint? speakerId = null)
        {
            string tag = candidate.ToLowerInvariant();
            if (tag is "player" or "player_m" or "player_f" || !IsValidTag(tag) || tags.Contains(tag)) return;
            uint id = CustomSpeakerId(game, root, tag);
            if (speakerId.HasValue ? speakerId.Value == id : mixers.Contains(id)) tags.Add(tag);
        }

        if (labels != null)
        {
            string prefix = SpeakerPrefix(ambient);
            foreach (uint id in mixers)
            {
                if (!labels.TryGetValue(new(id, WwiseHircNamespace.AudioNode), out string label) ||
                    !label.StartsWith(prefix, StringComparison.Ordinal)) continue;
                string tag = label[prefix.Length..];
                if (tag.EndsWith(LocalSuffix, StringComparison.Ordinal))
                    AddCustomTag(tag[..^LocalSuffix.Length]);
                else
                    AddCustomTag(tag, id);
            }
        }
        if (streamTags != null)
            foreach (string tag in streamTags) AddCustomTag(tag);
        return tags.Order(StringComparer.Ordinal).ToArray();
    }

    public static string SingleNpcTag(MEGame game, bool ambient, ISet<uint> mixers) =>
        BankNpcTags(game, ambient, mixers) is [var tag] ? tag : null;

    private static bool IsValidTag(string tag) =>
        tag.Length > 0 && tag.IndexOfAny([',', '.', '/', '\\', ':']) < 0 && !tag.Any(char.IsWhiteSpace);

    private static uint CustomSpeakerId(MEGame game, uint root, string tag) => WwiseHelper.GetId($"lex_vo_{game}_{root}_{tag}");

    public WwiseDialogueRoute(MEGame game, bool ambient, string tag)
    {
        this.game = game;
        Tag = tag?.Trim().ToLowerInvariant() ?? "";
        if (!IsValidTag(Tag))
            throw new ArgumentException("Enter a speaker tag without spaces or path separators.");
        RootId = Root(game, ambient, Tag is "player_m" or "player_f");
        preset = Presets.Value.GetValueOrDefault((game, RootId, Tag));
        // A custom speaker must be discoverable again after closing the editor.
        SpeakerId = preset?.Speaker ?? CustomSpeakerId(game, RootId, Tag);
    }

    public string StreamName(string bankName, int tlk, char sex) => game == MEGame.LE2
        ? $"en_us_{Tag}_{bankName}_{tlk:D8}_{sex}_wav"
        : $"en-us,{Tag},{bankName},{tlk:D8}_{sex}_wav";

    public static string TagFromStreamName(MEGame game, string bankName, string streamName)
    {
        string prefix = game == MEGame.LE2 ? "en_us_" : "en-us,";
        if (!streamName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        // LE2 uses underscores inside both the tag and bank name, as well as between them.
        int end = game == MEGame.LE2
            ? streamName.LastIndexOf($"_{bankName}_", StringComparison.OrdinalIgnoreCase)
            : streamName.IndexOf(',', prefix.Length);
        return end > prefix.Length ? streamName[prefix.Length..end] : null;
    }

    /// <summary>Read just the needed bank from the installed game. No audio or package entries are retained.</summary>
    public WwiseBank LoadDonor(ISet<uint> existingMixers)
    {
        bool needSpeaker = preset is { Profile: not Inherited } && !existingMixers.Contains(SpeakerId);
        if (!needSpeaker && existingMixers.Contains(RootId)) return null;

        return needSpeaker ? LoadBank(game, preset.Package, preset.Bank) : LoadRootDonor(game, RootId);
    }

    // Each example contains every root used by that game for that delivery type.
    internal static WwiseBank LoadRootDonor(MEGame game, uint rootId)
    {
        var (file, name) = game == MEGame.LE2
            ? ("CookedPCConsole/BioD_BchLmL_101Ship_LOC_INT.pcc", "bchlml_ambientmaster_a")
            : rootId is 765808416 or 30405860
                ? ("CookedPCConsole/BioD_Cat002_215CheapHarv_LOC_INT.pcc", "cat002_asari_encounters_b")
                : ("CookedPCConsole/BioA_Cat004_000LevelTrans_LOC_INT.pcc", "cat004_hangar_shuttle_m");
        return LoadBank(game, file, name);
    }

    internal static WwiseBank LoadBank(MEGame game, string file, string name)
    {
        string bioGame = MEDirectories.GetBioGamePath(game);
        if (string.IsNullOrEmpty(bioGame) || !File.Exists(Path.Combine(bioGame, file)))
            throw new FileNotFoundException($"Configure the {game} installation to load the dialogue mixer from {file}.");
        bool Matches(ExportEntry e) => e.ClassName == "WwiseBank" &&
            e.ObjectName.Instanced.Equals(name, StringComparison.OrdinalIgnoreCase);
        using var package = MEPackageHandler.UnsafePartialLoad(Path.Combine(bioGame, file), Matches);
        var donor = package.Exports.FirstOrDefault(Matches)?.GetBinaryData<BankExport>().Bank;
        if (package.Game != game || donor?.BKHD.BankGeneratorVersion != WwiseBankFactory.LEWwiseVersion ||
            donor.BKHD.SoundBankId != WwiseHelper.GetId(name))
            throw new InvalidDataException($"Cannot find the original {game} dialogue bank {name} in {file}.");
        return donor;
    }

    /// <summary>Keep the destination's existing branch. Strip donor children before following its local references.</summary>
    public uint EnsureLeaf(WwiseBank bank, WwiseBank donor, ISet<uint> used, uint templateSoundId = 0)
    {
        var root = EnsureRoot(bank, donor, used, RootId);
        var speaker = EnsureMixer(bank, donor, used, SpeakerId, root.Id, preset is { Profile: not Inherited });
        AddChildToContainer(root, speaker.Id);
        var leaves = bank.HIRC.Items.Select(c => c.Item).OfType<ActorMixer>()
            .Where(m => m.NodeBaseParameters.DirectParentId == speaker.Id).ToList();
        var template = FindItem(bank, templateSoundId, HircType.Sound)?.Item as WwiserSound;
        var leaf = leaves.FirstOrDefault(m => m.Id == template?.NodeBaseParameters.DirectParentId);
        if (leaf == null && leaves.Count > 1)
            throw new InvalidOperationException($"Multiple treatments exist for {Tag}. Select a Sound from the desired branch.");
        leaf ??= leaves.SingleOrDefault();
        if (leaf == null)
        {
            var fresh = WwiseBankFactory.CreateActorMixer(WwiseBankFactory.GenerateUniqueId(used), speaker.Id);
            bank.HIRC.Items.Add(fresh);
            leaf = (ActorMixer)fresh.Item;
        }
        AddChildToContainer(speaker, leaf.Id);
        return leaf.Id;
    }

    internal static bool SameDefinition(WwiseBank bank, HircItemContainer left, HircItemContainer right)
    {
        byte[] Serialized(HircItemContainer item)
        {
            using var bytes = new MemoryStream();
            new BinarySerializer().Serialize(bytes, item, BankSerializationContext.FromBank(bank));
            return bytes.ToArray();
        }
        return Serialized(left).AsSpan().SequenceEqual(Serialized(right));
    }

    internal static ActorMixer EnsureRoot(WwiseBank bank, WwiseBank donor, ISet<uint> used, uint rootId) =>
        EnsureMixer(bank, donor, used, rootId, 0, true);

    private static ActorMixer EnsureMixer(WwiseBank bank, WwiseBank donor, ISet<uint> used,
        uint id, uint parent, bool requireDonor)
    {
        if (FindItem(bank, id, HircType.ActorMixer) is { } current)
        {
            if (current.Item is ActorMixer existing && existing.NodeBaseParameters.DirectParentId == parent)
                return existing;
            throw new InvalidOperationException($"Dialogue mixer ID {id} is already used by a different branch.");
        }
        used.Add(id);
        if (!requireDonor)
        {
            var empty = WwiseBankFactory.CreateActorMixer(id, parent);
            bank.HIRC.Items.Add(empty);
            return (ActorMixer)empty.Item;
        }

        var source = FindItem(donor, id, HircType.ActorMixer);
        if (source?.Item is not ActorMixer original || original.NodeBaseParameters.DirectParentId != parent)
            throw new InvalidDataException($"Missing dialogue mixer {id} in the donor bank.");
        var copy = WwiseBankFactory.DeepCloneHircItem(source);
        var mixer = (ActorMixer)copy.Item;
        mixer.Children.ChildrenValues.Clear();
        var registry = new HircRegistry(donor.HIRC.Items);
        RewriteReferences(mixer, registry, Import);
        bank.HIRC.Items.Add(copy);
        return mixer;

        uint? Import(WwiseHircKey key)
        {
            if (key.Namespace is WwiseHircNamespace.AudioNode or WwiseHircNamespace.Bus) return key.Id;
            var originalDependency = FindItem(donor, key);
            if (FindItem(bank, key) is { } local)
            {
                // In particular, LE2 attenuation 313937001 has three distinct shipped definitions.
                if (!SameDefinition(bank, local, originalDependency))
                    throw new InvalidOperationException($"The bank already has different settings for {key.Namespace} {key.Id}. Resolve the conflict before importing mixer {id}.");
                return key.Id;
            }
            var dependency = WwiseBankFactory.DeepCloneHircItem(originalDependency);
            used.Add(key.Id);
            bank.HIRC.Items.Add(dependency);
            RewriteReferences(dependency.Item, registry, Import);
            return key.Id;
        }
    }
}
