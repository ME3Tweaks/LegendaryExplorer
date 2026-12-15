using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using FontAwesome5;
using LegendaryExplorer.Misc;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Sound.Wwise;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using ME3Tweaks.Wwiser;
using ME3Tweaks.Wwiser.Model.Action;
using ME3Tweaks.Wwiser.Model.Hierarchy;
using ME3Tweaks.Wwiser.Model.Hierarchy.Enums;
using Action = ME3Tweaks.Wwiser.Model.Hierarchy.Action;
using Sound = ME3Tweaks.Wwiser.Model.Hierarchy.Sound;
using WwiserBank = ME3Tweaks.Wwiser.WwiseBank;

namespace LegendaryExplorer.Tools.WwiseEditor;

public enum WwisePinKind
{
    EventExportOut,
    EventIn,
    EventActionsOut,
    ActionIn,
    ActionTargetOut,
    NodeIn,
    ChildrenOut,
    BusIn,
    BusOut,
    MediaOut,
    MediaIn
}

public enum WwiseConnectionKind
{
    EventToAction,
    ActionToTarget,
    ParentToChild,
    BusRoute,
    ExportLink
}

public sealed class WwiseGraphPin : NotifyPropertyChangedBase
{
    public WwiseGraphNode Owner { get; }
    public WwisePinKind Kind { get; }
    public bool IsInput { get; }
    public string Title { get; }
    public Brush Color { get; }

    private Point _anchor;
    public Point Anchor
    {
        get => _anchor;
        set => SetProperty(ref _anchor, value);
    }

    private bool _isConnected;
    public bool IsConnected
    {
        get => _isConnected;
        set => SetProperty(ref _isConnected, value);
    }

    public WwiseGraphPin(WwiseGraphNode owner, WwisePinKind kind, bool isInput, string title, Brush color)
    {
        Owner = owner;
        Kind = kind;
        IsInput = isInput;
        Title = title;
        Color = color;
    }
}

public sealed class WwiseGraphConnection : NotifyPropertyChangedBase
{
    public WwiseGraphPin From { get; }
    public WwiseGraphPin To { get; }
    public WwiseConnectionKind Kind { get; }
    public Brush Stroke { get; }
    public DoubleCollection DashArray { get; }
    public string ToolTipText { get; }

    private bool _isHighlighted;
    public bool IsHighlighted
    {
        get => _isHighlighted;
        set => SetProperty(ref _isHighlighted, value);
    }

    private double _opacity = 1.0;
    public double Opacity
    {
        get => _opacity;
        set => SetProperty(ref _opacity, value);
    }

    public WwiseGraphConnection(WwiseGraphPin from, WwiseGraphPin to, WwiseConnectionKind kind, Brush stroke, string tooltip, DoubleCollection dashArray = null)
    {
        From = from;
        To = to;
        Kind = kind;
        Stroke = stroke;
        ToolTipText = tooltip;
        DashArray = dashArray;
    }
}

public sealed class WwiseGraphNode : NotifyPropertyChangedBase
{
    public uint Id { get; }
    public bool IsExportNode { get; }
    public ExportEntry Export { get; }
    public HircItemContainer HircContainer { get; }
    public HircType HircType => HircContainer?.Type.Value ?? HircType.None;
    public string NodeKey => IsExportNode ? $"EXP:{Export.UIndex}" : $"HIRC:{Id}";

    public string TypeLabel { get; }
    public string Title { get; }
    public string Subtitle { get; }
    public string BadgeText { get; }
    public Brush HeaderBrush { get; }
    public Brush BadgeBrush { get; }
    public EFontAwesomeIcon Icon { get; }
    public ImageSource IconImage { get; }
    public bool CanPlayAudio { get; }
    public uint PlayableSourceId { get; }

    public ObservableCollection<WwiseGraphPin> Inputs { get; } = [];
    public ObservableCollection<WwiseGraphPin> Outputs { get; } = [];

    private Point _location;
    public Point Location
    {
        get => _location;
        set => SetProperty(ref _location, value);
    }

    private bool _hasIssue;
    public bool HasIssue
    {
        get => _hasIssue;
        set => SetProperty(ref _hasIssue, value);
    }

    private string _issueTooltip;
    public string IssueTooltip
    {
        get => _issueTooltip;
        set => SetProperty(ref _issueTooltip, value);
    }

    public WwiseGraphPin FindPin(WwisePinKind kind) =>
        Inputs.FirstOrDefault(p => p.Kind == kind) ?? Outputs.FirstOrDefault(p => p.Kind == kind);

