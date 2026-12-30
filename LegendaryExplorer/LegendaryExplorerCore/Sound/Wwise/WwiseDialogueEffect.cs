using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LegendaryExplorerCore.Packages;
using ME3Tweaks.Wwiser;
using ME3Tweaks.Wwiser.Model.Hierarchy;
using ME3Tweaks.Wwiser.Model.Hierarchy.Enums;
using ME3Tweaks.Wwiser.Model.ParameterNode;
using ME3Tweaks.Wwiser.Model.Plugins;
using WwiseSound = ME3Tweaks.Wwiser.Model.Hierarchy.Sound;

namespace LegendaryExplorerCore.Sound.Wwise;

/// <summary>Live insert effects from English dialogue mixers and Sounds. Rendered slots cannot filter new audio.</summary>
public sealed class WwiseDialogueEffect
{
    private const uint Eq = 0x00690003, Compressor = 0x006C0003, PeakLimiter = 0x006E0003,
        FutzBox = 0x006E1003, MatrixReverb = 0x00730003, Flanger = 0x007D0003;

    private const string Radio = "Radio and shuttle comms";
    private const string Helmet = "Helmet and suit comms";
    private const string Remote = "QEC, holograms and video";
    private const string Playback = "Recordings and broadcasts";
    private const string PA = "Intercom and public address";
    private const string Computer = "Computers, AI and VIs";
    private const string Special = "Special voices";

