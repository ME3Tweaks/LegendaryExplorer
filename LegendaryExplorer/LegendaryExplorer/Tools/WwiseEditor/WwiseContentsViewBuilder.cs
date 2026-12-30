using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using FontAwesome5;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Sound.Wwise;
using ME3Tweaks.Wwiser.Model.Action;
using ME3Tweaks.Wwiser.Model.Hierarchy;
using ME3Tweaks.Wwiser.Model.Hierarchy.Enums;
using Action = ME3Tweaks.Wwiser.Model.Hierarchy.Action;
using Sound = ME3Tweaks.Wwiser.Model.Hierarchy.Sound;
using WwiserBank = ME3Tweaks.Wwiser.WwiseBank;

namespace LegendaryExplorer.Tools.WwiseEditor;

public interface IWwiseContentsHost : IWwiseInspectorHost
{
    WwiseBankGraphIndex GraphIndex { get; }

    void FocusInFlowGraph(uint hircId);
    void FocusInFlowGraph(WwiseHircKey key) => FocusInFlowGraph(key.Id);
    void AddChildHirc(uint parentId, HircType childType);
}

public sealed class WwiseContentsRow
{
    internal IWwiseContentsHost Host { get; set; }
    internal uint ContextHircId { get; set; }
    public uint HircId { get; init; }
    public WwiseHircKey? HircKey { get; init; }
    public WwiseExportReference Export { get; init; }
    public ExportEntry ExternalBankExport { get; init; }
    public string RoleBadge { get; init; }
    public Brush RoleBrush { get; init; }
    public EFontAwesomeIcon Icon { get; init; }
    public Brush AccentBrush { get; init; }
    public string Name { get; init; }
    public string TypeLabel { get; init; }
    public string Detail { get; init; }
    public bool CanPlay { get; init; }
    public uint PlaySourceId { get; init; }
    private readonly uint? playNodeId;
    /// <summary>The node whose insert effects <see cref="PlaySourceId"/> plays through: the row's own, or an action's target.</summary>
    public uint PlayNodeId
    {
        get => playNodeId ?? (HircKey is { Namespace: WwiseHircNamespace.AudioNode } k ? k.Id : 0);
        init => playNodeId = value;
    }
    public bool CanDetach { get; init; }
    public bool CanRemoveAction { get; init; }
    public uint OwnerEventId { get; init; }
}

/// <summary>
/// Builds a Wwise Authoring-style Contents &amp; References center view for the currently selected HIRC object:
/// parent breadcrumbs, direct children / event actions (virtualized for huge containers), and incoming "Referenced By" links.
/// </summary>
public static class WwiseContentsViewBuilder
{
    private static readonly Brush CardBg = Freeze("#252526");
    private static readonly Brush RowBg = Freeze("#1E1E1E");
    private static readonly Brush BorderCol = Freeze("#3A3A3D");
    private static readonly Brush TextCol = Freeze("#E8E8EC");
    private static readonly Brush MutedCol = Freeze("#9A9AA6");
    private static readonly Brush AccentBg = Freeze("#2E3A47");