    public WwiseGraphNode(HircItemContainer container, WwiseNameResolver names, WwiseBusRouting routing, HashSet<uint> playableIds)
    {
        HircContainer = container;
        Id = container.Item.Id;
        IsExportNode = false;

        (TypeLabel, HeaderBrush, Icon) = GetPresentation(container.Type.Value);
        IconImage = WwisePalette.GetCachedWhiteIcon(Icon);
        Title = names.TryResolve(Id, out string resolved) ? resolved : $"{TypeLabel} {Id}";

        var subtitleParts = new List<string> { $"ID {Id}" };
        switch (container.Item)
        {
            case Event ev:
                BadgeText = $"{ev.ActionIds.Count} act";
                BadgeBrush = WwisePalette.EventBrush;
                break;
            case Action act:
                BadgeText = act.Type.Value.ToString();
                BadgeBrush = WwisePalette.ActionBrush;
                var scope = WwiseBankFactory.FlagsToScope(act.Type.Data);
                subtitleParts.Add(scope.ToString());
                break;
            case Sound snd:
                var st = snd.BankSourceData.StreamType.Value;
                BadgeText = st switch
                {
                    StreamType.StreamTypeInner.DataBnk => "Embedded",
                    StreamType.StreamTypeInner.PrefetchStreaming => "Prefetch",
                    _ => "Stream"
                };
                BadgeBrush = st == StreamType.StreamTypeInner.DataBnk ? WwisePalette.SoundBrush : WwisePalette.StreamBrush;
                PlayableSourceId = snd.BankSourceData.MediaInformation.SourceId;
                CanPlayAudio = PlayableSourceId != 0 && playableIds.Contains(PlayableSourceId);
                subtitleParts.Add($"Src 0x{PlayableSourceId:X8}");
                break;
            case RandSeqContainer rs:
                BadgeText = $"{rs.Mode} ({rs.Children.ChildrenValues.Count})";
                BadgeBrush = WwisePalette.ContainerBrush;
                break;
            case SwitchContainer sc:
                BadgeText = $"{sc.GroupType.Value} ({sc.Children.ChildrenValues.Count})";
                BadgeBrush = WwisePalette.SwitchBrush;
                break;
            case ActorMixer am:
                BadgeText = $"{am.Children.ChildrenValues.Count} ch";
                BadgeBrush = WwisePalette.MixerBrush;
                break;
            case LayerContainer lc:
                BadgeText = $"{lc.Layers.Count} layers";
                BadgeBrush = WwisePalette.ContainerBrush;
                break;
            case MusicTrack mt:
                BadgeText = $"{mt.TrackType} ({mt.Sources.Count})";
                BadgeBrush = WwisePalette.MusicBrush;
                PlayableSourceId = mt.Sources.FirstOrDefault()?.MediaInformation.SourceId ?? 0;
                CanPlayAudio = PlayableSourceId != 0 && playableIds.Contains(PlayableSourceId);
                break;
            case MusicSegment seg:
                BadgeText = $"{seg.Duration / 1000.0:0.0}s";
                BadgeBrush = WwisePalette.MusicBrush;
                subtitleParts.Add($"{seg.MusicNodeParams.MeterInfo.Tempo:0} BPM");
                break;
            case MusicRandomSequence mrs:
                BadgeText = $"{mrs.MusicTransNodeParams.MusicNodeParams.Children.ChildrenValues.Count} seg";
                BadgeBrush = WwisePalette.MusicBrush;
                break;
            case MusicSwitch ms:
                BadgeText = $"{ms.MusicTransNodeParams.MusicNodeParams.Children.ChildrenValues.Count} ch";
                BadgeBrush = WwisePalette.MusicBrush;
                break;
            case Bus bus:
                BadgeText = bus.OverrideBusId == 0 ? "Master" : (container.Type.Value == HircType.AuxiliaryBus ? "Aux" : "Bus");
                BadgeBrush = WwisePalette.BusBrush;
                break;
            case Attenuation att:
                BadgeText = $"{att.Curves.Count} curves";
                BadgeBrush = WwisePalette.ShareSetBrush;
                break;
            case State stObj:
                BadgeText = $"{stObj.Prop.PropIds.Count} props";
                BadgeBrush = WwisePalette.ShareSetBrush;
                break;
            default:
                BadgeText = container.Type.Value.ToString();
                BadgeBrush = WwisePalette.OtherBrush;
                break;
        }

        if (routing != null && container.Item is IHasNode)
        {
            var (busId, isOwn) = routing.ResolveBus(Id);
            if (busId != 0)
            {
                string busLabel = names.TryResolve(busId, out string bn) ? bn : busId.ToString();
                subtitleParts.Add(isOwn ? $"Bus: {busLabel}" : $"→ {busLabel}");
            }
        }

        Subtitle = string.Join(" · ", subtitleParts);
        BuildPins(container.Item);
    }

    public WwiseGraphNode(ExportEntry export)
    {
        Export = export;
        IsExportNode = true;
        Id = unchecked((uint)(export.GetProperty<IntProperty>("Id")?.Value ?? 0));
        bool isEvent = export.ClassName == "WwiseEvent";
        TypeLabel = isEvent ? "UE WwiseEvent" : "UE WwiseStream";
        Title = export.ObjectName.Instanced;
        Subtitle = $"Export #{export.UIndex} · ID {Id}";
        BadgeText = isEvent ? "Export" : "Stream";
        HeaderBrush = isEvent ? WwisePalette.UeEventBrush : WwisePalette.UeStreamBrush;
        BadgeBrush = HeaderBrush;
        Icon = isEvent ? EFontAwesomeIcon.Solid_Cube : EFontAwesomeIcon.Solid_FileAudio;
        IconImage = WwisePalette.GetCachedWhiteIcon(Icon);

        if (isEvent)
        {
            Outputs.Add(new WwiseGraphPin(this, WwisePinKind.EventExportOut, false, "Triggers", WwisePalette.UeEventBrush));
        }
        else
        {
            CanPlayAudio = true;
            PlayableSourceId = Id;
            Inputs.Add(new WwiseGraphPin(this, WwisePinKind.MediaIn, true, "Stream", WwisePalette.UeStreamBrush));
        }
    }