    private static readonly WwiseDialogueEffect[] Presets =
    [
        new(MEGame.LE2, Radio, "Radio · Squad comms", "CookedPCConsole/BioD_BchLmL_101Ship",
            "bchlml_edi_hint_a", 89972522, (2610685988, Eq), (1399409845, Compressor)),
        new(MEGame.LE2, Radio, "Radio · Merc chatter", "CookedPCConsole/BioD_JnkKgA_120Trench",
            "jnkkga_dyingmerc_d", 666247389, (970816665, Eq), (3486305007, Compressor)),
        new(MEGame.LE2, Radio, "Radio · Miranda", "CookedPCConsole/BioD_ProCer_100RezRoom",
            "procer_shooting_tutorial_a", 495177440, (2525352098, Eq), (1399409845, Compressor)),
        new(MEGame.LE3, Radio, "Radio · Citadel docking", "CookedPCConsole/BioA_CitHub_000Docking",
            "citprs_citadel_docking_v", 35039725, (1304436735, FutzBox)),
        new(MEGame.LE3, Radio, "Radio · Admiral Koris", "CookedPCConsole/BioD_Gth002_205Tunnel",
            "gth002_radioreact1_a", 848146097, (3761505027, FutzBox)),
        new(MEGame.LE3, Radio, "Radio · Ship-to-ground", "CookedPCConsole/BioD_ProEar_500",
            "promar_intro_m", 412330401, (149416932, FutzBox)),
        new(MEGame.LE3, Radio, "Shuttle · Tuchanka", "CookedPCConsole/BioA_Kro002_000LevelTrans",
            "kro002_shuttle_ride_in_m", 709852524, (648009062, FutzBox)),
        new(MEGame.LE2, Radio, "Radio · Patrol chatter (EQ only)", "CookedPCConsole/BioD_JnkKgA_130Wreck",
            "jnkkga_radio_chatter_e", 378377395, (970816665, Eq)),
        new(MEGame.LE2, Radio, "Radio · Squad comms (EQ only)", "CookedPCConsole/BioD_ProFre_400Turrets",
            "profre_mech_battle_a", 1056613456, (2610685988, Eq)),
        new(MEGame.LE3, Radio, "Radio · C-Sec engineer", "CookedPCConsole/BioD_Cat003_260LockersCombat",
            "cat003_csec_engineer_a", 350770267, (3209786730, FutzBox)),
        new(MEGame.LE3, Radio, "Radio · Krogan", "CookedPCConsole/BioD_Kro001_202MeetEve",
            "kro001_meet_female_m", 74218499, (3844228095, Eq), (3824924526, Compressor)),

        new(MEGame.LE2, Helmet, "Helmet · Normandy evacuation", "CookedPCConsole/BioD_ProNor",
            "pronor_evacuate_d", 1000902377, (3503853987, Eq)),
        new(MEGame.LE2, Helmet, "Helmet · Compressed comms", "CookedPCConsole/BioD_ProNor",
            "pronor_joker_escape_c", 1006507753, (3062306406, Eq), (2205280003, Compressor)),
        new(MEGame.LE2, Helmet, "Helmet · Tower guard", "CookedPCConsole/BioD_TwrAsA_201LowerOffices",
            "twrasa_surprisedguard_d", 429075624, (3062306406, Eq)),
        new(MEGame.LE3, Helmet, "Helmet · Field comms", "CookedPCConsole/BioD_MPRctr_050SPEntry",
            "n7_reactor_capt_riley_a", 116523867, (125287176, FutzBox)),

        new(MEGame.LE2, Remote, "QEC · Illusive Man", "CookedPCConsole/BioD_EndGm1_115IllusiveConv",
            "norcr4_illusive_d", 677984394, (1512578097, Eq), (1898489448, Compressor)),
        new(MEGame.LE2, Remote, "Hologram · Council", "CookedPCConsole/BioD_CitHub_Embassy",
            "citprs_council_d", 215436413, (4102321924, Eq), (4127338389, Compressor)),
        new(MEGame.LE2, Remote, "Hologram · Information VI", "CookedPCConsole/BioD_CitHub_200MainRoom",
            "cithub_avina_middle_d", 319142512, (2882987815, Eq)),
        new(MEGame.LE3, Remote, "QEC · Hackett", "CookedPCConsole/BioD_Nor_204CallHackett",
            "nor_hackett1_d", 948686610, (1827713496, FutzBox), (1487904704, Flanger)),
        new(MEGame.LE3, Remote, "Transmission · Video feed", "CookedPCConsole/BioD_ProMar_310Cafeteria",
            "promar_vid_murder_v", 969395144, (3377737767, FutzBox)),

        new(MEGame.LE2, Playback, "Recording · Audio logs", "CookedPCConsole/BioD_RprGtA_220WorkSite",
            "rprgta_reaper_log2_a", 938588092, (1219712594, Eq), (1832193943, Compressor)),
        new(MEGame.LE3, Playback, "Recording · Cerberus logs", "CookedPCConsole/BioD_Cat004_025LogsConv_EDI",
            "cat004_premech_log_edi_d", 993548435, (3676052843, FutzBox)),
        new(MEGame.LE2, Playback, "Recording · Shepard store endorsement", "CookedPCConsole/BioD_CitHub_420LowerSouth",
            "cithub_vend_biotic_d", 845326891, (361809433, Eq), (2699974063, Compressor)),
        new(MEGame.LE2, Playback, "Broadcast · Commercials", "CookedPCConsole/BioD_OmgHub",
            "omghub_news_a", 558302111, (720561177, Eq), (2699974063, Compressor)),
        new(MEGame.LE2, Playback, "Broadcast · Illium ads (EQ only)", "CookedPCConsole/BioD_TwrHub",
            "twrhub_news_a", 731993815, (720561177, Eq)),
        new(MEGame.LE2, Playback, "Recording · Overlord flashback", "DLC/DLC_UNC_Pack01/CookedPCConsole/BioD_Unc1Base4_220GethLab",
            "uncpk1_m4_flashback1_c", 646739914, (1832193943, Compressor), (1219712594, Eq)),

        new(MEGame.LE2, PA, "Public address · Citadel", "CookedPCConsole/BioD_CitHub_200MainRoom",
            "cithub_ad_mid_a", 314120685, (720561178, Eq), (2699974063, Compressor)),
        new(MEGame.LE2, PA, "Intercom · Public address", "CookedPCConsole/BioD_PrsCvA_105DCCombat",
            "prscva_warden_pa_a", 674470957, (2242617709, Eq), (1840375123, Compressor)),
        new(MEGame.LE3, PA, "Public address · Reverb", "CookedPCConsole/BioD_Kro001_100LandingArea",
            "kro001_elevator_m", 511652236, (149416932, FutzBox), (4260491419, MatrixReverb)),
        new(MEGame.LE2, PA, "Loudspeaker · Jedore", "CookedPCConsole/BioD_JnkKgA_240Ship1Upper",
            "jnkkga_loudspeaker_a", 324135981, (2242617709, Eq), (4107472314, PeakLimiter)),
        new(MEGame.LE2, PA, "Public address · Atlas Station", "DLC/DLC_UNC_Pack01/CookedPCConsole/BioD_Unc1Base3_500PuzRoom",
            "uncpk1_m3_override_c", 471555323, (2242617709, Eq), (1840375123, Compressor), (2656259783, MatrixReverb)),
        new(MEGame.LE2, PA, "Loudspeaker · Crash site", "CookedPCConsole/BioD_BchLmL_101Ship",
            "bchlml_ambientmaster_a", 615710003, (2242617709, Eq), (1840375123, Compressor), (4107472314, PeakLimiter)),
        new(MEGame.LE2, PA, "Intercom · Nassana", "CookedPCConsole/BioD_TwrAsA_201LowerOffices",
            "twrasa_thelaststop_a", 252388812, (2242617709, Eq)),
        new(MEGame.LE2, PA, "Intercom · Rooftop reverb", "CookedPCConsole/BioD_JnkKgA_280Rooftop",
            "jnkkga_thanoptis_a", 550346797, (2242617709, Eq), (3682681468, MatrixReverb)),
        new(MEGame.LE3, PA, "Public address · Citadel security", "CookedPCConsole/BioD_CitHub_DockWrex",
            "citprs_confront_wrexwreav_m", 1070955620, (149416932, FutzBox), (3258531888, Compressor)),

        new(MEGame.LE2, Computer, "Ship AI · EDI", "CookedPCConsole/BioD_ShpCr2_200Normandy",
            "cspcr2_bridge_console_d", 311198152, (3618319527, Eq)),
        new(MEGame.LE2, Computer, "Computer · Rogue VI", "CookedPCConsole/BioD_N7VIQ2_100",
            "n7viq2_ambient1_a", 830596830, (3012910061, Eq), (1840375123, Compressor)),
        new(MEGame.LE2, Computer, "Computer · Environmental warnings", "CookedPCConsole/BioD_N7BldInv1_100",
            "n7_hench_atmo_hostile", 529994501, (3259075925, Eq), (1399409845, Compressor)),
        new(MEGame.LE2, Computer, "Computer · Korlus alarm", "CookedPCConsole/BioD_JnkKgA_300Labs",
            "jnkkga_computer_a", 617198628, (2242617709, Eq), (2699974063, Compressor)),

        new(MEGame.LE2, Special, "Reverb · Rachni Queen messenger", "CookedPCConsole/BIOG_MORPH_FACE",
            "twrhub_rachni_d", 1043843112, (1685751333, MatrixReverb)),
        new(MEGame.LE2, Special, "Muffled · Trapped worker (double EQ)", "DLC/DLC_HEN_VT/CookedPCConsole/BioD_ZyaVTL_500Refinery",
            "zyavtl_workers_trapped_a", 1047866009, (2242617709, Eq), (2242617709, Eq)),
    ];