    private static SolidColorBrush Freeze(string hex)
    {
        var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex);
        b.Freeze();
        return b;
    }

    public static UIElement Build(IWwiseContentsHost host, uint? selectedHircId, WwiseExportReference selectedExport)
    {
        WwiseHircKey? key = selectedHircId.HasValue ? host?.GraphIndex?.ResolveKey(selectedHircId.Value) : null;
        return Build(host, key, selectedExport);
    }

    public static UIElement Build(IWwiseContentsHost host, WwiseHircKey? selectedHircKey, WwiseExportReference selectedExport)
    {
        if (host?.DraftBank == null || host.GraphIndex == null)
            return EmptyMessage("Open a SoundBank and select an object in the Hierarchy tree to inspect its contents and references.");

        if (selectedExport != null)
            return BuildExportContents(host, selectedExport);

        if (!selectedHircKey.HasValue || !host.GraphIndex.ItemsByKey.TryGetValue(selectedHircKey.Value, out var container))
            return EmptyMessage("Select an Event, Container, Sound, Bus, or ShareSet in the Hierarchy tree to browse its contents and references.");

        var grid = new Grid { Margin = new Thickness(8) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Breadcrumb + Header
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(3, GridUnitType.Star), MinHeight = 120 }); // Primary Contents
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(6) }); // Splitter
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2, GridUnitType.Star), MinHeight = 100 }); // Referenced By

        // Row 0: Header + Breadcrumb trail + Quick actions
        var header = BuildHeaderCard(host, container);
        Grid.SetRow(header, 0);
        grid.Children.Add(header);

        // Row 1: Primary Contents (Actions / Direct Children / Media Sources / Bus Users)
        var primary = BuildPrimaryContentsCard(host, container);
        Grid.SetRow(primary, 1);
        grid.Children.Add(primary);

        // Row 2: Splitter
        var splitter = new GridSplitter
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Background = Brushes.Transparent
        };
        Grid.SetRow(splitter, 2);
        grid.Children.Add(splitter);

        // Row 3: Referenced By (Incoming links)
        var refs = BuildReferencesCard(host, container);
        Grid.SetRow(refs, 3);
        grid.Children.Add(refs);

        return grid;
    }

    private static UIElement EmptyMessage(string msg) => new TextBlock
    {
        Text = msg,
        Foreground = MutedCol,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(24)
    };

    private static Border BuildHeaderCard(IWwiseContentsHost host, HircItemContainer container)
    {
        uint id = container.Item.Id;
        var key = WwiseBankOperations.GetHircKey(container);
        var (typeLabel, accentBrush, icon) = WwiseGraphNode.GetPresentation(container.Type.Value);
        string title = host.NameResolver.TryResolve(key, out string resolved) ? resolved : $"{typeLabel} {id}";

        var stack = new StackPanel();

        // 1. Clickable Breadcrumb trail (Root -> ... -> Parent -> Current)
        var chain = host.GraphIndex.GetBreadcrumbChain(key);
        if (chain.Count > 1)
        {
            var crumbs = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            for (int i = 0; i < chain.Count; i++)
            {
                var step = chain[i];
                var stepKey = WwiseBankOperations.GetHircKey(step);
                var (stLabel, stBrush, _) = WwiseGraphNode.GetPresentation(step.Type.Value);
                string stepName = host.NameResolver.TryResolve(WwiseBankOperations.GetHircKey(step), out string rn) ? rn : $"{stLabel} {step.Item.Id}";
                bool isCurrent = i == chain.Count - 1;

                if (isCurrent)
                {
                    crumbs.Children.Add(new TextBlock
                    {
                        Text = stepName,
                        Foreground = TextCol,
                        FontWeight = FontWeights.SemiBold,
                        FontSize = 11.5,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                }
                else
                {
                    var btn = new Button
                    {
                        Content = stepName,
                        Padding = new Thickness(5, 1, 5, 1),
                        FontSize = 11,
                        Foreground = stBrush,
                        Background = Brushes.Transparent,
                        BorderBrush = BorderCol,
                        BorderThickness = new Thickness(1),
                        Cursor = Cursors.Hand,
                        ToolTip = $"Navigate to {stLabel} {stepKey.Id}"
                    };
                    btn.Click += (_, _) => host.SelectHirc(stepKey);
                    crumbs.Children.Add(btn);
                    crumbs.Children.Add(new TextBlock
                    {
                        Text = " › ",
                        Foreground = MutedCol,
                        FontSize = 12,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                }
            }
            stack.Children.Add(crumbs);
        }

        // 2. Main title row + action buttons
        var topDock = new DockPanel();

        var actions = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(actions, Dock.Right);

        uint playSid = GetPrimarySourceId(container.Item);
        if (playSid != 0 && IsPlayable(host, playSid))
        {
            var playBtn = MakeActionButton("Play", EFontAwesomeIcon.Solid_Play, AccentBg);
            playBtn.Click += (_, _) => host.PlayNode(container.Item.Id, playSid, title);
            actions.Children.Add(playBtn);
        }

        var graphBtn = MakeActionButton("Show in Flow Graph", EFontAwesomeIcon.Solid_ProjectDiagram, null);
        graphBtn.Click += (_, _) => host.FocusInFlowGraph(key);
        actions.Children.Add(graphBtn);

        if (!host.IsReadOnly)
        {
            if (container.Item is Event)
            {
                var addActBtn = MakeActionButton("+ Action", EFontAwesomeIcon.Solid_Plus, null);
                addActBtn.Click += (_, _) => host.CreateActionForEvent(id);
                actions.Children.Add(addActBtn);
            }
            else if (WwiseBankOperations.CanHaveChildren(container.Item))
            {
                HircType defaultChild = container.Item is MusicSegment ? HircType.MusicTrack
                    : container.Item is MusicRandomSequence or MusicSwitch ? HircType.MusicSegment
                    : HircType.Sound;
                string childLabel = defaultChild switch
                {
                    HircType.MusicTrack => "+ Track",
                    HircType.MusicSegment => "+ Segment",
                    _ => "+ Sound"
                };
                var addChildBtn = MakeActionButton(childLabel, EFontAwesomeIcon.Solid_Plus, null);
                addChildBtn.Click += (_, _) => host.AddChildHirc(id, defaultChild);
                actions.Children.Add(addChildBtn);
            }

            if (container.Item is Sound)
            {
                var importBtn = MakeActionButton("Import Audio…", EFontAwesomeIcon.Solid_FileImport, null);
                importBtn.Click += (_, _) => host.ImportWavForHirc(id);
                actions.Children.Add(importBtn);
            }

            if (container.Item is IHasNode)
            {
                var playEvBtn = MakeActionButton("+ Play Event", EFontAwesomeIcon.Solid_Bolt, null);
                playEvBtn.Click += (_, _) => host.CreateEventForNode(id, ActionTypeValue.Play);
                actions.Children.Add(playEvBtn);

                var stopEvBtn = MakeActionButton("+ Stop Event", EFontAwesomeIcon.Solid_StopCircle, null);
                stopEvBtn.Click += (_, _) => host.CreateEventForNode(id, ActionTypeValue.Stop);
                actions.Children.Add(stopEvBtn);
            }
        }

        topDock.Children.Add(actions);

        var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new ImageAwesome
        {
            Icon = icon,
            Width = 16,
            Height = 16,
            Foreground = accentBrush,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        var nameBlock = new StackPanel();
        nameBlock.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextCol,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        var metaParts = new List<string> { typeLabel, $"ID {id} (0x{id:X8})" };
        if (container.Item is IHasNode && host.BusRouting != null)
        {
            var (busId, isOwn) = host.BusRouting.ResolveBus(id);
            if (busId != 0)
            {
                string bn = host.NameResolver.TryResolve(busId, out string bName) ? bName : busId.ToString();
                metaParts.Add(isOwn ? $"Bus: {bn}" : $"Inherited Bus: {bn}");
            }
        }
        nameBlock.Children.Add(new TextBlock
        {
            Text = string.Join("  ·  ", metaParts),
            FontSize = 11,
            Foreground = MutedCol
        });
        titleStack.Children.Add(nameBlock);
        topDock.Children.Add(titleStack);

        stack.Children.Add(topDock);

        return new Border
        {
            Background = CardBg,
            BorderBrush = BorderCol,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 6),
            Child = stack
        };
    }

    private static Border BuildPrimaryContentsCard(IWwiseContentsHost host, HircItemContainer container)
    {
        uint id = container.Item.Id;
        var key = WwiseBankOperations.GetHircKey(container);
        var rows = new List<WwiseContentsRow>();
        string sectionTitle;
        string emptyHint;

        switch (container.Item)
        {
            case Event ev:
                sectionTitle = $"Event Actions ({ev.ActionIds.Count})";
                emptyHint = "This Event has no Actions yet. Click '+ Action' above to add one.";
                for (int i = 0; i < ev.ActionIds.Count; i++)
                {
                    uint aid = ev.ActionIds[i];
                    var actKey = new WwiseHircKey(aid, WwiseHircNamespace.Action);
                    if (host.GraphIndex.ItemsByKey.TryGetValue(actKey, out var actC) && actC.Item is Action act)
                    {
                        string targetStr = act.TargetId == 0 ? "(No Target)" : FormatHircBrief(host, act.TargetId);
                        var scope = WwiseBankFactory.FlagsToScope(act.Type.Data);
                        uint targetPlaySid = act.TargetId != 0 && host.GraphIndex.ItemsByKey.TryGetValue(new WwiseHircKey(act.TargetId, WwiseHircNamespace.AudioNode), out var tc)
                            ? GetPrimarySourceId(tc.Item) : 0;
                        rows.Add(new WwiseContentsRow
                        {
                            HircId = aid,
                            HircKey = actKey,
                            RoleBadge = $"#{i + 1} {act.Type.Value}",
                            RoleBrush = WwisePalette.ActionBrush,
                            Icon = EFontAwesomeIcon.Solid_PlayCircle,
                            AccentBrush = WwisePalette.ActionBrush,
                            Name = host.NameResolver.TryResolve(new WwiseHircKey(aid, WwiseHircNamespace.Action), out string an) ? an : $"Action {aid}",
                            TypeLabel = scope.ToString(),
                            Detail = $"Target → {targetStr}",
                            CanPlay = targetPlaySid != 0 && IsPlayable(host, targetPlaySid),
                            PlaySourceId = targetPlaySid,
                            PlayNodeId = act.TargetId,
                            CanRemoveAction = !host.IsReadOnly,
                            OwnerEventId = id
                        });
                    }
                    else
                    {
                        rows.Add(new WwiseContentsRow
                        {
                            HircId = aid,
                            RoleBadge = $"#{i + 1} Missing",
                            RoleBrush = WwisePalette.EventBrush,
                            Icon = EFontAwesomeIcon.Solid_ExclamationTriangle,
                            AccentBrush = WwisePalette.EventBrush,
                            Name = $"Missing Action {aid}",
                            TypeLabel = "External / Missing",
                            Detail = $"ID {aid}",
                            CanRemoveAction = !host.IsReadOnly,
                            OwnerEventId = id
                        });
                    }
                }
                break;

            case Action act:
                sectionTitle = "Action Target";
                emptyHint = "This Action has no TargetId set. Choose a target in the Inspector on the right.";
                if (act.TargetId != 0)
                {
                    var targetKey = new WwiseHircKey(act.TargetId, act.IsBus ? WwiseHircNamespace.Bus : WwiseHircNamespace.AudioNode);
                    if (!host.GraphIndex.ItemsByKey.TryGetValue(targetKey, out var targetC))
                        host.GraphIndex.ItemsById.TryGetValue(act.TargetId, out targetC);
                    if (targetC != null)
                        rows.Add(MakeHircRow(host, targetC, "Target", WwisePalette.ActionBrush, canDetach: false));
                    else
                    {
                        var extRefs = host.CrossBankIndex?.FindOtherBanks(act.TargetId, host.BankExport);
                        if (extRefs is { Count: > 0 })
                        {
                            foreach (var ext in extRefs)
                                rows.Add(MakeExternalHircRow(host, ext, "Other Bank"));
                        }
                        else
                        {
                            rows.Add(new WwiseContentsRow
                            {
                                HircId = act.TargetId,
                                RoleBadge = "External",
                                RoleBrush = WwisePalette.OtherBrush,
                                Icon = EFontAwesomeIcon.Solid_ExternalLinkAlt,
                                AccentBrush = WwisePalette.OtherBrush,
                                Name = host.NameResolver.FormatId(act.TargetId),
                                TypeLabel = act.IsBus ? "External Bus" : "External Object",
                                Detail = $"Target ID {act.TargetId} (not found in this package)"
                            });
                        }
                    }
                }
                break;

            case Sound snd:
                sectionTitle = "Sound Audio Source";
                emptyHint = "No audio source assigned.";
                {
                    uint sid = snd.BankSourceData.MediaInformation.SourceId;
                    if (WwiseBankOperations.IsSourcePlugin(snd.BankSourceData))
                    {
                        string pluginName = WwiseBankOperations.GetKnownPluginName(snd.BankSourceData.Plugin)
                            ?? $"Plugin 0x{snd.BankSourceData.Plugin.PluginId:X8}";
                        var fxKey = host.GraphIndex.ResolveSourcePluginKey(snd.BankSourceData);
                        if (fxKey.HasValue && host.GraphIndex.ItemsByKey.TryGetValue(fxKey.Value, out var fxC))
                        {
                            rows.Add(MakeHircRow(host, fxC, "Source Plugin", WwisePalette.FxBrush, canDetach: false));
                        }
                        else if (sid != 0 && host.CrossBankIndex?.FindOtherBanks(sid, host.BankExport) is { Count: > 0 } extFx)
                        {
                            foreach (var ext in extFx)
                                rows.Add(MakeExternalHircRow(host, ext, "Source Plugin"));
                        }
                        else
                        {
                            rows.Add(new WwiseContentsRow
                            {
                                HircId = sid,
                                RoleBadge = "Source Plugin",
                                RoleBrush = WwisePalette.FxBrush,
                                Icon = EFontAwesomeIcon.Solid_Magic,
                                AccentBrush = WwisePalette.FxBrush,
                                Name = pluginName,
                                TypeLabel = "Source Plugin FX",
                                Detail = sid != 0 ? $"FX ID {sid} (external/missing)" : "Inline Source Plugin"
                            });
                        }
                    }
                    else
                    {
                        var st = snd.BankSourceData.StreamType.Value;
                        string srcDetail = DescribeMediaSource(host, sid, st, snd.BankSourceData.MediaInformation.InMemoryMediaSize);
                        var linkedStream = st == StreamType.StreamTypeInner.DataBnk ? null : host.Exports.Streams.GetValueOrDefault(sid);
                        rows.Add(new WwiseContentsRow
                        {
                            HircId = id,
                            HircKey = key,
                            Export = linkedStream,
                            RoleBadge = st == StreamType.StreamTypeInner.DataBnk ? "Embedded" : st == StreamType.StreamTypeInner.PrefetchStreaming ? "Prefetch" : "Stream",
                            RoleBrush = st == StreamType.StreamTypeInner.DataBnk ? WwisePalette.SoundBrush : WwisePalette.StreamBrush,
                            Icon = EFontAwesomeIcon.Solid_FileAudio,
                            AccentBrush = WwisePalette.StreamBrush,
                            Name = linkedStream?.Name ?? $"Media Source 0x{sid:X8}",
                            TypeLabel = linkedStream != null ? $"UE {linkedStream.Label}" : "Bank Media",
                            Detail = srcDetail,
                            CanPlay = sid != 0 && IsPlayable(host, sid),
                            PlaySourceId = sid
                        });
                    }
                }
                break;

            case MusicTrack mt:
                sectionTitle = $"Music Track Sources ({mt.Sources.Count})";
                emptyHint = "This MusicTrack has no media sources.";
                for (int i = 0; i < mt.Sources.Count; i++)
                {
                    var src = mt.Sources[i];
                    uint sid = src.MediaInformation.SourceId;
                    if (WwiseBankOperations.IsSourcePlugin(src))
                    {
                        var fxKey = host.GraphIndex.ResolveSourcePluginKey(src);
                        if (fxKey.HasValue && host.GraphIndex.ItemsByKey.TryGetValue(fxKey.Value, out var fxC))
                            rows.Add(MakeHircRow(host, fxC, $"Src #{i + 1} Plugin", WwisePalette.FxBrush, canDetach: false));
                        else
                        {
                            string pn = WwiseBankOperations.GetKnownPluginName(src.Plugin) ?? $"Plugin 0x{src.Plugin.PluginId:X8}";
                            rows.Add(new WwiseContentsRow
                            {
                                HircId = sid,
                                RoleBadge = $"Src #{i + 1} Plugin",
                                RoleBrush = WwisePalette.FxBrush,
                                Icon = EFontAwesomeIcon.Solid_Magic,
                                AccentBrush = WwisePalette.FxBrush,
                                Name = pn,
                                TypeLabel = "Source Plugin FX",
                                Detail = sid != 0 ? $"FX ID {sid}" : "Inline Source Plugin"
                            });
                        }
                        continue;
                    }
                    var st = src.StreamType.Value;
                    var linkedStream = st == StreamType.StreamTypeInner.DataBnk ? null : host.Exports.Streams.GetValueOrDefault(sid);
                    rows.Add(new WwiseContentsRow
                    {
                        HircId = id,
                        HircKey = key,
                        Export = linkedStream,
                        RoleBadge = $"Src #{i + 1}",
                        RoleBrush = WwisePalette.MusicBrush,
                        Icon = EFontAwesomeIcon.Solid_Music,
                        AccentBrush = WwisePalette.MusicBrush,
                        Name = linkedStream?.Name ?? $"Media Source 0x{sid:X8}",
                        TypeLabel = st.ToString(),
                        Detail = DescribeMediaSource(host, sid, st, src.MediaInformation.InMemoryMediaSize),
                        CanPlay = sid != 0 && IsPlayable(host, sid),
                        PlaySourceId = sid
                    });
                }
                break;

            case Bus bus:
                {
                    var childBuses = host.GraphIndex.ChildrenByParentKey.TryGetValue(key, out var cb) ? cb : [];
                    var routedNodes = host.GraphIndex.BusUsersByBusKey.TryGetValue(key, out var bu) ? bu : [];
                    var busFxKeys = new List<(WwiseHircKey FxKey, string Badge)>();
                    if (bus.FxParams?.FxChunks != null)
                    {
                        foreach (var fx in bus.FxParams.FxChunks)
                        {
                            if (fx.Id != 0 && host.GraphIndex.ResolveFxKey(fx.Id, fx.IsShareSet) is { } fk)
                                busFxKeys.Add((fk, $"FX Slot {fx.FxIndex}"));
                        }
                    }
                    if (bus.FxParams != null && bus.FxParams.FxId0 != 0 &&
                        host.GraphIndex.ResolveFxKey(bus.FxParams.FxId0, bus.FxParams.IsShareSet0) is { } fk0)
                    {
                        busFxKeys.Add((fk0, "Bus FX0"));
                    }

                    var stateRefs = new List<(uint GroupId, uint StateValId, uint InstanceId)>();
                    if (bus.StateChunk?.GroupChunks != null)
                    {
                        foreach (var gc in bus.StateChunk.GroupChunks)
                            foreach (var st in gc.StateGroup?.States ?? [])
                                if (st.StateInstanceId != 0)
                                    stateRefs.Add((gc.Id, st.Id, st.StateInstanceId));
                    }

                    var parts = new List<string>();
                    if (childBuses.Count > 0) parts.Add($"Children ({childBuses.Count})");
                    if (busFxKeys.Count > 0) parts.Add($"FX ({busFxKeys.Count})");
                    if (stateRefs.Count > 0) parts.Add($"States ({stateRefs.Count})");
                    if (bus.Ducks is { Count: > 0 }) parts.Add($"Ducks ({bus.Ducks.Count})");
                    if (routedNodes.Count > 0) parts.Add($"Routed ({routedNodes.Count})");
                    sectionTitle = parts.Count > 0 ? $"Bus: {string.Join(", ", parts)}" : "Bus Contents";
                    emptyHint = "No child buses, FX, states, or routed objects in this bank.";

                    foreach (var ck in childBuses)
                        if (host.GraphIndex.ItemsByKey.TryGetValue(ck, out var cc))
                            rows.Add(MakeHircRow(host, cc, "Child Bus", WwisePalette.BusBrush, canDetach: false));
                    if (bus.IdDeviceShareset != 0 && host.GraphIndex.ItemsByKey.TryGetValue(new WwiseHircKey(bus.IdDeviceShareset, WwiseHircNamespace.AudioDevice), out var devC))
                        rows.Add(MakeHircRow(host, devC, "Audio Device", WwisePalette.OtherBrush, canDetach: false));
                    foreach (var (fk, badge) in busFxKeys)
                        if (host.GraphIndex.ItemsByKey.TryGetValue(fk, out var fc))
                            rows.Add(MakeHircRow(host, fc, badge, WwisePalette.FxBrush, canDetach: false));
                    foreach (var (grpId, valId, instId) in stateRefs)
                    {
                        var stKey = new WwiseHircKey(instId, WwiseHircNamespace.State);
                        if (host.GraphIndex.ItemsByKey.TryGetValue(stKey, out var sc))
                            rows.Add(MakeHircRow(host, sc, "State", WwisePalette.ShareSetBrush, canDetach: false,
                                extraDetail: $"Group {host.NameResolver.FormatId(grpId)} · Value {host.NameResolver.FormatId(valId)}"));
                    }
                    foreach (var duck in bus.Ducks ?? [])
                    {
                        var duckKey = new WwiseHircKey(duck.BusId, WwiseHircNamespace.Bus);
                        if (host.GraphIndex.ItemsByKey.TryGetValue(duckKey, out var dc))
                            rows.Add(MakeHircRow(host, dc, $"Ducks {duck.DuckVolume:0.#} dB", WwisePalette.ActionBrush, canDetach: false));
                    }
                    foreach (var uk in routedNodes)
                        if (host.GraphIndex.ItemsByKey.TryGetValue(uk, out var uc))
                            rows.Add(MakeHircRow(host, uc, "Routed", WwisePalette.SoundBrush, canDetach: false));
                }
                break;

            case FxBase fxBase:
                {
                    var stateRefs = new List<(uint GroupId, uint StateValId, uint InstanceId)>();
                    if (fxBase.StateChunk?.GroupChunks != null)
                    {
                        foreach (var gc in fxBase.StateChunk.GroupChunks)
                            foreach (var st in gc.StateGroup?.States ?? [])
                                if (st.StateInstanceId != 0)
                                    stateRefs.Add((gc.Id, st.Id, st.StateInstanceId));
                    }
                    sectionTitle = stateRefs.Count > 0
                        ? $"Effect FX States ({stateRefs.Count}) & Media ({fxBase.Media?.Count ?? 0})"
                        : "Effect FX Contents";
                    emptyHint = "Use the Property Inspector on the right to inspect plugin details and parameters. Incoming references are listed below.";

                    foreach (var (grpId, valId, instId) in stateRefs)
                    {
                        var stKey = new WwiseHircKey(instId, WwiseHircNamespace.State);
                        if (host.GraphIndex.ItemsByKey.TryGetValue(stKey, out var sc))
                            rows.Add(MakeHircRow(host, sc, "State", WwisePalette.ShareSetBrush, canDetach: false,
                                extraDetail: $"Group {host.NameResolver.FormatId(grpId)} · Value {host.NameResolver.FormatId(valId)}"));
                    }
                    foreach (var m in fxBase.Media ?? [])
                    {
                        rows.Add(new WwiseContentsRow
                        {
                            HircId = id,
                            HircKey = key,
                            RoleBadge = $"Media #{m.Index}",
                            RoleBrush = WwisePalette.StreamBrush,
                            Icon = EFontAwesomeIcon.Solid_FileAudio,
                            AccentBrush = WwisePalette.StreamBrush,
                            Name = $"Media Source 0x{m.SourceId:X8}",
                            TypeLabel = "FX Media Map",
                            Detail = $"Index {m.Index} · Source ID {m.SourceId}",
                            CanPlay = m.SourceId != 0 && IsPlayable(host, m.SourceId),
                            PlaySourceId = m.SourceId
                        });
                    }
                }
                break;

            default:
                if (host.GraphIndex.ChildrenByParentKey.TryGetValue(key, out var children) && children.Count > 0)
                {
                    Dictionary<uint, int> randWeights = null;
                    if (container.Item is RandSeqContainer rs && rs.Playlist?.Items != null)
                        randWeights = rs.Playlist.Items.GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.First().Weight);

                    sectionTitle = $"Direct Children ({children.Count})";
                    emptyHint = "This container has no children.";
                    foreach (var ck in children)
                    {
                        if (!host.GraphIndex.ItemsByKey.TryGetValue(ck, out var childC)) continue;
                        string badge = randWeights != null && randWeights.TryGetValue(ck.Id, out int w)
                            ? $"Weight {w}"
                            : "Child";
                        rows.Add(MakeHircRow(host, childC, badge, WwisePalette.ContainerBrush, canDetach: !host.IsReadOnly));
                    }
                }
                else
                {
                    sectionTitle = WwiseBankOperations.CanHaveChildren(container.Item) ? "Direct Children (0)" : "Contents";
                    emptyHint = WwiseBankOperations.CanHaveChildren(container.Item)
                        ? "This container currently has no children. Use the '+ Sound' / '+ Track' / '+ Segment' button above or drag a wire in Flow Graph."
                        : "Use the Property Inspector on the right to edit this object's parameters. Incoming references are listed below.";
                }
                break;
        }

        return BuildRowListCard(host, sectionTitle, emptyHint, rows, id);
    }

    private static Border BuildReferencesCard(IWwiseContentsHost host, HircItemContainer container)
    {
        uint id = container.Item.Id;
        var key = WwiseBankOperations.GetHircKey(container);
        var rows = new List<WwiseContentsRow>();
        var seenKeys = new HashSet<string>();

        // 1. Direct Parent
        if (host.GraphIndex.ParentByChildKey.TryGetValue(key, out var parentKey) &&
            host.GraphIndex.ItemsByKey.TryGetValue(parentKey, out var parentC))
        {
            if (seenKeys.Add($"P:{parentKey}"))
                rows.Add(MakeHircRow(host, parentC, "Parent", WwisePalette.MixerBrush, canDetach: false));
        }

        // 2. Triggering Actions & their Events
        if (container.Item is Action)
        {
            if (host.GraphIndex.EventsByActionId.TryGetValue(id, out var evIds))
            {
                foreach (uint eid in evIds)
                {
                    var ek = new WwiseHircKey(eid, WwiseHircNamespace.Event);
                    if (seenKeys.Add($"E:{ek}") && host.GraphIndex.ItemsByKey.TryGetValue(ek, out var evC))
                        rows.Add(MakeHircRow(host, evC, "Event", WwisePalette.EventBrush, canDetach: false));
                }
            }
        }
        else if (host.GraphIndex.ActionsByTargetKey.TryGetValue(key, out var actKeys))
        {
            foreach (var actKey in actKeys)
            {
                if (host.GraphIndex.EventsByActionId.TryGetValue(actKey.Id, out var evIds))
                {
                    foreach (uint eid in evIds)
                    {
                        var ek = new WwiseHircKey(eid, WwiseHircNamespace.Event);
                        if (seenKeys.Add($"E:{ek}") && host.GraphIndex.ItemsByKey.TryGetValue(ek, out var evC))
                        {
                            string actDesc = host.GraphIndex.ItemsByKey.TryGetValue(actKey, out var ac) && ac.Item is Action a
                                ? a.Type.Value.ToString() : "Action";
                            rows.Add(MakeHircRow(host, evC, $"Triggers ({actDesc})", WwisePalette.EventBrush, canDetach: false));
                        }
                    }
                }
                if (seenKeys.Add($"A:{actKey}") && host.GraphIndex.ItemsByKey.TryGetValue(actKey, out var actC))
                    rows.Add(MakeHircRow(host, actC, "Action", WwisePalette.ActionBrush, canDetach: false));
            }
        }

        // 3. ShareSet / FX / Source Plugin / Attenuation / State / AudioDevice users
        if (host.GraphIndex.ShareSetUsersByKey.TryGetValue(key, out var ssUsers))
        {
            foreach (var uk in ssUsers)
            {
                if (seenKeys.Add($"U:{uk}") && host.GraphIndex.ItemsByKey.TryGetValue(uk, out var uc))
                {
                    string role = container.Item switch
                    {
                        Attenuation => "Uses Attenuation",
                        State => "Uses State",
                        FxBase when WwiseBankOperations.GetMediaSources(uc.Item).Any(s =>
                            host.GraphIndex.ResolveSourcePluginKey(s) == key) => "Source Plugin",
                        FxBase => "Uses FX",
                        _ when container.Type.Value == HircType.AudioDevice => "Uses Device",
                        _ => "Uses This"
                    };
                    rows.Add(MakeHircRow(host, uc, role, WwisePalette.FxBrush, canDetach: false));
                }
            }
        }

        // 4. Linked UE WwiseEvent exports (when inspecting an Event)
        if (container.Item is Event && host.Exports.Events.TryGetValue(id, out var ueEvents))
        {
            foreach (var ueEv in ueEvents)
            {
                rows.Add(new WwiseContentsRow
                {
                    Export = ueEv,
                    RoleBadge = "UE Export",
                    RoleBrush = WwisePalette.UeEventBrush,
                    Icon = EFontAwesomeIcon.Solid_Cube,
                    AccentBrush = WwisePalette.UeEventBrush,
                    Name = ueEv.Name,
                    TypeLabel = ueEv.Label,
                    Detail = ueEv.IsPending ? $"ID {ueEv.Id}" : ueEv.Export.InstancedFullPath
                });
            }
        }

        return BuildRowListCard(host, $"Referenced By ({rows.Count})",
            "No incoming references found in this bank.", rows, id);
    }

    private static UIElement BuildExportContents(IWwiseContentsHost host, WwiseExportReference export)
    {
        bool isEvent = export.IsEvent;
        uint expId = export.Id;
        var rows = new List<WwiseContentsRow>();

        if (isEvent)
        {
            if (expId != 0 && host.GraphIndex.ItemsByKey.TryGetValue(new WwiseHircKey(expId, WwiseHircNamespace.Event), out var evC))
                rows.Add(MakeHircRow(host, evC, "HIRC Event", WwisePalette.EventBrush, canDetach: false));
        }
        else if (expId != 0 && host.GraphIndex.ItemsBySourceKey.TryGetValue(expId, out var users))
        {
            foreach (var ukey in users)
            {
                if (host.GraphIndex.ItemsByKey.TryGetValue(ukey, out var uc))
                    rows.Add(MakeHircRow(host, uc, "Plays Stream", WwisePalette.SoundBrush, canDetach: false));
            }
        }

        var dock = new DockPanel { Margin = new Thickness(8) };
        var hdr = new DockPanel();
        if (export.Export != null)
        {
            var openBtn = MakeActionButton("Open in Package Editor", EFontAwesomeIcon.Solid_ExternalLinkAlt, AccentBg);
            openBtn.Click += (_, _) => host.OpenExportInPackageEditor(export.Export);
            DockPanel.SetDock(openBtn, Dock.Right);
            hdr.Children.Add(openBtn);
        }
        hdr.Children.Add(new TextBlock
        {
            Text = $"{export.Label} — {export.Name} (ID {expId})",
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextCol,
            VerticalAlignment = VerticalAlignment.Center
        });
        var hdrCard = new Border
        {
            Background = CardBg,
            BorderBrush = BorderCol,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 6),
            Child = hdr
        };
        DockPanel.SetDock(hdrCard, Dock.Top);
        dock.Children.Add(hdrCard);
        dock.Children.Add(BuildRowListCard(host, $"Linked Bank Objects ({rows.Count})",
            "No HIRC objects in this bank reference this export.", rows, 0));
        return dock;
    }

    private static Border BuildRowListCard(IWwiseContentsHost host, string title, string emptyHint, List<WwiseContentsRow> rows, uint contextHircId)
    {
        var dock = new DockPanel();
        var titleBlock = new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextCol,
            Margin = new Thickness(10, 7, 10, 6)
        };
        DockPanel.SetDock(titleBlock, Dock.Top);
        dock.Children.Add(titleBlock);

        if (rows.Count == 0)
        {
            dock.Children.Add(new TextBlock
            {
                Text = emptyHint,
                Foreground = MutedCol,
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(10, 2, 10, 10)
            });
        }
        else
        {
            foreach (var r in rows)
            {
                r.Host = host;
                r.ContextHircId = contextHircId;
            }

            var list = new ListBox
            {
                ItemsSource = rows,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(4, 0, 4, 4)
            };
            VirtualizingPanel.SetIsVirtualizing(list, true);
            VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);

            list.ItemTemplate = CreateRowTemplate();
            list.MouseDoubleClick += (_, _) =>
            {
                if (list.SelectedItem is WwiseContentsRow r)
                    NavigateToRow(host, r);
            };
            dock.Children.Add(list);
        }

        return new Border
        {
            Background = CardBg,
            BorderBrush = BorderCol,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Child = dock
        };
    }

    private static DataTemplate CreateRowTemplate()
    {
        var tpl = new DataTemplate(typeof(WwiseContentsRow))
        {
            VisualTree = new FrameworkElementFactory(typeof(WwiseContentsRowElement))
        };
        tpl.Seal();
        return tpl;
    }

    internal static void NavigateToRow(IWwiseContentsHost host, WwiseContentsRow row)
    {
        if (row.Export is { IsPending: true })
            host.SelectExport(row.Export);
        else if (row.ExternalBankExport != null && row.HircId != 0)
            host.OpenExternalHirc(row.ExternalBankExport, row.HircId);
        else if (row.HircKey.HasValue && host.GraphIndex.ItemsByKey.ContainsKey(row.HircKey.Value))
            host.SelectHirc(row.HircKey.Value);
        else if (row.HircId != 0 && host.GraphIndex.ItemsById.ContainsKey(row.HircId))
            host.SelectHircById(row.HircId);
        else if (row.Export?.Export != null)
            host.OpenExportInPackageEditor(row.Export.Export);
    }

    private static WwiseContentsRow MakeExternalHircRow(IWwiseContentsHost host, WwiseExternalHircRef ext, string badge)
    {
        var (typeLabel, accentBrush, icon) = WwiseGraphNode.GetPresentation(ext.Type);
        var key = new WwiseHircKey(ext.HircId, WwiseBankOperations.GetHircNamespace(ext.Type));
        string name = host.NameResolver.TryResolveSharedName(key, out string resolved) ? resolved : $"{typeLabel} {ext.HircId}";
        return new WwiseContentsRow
        {
            HircId = ext.HircId,
            ExternalBankExport = ext.BankExport,
            RoleBadge = badge,
            RoleBrush = accentBrush,
            Icon = icon,
            AccentBrush = accentBrush,
            Name = name,
            TypeLabel = $"{typeLabel} in {ext.BankExport.ObjectName.Instanced}",
            Detail = $"ID {ext.HircId} · Bank #{ext.BankExport.UIndex} (double-click to open)"
        };
    }

    private static WwiseContentsRow MakeHircRow(IWwiseContentsHost host, HircItemContainer c, string badge, Brush badgeBrush, bool canDetach, string extraDetail = null)
    {
        uint id = c.Item.Id;
        var key = WwiseBankOperations.GetHircKey(c);
        var (typeLabel, accentBrush, icon) = WwiseGraphNode.GetPresentation(c.Type.Value);
        string name = host.NameResolver.TryResolve(key, out string resolved) ? resolved : $"{typeLabel} {id}";

        var detailParts = new List<string> { $"ID {id}" };
        if (!string.IsNullOrEmpty(extraDetail))
            detailParts.Add(extraDetail);
        switch (c.Item)
        {
            case Sound s:
                if (WwiseBankOperations.IsSourcePlugin(s.BankSourceData))
                {
                    string pn = WwiseBankOperations.GetKnownPluginName(s.BankSourceData.Plugin) ?? "Source Plugin";
                    detailParts.Add(pn);
                    detailParts.Add($"FX {s.BankSourceData.MediaInformation.SourceId}");
                }
                else
                {
                    detailParts.Add(s.BankSourceData.StreamType.Value == StreamType.StreamTypeInner.DataBnk ? "Embedded" : "Stream");
                    detailParts.Add($"Src 0x{s.BankSourceData.MediaInformation.SourceId:X8}");
                }
                break;
            case FxBase fx:
                detailParts.Add(WwiseBankOperations.GetKnownPluginName(fx.Plugin) ?? $"Plugin 0x{fx.Plugin.PluginId:X8}");
                break;
            case Action a:
                detailParts.Add(a.Type.Value.ToString());
                if (a.TargetId != 0) detailParts.Add($"→ {FormatHircBrief(host, a.TargetId)}");
                break;
            case Event e:
                detailParts.Add($"{e.ActionIds.Count} action(s)");
                break;
            default:
                var kids = WwiseBankOperations.GetChildrenList(c.Item);
                if (kids != null) detailParts.Add($"{kids.Count} child(ren)");
                break;
        }

        if (c.Item is IHasNode && host.BusRouting != null)
        {
            var (busId, isOwn) = host.BusRouting.ResolveBus(id);
            if (busId != 0)
            {
                string bn = host.NameResolver.TryResolve(busId, out string bName) ? bName : busId.ToString();
                detailParts.Add(isOwn ? $"Bus: {bn}" : $"→ {bn}");
            }
        }

        uint playSid = GetPrimarySourceId(c.Item);
        return new WwiseContentsRow
        {
            HircId = id,
            HircKey = key,
            RoleBadge = badge,
            RoleBrush = badgeBrush,
            Icon = icon,
            AccentBrush = accentBrush,
            Name = name,
            TypeLabel = typeLabel,
            Detail = string.Join(" · ", detailParts),
            CanPlay = playSid != 0 && IsPlayable(host, playSid),
            PlaySourceId = playSid,
            CanDetach = canDetach
        };
    }

    private static string FormatHircBrief(IWwiseContentsHost host, uint id)
    {
        if (host.NameResolver.TryResolve(id, out string n))
        {
            if (!host.GraphIndex.ItemsById.ContainsKey(id) &&
                host.CrossBankIndex?.FindOtherBanks(id, host.BankExport) is { Count: > 0 } extNamed)
            {
                return $"{n} ({id} · {extNamed[0].BankExport.ObjectName.Instanced})";
            }
            return $"{n} ({id})";
        }
        if (host.GraphIndex.ItemsById.TryGetValue(id, out var c))
        {
            var (lbl, _, _) = WwiseGraphNode.GetPresentation(c.Type.Value);
            return $"{lbl} {id}";
        }
        if (host.CrossBankIndex?.FindOtherBanks(id, host.BankExport) is { Count: > 0 } extRefs)
        {
            var (lbl, _, _) = WwiseGraphNode.GetPresentation(extRefs[0].Type);
            return $"{lbl} {id} ({extRefs[0].BankExport.ObjectName.Instanced})";
        }
        return id.ToString(CultureInfo.InvariantCulture);
    }

    private static uint GetPrimarySourceId(HircItem item) => item switch
    {
        Sound s => WwiseBankOperations.IsSourcePlugin(s.BankSourceData) ? 0u : s.BankSourceData.MediaInformation.SourceId,
        MusicTrack mt => mt.Sources.FirstOrDefault(s => !WwiseBankOperations.IsSourcePlugin(s))?.MediaInformation.SourceId ?? 0,
        _ => 0
    };

    private static bool IsPlayable(IWwiseContentsHost host, uint sourceId) =>
        sourceId != 0 && (host.DraftBank.EmbeddedFiles.Any(f => f.Id == sourceId) || host.Exports.Streams.ContainsKey(sourceId));

    private static string DescribeMediaSource(IWwiseContentsHost host, uint sourceId, StreamType.StreamTypeInner streamType, uint inMemSize)
    {
        if (sourceId == 0) return "No SourceId assigned";
        var emb = host.DraftBank.EmbeddedFiles.FirstOrDefault(f => f.Id == sourceId);
        if (emb != null)
            return $"Embedded WEM · {emb.Data.Length:N0} bytes (InMemorySize: {inMemSize:N0})";
        if (host.Exports.Streams.TryGetValue(sourceId, out var stream))
            return $"{stream.Label} · {stream.Storage}";
        return $"{streamType} · Source 0x{sourceId:X8}";
    }

    private static Button MakeActionButton(string text, EFontAwesomeIcon icon, Brush bg)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(new ImageAwesome { Icon = icon, Width = 11, Height = 11, Foreground = TextCol, Margin = new Thickness(0, 0, 5, 0) });
        sp.Children.Add(new TextBlock { Text = text, FontSize = 11.5, Foreground = TextCol });
        var btn = new Button
        {
            Content = sp,
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(4, 0, 0, 0),
            Cursor = Cursors.Hand
        };
        if (bg != null) btn.Background = bg;
        return btn;
    }

    /// <summary>
    /// Lightweight virtualized row visual for Contents &amp; References list items.
    /// </summary>
    public sealed class WwiseContentsRowElement : Border
    {
        private readonly ImageAwesome iconElem;
        private readonly Border roleBadge;
        private readonly TextBlock roleText;
        private readonly TextBlock nameText;
        private readonly TextBlock detailText;
        private readonly Button playBtn;
        private readonly Button openBtn;
        private readonly Button removeBtn;

        public WwiseContentsRowElement()
        {
            Background = RowBg;
            BorderBrush = BorderCol;
            BorderThickness = new Thickness(1);
            CornerRadius = new CornerRadius(3);
            Padding = new Thickness(8, 5, 8, 5);
            Margin = new Thickness(0, 0, 0, 3);

            var dock = new DockPanel();

            var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(rightBtns, Dock.Right);

            playBtn = new Button
            {
                Content = new ImageAwesome { Icon = EFontAwesomeIcon.Solid_Play, Width = 10, Height = 10, Foreground = TextCol },
                Padding = new Thickness(6, 3, 6, 3),
                Margin = new Thickness(4, 0, 0, 0),
                ToolTip = "Preview audio"
            };
            playBtn.Click += (_, _) =>
            {
                if (DataContext is WwiseContentsRow r && r.CanPlay)
                    r.Host?.PlayNode(r.PlayNodeId, r.PlaySourceId, r.Name);
            };

            openBtn = new Button
            {
                Content = "Open",
                FontSize = 11,
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(4, 0, 0, 0),
                ToolTip = "Navigate to this object"
            };
            openBtn.Click += (_, _) =>
            {
                if (DataContext is WwiseContentsRow r && r.Host != null)
                    NavigateToRow(r.Host, r);
            };

            removeBtn = new Button
            {
                Content = "×",
                FontSize = 12,
                FontWeight = FontWeights.Bold,
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(4, 0, 0, 0)
            };
            removeBtn.Click += (_, _) =>
            {
                if (DataContext is not WwiseContentsRow r || r.Host == null) return;
                if (r.CanRemoveAction && r.OwnerEventId != 0)
                    r.Host.CommitEdit($"Unlink Action {r.HircId} from Event {r.OwnerEventId}",
                        b => WwiseBankOperations.UnlinkEventFromAction(b, r.OwnerEventId, r.HircId));
                else if (r.CanDetach && r.HircId != 0)
                    r.Host.CommitEdit($"Detach {r.HircId} from {r.ContextHircId}",
                        b => WwiseBankOperations.SetDirectParent(b, r.HircId, 0));
            };

            rightBtns.Children.Add(playBtn);
            rightBtns.Children.Add(openBtn);
            rightBtns.Children.Add(removeBtn);
            dock.Children.Add(rightBtns);

            roleText = new TextBlock { FontSize = 10, Foreground = Brushes.White, FontWeight = FontWeights.SemiBold };
            roleBadge = new Border
            {
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = roleText
            };
            DockPanel.SetDock(roleBadge, Dock.Left);
            dock.Children.Add(roleBadge);

            iconElem = new ImageAwesome { Width = 13, Height = 13, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(iconElem, Dock.Left);
            dock.Children.Add(iconElem);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            nameText = new TextBlock { FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = TextCol, TextTrimming = TextTrimming.CharacterEllipsis };
            detailText = new TextBlock { FontSize = 10.5, Foreground = MutedCol, TextTrimming = TextTrimming.CharacterEllipsis };
            info.Children.Add(nameText);
            info.Children.Add(detailText);
            dock.Children.Add(info);

            Child = dock;
            DataContextChanged += (_, _) => RefreshVisual();
        }

        private void RefreshVisual()
        {
            if (DataContext is not WwiseContentsRow r) return;
            iconElem.Icon = r.Icon;
            iconElem.Foreground = r.AccentBrush ?? TextCol;
            roleText.Text = r.RoleBadge ?? "";
            roleBadge.Background = r.RoleBrush ?? BorderCol;
            roleBadge.Visibility = string.IsNullOrEmpty(r.RoleBadge) ? Visibility.Collapsed : Visibility.Visible;
            nameText.Text = r.Name ?? "";
            detailText.Text = string.IsNullOrEmpty(r.TypeLabel) ? r.Detail : $"{r.TypeLabel} · {r.Detail}";
            playBtn.Visibility = r.CanPlay ? Visibility.Visible : Visibility.Collapsed;
            bool canOpenExternal = r.ExternalBankExport != null && r.HircId != 0;
            bool canOpenLocal = (r.HircKey.HasValue && r.Host?.GraphIndex.ItemsByKey.ContainsKey(r.HircKey.Value) == true)
                                || (r.HircId != 0 && r.Host?.GraphIndex.ItemsById.ContainsKey(r.HircId) == true);
            bool canOpenExport = r.Export != null;
            openBtn.Visibility = (canOpenExternal || canOpenLocal || canOpenExport) ? Visibility.Visible : Visibility.Collapsed;
            openBtn.Content = canOpenExternal ? "Open Bank" : "Open";
            openBtn.ToolTip = canOpenExternal
                ? $"Open {r.ExternalBankExport.ObjectName.Instanced} and select ID {r.HircId}"
                : "Navigate to this object";
            if (r.CanRemoveAction)
            {
                removeBtn.Visibility = Visibility.Visible;
                removeBtn.ToolTip = "Unlink action from event";
            }
            else if (r.CanDetach)
            {
                removeBtn.Visibility = Visibility.Visible;
                removeBtn.ToolTip = "Detach child from this container";
            }
            else
            {
                removeBtn.Visibility = Visibility.Collapsed;
            }
        }
    }
}