    private void BuildPins(HircItem item)
    {
        switch (item)
        {
            case Event:
                Inputs.Add(new WwiseGraphPin(this, WwisePinKind.EventIn, true, "UE Event", WwisePalette.UeEventBrush));
                Outputs.Add(new WwiseGraphPin(this, WwisePinKind.EventActionsOut, false, "Actions", WwisePalette.EventBrush));
                break;
            case Action:
                Inputs.Add(new WwiseGraphPin(this, WwisePinKind.ActionIn, true, "From Event", WwisePalette.EventBrush));
                Outputs.Add(new WwiseGraphPin(this, WwisePinKind.ActionTargetOut, false, "Target", WwisePalette.ActionBrush));
                break;
            case Sound:
                Inputs.Add(new WwiseGraphPin(this, WwisePinKind.NodeIn, true, "Parent / Trigger", WwisePalette.SoundBrush));
                Outputs.Add(new WwiseGraphPin(this, WwisePinKind.MediaOut, false, "Media", WwisePalette.StreamBrush));
                Outputs.Add(new WwiseGraphPin(this, WwisePinKind.BusOut, false, "Bus", WwisePalette.BusBrush));
                break;
            case MusicTrack:
                Inputs.Add(new WwiseGraphPin(this, WwisePinKind.NodeIn, true, "Segment / Trigger", WwisePalette.MusicBrush));
                Outputs.Add(new WwiseGraphPin(this, WwisePinKind.MediaOut, false, "Media", WwisePalette.StreamBrush));
                Outputs.Add(new WwiseGraphPin(this, WwisePinKind.BusOut, false, "Bus", WwisePalette.BusBrush));
                break;
            case ActorMixer or RandSeqContainer or SwitchContainer or LayerContainer
                or MusicSegment or MusicRandomSequence or MusicSwitch:
                Inputs.Add(new WwiseGraphPin(this, WwisePinKind.NodeIn, true, "Parent / Trigger", HeaderBrush));
                Outputs.Add(new WwiseGraphPin(this, WwisePinKind.ChildrenOut, false, "Children", HeaderBrush));
                Outputs.Add(new WwiseGraphPin(this, WwisePinKind.BusOut, false, "Bus", WwisePalette.BusBrush));
                break;
            case Bus:
                Inputs.Add(new WwiseGraphPin(this, WwisePinKind.BusIn, true, "Routed In", WwisePalette.BusBrush));
                Outputs.Add(new WwiseGraphPin(this, WwisePinKind.BusOut, false, "Parent Bus", WwisePalette.BusBrush));
                break;
            default:
                Inputs.Add(new WwiseGraphPin(this, WwisePinKind.NodeIn, true, "Ref", HeaderBrush));
                break;
        }
    }

    public static (string Label, Brush Brush, EFontAwesomeIcon Icon) GetPresentation(HircType type) => type switch
    {
        HircType.Event => ("Event", WwisePalette.EventBrush, EFontAwesomeIcon.Solid_Bolt),
        HircType.Action => ("Action", WwisePalette.ActionBrush, EFontAwesomeIcon.Solid_PlayCircle),
        HircType.Sound => ("Sound", WwisePalette.SoundBrush, EFontAwesomeIcon.Solid_VolumeUp),
        HircType.RandomSequenceContainer => ("Rand/Seq", WwisePalette.ContainerBrush, EFontAwesomeIcon.Solid_Random),
        HircType.SwitchContainer => ("Switch", WwisePalette.SwitchBrush, EFontAwesomeIcon.Solid_CodeBranch),
        HircType.ActorMixer => ("Actor-Mixer", WwisePalette.MixerBrush, EFontAwesomeIcon.Solid_SlidersH),
        HircType.LayerContainer => ("Blend/Layer", WwisePalette.ContainerBrush, EFontAwesomeIcon.Solid_LayerGroup),
        HircType.MusicTrack => ("Music Track", WwisePalette.MusicBrush, EFontAwesomeIcon.Solid_Music),
        HircType.MusicSegment => ("Music Segment", WwisePalette.MusicBrush, EFontAwesomeIcon.Solid_Stream),
        HircType.MusicRandomSequence => ("Music Playlist", WwisePalette.MusicBrush, EFontAwesomeIcon.Solid_ListOl),
        HircType.MusicSwitch => ("Music Switch", WwisePalette.MusicBrush, EFontAwesomeIcon.Solid_Sitemap),
        HircType.Bus => ("Audio Bus", WwisePalette.BusBrush, EFontAwesomeIcon.Solid_BroadcastTower),
        HircType.AuxiliaryBus => ("Aux Bus", WwisePalette.BusBrush, EFontAwesomeIcon.Solid_WaveSquare),
        HircType.Attenuation => ("Attenuation", WwisePalette.ShareSetBrush, EFontAwesomeIcon.Solid_Bullseye),
        HircType.State => ("State", WwisePalette.ShareSetBrush, EFontAwesomeIcon.Solid_ToggleOn),
        HircType.FxShareSet or HircType.FxCustom => ("Effect FX", WwisePalette.FxBrush, EFontAwesomeIcon.Solid_Magic),
        _ => (type.ToString(), WwisePalette.OtherBrush, EFontAwesomeIcon.Solid_Cog)
    };
}

public static class WwisePalette
{
    public static readonly Brush EventBrush = Freeze("#C94A4A");
    public static readonly Brush ActionBrush = Freeze("#D1863C");
    public static readonly Brush SoundBrush = Freeze("#3A8FD6");
    public static readonly Brush StreamBrush = Freeze("#2FA3A8");
    public static readonly Brush ContainerBrush = Freeze("#3D9B6E");
    public static readonly Brush SwitchBrush = Freeze("#2D9988");
    public static readonly Brush MixerBrush = Freeze("#5A9A4E");
    public static readonly Brush MusicBrush = Freeze("#7E63C4");
    public static readonly Brush BusBrush = Freeze("#B89635");
    public static readonly Brush ShareSetBrush = Freeze("#8B6F99");
    public static readonly Brush FxBrush = Freeze("#B85A8F");
    public static readonly Brush OtherBrush = Freeze("#6E7480");
    public static readonly Brush UeEventBrush = Freeze("#8E4242");
    public static readonly Brush UeStreamBrush = Freeze("#2D767A");
    public static readonly DoubleCollection DashedStrokeArray = FreezeDash(5, 3);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<EFontAwesomeIcon, ImageSource> WhiteIconCache = new();