    /// <summary>Source game of the donor, even when applied to another game's bank.</summary>
    public MEGame Game { get; }
    public string Purpose { get; }
    public string Name { get; }
    public string Chain => string.Join(" → ", slots.Select(s => PluginName(s.Plugin)));
    private readonly string package;
    private readonly string bankName;
    private readonly uint ownerId;
    private readonly (uint Id, uint Plugin)[] slots;

    private WwiseDialogueEffect(MEGame game, string purpose, string name, string package, string bankName, uint ownerId,
        params (uint Id, uint Plugin)[] slots)
    {
        Game = game;
        Purpose = purpose;
        Name = name;
        this.package = package;
        this.bankName = bankName;
        this.ownerId = ownerId;
        this.slots = slots;
    }

    private static string PluginName(uint plugin) => plugin switch
    {
        Eq => "Parametric EQ", Compressor => "Compressor", PeakLimiter => "Peak Limiter",
        FutzBox => "FutzBox",
        MatrixReverb => "Matrix Reverb", Flanger => "Flanger",
        _ => throw new ArgumentOutOfRangeException(nameof(plugin))
    };

    public bool IsSupportedBy(MEGame game) =>
        WwisePackageSync.MediaGame(game) is MEGame.LE2 or MEGame.LE3 &&
        slots.All(s => WwiseGamePlugins.IsRegistered(game, s.Plugin));

    public string DisplayName(MEGame target) =>
        Game == WwisePackageSync.MediaGame(target) ? Name : $"[{Game}] {Name}";

    public static IEnumerable<WwiseDialogueEffect> ForGame(MEGame game) =>
        Presets.Where(p => p.IsSupportedBy(game)).OrderBy(p => p.Game != WwisePackageSync.MediaGame(game));

    public static IReadOnlyDictionary<uint, string> ShareSetNames(MEGame game)
    {
        var target = WwisePackageSync.MediaGame(game);
        var names = NativeNames(target);
        if (target is MEGame.LE2 or MEGame.LE3)
        {
            var source = target == MEGame.LE2 ? MEGame.LE3 : MEGame.LE2;
            var imported = NativeNames(source);
            foreach (var preset in Presets.Where(p => p.Game == source && p.IsSupportedBy(target)))
                foreach (var slot in preset.slots)
                    names.TryAdd(slot.Id, $"[{source}] {imported[slot.Id]}");
        }
        return names;
    }

    private static Dictionary<uint, string> NativeNames(MEGame game)
    {
        // Name shared effects independently of preset order. Also include manual-only effects,
        // such as the root inserts whose bypass is controlled by game parameters.
        var names = new Dictionary<uint, string>();
        switch (game)
        {
            case MEGame.LE2:
                names[3659146420] = "Conversation · Parametric EQ";
                names[3322826795] = "Ambient · Parametric EQ";
                names[2974942658] = "Ambient squad · Parametric EQ";
                names[3062306406] = "Toggleable Helmet Effect · Parametric EQ";
                names[2205280003] = "Toggleable Helmet Effect · Compressor";
                names[1399409845] = "Radio and VI alerts · Compressor";
                names[1840375123] = "Intercom and rogue VI · Compressor";
                names[2699974063] = "Public address · Citadel · Compressor";
                names[361809433] = "Shepard store endorsement · Parametric EQ";
                names[4107472314] = "Loudspeaker · Peak Limiter";
                names[3503853987] = "Normandy evacuation · Parametric EQ";
                names[2656259783] = "Atlas Station PA · Matrix Reverb";
                names[720561177] = "Commercial broadcasts · Parametric EQ";
                names[1685751333] = "Rachni Queen messenger · Matrix Reverb";
                names[3682681468] = "Rana rooftop call · Matrix Reverb";
                names[1057611823] = "Galaxy map distress signal · Parametric EQ";
                names[691320478] = "Galaxy map distress signal · Compressor";
                names[1090707130] = "Haestrom and Normandy crew · Parametric EQ";
                names[405565999] = "Haestrom and Normandy crew · Compressor";
                names[1341471444] = "Collector Base vents · Matrix Reverb";
                names[4097090259] = "Lazarus Station wake-up · Matrix Reverb";
                break;
            case MEGame.LE3:
                names[125287176] = "Toggleable Helmet Effect · FutzBox";
                names[1177780410] = "Ambient · Parametric EQ";
                names[149416932] = "Ship-to-ground and PA · FutzBox";
                names[3209786730] = "C-Sec engineer radio · FutzBox";
                names[3258531888] = "Citadel security PA · Compressor";
                names[3844228095] = "Krogan radio · Parametric EQ";
                names[3824924526] = "Krogan radio · Compressor";
                names[3061752337] = "Grunt · Switched Parametric EQ";
                break;
        }
        foreach (var preset in Presets.Where(p => p.Game == game))
            foreach (var slot in preset.slots)
                names.TryAdd(slot.Id, $"{preset.Name} · {PluginName(slot.Plugin)}");
        return names;
    }