    public static void PrewarmIconCache()
    {
        EFontAwesomeIcon[] icons =
        [
            EFontAwesomeIcon.Solid_Bolt,
            EFontAwesomeIcon.Solid_PlayCircle,
            EFontAwesomeIcon.Solid_VolumeUp,
            EFontAwesomeIcon.Solid_Random,
            EFontAwesomeIcon.Solid_CodeBranch,
            EFontAwesomeIcon.Solid_SlidersH,
            EFontAwesomeIcon.Solid_LayerGroup,
            EFontAwesomeIcon.Solid_Music,
            EFontAwesomeIcon.Solid_Stream,
            EFontAwesomeIcon.Solid_ListOl,
            EFontAwesomeIcon.Solid_Sitemap,
            EFontAwesomeIcon.Solid_BroadcastTower,
            EFontAwesomeIcon.Solid_WaveSquare,
            EFontAwesomeIcon.Solid_Bullseye,
            EFontAwesomeIcon.Solid_ToggleOn,
            EFontAwesomeIcon.Solid_Magic,
            EFontAwesomeIcon.Solid_Cog,
            EFontAwesomeIcon.Solid_Cube,
            EFontAwesomeIcon.Solid_FileAudio
        ];
        foreach (var icon in icons)
            GetCachedWhiteIcon(icon);
    }

    public static ImageSource GetCachedWhiteIcon(EFontAwesomeIcon icon) =>
        WhiteIconCache.GetOrAdd(icon, static ic =>
        {
            var img = FontAwesome5.Extensions.EFontAwesomeIconsExtensions.CreateImageSource(ic, Brushes.White);
            if (img is Freezable f && f.CanFreeze) f.Freeze();
            return img;
        });

    private static SolidColorBrush Freeze(string hex)
    {
        var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex);
        b.Freeze();
        return b;
    }

    private static DoubleCollection FreezeDash(params double[] values)
    {
        var dc = new DoubleCollection(values);
        dc.Freeze();
        return dc;
    }
}

public sealed class WwiseTreeItem : NotifyPropertyChangedBase
{
    public string Header { get; set; }
    public string Detail { get; set; }
    public uint? HircId { get; set; }
    public HircType? HircType { get; set; }
    public bool IsCategory { get; set; }
    public EFontAwesomeIcon Icon { get; set; }
    public Brush AccentBrush { get; set; }
    public ObservableCollection<WwiseTreeItem> Children { get; } = [];

    private bool _isExpanded;
    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class WwiseHircListRow
{
    public int Index { get; init; }
    public uint Id { get; init; }
    public HircType Type { get; init; }
    public string DisplayName { get; init; }
    public string Summary { get; init; }
    public Brush AccentBrush { get; init; }
    public EFontAwesomeIcon Icon { get; init; }
    public HircItemContainer Container { get; init; }
}

public sealed class WwiseMediaEntry
{
    public uint Id { get; init; }
    public string IdHex => $"0x{Id:X8}";
    public int SizeBytes { get; init; }
    public string SizeFormatted => SizeBytes >= 1024 ? $"{SizeBytes / 1024.0:0.0} KB" : $"{SizeBytes} B";
    public string FormatSummary { get; init; }
    public int ReferenceCount { get; init; }
    public bool IsPrefetch { get; init; }
    public byte[] Data { get; init; }
}

public sealed class WwiseStreamListEntry
{
    public ExportEntry Export { get; init; }
    public uint Id { get; init; }
    public string IdHex => $"0x{Id:X8}";
    public string Name => Export.ObjectName.Instanced;
    public string Storage { get; init; }
    public int SizeBytes { get; init; }
    public int ReferenceCount { get; init; }
}

public sealed class WwiseBankListItem : NotifyPropertyChangedBase
{
    public ExportEntry Export { get; }
    public int UIndex => Export.UIndex;
    public string Name => Export.ObjectName.Instanced;
    public string ParentPath => Export.ParentFullPath;
    public string VersionTag { get; private set; }
    public bool IsReadOnly { get; private set; }
    public bool IsModified => Export.EntryHasPendingChanges;

    public WwiseBankListItem(ExportEntry export)
    {
        Export = export;
        RefreshHeaderInfo();
    }

    private void RefreshHeaderInfo()
    {
        try
        {
            // Fast header-only peek: reads raw bulk bytes and scans 8-byte chunk headers (BKHD/HIRC/DIDX)
            // without running full BinarySerializer deserialization on every bank in the package.
            var bin = Export.GetBinaryData<LegendaryExplorerCore.Unreal.BinaryConverters.WwiseBank>();
            byte[] raw = bin.BnkFile;
            if (raw == null || raw.Length < 16)
            {
                VersionTag = "Empty";
                IsReadOnly = true;
            }
            else if (TryPeekBankHeader(raw, out uint version, out int hircCount, out int wemCount))
            {
                if (Export.Game == MEGame.LE2 && version == 38)
                {
                    VersionTag = "v38 · Read-Only";
                    IsReadOnly = true;
                }
                else
                {
                    VersionTag = $"v{version} · {hircCount} HIRC · {wemCount} WEM";
                    IsReadOnly = !WwisePackageSync.IsSupportedGame(Export.Game);
                }
            }
            else
            {
                VersionTag = "Unreadable";
                IsReadOnly = true;
            }
        }
        catch
        {
            VersionTag = "Unreadable";
            IsReadOnly = true;
        }
    }

    /// <summary>
    /// Scans Wwise SoundBank chunk headers (BKHD, HIRC, DIDX) in O(chunks) with zero allocations.
    /// </summary>
    private static bool TryPeekBankHeader(byte[] data, out uint version, out int hircCount, out int wemCount)
    {
        version = 0;
        hircCount = 0;
        wemCount = 0;
        if (data == null || data.Length < 16) return false;

        // First chunk must be BKHD (0x44484B42 LE)
        if (data[0] != (byte)'B' || data[1] != (byte)'K' || data[2] != (byte)'H' || data[3] != (byte)'D')
            return false;

        int pos = 0;
        while (pos + 8 <= data.Length)
        {
            uint tag = BitConverter.ToUInt32(data, pos);
            uint chunkSize = BitConverter.ToUInt32(data, pos + 4);
            int payloadStart = pos + 8;
            if (payloadStart > data.Length) break;

            switch (tag)
            {
                case 0x44484B42: // "BKHD"
                    if (payloadStart + 4 <= data.Length)
                        version = BitConverter.ToUInt32(data, payloadStart);
                    break;
                case 0x43524948: // "HIRC"
                    if (payloadStart + 4 <= data.Length)
                        hircCount = (int)BitConverter.ToUInt32(data, payloadStart);
                    break;
                case 0x58444944: // "DIDX" (12 bytes per MediaHeader entry)
                    wemCount = (int)(chunkSize / 12);
                    break;
            }

            long nextPos = (long)payloadStart + chunkSize;
            if (nextPos <= pos || nextPos > data.Length) break;
            pos = (int)nextPos;
        }

        return version != 0;
    }

    public void RefreshModified()
    {
        RefreshHeaderInfo();
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(ParentPath));
        OnPropertyChanged(nameof(VersionTag));
        OnPropertyChanged(nameof(IsReadOnly));
        OnPropertyChanged(nameof(IsModified));
    }
}