    public bool Matches(InitialFxParams fx)
    {
        if (!fx.IsOverrideParentFx || fx.BitsFxBypass != 0 || fx.FxChunks.Count != slots.Length)
            return false;
        for (int i = 0; i < slots.Length; ++i)
        {
            var slot = fx.FxChunks[i];
            if (slot.FxIndex != i || !slot.IsShareSet || slot.IsRendered || slot.Id != slots[i].Id)
                return false;
        }
        return true;
    }

    /// <summary>Read the chain's settings from the installed game off the UI thread, in slot order, for previews.</summary>
    public IReadOnlyList<IPluginParams> LoadPreviewSettings()
    {
        return LoadDefinitions().Select((c, i) => PluginParamRegistry.Deserialize(slots[i].Plugin,
            ((FxShareSet)c.Item).PluginParameters.GetRawBytes(WwiseBankFactory.LEWwiseVersion))).ToList();
    }

    /// <summary>Read and verify the installed donor off the UI thread. Retain only its standalone ShareSets.</summary>
    public Action<WwiseBank, NodeBaseParameters> Prepare()
    {
        var definitions = LoadDefinitions();
        return (bank, node) =>
        {
            if (bank.BKHD.BankGeneratorVersion != WwiseBankFactory.LEWwiseVersion)
                throw new InvalidOperationException("Dialogue effects require a v134 bank.");

            // Validate every slot before editing. An existing ShareSet may be used by other voices.
            var missing = new List<HircItemContainer>();
            // The trapped worker uses the same EQ in two slots. Import its definition only once.
            foreach (var source in definitions.DistinctBy(c => c.Item.Id))
            {
                var key = WwiseBankOperations.GetHircKey(source);
                var local = WwiseBankOperations.FindItem(bank, key);
                if (local == null)
                    missing.Add(WwiseBankFactory.DeepCloneHircItem(source));
                else if (!WwiseDialogueRoute.SameDefinition(bank, local, source))
                    throw new InvalidOperationException($"ShareSet {key.Id} already has different settings in this bank. Resolve the conflict before applying {Name}.");
            }
            bank.HIRC.Items.AddRange(missing);
            node.FxParams = new InitialFxParams
            {
                IsOverrideParentFx = true,
                NumFx = (byte)slots.Length,
                FxChunks = slots.Select((s, i) => new FxChunk { Id = s.Id, FxIndex = (byte)i, IsShareSet = true }).ToList()
            };
        };
    }

    // The installed donor's ShareSets, in slot order, after checking its mixer or Sound still has this chain
    private List<HircItemContainer> LoadDefinitions()
    {
        var donor = WwiseDialogueRoute.LoadBank(Game, $"{package}_LOC_INT.pcc", bankName);
        if (WwiseBankOperations.FindItem(donor, ownerId, WwiseHircNamespace.AudioNode)?.Item is not IHasNode owner ||
            owner is not (ActorMixer or WwiseSound) || !Matches(owner.NodeBaseParameters.FxParams))
            throw new InvalidDataException($"The {Name} node in {bankName} does not match the shipped effect chain.");

        var definitions = new List<HircItemContainer>();
        foreach (var (id, plugin) in slots)
        {
            var source = WwiseBankOperations.FindItem(donor, id, HircType.FxShareSet);
            if (source?.Item is not FxShareSet fx || fx.Plugin.PluginId != plugin ||
                fx.Media.Count != 0 || fx.StateChunk.GroupChunks.Count != 0 || fx.RtpcParameterNodeBase.Rtpcs.Count != 0 ||
                fx.RtpcInitValues.Count != 0)
                throw new InvalidDataException($"Expected a standalone {PluginName(plugin)} ShareSet {id} in {bankName}.");
            definitions.Add(source);
        }
        return definitions;
    }
}