/// <summary>
/// Builds both the Wwise-Authoring-style hierarchy tree and the interactive Nodify graph + layered auto-layout.
/// </summary>
public static class WwiseGraphAndTreeBuilder
{
    public static List<WwiseTreeItem> BuildHierarchyTree(
        WwiserBank bank,
        WwiseNameResolver names,
        string searchFilter = null,
        string typeCategoryFilter = null)
    {
        if (bank?.HIRC == null) return [];

        var itemsById = bank.HIRC.Items.GroupBy(i => i.Item.Id).ToDictionary(g => g.Key, g => g.First());
        string query = searchFilter?.Trim();
        bool hasQuery = !string.IsNullOrEmpty(query);

        bool MatchesFilter(HircItemContainer c)
        {
            if (!string.IsNullOrEmpty(typeCategoryFilter) && typeCategoryFilter != "All")
            {
                bool typeOk = typeCategoryFilter switch
                {
                    "Events" => c.Type.Value == HircType.Event,
                    "Actions" => c.Type.Value == HircType.Action,
                    "Sounds" => c.Type.Value == HircType.Sound,
                    "Containers" => c.Type.Value is HircType.ActorMixer or HircType.RandomSequenceContainer or HircType.SwitchContainer or HircType.LayerContainer,
                    "Music" => c.Type.Value is HircType.MusicTrack or HircType.MusicSegment or HircType.MusicRandomSequence or HircType.MusicSwitch,
                    "Buses" => c.Type.Value is HircType.Bus or HircType.AuxiliaryBus,
                    "ShareSets" => c.Type.Value is HircType.Attenuation or HircType.State or HircType.FxShareSet or HircType.FxCustom,
                    _ => true
                };
                if (!typeOk) return false;
            }
            if (!hasQuery) return true;
            if (c.Item.Id.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
            if ($"0x{c.Item.Id:X8}".Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
            if (c.Type.Value.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
            if (names.TryResolve(c.Item.Id, out string n) && n.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
            if (c.Item is Sound s && ($"{s.BankSourceData.MediaInformation.SourceId}".Contains(query, StringComparison.OrdinalIgnoreCase)
                || $"0x{s.BankSourceData.MediaInformation.SourceId:X8}".Contains(query, StringComparison.OrdinalIgnoreCase)))
                return true;
            return false;
        }

        WwiseTreeItem MakeNodeItem(HircItemContainer c, string extraDetail = null)
        {
            var (label, brush, icon) = WwiseGraphNode.GetPresentation(c.Type.Value);
            string name = names.TryResolve(c.Item.Id, out string r) ? r : $"{label} {c.Item.Id}";
            string detail = extraDetail ?? $"[{label}] {c.Item.Id}";
            return new WwiseTreeItem
            {
                Header = name,
                Detail = detail,
                HircId = c.Item.Id,
                HircType = c.Type.Value,
                Icon = icon,
                AccentBrush = brush,
                IsExpanded = hasQuery
            };
        }

        // 1. Events
        var eventsCat = MakeCategory("Events", EFontAwesomeIcon.Solid_Bolt, WwisePalette.EventBrush);
        var referencedActionIds = new HashSet<uint>();
        foreach (var c in bank.HIRC.Items.Where(i => i.Item is Event))
        {
            var ev = (Event)c.Item;
            var evNode = MakeNodeItem(c, $"[Event] {ev.Id} ({ev.ActionIds.Count} actions)");
            foreach (uint aid in ev.ActionIds)
            {
                referencedActionIds.Add(aid);
                if (itemsById.TryGetValue(aid, out var actC) && actC.Item is Action act)
                {
                    string targetStr = act.TargetId != 0 ? $" → {names.FormatId(act.TargetId)}" : "";
                    evNode.Children.Add(MakeNodeItem(actC, $"[{act.Type.Value}]{targetStr}"));
                }
            }
            if (TreeMatches(evNode, c, MatchesFilter))
                eventsCat.Children.Add(evNode);
        }

        // 2. Actor-Mixer Hierarchy (Sound, ActorMixer, RandSeq, Switch, Layer)
        var actorCat = MakeCategory("Actor-Mixer Hierarchy", EFontAwesomeIcon.Solid_SlidersH, WwisePalette.MixerBrush);
        var actorItems = bank.HIRC.Items.Where(i => i.Type.Value is HircType.ActorMixer or HircType.RandomSequenceContainer
            or HircType.SwitchContainer or HircType.LayerContainer or HircType.Sound).ToList();
        var actorSet = new HashSet<uint>(actorItems.Select(i => i.Item.Id));
        var actorRoots = actorItems.Where(i =>
        {
            uint pid = WwiseBankOperations.GetDirectParentId(i.Item);
            return pid == 0 || !actorSet.Contains(pid);
        }).ToList();

        var visitedActor = new HashSet<uint>();
        WwiseTreeItem BuildActorSubtree(HircItemContainer c)
        {
            var node = MakeNodeItem(c);
            if (!visitedActor.Add(c.Item.Id)) return node;
            var childIds = WwiseBankOperations.GetChildrenList(c.Item);
            if (childIds != null)
            {
                foreach (uint cid in childIds)
                {
                    if (itemsById.TryGetValue(cid, out var childC) && actorSet.Contains(cid))
                        node.Children.Add(BuildActorSubtree(childC));
                }
            }
            return node;
        }
        foreach (var root in actorRoots)
        {
            var sub = BuildActorSubtree(root);
            if (PruneOrKeep(sub, itemsById, MatchesFilter))
                actorCat.Children.Add(sub);
        }

        // 3. Interactive Music Hierarchy
        var musicCat = MakeCategory("Interactive Music", EFontAwesomeIcon.Solid_Music, WwisePalette.MusicBrush);
        var musicItems = bank.HIRC.Items.Where(i => i.Type.Value is HircType.MusicSwitch or HircType.MusicRandomSequence
            or HircType.MusicSegment or HircType.MusicTrack).ToList();
        var musicSet = new HashSet<uint>(musicItems.Select(i => i.Item.Id));
        var musicRoots = musicItems.Where(i =>
        {
            uint pid = WwiseBankOperations.GetDirectParentId(i.Item);
            return pid == 0 || !musicSet.Contains(pid);
        }).ToList();

        var visitedMusic = new HashSet<uint>();
        WwiseTreeItem BuildMusicSubtree(HircItemContainer c)
        {
            var node = MakeNodeItem(c);
            if (!visitedMusic.Add(c.Item.Id)) return node;
            var childIds = WwiseBankOperations.GetChildrenList(c.Item);
            if (childIds != null)
            {
                foreach (uint cid in childIds)
                {
                    if (itemsById.TryGetValue(cid, out var childC) && musicSet.Contains(cid))
                        node.Children.Add(BuildMusicSubtree(childC));
                }
            }
            return node;
        }
        foreach (var root in musicRoots)
        {
            var sub = BuildMusicSubtree(root);
            if (PruneOrKeep(sub, itemsById, MatchesFilter))
                musicCat.Children.Add(sub);
        }

        // 4. Master-Mixer Hierarchy (Buses & AuxBuses)
        var busCat = MakeCategory("Master-Mixer (Buses)", EFontAwesomeIcon.Solid_BroadcastTower, WwisePalette.BusBrush);
        var busItems = bank.HIRC.Items.Where(i => i.Item is Bus).ToList();
        var busSet = new HashSet<uint>(busItems.Select(i => i.Item.Id));
        var busChildren = busItems.ToLookup(b => ((Bus)b.Item).OverrideBusId);
        var busRoots = busItems.Where(b => ((Bus)b.Item).OverrideBusId == 0 || !busSet.Contains(((Bus)b.Item).OverrideBusId)).ToList();
        var visitedBus = new HashSet<uint>();
        WwiseTreeItem BuildBusSubtree(HircItemContainer c)
        {
            var node = MakeNodeItem(c);
            if (!visitedBus.Add(c.Item.Id)) return node;
            foreach (var child in busChildren[c.Item.Id])
                node.Children.Add(BuildBusSubtree(child));
            return node;
        }
        foreach (var root in busRoots)
        {
            var sub = BuildBusSubtree(root);
            if (PruneOrKeep(sub, itemsById, MatchesFilter))
                busCat.Children.Add(sub);
        }

        // 5. ShareSets, Orphan Actions, & Other
        var otherCat = MakeCategory("ShareSets & Other", EFontAwesomeIcon.Solid_Cog, WwisePalette.ShareSetBrush);
        foreach (var c in bank.HIRC.Items)
        {
            bool handled = c.Item is Event or Bus
                || actorSet.Contains(c.Item.Id)
                || musicSet.Contains(c.Item.Id)
                || (c.Item is Action && referencedActionIds.Contains(c.Item.Id));
            if (handled) continue;
            if (MatchesFilter(c))
                otherCat.Children.Add(MakeNodeItem(c));
        }

        var result = new List<WwiseTreeItem>();
        foreach (var cat in new[] { eventsCat, actorCat, musicCat, busCat, otherCat })
        {
            if (cat.Children.Count > 0)
            {
                cat.Header = $"{cat.Header} ({cat.Children.Count})";
                cat.IsExpanded = true;
                result.Add(cat);
            }
        }
        return result;
    }

    private static bool TreeMatches(WwiseTreeItem node, HircItemContainer c, Func<HircItemContainer, bool> predicate)
    {
        if (predicate(c)) return true;
        return node.Children.Any();
    }

    private static bool PruneOrKeep(WwiseTreeItem node, Dictionary<uint, HircItemContainer> itemsById, Func<HircItemContainer, bool> predicate)
    {
        bool selfMatches = node.HircId.HasValue && itemsById.TryGetValue(node.HircId.Value, out var c) && predicate(c);
        if (selfMatches) return true;

        for (int i = node.Children.Count - 1; i >= 0; i--)
        {
            if (!PruneOrKeep(node.Children[i], itemsById, predicate))
                node.Children.RemoveAt(i);
        }
        return node.Children.Count > 0;
    }

    private static WwiseTreeItem MakeCategory(string title, EFontAwesomeIcon icon, Brush brush) => new()
    {
        Header = title,
        IsCategory = true,
        Icon = icon,
        AccentBrush = brush,
        IsExpanded = true
    };

    public static (List<WwiseGraphNode> Nodes, List<WwiseGraphConnection> Connections) BuildGraph(
        WwiserBank bank,
        IMEPackage package,
        WwiseNameResolver names,
        WwiseBusRouting routing,
        bool showBusEdges,
        bool showPackageExports,
        IReadOnlyDictionary<string, Point> savedLocations,
        IReadOnlyList<WwiseValidationIssue> issues,
        IReadOnlyDictionary<uint, ExportEntry> cachedStreamExports = null,
        IReadOnlyDictionary<uint, List<ExportEntry>> cachedEventExports = null)
    {
        var nodes = new List<WwiseGraphNode>();
        var connections = new List<WwiseGraphConnection>();
        if (bank?.HIRC == null) return (nodes, connections);

        IReadOnlyDictionary<uint, ExportEntry> streamExportsById = cachedStreamExports;
        IReadOnlyDictionary<uint, List<ExportEntry>> eventExportsById = cachedEventExports;
        if (streamExportsById == null || eventExportsById == null)
        {
            var streams = new Dictionary<uint, ExportEntry>();
            var events = new Dictionary<uint, List<ExportEntry>>();
            if (package != null)
            {
                foreach (var exp in package.Exports)
                {
                    if (exp.IsDefaultObject) continue;
                    if (exp.ClassName == "WwiseStream")
                    {
                        uint sid = unchecked((uint)(exp.GetProperty<IntProperty>("Id")?.Value ?? 0));
                        if (sid != 0) streams.TryAdd(sid, exp);
                    }
                    else if (exp.ClassName == "WwiseEvent")
                    {
                        uint eid = unchecked((uint)(exp.GetProperty<IntProperty>("Id")?.Value ?? 0));
                        uint nh = WwiseHelper.GetId(exp.ObjectName.Instanced);
                        if (eid != 0) AddToMulti(events, eid, exp);
                        if (nh != 0 && nh != eid) AddToMulti(events, nh, exp);
                    }
                }
            }
            streamExportsById = streams;
            eventExportsById = events;
        }

        var playableIds = new HashSet<uint>(bank.EmbeddedFiles.Select(f => f.Id));
        foreach (uint sid in streamExportsById.Keys) playableIds.Add(sid);

        var issueLookup = (issues ?? [])
            .Where(i => i.ObjectId.HasValue && i.Severity != WwiseValidationSeverity.Info)
            .GroupBy(i => i.ObjectId.Value)
            .ToDictionary(g => g.Key, g => string.Join("\n", g.Select(x => $"[{x.Severity}] {x.Message}")));

        var hircNodes = new Dictionary<uint, WwiseGraphNode>();
        foreach (var item in bank.HIRC.Items)
        {
            if (hircNodes.ContainsKey(item.Item.Id)) continue;
            var node = new WwiseGraphNode(item, names, routing, playableIds);
            if (issueLookup.TryGetValue(item.Item.Id, out string tip))
            {
                node.HasIssue = true;
                node.IssueTooltip = tip;
            }
            hircNodes[item.Item.Id] = node;
            nodes.Add(node);
        }

        var exportNodes = new Dictionary<int, WwiseGraphNode>();
        WwiseGraphNode GetOrAddExportNode(ExportEntry exp)
        {
            if (!exportNodes.TryGetValue(exp.UIndex, out var n))
            {
                n = new WwiseGraphNode(exp);
                exportNodes[exp.UIndex] = n;
                nodes.Add(n);
            }
            return n;
        }

        void Connect(WwiseGraphPin from, WwiseGraphPin to, WwiseConnectionKind kind, Brush stroke, string tip, bool dashed = false)
        {
            if (from == null || to == null) return;
            from.IsConnected = true;
            to.IsConnected = true;
            connections.Add(new WwiseGraphConnection(from, to, kind, stroke, tip,
                dashed ? WwisePalette.DashedStrokeArray : null));
        }

        foreach (var node in hircNodes.Values.ToList())
        {
            var item = node.HircContainer.Item;
            switch (item)
            {
                case Event ev:
                    if (showPackageExports && eventExportsById.TryGetValue(ev.Id, out var ueEvents))
                    {
                        foreach (var ueEv in ueEvents)
                        {
                            var expNode = GetOrAddExportNode(ueEv);
                            Connect(expNode.FindPin(WwisePinKind.EventExportOut), node.FindPin(WwisePinKind.EventIn),
                                WwiseConnectionKind.ExportLink, WwisePalette.UeEventBrush, "UE WwiseEvent → HIRC Event", dashed: true);
                        }
                    }
                    foreach (uint aid in ev.ActionIds)
                    {
                        if (hircNodes.TryGetValue(aid, out var actNode))
                        {
                            Connect(node.FindPin(WwisePinKind.EventActionsOut), actNode.FindPin(WwisePinKind.ActionIn),
                                WwiseConnectionKind.EventToAction, WwisePalette.EventBrush, "Event → Action");
                        }
                    }
                    break;

                case Action act:
                    if (act.TargetId != 0 && hircNodes.TryGetValue(act.TargetId, out var targetNode))
                    {
                        var targetPin = targetNode.FindPin(WwisePinKind.NodeIn) ?? targetNode.FindPin(WwisePinKind.BusIn);
                        Connect(node.FindPin(WwisePinKind.ActionTargetOut), targetPin,
                            WwiseConnectionKind.ActionToTarget, WwisePalette.ActionBrush, $"Action ({act.Type.Value}) → Target");
                    }
                    break;

                case Sound snd:
                    if (showPackageExports && snd.BankSourceData.StreamType.Value != StreamType.StreamTypeInner.DataBnk &&
                        streamExportsById.TryGetValue(snd.BankSourceData.MediaInformation.SourceId, out var streamExp))
                    {
                        var expNode = GetOrAddExportNode(streamExp);
                        Connect(node.FindPin(WwisePinKind.MediaOut), expNode.FindPin(WwisePinKind.MediaIn),
                            WwiseConnectionKind.ExportLink, WwisePalette.UeStreamBrush, "Sound → UE WwiseStream", dashed: true);
                    }
                    break;

                case MusicTrack mt:
                    if (showPackageExports)
                    {
                        foreach (var src in mt.Sources)
                        {
                            if (src.StreamType.Value != StreamType.StreamTypeInner.DataBnk &&
                                streamExportsById.TryGetValue(src.MediaInformation.SourceId, out var mStreamExp))
                            {
                                var expNode = GetOrAddExportNode(mStreamExp);
                                Connect(node.FindPin(WwisePinKind.MediaOut), expNode.FindPin(WwisePinKind.MediaIn),
                                    WwiseConnectionKind.ExportLink, WwisePalette.UeStreamBrush, "MusicTrack → UE WwiseStream", dashed: true);
                            }
                        }
                    }
                    break;
            }

            // Hierarchy parent -> child edges
            var childIds = WwiseBankOperations.GetChildrenList(item);
            if (childIds != null)
            {
                var outPin = node.FindPin(WwisePinKind.ChildrenOut);
                foreach (uint cid in childIds)
                {
                    if (hircNodes.TryGetValue(cid, out var childNode))
                    {
                        Connect(outPin, childNode.FindPin(WwisePinKind.NodeIn),
                            WwiseConnectionKind.ParentToChild, node.HeaderBrush, "Parent → Child");
                    }
                }
            }

            // Bus routing edges (optional for non-bus nodes, always drawn between Bus -> Parent Bus)
            if (item is Bus bus && bus.OverrideBusId != 0 && hircNodes.TryGetValue(bus.OverrideBusId, out var parentBus))
            {
                Connect(node.FindPin(WwisePinKind.BusOut), parentBus.FindPin(WwisePinKind.BusIn),
                    WwiseConnectionKind.BusRoute, WwisePalette.BusBrush, "Child Bus → Parent Bus");
            }
            else if (showBusEdges && item is IHasNode hasNode && hasNode.NodeBaseParameters.OverrideBusId != 0 &&
                     hircNodes.TryGetValue(hasNode.NodeBaseParameters.OverrideBusId, out var targetBus))
            {
                Connect(node.FindPin(WwisePinKind.BusOut), targetBus.FindPin(WwisePinKind.BusIn),
                    WwiseConnectionKind.BusRoute, WwisePalette.BusBrush, "Routes to Bus", dashed: true);
            }
        }

        // Apply saved positions where available; auto-layout any unpositioned nodes.
        bool allHavePositions = savedLocations != null && nodes.Count > 0 && nodes.All(n => savedLocations.ContainsKey(n.NodeKey));
        if (allHavePositions)
        {
            foreach (var n in nodes)
                n.Location = savedLocations[n.NodeKey];
        }
        else
        {
            AutoLayout(nodes, connections);
            if (savedLocations != null && savedLocations.Count > 0)
            {
                foreach (var n in nodes)
                    if (savedLocations.TryGetValue(n.NodeKey, out var pt))
                        n.Location = pt;
            }
        }

        return (nodes, connections);
    }

    /// <summary>
    /// Sugiyama-style layered DAG auto-layout with edge-span tightening, crossing minimization,
    /// and quadratic vertical alignment (PAV) so connected nodes stay close together.
    /// </summary>
    public static void AutoLayout(
        IReadOnlyList<WwiseGraphNode> nodes,
        IReadOnlyList<WwiseGraphConnection> connections,
        IReadOnlyDictionary<WwiseGraphNode, Size> measuredSizes = null)
    {
        WwiseGraphLayout.Arrange(nodes, connections, measuredSizes);
    }

    private static void AddToMulti<TKey, TVal>(Dictionary<TKey, List<TVal>> dict, TKey key, TVal val)
    {
        if (!dict.TryGetValue(key, out var list))
        {
            list = [];
            dict[key] = list;
        }
        if (!list.Contains(val)) list.Add(val);
    }
}
