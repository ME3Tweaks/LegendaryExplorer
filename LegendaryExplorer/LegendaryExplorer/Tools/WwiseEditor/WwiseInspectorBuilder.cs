using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using BinarySerialization;
using FontAwesome5;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Sound.Wwise;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using ME3Tweaks.Wwiser;
using ME3Tweaks.Wwiser.Formats;
using ME3Tweaks.Wwiser.Model.Action;
using ME3Tweaks.Wwiser.Model.Action.Specific;
using ME3Tweaks.Wwiser.Model.Hierarchy;
using ME3Tweaks.Wwiser.Model.Hierarchy.Enums;
using ME3Tweaks.Wwiser.Model.ParameterNode;
using ME3Tweaks.Wwiser.Model.ParameterNode.Positioning;
using ME3Tweaks.Wwiser.Model.Plugins;
using ME3Tweaks.Wwiser.Model.RTPC;
using Action = ME3Tweaks.Wwiser.Model.Hierarchy.Action;
using Sound = ME3Tweaks.Wwiser.Model.Hierarchy.Sound;
using WwiserBank = ME3Tweaks.Wwiser.WwiseBank;

namespace LegendaryExplorer.Tools.WwiseEditor;

public interface IWwiseInspectorHost
{
    WwiserBank DraftBank { get; }
    IMEPackage Package { get; }
    WwiseExportIndex Exports { get; }
    ExportEntry BankExport { get; }
    WwiseNameResolver NameResolver { get; }
    WwiseBusRouting BusRouting { get; }
    WwisePackageCrossBankIndex CrossBankIndex { get; }
    bool IsReadOnly { get; }

    /// <summary>Records an undoable edit; false when it failed or changed nothing.</summary>
    bool CommitEdit(string description, Action<WwiserBank> edit);
    void SelectHircById(uint id);
    void SelectHirc(WwiseHircKey key) => SelectHircById(key.Id);
    void OpenExternalHirc(ExportEntry bankExport, uint hircId);
    void PlayMediaSource(uint sourceId, string label, IReadOnlyList<IPluginParams> effect = null);
    void ImportWavForHirc(uint hircId, int musicTrackSourceIndex = -1);
    void CreateOrSyncUeEvent(uint eventId, string suggestedName);
    void CreateActionForEvent(uint eventId);
    void CreateEventForNode(uint targetId, ActionTypeValue actionType);
    void CloneHirc(uint hircId, bool deepSubtree);
    void CloneHirc(WwiseHircKey key, bool deepSubtree) => CloneHirc(key.Id, deepSubtree);
    void DeleteHirc(uint hircId);
    void DeleteHirc(WwiseHircKey key) => DeleteHirc(key.Id);
    void SetUserLabel(WwiseHircKey key, string label, bool hashName = false);
    void SelectExport(WwiseExportReference export);
    void OpenExportInPackageEditor(ExportEntry export);
}

public static class WwiseInspectorHostExtensions
{
    /// <summary>Plays a Sound's or Music Track's media through the insert effects it uses in the draft bank.</summary>
    public static void PlayNode(this IWwiseInspectorHost host, uint nodeId, uint sourceId, string label)
    {
        var chain = WwiseFxChain.Resolve(host.DraftBank, nodeId, host.BankExport?.Game ?? MEGame.Unknown);
        if (chain.Effects.Count > 0)
            label += $" · {string.Join(" → ", chain.Names)}";
        if (chain.Notes.Count > 0)
            label += $" · Not previewed: {string.Join("; ", chain.Notes)}";
        host.PlayMediaSource(sourceId, label, chain.Effects.Count > 0 ? chain.Effects : null);
    }
}

/// <summary>
/// Dynamically builds rich, dark-themed WPF property inspector views for every Wwise HIRC object type.
/// All mutations flow through <see cref="IWwiseInspectorHost.CommitEdit"/> so every change is Undo/Redo-tracked.
/// </summary>
public static partial class WwiseInspectorBuilder
{
    private static readonly PropId[] IntegerPropIds =
    [
        PropId.Loop, PropId.DelayTime, PropId.TransitionTime, PropId.DialogueMode,
        PropId.InitialDelay, PropId.AttachedPluginFXID, PropId.AttenuationID,
        PropId.FadeInCurve, PropId.FadeOutCurve, PropId.CrossfadeUpCurve, PropId.CrossfadeDownCurve,
        PropId.MidiTrackingRootNote, PropId.MidiPlayOnNoteType, PropId.MidiTransposition,
        PropId.MidiVelocityOffset, PropId.MidiKeyRangeMin, PropId.MidiKeyRangeMax,
        PropId.MidiVelocityRangeMn, PropId.MidiVelocityRangeMx, PropId.MidiChannelMask,
        PropId.MidiTempoSource, PropId.MidiTargetNode
    ];

    private static bool IsIntProp(PropId id) => Array.IndexOf(IntegerPropIds, id) >= 0;

    public static UIElement BuildInspector(IWwiseInspectorHost host, HircItemContainer container)
    {
        var root = new StackPanel { Margin = new Thickness(8) };
        if (host?.DraftBank == null || container == null)
        {
            root.Children.Add(MutedText("Select a HIRC object in the Hierarchy tree, list, or graph to inspect and edit its properties."));
            return root;
        }

        uint hircId = container.Item.Id;
        bool ro = host.IsReadOnly;

        // 1. Header Card + Identity / FNV-1 Hash Helper
        root.Children.Add(BuildHeaderCard(host, container));
        if (container.Item is ActorMixer or Sound && host.BankExport != null &&
            host.DraftBank.BKHD?.LanguageIdStringHash == WwiseDialogueRoute.English &&
            host.DraftBank.BKHD.BankGeneratorVersion == WwiseBankFactory.LEWwiseVersion &&
            WwisePackageSync.IsSupportedGame(host.BankExport.Game))
            root.Children.Add(BuildDialogueEffectCard(host, container));

        // 2. Type-specific sections
        switch (container.Item)
        {
            case Event ev:
                BuildEventInspector(root, host, ev, ro);
                break;
            case Action act:
                BuildActionInspector(root, host, act, ro);
                break;
            case Sound snd:
                BuildSoundInspector(root, host, snd, ro);
                break;
            case RandSeqContainer rs:
                BuildRandSeqInspector(root, host, rs, ro);
                break;
            case SwitchContainer sc:
                BuildSwitchContainerInspector(root, host, sc, ro);
                break;
            case ActorMixer am:
                BuildActorMixerInspector(root, host, am, ro);
                break;
            case LayerContainer lc:
                BuildLayerContainerInspector(root, host, lc, ro);
                break;
            case MusicTrack mt:
                BuildMusicTrackInspector(root, host, mt, ro);
                break;
            case MusicSegment seg:
                BuildMusicSegmentInspector(root, host, seg, ro);
                break;
            case MusicRandomSequence mrs:
                BuildMusicRanSeqInspector(root, host, mrs, ro);
                break;
            case MusicSwitch ms:
                BuildMusicSwitchInspector(root, host, ms, ro);
                break;
            case Bus bus:
                BuildBusInspector(root, host, bus, container.Type.Value == HircType.AuxiliaryBus, ro);
                break;
            case Attenuation att:
                BuildAttenuationInspector(root, host, att, ro);
                break;
            case State state:
                BuildStateInspector(root, host, state, ro);
                break;
            case FxBase fx:
                BuildFxInspector(root, host, fx, ro);
                break;
            default:
                root.Children.Add(InfoBanner($"Raw HIRC type {container.Type.Value} is preserved verbatim on save. Use the Raw Binary (Hex) section below to inspect or patch bytes."));
                break;
        }

        // 3. Always offer an expandable Raw Binary (Hex) inspector/editor at the bottom (expanded by default for EmptyHircItem).
        root.Children.Add(BuildRawHexSection(host, container, expandedByDefault: container.Item is EmptyHircItem));

        return root;
    }

    public static UIElement BuildExportInspector(IWwiseInspectorHost host, WwiseExportReference reference)
    {
        var root = new StackPanel { Margin = new Thickness(8) };
        var export = reference.Export;
        bool isEvent = reference.IsEvent;
        var card = MakeSectionCard(reference.Label, isEvent ? WwisePalette.UeEventBrush : WwisePalette.UeStreamBrush);
        var body = (StackPanel)card.Child;

        body.Children.Add(KeyValueRow("Object Name", reference.Name));
        if (export != null && !reference.IsPending) body.Children.Add(KeyValueRow("Full Path", export.InstancedFullPath));
        uint id = reference.Id;
        body.Children.Add(KeyValueRow("Wwise ID", $"{id} (0x{id:X8})"));

        if (!isEvent)
        {
            if (reference.PendingStream is { } pending)
            {
                body.Children.Add(KeyValueRow("Storage", pending.Storage));
                body.Children.Add(KeyValueRow("Size", $"{pending.Wem.Length:N0} bytes"));
            }
            else
            {
                try
                {
                    var ws = export.GetBinaryData<WwiseStream>();
                    body.Children.Add(KeyValueRow("Storage", ws.IsPCCStored ? "Embedded in PCC" : $"{ws.Filename}.afc @ 0x{ws.DataOffset:X8}"));
                    body.Children.Add(KeyValueRow("Size", $"{ws.DataSize:N0} bytes"));
                }
                catch { }
            }

            var playBtn = MakeActionButton("Play Stream Audio", EFontAwesomeIcon.Solid_Play, true, () => host.PlayMediaSource(id, reference.Name));
            playBtn.Margin = new Thickness(0, 8, 0, 0);
            body.Children.Add(playBtn);
        }
        else
        {
            var dur = reference.PendingEvent?.DurationSeconds ?? export?.GetProperty<FloatProperty>("DurationSeconds")?.Value;
            if (dur.HasValue) body.Children.Add(KeyValueRow("Duration", $"{dur.Value:0.000} s"));
            if (WwiseBankOperations.FindItem(host.DraftBank, id, WwiseHircNamespace.Event) != null)
            {
                var jump = MakeActionButton("Select HIRC Event in Bank", EFontAwesomeIcon.Solid_Crosshairs, true, () => host.SelectHirc(new WwiseHircKey(id, WwiseHircNamespace.Event)));
                jump.Margin = new Thickness(0, 8, 0, 0);
                body.Children.Add(jump);
            }
        }

        if (export != null)
        {
            var openBtn = MakeActionButton("Open in Package Editor", EFontAwesomeIcon.Solid_ExternalLinkAlt, true, () => host.OpenExportInPackageEditor(export));
            openBtn.Margin = new Thickness(0, 6, 0, 0);
            body.Children.Add(openBtn);
        }

        root.Children.Add(card);
        return root;
    }

    #region Header & Identity

    private static Border BuildHeaderCard(IWwiseInspectorHost host, HircItemContainer container)
    {
        uint id = container.Item.Id;
        var key = WwiseBankOperations.GetHircKey(container);
        var (typeLabel, brush, icon) = WwiseGraphNode.GetPresentation(container.Type.Value);
        bool ro = host.IsReadOnly;

        var card = MakeSectionCard($"{typeLabel}", brush, icon);
        var panel = (StackPanel)card.Child;

        // Top quick-action bar
        var btnBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        if (container.Item is Sound snd && !WwiseBankOperations.IsSourcePlugin(snd.BankSourceData) && snd.BankSourceData.MediaInformation.SourceId != 0)
        {
            btnBar.Children.Add(MakeActionButton("Play", EFontAwesomeIcon.Solid_Play, true,
                () => host.PlayNode(id, snd.BankSourceData.MediaInformation.SourceId, $"Sound {id}"), accent: true));
        }
        else if (container.Item is MusicTrack mt && mt.Sources.FirstOrDefault(s => !WwiseBankOperations.IsSourcePlugin(s))?.MediaInformation.SourceId is uint msid and > 0)
        {
            btnBar.Children.Add(MakeActionButton("Play", EFontAwesomeIcon.Solid_Play, true,
                () => host.PlayNode(id, msid, $"MusicTrack {id}"), accent: true));
        }

        if (!ro)
        {
            if (container.Item is IHasNode)
            {
                btnBar.Children.Add(MakeActionButton("+ Play Event", EFontAwesomeIcon.Solid_Bolt, true,
                    () => host.CreateEventForNode(id, ActionTypeValue.Play)));
                btnBar.Children.Add(MakeActionButton("+ Stop Event", EFontAwesomeIcon.Solid_StopCircle, true,
                    () => host.CreateEventForNode(id, ActionTypeValue.Stop)));
            }
            btnBar.Children.Add(MakeActionButton("Clone", EFontAwesomeIcon.Solid_Clone, true, () => host.CloneHirc(key, false)));
            if (container.Item is Event or Action || WwiseBankOperations.CanHaveChildren(container.Item))
                btnBar.Children.Add(MakeActionButton("Clone Subtree", EFontAwesomeIcon.Solid_Sitemap, true, () => host.CloneHirc(key, true)));
            btnBar.Children.Add(MakeActionButton("Delete", EFontAwesomeIcon.Solid_TrashAlt, true, () => host.DeleteHirc(key)));
        }
        panel.Children.Add(btnBar);

        // Numeric ID + Hex
        var idRow = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        idRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });
        idRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        idRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        idRow.Children.Add(FieldLabel("HIRC ID"));
        var idBox = MakeUIntBox(id, !ro, newId =>
        {
            if (newId == 0 || newId == id) return;
            if (host.CommitEdit($"Change ID {id} → {newId}", b =>
            {
                var target = WwiseBankOperations.FindItem(b, key);
                if (target != null) target.Item.Id = newId;
            }))
                host.SelectHirc(new WwiseHircKey(newId, key.Namespace));
        });
        Grid.SetColumn(idBox, 1);
        idRow.Children.Add(idBox);
        var hexLbl = new TextBlock
        {
            Text = $"0x{id:X8}",
            Foreground = Res("EditorMuted"),
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        };
        Grid.SetColumn(hexLbl, 2);
        idRow.Children.Add(hexLbl);
        panel.Children.Add(idRow);

        // Name / FNV-1 Hash helper
        host.NameResolver.TryResolve(key, out string resolvedName);
        var nameRow = new Grid { Margin = new Thickness(0, 0, 0, 2) };
        nameRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });
        nameRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        nameRow.Children.Add(FieldLabel("Name / Hash"));
        var nameBox = new TextBox { Text = resolvedName ?? "" };
        Grid.SetColumn(nameBox, 1);
        nameRow.Children.Add(nameBox);
        panel.Children.Add(nameRow);

        var hashBtns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 4, 0, 0) };
        var labelBtn = new Button { Content = "Set Display Label", Padding = new Thickness(8, 3, 8, 3), FontSize = 11, Margin = new Thickness(0, 0, 6, 0) };
        labelBtn.IsEnabled = !ro;
        labelBtn.ToolTip = "Store this label on the bank export when you Apply. Leave blank to clear it. The Wwise ID stays unchanged.";
        labelBtn.Click += (_, _) => host.SetUserLabel(key, nameBox.Text);
        hashBtns.Children.Add(labelBtn);

        if (!ro)
        {
            var hashBtn = new Button
            {
                Content = "Hash Name → ID",
                ToolTip = "Computes the Wwise FNV-1 32-bit hash of the entered name and assigns it as this object's ID",
                Padding = new Thickness(8, 3, 8, 3),
                FontSize = 11
            };
            hashBtn.Click += (_, _) => host.SetUserLabel(key, nameBox.Text, hashName: true);
            hashBtns.Children.Add(hashBtn);
        }
        panel.Children.Add(hashBtns);

        return card;
    }

    #endregion

    #region Event Inspector

    private static void BuildEventInspector(StackPanel root, IWwiseInspectorHost host, Event ev, bool ro)
    {
        uint eventId = ev.Id;

        // Paired UE WwiseEvent export section
        var ueCard = MakeSectionCard("Unreal Engine WwiseEvent Sync", WwisePalette.UeEventBrush, EFontAwesomeIcon.Solid_Cube);
        var uePanel = (StackPanel)ueCard.Child;

        var pairedExports = host.Exports.Events.GetValueOrDefault(eventId) ?? [];
        if (pairedExports.Count > 0)
        {
            foreach (var exp in pairedExports)
            {
                var row = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
                var openBtn = exp.IsPending
                    ? SmallButton("Inspect", () => host.SelectExport(exp))
                    : SmallButton("Package Ed", () => host.OpenExportInPackageEditor(exp.Export));
                DockPanel.SetDock(openBtn, Dock.Right);
                row.Children.Add(openBtn);
                row.Children.Add(new TextBlock
                {
                    Text = $"{exp.Name} · {exp.Label}",
                    ToolTip = exp.Label,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                uePanel.Children.Add(row);
            }
        }
        else
        {
            uePanel.Children.Add(MutedText("No paired UE WwiseEvent export found in this package."));
        }

        if (!ro && !pairedExports.Any(e => e.IsPending) && host.Package != null && WwisePackageSync.IsSupportedGame(host.Package.Game))
        {
            host.NameResolver.TryResolve(eventId, out string resolved);
            var syncBtn = MakeActionButton(
                pairedExports.Count > 0 ? "Sync UE WwiseEvent Streams & Duration" : "Create Paired UE WwiseEvent Export",
                EFontAwesomeIcon.Solid_Sync, true,
                () => host.CreateOrSyncUeEvent(eventId, resolved ?? pairedExports.FirstOrDefault()?.Name),
                accent: pairedExports.Count == 0);
            syncBtn.Margin = new Thickness(0, 6, 0, 0);
            uePanel.Children.Add(syncBtn);
        }
        root.Children.Add(ueCard);

        // Actions List
        var actCard = MakeSectionCard($"Event Actions ({ev.ActionIds.Count})", WwisePalette.ActionBrush, EFontAwesomeIcon.Solid_PlayCircle);
        var actPanel = (StackPanel)actCard.Child;

        for (int i = 0; i < ev.ActionIds.Count; i++)
        {
            int idx = i;
            uint aid = ev.ActionIds[i];
            var actItem = WwiseBankOperations.FindItem(host.DraftBank, aid, WwiseHircNamespace.Action)?.Item as Action;
            string desc;
            if (actItem != null)
            {
                string targetLabel = host.NameResolver.FormatId(actItem.TargetId, WwiseBankOperations.ActionTargetNamespace(actItem));
                if (actItem.TargetId != 0 && WwiseBankOperations.FindItem(host.DraftBank, actItem.TargetId) == null)
                {
                    var extRefs = host.CrossBankIndex?.FindOtherBanks(actItem.TargetId, host.BankExport);
                    if (extRefs is { Count: > 0 })
                    {
                        var (el, _, _) = WwiseGraphNode.GetPresentation(extRefs[0].Type);
                        string baseName = host.NameResolver.TryResolve(actItem.TargetId, out string rn) ? rn : $"{el} {actItem.TargetId}";
                        targetLabel = $"{baseName} [{extRefs[0].BankExport.ObjectName.Instanced}]";
                    }
                }
                desc = $"{actItem.Type.Value} → {targetLabel}";
            }
            else
            {
                desc = $"Missing Action ({aid})";
            }

            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            if (!ro)
            {
                var rm = SmallButton("✕", () => host.CommitEdit($"Remove Action {aid} from Event", b =>
                {
                    if (WwiseBankOperations.FindItem(b, eventId, WwiseHircNamespace.Event)?.Item is Event e2 && idx < e2.ActionIds.Count)
                        e2.ActionIds.RemoveAt(idx);
                }));
                DockPanel.SetDock(rm, Dock.Right);
                row.Children.Add(rm);

                if (idx < ev.ActionIds.Count - 1)
                {
                    var dn = SmallButton("↓", () => host.CommitEdit("Move Action down", b =>
                    {
                        if (WwiseBankOperations.FindItem(b, eventId, WwiseHircNamespace.Event)?.Item is Event e2 && idx + 1 < e2.ActionIds.Count)
                            (e2.ActionIds[idx], e2.ActionIds[idx + 1]) = (e2.ActionIds[idx + 1], e2.ActionIds[idx]);
                    }));
                    DockPanel.SetDock(dn, Dock.Right);
                    row.Children.Add(dn);
                }
                if (idx > 0)
                {
                    var up = SmallButton("↑", () => host.CommitEdit("Move Action up", b =>
                    {
                        if (WwiseBankOperations.FindItem(b, eventId, WwiseHircNamespace.Event)?.Item is Event e2 && idx > 0)
                            (e2.ActionIds[idx], e2.ActionIds[idx - 1]) = (e2.ActionIds[idx - 1], e2.ActionIds[idx]);
                    }));
                    DockPanel.SetDock(up, Dock.Right);
                    row.Children.Add(up);
                }
            }
            if (actItem != null)
            {
                var jump = SmallButton("Go", () => host.SelectHirc(new WwiseHircKey(aid, WwiseHircNamespace.Action)));
                DockPanel.SetDock(jump, Dock.Right);
                row.Children.Add(jump);
            }

            row.Children.Add(new TextBlock
            {
                Text = $"{idx + 1}. {desc}",
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = $"Action ID {aid}: {desc}"
            });
            actPanel.Children.Add(row);
        }

        if (!ro)
        {
            var btnRow = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            Button linkBtn = null;
            linkBtn = MakeActionButton("Link Existing Action…", EFontAwesomeIcon.Solid_Link, true, () =>
            {
                var items = BuildActionPickerItems(host);
                var dlg = new WwiseObjectPickerDialog("Link Action to Event", 0, items,
                    defaultCategory: "Current Bank", allowClearToZero: false, allowCustomId: true)
                {
                    Owner = Window.GetWindow(linkBtn)
                };
                if (dlg.ShowDialog() == true && dlg.SelectedId != 0)
                    host.CommitEdit($"Link Action {dlg.SelectedId} to Event", b => WwiseBankOperations.LinkEventToAction(b, eventId, dlg.SelectedId));
            });
            btnRow.Children.Add(linkBtn);

            var createActBtn = MakeActionButton("Create New Play Action", EFontAwesomeIcon.Solid_Plus, true,
                () => host.CreateActionForEvent(eventId));
            btnRow.Children.Add(createActBtn);
            actPanel.Children.Add(btnRow);
        }

        root.Children.Add(actCard);
    }

    #endregion

    #region Action Inspector

    private static void BuildActionInspector(StackPanel root, IWwiseInspectorHost host, Action act, bool ro)
    {
        uint actId = act.Id;
        var card = MakeSectionCard("Action Settings", WwisePalette.ActionBrush, EFontAwesomeIcon.Solid_PlayCircle);
        var panel = (StackPanel)card.Child;

        // ActionType dropdown (filter out v56-only enum entries that collide on v134)
        var validActionTypes = Enum.GetValues<ActionTypeValue>()
            .Where(t => t is not (ActionTypeValue.Unknown or ActionTypeValue.SetLFE1 or ActionTypeValue.SetLFE2 or ActionTypeValue.SetRTPC) || t == act.Type.Value)
            .ToArray();
        var actTypeCombo = new ComboBox { ItemsSource = validActionTypes, SelectedItem = act.Type.Value, IsEnabled = !ro };
        actTypeCombo.SelectionChanged += (_, _) =>
        {
            if (actTypeCombo.SelectedItem is ActionTypeValue newType && newType != act.Type.Value)
            {
                host.CommitEdit($"Set Action Type to {newType}", b =>
                {
                    if (WwiseBankOperations.FindItem(b, actId, WwiseHircNamespace.Action)?.Item is Action a)
                    {
                        a.Type.Value = newType;
                        a.ActionParams = WwiseBankFactory.CreateActionParamsForType(newType);
                    }
                });
            }
        };
        panel.Children.Add(LabeledRow("Action Type", actTypeCombo));

        // Scope dropdown
        panel.Children.Add(LabeledRow("Scope", MakeEnumCombo(WwiseBankFactory.FlagsToScope(act.Type.Data), !ro, newScope =>
        {
            host.CommitEdit($"Set Action Scope to {newScope}", b =>
            {
                if (WwiseBankOperations.FindItem(b, actId, WwiseHircNamespace.Action)?.Item is Action a)
                    a.Type.Data = WwiseBankFactory.ScopeToFlags(newScope);
            });
        })));

        // TargetId: inline editable ID + searchable picker (Current Bank / Other Banks / Known Buses / Custom ID) + Jump
        var targetNamespace = WwiseBankOperations.ActionTargetNamespace(act);
        var targetContainer = act.TargetId != 0
            ? (WwiseBankOperations.FindItem(host.DraftBank, act.TargetId, targetNamespace)
               ?? WwiseBankOperations.FindItem(host.DraftBank, act.TargetId))
            : null;
        bool targetInBank = targetContainer != null;
        var extTargetRefs = !targetInBank && act.TargetId != 0
            ? host.CrossBankIndex?.FindOtherBanks(act.TargetId, host.BankExport)
            : null;
        panel.Children.Add(MakeIdPickerRow(
            label: "Target",
            currentId: act.TargetId,
            resolvedSummary: DescribeHircOrBusId(host, act.TargetId, targetNamespace),
            pickerTitle: "Select Action Target (Current Bank, Other Banks, Buses, or Custom ID)",
            buildItems: () => BuildActionTargetPickerItems(host),
            defaultCategory: act.IsBus ? "Known Buses" : "Current Bank",
            enabled: !ro,
            onChange: newId => host.CommitEdit($"Set Action Target to {newId}", b =>
            {
                if (WwiseBankOperations.FindItem(b, actId, WwiseHircNamespace.Action)?.Item is Action a) a.TargetId = newId;
            }),
            onJump: targetInBank
                ? () => host.SelectHirc(WwiseBankOperations.GetHircKey(targetContainer))
                : extTargetRefs is { Count: > 0 }
                    ? () => host.OpenExternalHirc(extTargetRefs[0].BankExport, act.TargetId)
                    : null));

        if (extTargetRefs is { Count: > 0 })
        {
            string summary = host.CrossBankIndex.FormatExternalSummary(act.TargetId, host.BankExport, host.NameResolver);
            panel.Children.Add(InfoBanner($"Found in sibling bank: {summary}"));
            var jumpWrap = new WrapPanel { Margin = new Thickness(0, 4, 0, 6) };
            foreach (var ext in extTargetRefs.Take(3))
            {
                var targetBank = ext.BankExport;
                jumpWrap.Children.Add(MakeActionButton($"Open in {targetBank.ObjectName.Instanced}", EFontAwesomeIcon.Solid_ExternalLinkAlt, true,
                    () => host.OpenExternalHirc(targetBank, act.TargetId)));
            }
            panel.Children.Add(jumpWrap);
        }

        // IsBus & BankId
        panel.Children.Add(MakeCheckRow("Targets Bus (IsBus)", act.IsBus, !ro, val =>
        {
            host.CommitEdit("Toggle Action IsBus", b =>
            {
                if (WwiseBankOperations.FindItem(b, actId, WwiseHircNamespace.Action)?.Item is Action a) a.IsBus = val;
            });
        }));

        if (HasBankData(act.Type.Value))
        {
            panel.Children.Add(LabeledRow("Bank ID", MakeUIntBox(act.BankData.BankId, !ro, val =>
            {
                host.CommitEdit($"Set Action BankId to {val}", b =>
                {
                    if (WwiseBankOperations.FindItem(b, actId, WwiseHircNamespace.Action)?.Item is Action a) a.BankData.BankId = val;
                });
            })));
        }

        root.Children.Add(card);

        // Action Timing / PropBundle
        root.Children.Add(BuildInitialParamsSection(host, "Action Properties (Delay / Fade)", act.PropBundle, ro,
            (desc, mutate) => host.CommitEdit(desc, b =>
            {
                if (WwiseBankOperations.FindItem(b, actId, WwiseHircNamespace.Action)?.Item is Action a) mutate(a.PropBundle);
            }),
            quickProps: [PropId.DelayTime, PropId.TransitionTime]));

        // Action-Specific Parameters
        void CommitAct(string desc, Action<Action> mutate) =>
            host.CommitEdit(desc, b => { if (WwiseBankOperations.FindItem(b, actId, WwiseHircNamespace.Action)?.Item is Action a) mutate(a); });

        var specCard = MakeSectionCard($"Parameters ({act.ActionParams.GetType().Name})", WwisePalette.ActionBrush);
        var specPanel = (StackPanel)specCard.Child;
        switch (act.ActionParams)
        {
            case Active active:
                specPanel.Children.Add(LabeledRow("Fade Curve", MakeEnumCombo(active.CurveInterpolation, !ro, val =>
                    CommitAct("Change Fade Curve", a => { if (a.ActionParams is Active ap) ap.CurveInterpolation = val; }))));

                if (active.SpecificParams is SetAkProp akProp)
                {
                    specPanel.Children.Add(LabeledRow("Value Meaning", MakeEnumCombo(akProp.ValueMeaning.Value, !ro, val =>
                        CommitAct("Change ValueMeaning", a => { if (a.ActionParams is Active { SpecificParams: SetAkProp p }) p.ValueMeaning.Value = val; }))));
                    specPanel.Children.Add(LabeledRow("Base Value", MakeFloatBox(akProp.RandomizerModifier.Base, !ro, val =>
                        CommitAct("Edit Action Value", a => { if (a.ActionParams is Active { SpecificParams: SetAkProp p }) p.RandomizerModifier.Base = val; }))));
                    specPanel.Children.Add(LabeledRow("Random Min / Max", MakeMinMaxFloatRow(akProp.RandomizerModifier.Min, akProp.RandomizerModifier.Max, !ro,
                        (min, max) => CommitAct("Edit Action Value Range", a =>
                        {
                            if (a.ActionParams is Active { SpecificParams: SetAkProp p })
                            {
                                p.RandomizerModifier.Min = min;
                                p.RandomizerModifier.Max = max;
                            }
                        }))));
                }
                else if (active.SpecificParams is SetGameParameter gp)
                {
                    specPanel.Children.Add(MakeCheckRow("Bypass Transition", gp.BypassTransition, !ro, val =>
                        CommitAct("Toggle BypassTransition", a => { if (a.ActionParams is Active { SpecificParams: SetGameParameter p }) p.BypassTransition = val; })));
                    specPanel.Children.Add(LabeledRow("Value Meaning", MakeEnumCombo(gp.ValueMeaning.Value, !ro, val =>
                        CommitAct("Change GameParameter ValueMeaning", a => { if (a.ActionParams is Active { SpecificParams: SetGameParameter p }) p.ValueMeaning.Value = val; }))));
                    specPanel.Children.Add(LabeledRow("Base Value", MakeFloatBox(gp.RandomizerModifier.Base, !ro, val =>
                        CommitAct("Edit GameParameter Value", a => { if (a.ActionParams is Active { SpecificParams: SetGameParameter p }) p.RandomizerModifier.Base = val; }))));
                    specPanel.Children.Add(LabeledRow("Random Min / Max", MakeMinMaxFloatRow(gp.RandomizerModifier.Min, gp.RandomizerModifier.Max, !ro,
                        (min, max) => CommitAct("Edit GameParameter Range", a =>
                        {
                            if (a.ActionParams is Active { SpecificParams: SetGameParameter p })
                            {
                                p.RandomizerModifier.Min = min;
                                p.RandomizerModifier.Max = max;
                            }
                        }))));
                }
                else if (active.SpecificParams is PauseResume pr)
                {
                    specPanel.Children.Add(MakeCheckRow("Include Pending Resume", pr.Flags.IncludePendingResume, !ro, val =>
                        CommitAct("Toggle IncludePendingResume", a => { if (a.ActionParams is Active { SpecificParams: PauseResume p }) p.Flags.IncludePendingResume = val; })));
                    specPanel.Children.Add(MakeCheckRow("Apply to State Transitions", pr.Flags.ApplyToStateTransitions, !ro, val =>
                        CommitAct("Toggle ApplyToStateTransitions", a => { if (a.ActionParams is Active { SpecificParams: PauseResume p }) p.Flags.ApplyToStateTransitions = val; })));
                    specPanel.Children.Add(MakeCheckRow("Apply to Dynamic Sequence", pr.Flags.ApplyToDynamicSequence, !ro, val =>
                        CommitAct("Toggle ApplyToDynamicSequence", a => { if (a.ActionParams is Active { SpecificParams: PauseResume p }) p.Flags.ApplyToDynamicSequence = val; })));
                }

                if (!HasBankData(act.Type.Value))
                {
                    BuildExceptParamsEditor(specPanel, host, active.ExceptParams, ro,
                        (desc, mutate) => CommitAct(desc, a => { if (a.ActionParams is Active ap) mutate(ap.ExceptParams); }));
                }
                break;

            case SetState ss:
                specPanel.Children.Add(LabeledRow("State Group ID", MakeUIntBox(ss.StateGroupId, !ro, val =>
                    CommitAct("Set StateGroupId", a => { if (a.ActionParams is SetState p) p.StateGroupId = val; }))));
                specPanel.Children.Add(LabeledRow("Target State ID", MakeUIntBox(ss.TargetStateId, !ro, val =>
                    CommitAct("Set TargetStateId", a => { if (a.ActionParams is SetState p) p.TargetStateId = val; }))));
                break;

            case SetSwitch sw:
                specPanel.Children.Add(LabeledRow("Switch Group ID", MakeUIntBox(sw.SwitchGroupId, !ro, val =>
                    CommitAct("Set SwitchGroupId", a => { if (a.ActionParams is SetSwitch p) p.SwitchGroupId = val; }))));
                specPanel.Children.Add(LabeledRow("Switch State ID", MakeUIntBox(sw.SwitchStateId, !ro, val =>
                    CommitAct("Set SwitchStateId", a => { if (a.ActionParams is SetSwitch p) p.SwitchStateId = val; }))));
                break;

            case SetRTPC rtpc:
                specPanel.Children.Add(LabeledRow("RTPC ID", MakeUIntBox(rtpc.RTPCId, !ro, val =>
                    CommitAct("Set RTPCId", a => { if (a.ActionParams is SetRTPC p) p.RTPCId = val; }))));
                specPanel.Children.Add(LabeledRow("RTPC Value", MakeFloatBox(rtpc.RTPCValue, !ro, val =>
                    CommitAct("Set RTPCValue", a => { if (a.ActionParams is SetRTPC p) p.RTPCValue = val; }))));
                break;

            case Seek seek:
                specPanel.Children.Add(MakeCheckRow("Relative to Duration", seek.IsSeekRelativeToDuration, !ro, val =>
                    CommitAct("Toggle Seek Relative", a => { if (a.ActionParams is Seek p) p.IsSeekRelativeToDuration = val; })));
                specPanel.Children.Add(LabeledRow("Seek Value", MakeFloatBox(seek.SeekValue.Base, !ro, val =>
                    CommitAct("Edit Seek Value", a => { if (a.ActionParams is Seek p) p.SeekValue.Base = val; }))));
                specPanel.Children.Add(LabeledRow("Random Min / Max", MakeMinMaxFloatRow(seek.SeekValue.Min, seek.SeekValue.Max, !ro,
                    (min, max) => CommitAct("Edit Seek Value Range", a =>
                    {
                        if (a.ActionParams is Seek p)
                        {
                            p.SeekValue.Min = min;
                            p.SeekValue.Max = max;
                        }
                    }))));
                specPanel.Children.Add(MakeCheckRow("Snap to Nearest Marker", seek.SnapToNearestMarker, !ro, val =>
                    CommitAct("Toggle SnapToNearestMarker", a => { if (a.ActionParams is Seek p) p.SnapToNearestMarker = val; })));
                BuildExceptParamsEditor(specPanel, host, seek.ExceptParams, ro,
                    (desc, mutate) => CommitAct(desc, a => { if (a.ActionParams is Seek p) mutate(p.ExceptParams); }));
                break;

            case BypassFX bfx:
                specPanel.Children.Add(MakeCheckRow("Bypass Enabled", bfx.IsBypass, !ro, val =>
                    CommitAct("Toggle BypassFX IsBypass", a => { if (a.ActionParams is BypassFX p) p.IsBypass = val; })));
                specPanel.Children.Add(LabeledRow("Target Slots", BuildFxBypassBar(bfx.TargetMask, ro, mask =>
                    CommitAct("Set BypassFX TargetMask", a => { if (a.ActionParams is BypassFX p) p.TargetMask = mask; }))));
                BuildExceptParamsEditor(specPanel, host, bfx.ExceptParams, ro,
                    (desc, mutate) => CommitAct(desc, a => { if (a.ActionParams is BypassFX p) mutate(p.ExceptParams); }));
                break;

            case SetFX sfx:
                specPanel.Children.Add(MakeCheckRow("Is Audio Device Element", sfx.IsAudioDeviceElement, !ro, val =>
                    CommitAct("Toggle SetFX IsAudioDeviceElement", a => { if (a.ActionParams is SetFX p) p.IsAudioDeviceElement = val; })));
                specPanel.Children.Add(LabeledRow("FX Slot Index", MakeByteBox(sfx.SlotIndex, !ro, val =>
                    CommitAct("Set SetFX SlotIndex", a => { if (a.ActionParams is SetFX p) p.SlotIndex = val; }))));
                var sfxKey = ResolveFxKeyInBank(host.DraftBank, sfx.FXId, sfx.IsShared);
                specPanel.Children.Add(MakeIdPickerRow(
                    label: "FX Object",
                    currentId: sfx.FXId,
                    resolvedSummary: sfx.FXId == 0 ? "(None / 0)" : sfxKey.HasValue ? $"{sfxKey.Value.Namespace} {sfx.FXId} (in this bank)" : $"FX {sfx.FXId}",
                    pickerTitle: "Select Effect FX for SetFX Action",
                    buildItems: () => BuildShareSetPickerItems(host, sfx.IsShared ? HircType.FxShareSet : HircType.FxCustom),
                    defaultCategory: "Current Bank",
                    enabled: !ro,
                    onChange: val => CommitAct("Set SetFX FXId", a => { if (a.ActionParams is SetFX p) p.FXId = val; }),
                    onJump: sfxKey.HasValue ? () => host.SelectHirc(sfxKey.Value) : null));
                specPanel.Children.Add(MakeCheckRow("Is ShareSet", sfx.IsShared, !ro, val =>
                    CommitAct("Toggle SetFX IsShared", a => { if (a.ActionParams is SetFX p) p.IsShared = val; })));
                BuildExceptParamsEditor(specPanel, host, sfx.ExceptParams, ro,
                    (desc, mutate) => CommitAct(desc, a => { if (a.ActionParams is SetFX p) mutate(p.ExceptParams); }));
                break;

            default:
                specPanel.Children.Add(MutedText("No additional parameters for this action type."));
                break;
        }
        root.Children.Add(specCard);
    }

    private static bool HasBankData(ActionTypeValue t) => t is ActionTypeValue.Play or ActionTypeValue.PlayAndContinue or ActionTypeValue.PlayEventUnknown;

    #endregion

    #region Sound Inspector

    private static void BuildSoundInspector(StackPanel root, IWwiseInspectorHost host, Sound snd, bool ro)
    {
        uint sndId = snd.Id;
        var mediaCard = BuildMediaSourceCard(host, "Audio Source", snd.BankSourceData, sndId, -1, ro,
            (desc, mutate) => host.CommitEdit(desc, b =>
            {
                if (WwiseBankOperations.FindItem(b, sndId, WwiseHircNamespace.AudioNode)?.Item is Sound s) mutate(s.BankSourceData);
            }));
        var mediaPanel = (StackPanel)mediaCard.Child;
        mediaPanel.Children.Add(MakeCheckRow("Loop Indefinitely (Loop = 0)", WwiseBankOperations.IsLoopingIndefinitely(snd), !ro, val =>
            host.CommitEdit(val ? "Enable Infinite Loop" : "Disable Infinite Loop", b =>
            {
                if (WwiseBankOperations.FindItem(b, sndId, WwiseHircNamespace.AudioNode)?.Item is Sound s)
                    WwiseBankOperations.SetNodeVolumeAndLoop(s, loopIndefinitely: val);
            })));
        root.Children.Add(mediaCard);

        BuildNodeBaseParametersSections(root, host, sndId, snd.NodeBaseParameters, ro);
    }

    private static Border BuildMediaSourceCard(
        IWwiseInspectorHost host,
        string title,
        BankSourceData src,
        uint ownerHircId,
        int musicTrackSourceIndex,
        bool ro,
        Action<string, Action<BankSourceData>> commit)
    {
        var card = MakeSectionCard(title, WwisePalette.SoundBrush, EFontAwesomeIcon.Solid_VolumeUp);
        var panel = (StackPanel)card.Child;

        uint sid = src.MediaInformation.SourceId;
        bool isSourcePlugin = WwiseBankOperations.IsSourcePlugin(src);
        var sourceKey = WwiseBankOperations.ResolveSourcePluginKey(src,
            key => (WwiseBankOperations.FindItem(host.DraftBank, key)?.Item as FxBase)?.Plugin.PluginId);
        var sourcePluginHirc = sourceKey.HasValue ? WwiseBankOperations.FindItem(host.DraftBank, sourceKey.Value) : null;
        var extSourcePluginRefs = isSourcePlugin && sourcePluginHirc == null && sid != 0
            ? host.CrossBankIndex?.FindOtherBanks(sid, host.BankExport)
            : null;
        var embFile = !isSourcePlugin ? host.DraftBank.EmbeddedFiles.FirstOrDefault(f => f.Id == sid) : null;
        var stream = isSourcePlugin ? null : host.Exports.Streams.GetValueOrDefault(sid);

        // Media info banner + Play & Import buttons
        string infoText = "No matching media found in bank or package";
        if (isSourcePlugin)
        {
            string pluginName = WwiseBankOperations.GetKnownPluginName(src.Plugin) ?? $"Plugin 0x{src.Plugin.PluginId:X8}";
            infoText = sourcePluginHirc != null
                ? $"Source Plugin: {pluginName} → {sourcePluginHirc.Type.Value} {sid}"
                : extSourcePluginRefs is { Count: > 0 }
                    ? $"Source Plugin: {pluginName} → {host.CrossBankIndex.FormatExternalSummary(sid, host.BankExport, host.NameResolver)}"
                    : $"Source Plugin: {pluginName} (FX ID {sid})";
        }
        else if (embFile != null)
        {
            var info = WwiseMedia.GetAudioInfo(embFile.Data);
            string fmt = info != null ? $"{info.CodecName} · {info.SampleRate}Hz · {info.Channels}ch · {info.GetLength().TotalSeconds:0.00}s" : "Raw WEM";
            infoText = src.StreamType.Value == StreamType.StreamTypeInner.PrefetchStreaming
                ? $"Prefetch · {embFile.Data.Length:N0} bytes ({fmt}) · WwiseStream: {stream?.Name ?? "external"}"
                : $"Embedded WEM: {embFile.Data.Length:N0} bytes ({fmt})";
        }
        else if (stream != null)
        {
            infoText = stream.IsPending
                ? $"WwiseStream: {stream.Name} · {stream.Storage} (pending)"
                : $"Package WwiseStream: #{stream.Export.UIndex} {stream.Name}";
        }
        panel.Children.Add(InfoBanner(infoText));

        var btns = new WrapPanel { Margin = new Thickness(0, 6, 0, 8) };
        if (sourcePluginHirc != null)
        {
            var fxKey = WwiseBankOperations.GetHircKey(sourcePluginHirc);
            btns.Children.Add(MakeActionButton("Go to Source Plugin FX", EFontAwesomeIcon.Solid_Magic, true,
                () => host.SelectHirc(fxKey)));
        }
        else if (extSourcePluginRefs is { Count: > 0 })
        {
            var extBank = extSourcePluginRefs[0].BankExport;
            btns.Children.Add(MakeActionButton($"Open FX in {extBank.ObjectName.Instanced}", EFontAwesomeIcon.Solid_ExternalLinkAlt, true,
                () => host.OpenExternalHirc(extBank, sid)));
        }
        if (embFile != null || stream != null)
        {
            btns.Children.Add(MakeActionButton("Play Raw Source", EFontAwesomeIcon.Solid_Play, true,
                () => host.PlayMediaSource(sid, $"Source 0x{sid:X8}"), accent: true));
        }
        if (!ro)
        {
            btns.Children.Add(MakeActionButton("Import Audio & Assign…", EFontAwesomeIcon.Solid_FileImport, true,
                () => host.ImportWavForHirc(ownerHircId, musicTrackSourceIndex)));
        }
        panel.Children.Add(btns);

        bool paired = src.StreamType.Value == StreamType.StreamTypeInner.PrefetchStreaming;
        var streamType = MakeEnumCombo(src.StreamType.Value, !ro && !paired, newType =>
        {
            commit($"Change StreamType to {newType}", s =>
            {
                s.StreamType.Value = newType;
                s.MediaInformation.Flags &= ~MediaInformation.MediaInformationFlags.Prefetch;
                s.MediaInformation.InMemoryMediaSize = newType == StreamType.StreamTypeInner.Streaming
                    ? 0 : (uint)(embFile?.Data.Length ?? 0);
            });
        });
        // Prefetch requires a complete WEM and a staged stream. Offer it through Import & Assign.
        if (!paired) streamType.ItemsSource = new[] { StreamType.StreamTypeInner.DataBnk, StreamType.StreamTypeInner.Streaming };
        panel.Children.Add(LabeledRow("Stream Type", streamType));

        // SourceId: inline editable ID + searchable picker (Embedded WEMs / Package Streams / Source Plugin FX / Custom ID)
        string sourceSummary = sid == 0
            ? "(None / 0)"
            : isSourcePlugin
                ? infoText
                : embFile != null
                    ? $"Embedded WEM · {embFile.Data.Length:N0} B (0x{sid:X8})"
                    : stream != null
                        ? $"{stream.Label} · {stream.Name}"
                        : $"External / Custom Source ID (0x{sid:X8})";

        panel.Children.Add(MakeIdPickerRow(
            label: "Source ID",
            currentId: sid,
            resolvedSummary: sourceSummary,
            pickerTitle: "Select Audio Source ID (Embedded WEM, WwiseStream, Source Plugin FX, or Custom ID)",
            buildItems: () => BuildSourceIdPickerItems(host),
            defaultCategory: isSourcePlugin ? "Source Plugin FX" : null,
            enabled: !ro && !paired,
            onChange: newId =>
            {
                commit($"Set SourceId to 0x{newId:X8}", s =>
                {
                    s.MediaInformation.SourceId = newId;
                    if (WwiseBankOperations.IsSourcePlugin(s) || WwiseBankOperations.UseExistingPrefetch(host.DraftBank, s)) return;
                    var emb = host.DraftBank.EmbeddedFiles.FirstOrDefault(f => f.Id == newId);
                    if (emb == null) return;
                    if (s.StreamType.Value != StreamType.StreamTypeInner.Streaming)
                        s.MediaInformation.InMemoryMediaSize = (uint)emb.Data.Length;
                });
            },
            onJump: sourcePluginHirc != null
                ? () => host.SelectHirc(WwiseBankOperations.GetHircKey(sourcePluginHirc))
                : extSourcePluginRefs is { Count: > 0 }
                    ? () => host.OpenExternalHirc(extSourcePluginRefs[0].BankExport, sid)
                    : null));

        panel.Children.Add(LabeledRow("In-Memory Size", MakeUIntBox(src.MediaInformation.InMemoryMediaSize, !ro && !paired, val =>
            commit("Set InMemoryMediaSize", s => s.MediaInformation.InMemoryMediaSize = val))));

        uint bankVersion = GetBankVersion(host);
        panel.Children.Add(LabeledRow("Plugin / Codec", MakePluginIdPicker(src.Plugin.PluginId, PluginParamRegistry.KnownSourcePlugins, host.BankExport?.Game ?? MEGame.Unknown, !ro && !paired, val =>
            commit($"Change Source Plugin to {PluginParamRegistry.GetKnownPluginName(val) ?? $"0x{val:X8}"}", s =>
            {
                s.Plugin.PluginId = val;
                if (s.Plugin.PluginType == 2)
                {
                    s.PluginParameters ??= new PluginParameters();
                    var def = PluginParamRegistry.CreateDefault(val);
                    if (def != null)
                    {
                        s.PluginParameters.PluginParams = def;
                        s.PluginParameters.ParamSize = (uint)s.PluginParameters.GetRawBytes(bankVersion).Length;
                    }
                    else
                    {
                        s.PluginParameters.PluginParams = new EmptyPluginParams();
                        s.PluginParameters.ParamSize = 0;
                    }
                }
                else
                {
                    s.PluginParameters = new PluginParameters();
                }
            }))));

        var flags = src.MediaInformation.Flags;
        panel.Children.Add(MakeCheckRow("Language Specific", flags.HasFlag(MediaInformation.MediaInformationFlags.IsLanguageSpecific), !ro, val =>
            commit("Toggle IsLanguageSpecific", s => s.MediaInformation.Flags = SetFlag(s.MediaInformation.Flags, MediaInformation.MediaInformationFlags.IsLanguageSpecific, val))));
        panel.Children.Add(MakeCheckRow("Non-Cachable", flags.HasFlag(MediaInformation.MediaInformationFlags.NonCachable), !ro, val =>
            commit("Toggle NonCachable", s => s.MediaInformation.Flags = SetFlag(s.MediaInformation.Flags, MediaInformation.MediaInformationFlags.NonCachable, val))));
        panel.Children.Add(MakeCheckRow("Has Source", flags.HasFlag(MediaInformation.MediaInformationFlags.HasSource), !ro, val =>
            commit("Toggle HasSource", s => s.MediaInformation.Flags = SetFlag(s.MediaInformation.Flags, MediaInformation.MediaInformationFlags.HasSource, val))));

        if (src.Plugin.PluginType == 2)
        {
            panel.Children.Add(BuildPluginParamsEditor(host, "Source Plugin Parameters", src.Plugin.PluginId, src.PluginParameters ?? new PluginParameters(), ro,
                (desc, mutate) => commit(desc, s => { s.PluginParameters ??= new PluginParameters(); mutate(s.PluginParameters); })));
        }

        return card;
    }

    #endregion

    #region Shared NodeBaseParameters Inspector

    private static void BuildNodeBaseParametersSections(StackPanel root, IWwiseInspectorHost host, uint hircId, NodeBaseParameters nbp, bool ro)
    {
        void CommitNode(string desc, Action<NodeBaseParameters> mutate) =>
            host.CommitEdit(desc, b =>
            {
                if (WwiseBankOperations.FindItem(b, hircId, WwiseHircNamespace.AudioNode)?.Item is IHasNode hasNode)
                    mutate(hasNode.NodeBaseParameters);
            });

        // 1. Routing & Hierarchy
        var routeCard = MakeSectionCard("Hierarchy & Bus Routing", WwisePalette.BusBrush, EFontAwesomeIcon.Solid_BroadcastTower);
        var routePanel = (StackPanel)routeCard.Child;

        var self = WwiseBankOperations.FindItem(host.DraftBank, hircId, WwiseHircNamespace.AudioNode)?.Item;
        bool parentInBank = nbp.DirectParentId != 0 && WwiseBankOperations.FindItem(host.DraftBank, nbp.DirectParentId, WwiseHircNamespace.AudioNode) != null;
        var extParentRefs = !parentInBank && nbp.DirectParentId != 0
            ? host.CrossBankIndex?.FindOtherBanks(nbp.DirectParentId, host.BankExport)
            : null;
        routePanel.Children.Add(MakeIdPickerRow(
            label: "Direct Parent",
            currentId: nbp.DirectParentId,
            resolvedSummary: DescribeHircOrBusId(host, nbp.DirectParentId, WwiseHircNamespace.AudioNode),
            pickerTitle: "Select Direct Parent Container (or Custom ID)",
            buildItems: () => BuildDirectParentPickerItems(host, hircId, self),
            defaultCategory: "Current Bank",
            enabled: !ro,
            onChange: newParentId => host.CommitEdit($"Reparent {hircId} → {newParentId}", b => WwiseBankOperations.SetDirectParent(b, hircId, newParentId)),
            onJump: parentInBank
                ? () => host.SelectHirc(new WwiseHircKey(nbp.DirectParentId, WwiseHircNamespace.AudioNode))
                : extParentRefs is { Count: > 0 }
                    ? () => host.OpenExternalHirc(extParentRefs[0].BankExport, nbp.DirectParentId)
                    : null));

        bool busInBank = nbp.OverrideBusId != 0 && WwiseBankOperations.FindItem(host.DraftBank, nbp.OverrideBusId, WwiseHircNamespace.Bus) != null;
        var extBusRefs = !busInBank && nbp.OverrideBusId != 0
            ? host.CrossBankIndex?.FindOtherBanks(nbp.OverrideBusId, host.BankExport)
            : null;
        routePanel.Children.Add(MakeIdPickerRow(
            label: "Override Bus",
            currentId: nbp.OverrideBusId,
            resolvedSummary: DescribeHircOrBusId(host, nbp.OverrideBusId, WwiseHircNamespace.Bus, zeroLabel: "(None / Inherit)"),
            pickerTitle: "Select Override Bus (Bank Buses, Known Init Buses, or Custom ID)",
            buildItems: () => BuildBusPickerItems(host),
            defaultCategory: null,
            enabled: !ro,
            onChange: newBusId => CommitNode($"Set OverrideBusId to {newBusId}", n => n.OverrideBusId = newBusId),
            onJump: busInBank
                ? () => host.SelectHirc(new WwiseHircKey(nbp.OverrideBusId, WwiseHircNamespace.Bus))
                : extBusRefs is { Count: > 0 }
                    ? () => host.OpenExternalHirc(extBusRefs[0].BankExport, nbp.OverrideBusId)
                    : null));

        if (host.BusRouting != null)
        {
            var (effBus, isOwn) = host.BusRouting.ResolveBus(hircId);
            string effLabel = effBus == 0 ? "Master Audio Bus (default)" : host.NameResolver.FormatId(effBus);
            routePanel.Children.Add(MutedText($"Effective Bus: {effLabel} ({(isOwn ? "overridden here" : "inherited")})"));
        }

        routePanel.Children.Add(MakeCheckRow("Override Attachment Params", nbp.OverrideAttachmentParams, !ro, val =>
            CommitNode("Toggle OverrideAttachmentParams", n => n.OverrideAttachmentParams = val)));

        var prioExp = MakeExpander("Priority & MIDI Override Flags", isExpanded: nbp.PriorityOverrideFlags.Value != 0);
        var prioPanel = new StackPanel();
        var pf = nbp.PriorityOverrideFlags.Value;
        prioPanel.Children.Add(MakeCheckRow("Override Parent Priority", pf.HasFlag(PriorityOverrideFlags.PriorityFlagsInner.PriorityOverrideParent), !ro, val =>
            CommitNode("Toggle PriorityOverrideParent", n => n.PriorityOverrideFlags.Value = SetFlag(n.PriorityOverrideFlags.Value, PriorityOverrideFlags.PriorityFlagsInner.PriorityOverrideParent, val))));
        prioPanel.Children.Add(MakeCheckRow("Apply Distance Factor to Priority", pf.HasFlag(PriorityOverrideFlags.PriorityFlagsInner.PriorityApplyDistFactor), !ro, val =>
            CommitNode("Toggle PriorityApplyDistFactor", n => n.PriorityOverrideFlags.Value = SetFlag(n.PriorityOverrideFlags.Value, PriorityOverrideFlags.PriorityFlagsInner.PriorityApplyDistFactor, val))));
        prioPanel.Children.Add(MakeCheckRow("Override MIDI Events Behavior", pf.HasFlag(PriorityOverrideFlags.PriorityFlagsInner.OverrideMidiEventsBehavior), !ro, val =>
            CommitNode("Toggle OverrideMidiEventsBehavior", n => n.PriorityOverrideFlags.Value = SetFlag(n.PriorityOverrideFlags.Value, PriorityOverrideFlags.PriorityFlagsInner.OverrideMidiEventsBehavior, val))));
        prioPanel.Children.Add(MakeCheckRow("Override MIDI Note Tracking", pf.HasFlag(PriorityOverrideFlags.PriorityFlagsInner.OverrideMidiNoteTracking), !ro, val =>
            CommitNode("Toggle OverrideMidiNoteTracking", n => n.PriorityOverrideFlags.Value = SetFlag(n.PriorityOverrideFlags.Value, PriorityOverrideFlags.PriorityFlagsInner.OverrideMidiNoteTracking, val))));
        prioPanel.Children.Add(MakeCheckRow("Enable MIDI Note Tracking", pf.HasFlag(PriorityOverrideFlags.PriorityFlagsInner.EnableMidiNoteTracking), !ro, val =>
            CommitNode("Toggle EnableMidiNoteTracking", n => n.PriorityOverrideFlags.Value = SetFlag(n.PriorityOverrideFlags.Value, PriorityOverrideFlags.PriorityFlagsInner.EnableMidiNoteTracking, val))));
        prioPanel.Children.Add(MakeCheckRow("MIDI Break Loop On Note Off", pf.HasFlag(PriorityOverrideFlags.PriorityFlagsInner.IsMidiBreakLoopOnNoteOff), !ro, val =>
            CommitNode("Toggle IsMidiBreakLoopOnNoteOff", n => n.PriorityOverrideFlags.Value = SetFlag(n.PriorityOverrideFlags.Value, PriorityOverrideFlags.PriorityFlagsInner.IsMidiBreakLoopOnNoteOff, val))));
        prioExp.Content = prioPanel;
        prioExp.Margin = new Thickness(0, 6, 0, 0);
        routePanel.Children.Add(prioExp);

        root.Children.Add(routeCard);

        // 2. Audio Parameters (InitialParamsV62)
        root.Children.Add(BuildInitialParamsSection(host, "Audio Properties (Volume, Pitch, Filter, Attenuation)", nbp.InitialParams62, ro,
            (desc, mutate) => CommitNode(desc, n => mutate(n.InitialParams62)),
            quickProps: [PropId.Volume, PropId.Pitch, PropId.LPF, PropId.HPF, PropId.BusVolume, PropId.MakeUpGain, PropId.InitialDelay, PropId.Loop, PropId.AttenuationID]));

        // 3. Positioning & 3D Spatialization (shared full editor including AutomationData)
        root.Children.Add(BuildPositioningSection(nbp.PositioningChunk, ro,
            (desc, mutate) => CommitNode(desc, n => mutate(n.PositioningChunk))));

        // 4. Advanced Settings (Voice Limiting / Virtual Voice / HDR)
        var advExp = MakeExpander("Advanced Settings (Voices & Priority)", isExpanded: false);
        var advPanel = new StackPanel();
        var adv = nbp.AdvSettingsParams;
        advPanel.Children.Add(LabeledRow("Max Instances", MakeUShortBox(adv.MaxNumInstance, !ro, val =>
            CommitNode("Set MaxNumInstance", n => n.AdvSettingsParams.MaxNumInstance = val))));
        advPanel.Children.Add(MakeCheckRow("Override Parent Max Instances", adv.IsMaxNumInstOverrideParent, !ro, val =>
            CommitNode("Toggle OverrideParentMaxInstances", n => n.AdvSettingsParams.IsMaxNumInstOverrideParent = val)));
        advPanel.Children.Add(MakeCheckRow("Override Parent Virtual Voice", adv.IsVVoicesOptOverrideParent, !ro, val =>
            CommitNode("Toggle IsVVoicesOptOverrideParent", n => n.AdvSettingsParams.IsVVoicesOptOverrideParent = val)));
        advPanel.Children.Add(MakeCheckRow("Kill Newest (unchecked = Kill Oldest)", adv.KillNewest, !ro, val =>
            CommitNode("Toggle KillNewest", n => n.AdvSettingsParams.KillNewest = val)));
        advPanel.Children.Add(MakeCheckRow("Use Virtual Voice Behavior", adv.UseVirtualBehavior, !ro, val =>
            CommitNode("Toggle UseVirtualBehavior", n => n.AdvSettingsParams.UseVirtualBehavior = val)));
        advPanel.Children.Add(LabeledRow("Virtual Queue", MakeEnumCombo(adv.QueueBehavior, !ro, val =>
            CommitNode("Set VirtualQueueBehavior", n => n.AdvSettingsParams.QueueBehavior = val))));
        advPanel.Children.Add(LabeledRow("Below Threshold", MakeEnumCombo(adv.ThresholdBehavior, !ro, val =>
            CommitNode("Set BelowThresholdBehavior", n => n.AdvSettingsParams.ThresholdBehavior = val))));
        advPanel.Children.Add(MakeCheckRow("Override HDR Envelope", adv.OverrideHdrEnvelope, !ro, val =>
            CommitNode("Toggle OverrideHdrEnvelope", n => n.AdvSettingsParams.OverrideHdrEnvelope = val)));
        advPanel.Children.Add(MakeCheckRow("Override Analysis", adv.OverrideAnalysis, !ro, val =>
            CommitNode("Toggle OverrideAnalysis", n => n.AdvSettingsParams.OverrideAnalysis = val)));
        advPanel.Children.Add(MakeCheckRow("Normalize Loudness", adv.NormalizeLoudness, !ro, val =>
            CommitNode("Toggle NormalizeLoudness", n => n.AdvSettingsParams.NormalizeLoudness = val)));
        advPanel.Children.Add(MakeCheckRow("Enable Envelope", adv.EnableEnvelope, !ro, val =>
            CommitNode("Toggle EnableEnvelope", n => n.AdvSettingsParams.EnableEnvelope = val)));
        advExp.Content = advPanel;
        root.Children.Add(advExp);

        // 5. Aux Sends, FX, States & RTPCs (all fully addable & editable!)
        int nodeStateCount = nbp.StateChunk?.GroupChunks?.Sum(g => g.StateGroup?.States?.Count ?? 0) ?? 0;
        int auxSendCount = nbp.AuxParams.HasAux ? nbp.AuxParams.AuxId.Count(auxId => auxId != 0) : 0;
        var auxExp = MakeExpander($"Aux Sends ({auxSendCount}), FX ({nbp.FxParams.FxChunks.Count}), States ({nodeStateCount}), RTPCs ({nbp.Rtpc.Rtpcs.Count})",
            isExpanded: nbp.AuxParams.HasAux || nbp.FxParams.FxChunks.Count > 0 || nodeStateCount > 0 || nbp.Rtpc.Rtpcs.Count > 0);
        var auxPanel = new StackPanel();
        auxPanel.Children.Add(SectionSubHeader("Aux Sends"));
        BuildAuxParamsRows(auxPanel, host, nbp.AuxParams, excludeBusId: 0, ro,
            (desc, mutate) => CommitNode(desc, n => mutate(n.AuxParams)));

        auxPanel.Children.Add(SectionSubHeader($"Insert Effects ({nbp.FxParams.FxChunks.Count})"));
        auxPanel.Children.Add(MakeCheckRow("Override Parent FX", nbp.FxParams.IsOverrideParentFx, !ro, val =>
            CommitNode("Toggle OverrideParentFx", n => n.FxParams.IsOverrideParentFx = val)));
        BuildFxChunksEditor(
            auxPanel,
            host,
            nbp.FxParams.FxChunks,
            nbp.FxParams.BitsFxBypass,
            ro,
            (desc, mutate) => CommitNode(desc, n => mutate(n.FxParams.FxChunks)),
            mask => CommitNode("Toggle Node FX Bypass", n => n.FxParams.BitsFxBypass = mask));

        BuildStateChunkRows(auxPanel, host, nbp.StateChunk, ro, (desc, mutate) => CommitNode(desc, n => mutate(n.StateChunk)));
        BuildRtpcRows(auxPanel, host, nbp.Rtpc, ro, (desc, mutate) => CommitNode(desc, n => mutate(n.Rtpc)));
        auxExp.Content = auxPanel;
        root.Children.Add(auxExp);
    }

    private static Border BuildInitialParamsSection(
        IWwiseInspectorHost host,
        string title,
        InitialParamsV62 ip,
        bool ro,
        Action<string, Action<InitialParamsV62>> commit,
        PropId[] quickProps)
    {
        var card = MakeSectionCard(title, WwisePalette.MixerBrush, EFontAwesomeIcon.Solid_SlidersH);
        var panel = (StackPanel)card.Child;

        // Current properties list
        if (ip.ParameterIds.Count == 0)
        {
            panel.Children.Add(MutedText("All properties at Wwise defaults (0 dB volume, 0 pitch)."));
        }
        else
        {
            for (int i = 0; i < ip.ParameterIds.Count && i < ip.ParameterValues.Count; i++)
            {
                int idx = i;
                PropId pid = ip.ParameterIds[i].PropValue;
                var pval = ip.ParameterValues[i];
                var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(125) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                row.Children.Add(FieldLabel(pid.ToString()));

                FrameworkElement editor;
                if (pid is PropId.AttenuationID or PropId.AttachedPluginFXID)
                {
                    bool isAtt = pid == PropId.AttenuationID;
                    uint curRefId = pval.RawUInt;
                    WwiseHircKey? refKey = isAtt
                        ? (curRefId != 0 && WwiseBankOperations.FindItem(host.DraftBank, curRefId, WwiseHircNamespace.Attenuation) != null
                            ? new WwiseHircKey(curRefId, WwiseHircNamespace.Attenuation) : null)
                        : ResolveFxKeyInBank(host.DraftBank, curRefId, preferShareSet: true);
                    editor = MakeCompactIdPicker(
                        currentId: curRefId,
                        pickerTitle: isAtt ? "Select Attenuation ShareSet (or Custom ID)" : "Select Attached FX Plugin (or Custom ID)",
                        buildItems: () => BuildShareSetPickerItems(host, isAtt ? HircType.Attenuation : HircType.FxShareSet),
                        enabled: !ro,
                        onChange: newId => commit($"Set {pid}", p => p.ParameterValues[idx] = InitialParamsV62.ParameterValue.FromRawUInt(newId)),
                        onJump: refKey.HasValue ? () => host.SelectHirc(refKey.Value) : null);
                }
                else if (IsIntProp(pid))
                {
                    editor = MakeIntBox(pval.RawInt, !ro, newInt =>
                        commit($"Set {pid} = {newInt}", p => p.ParameterValues[idx] = InitialParamsV62.ParameterValue.FromRawInt(newInt)));
                }
                else
                {
                    editor = MakeFloatBox(pval.RawFloat, !ro, newFloat =>
                        commit($"Set {pid} = {newFloat:0.##}", p => p.ParameterValues[idx] = InitialParamsV62.ParameterValue.FromRawFloat(newFloat)));
                }
                Grid.SetColumn(editor, 1);
                row.Children.Add(editor);

                if (!ro)
                {
                    var rm = SmallButton("✕", () => commit($"Remove {pid}", p =>
                    {
                        if (idx < p.ParameterIds.Count) p.ParameterIds.RemoveAt(idx);
                        if (idx < p.ParameterValues.Count) p.ParameterValues.RemoveAt(idx);
                    }));
                    Grid.SetColumn(rm, 2);
                    row.Children.Add(rm);
                }
                panel.Children.Add(row);
            }
        }

        // Add property bar
        if (!ro)
        {
            var addGrid = new Grid { Margin = new Thickness(0, 8, 0, 0) };
            addGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            addGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var allProps = quickProps.Concat(Enum.GetValues<PropId>().Except(quickProps)).ToList();
            var propCombo = new ComboBox { ItemsSource = allProps, SelectedIndex = 0 };
            addGrid.Children.Add(propCombo);

            var addBtn = SmallButton("+ Add Prop", () =>
            {
                if (propCombo.SelectedItem is not PropId selectedProp) return;
                commit($"Add {selectedProp}", p =>
                {
                    if (p.ParameterIds.Any(x => x.PropValue == selectedProp)) return;
                    var defVal = IsIntProp(selectedProp)
                        ? InitialParamsV62.ParameterValue.FromRawInt(0)
                        : InitialParamsV62.ParameterValue.FromRawFloat(0f);
                    p.AddParameter(selectedProp, defVal);
                });
            });
            Grid.SetColumn(addBtn, 1);
            addGrid.Children.Add(addBtn);
            panel.Children.Add(addGrid);
        }

        // Randomizer Ranges (if any, or addable)
        if (ip.RangeIds.Count > 0 || !ro)
        {
            var rngExp = MakeExpander($"Randomizer Ranges ({ip.RangeIds.Count})", isExpanded: ip.RangeIds.Count > 0);
            var rngPanel = new StackPanel();
            for (int i = 0; i < ip.RangeIds.Count && i < ip.RangeValues.Count; i++)
            {
                int idx = i;
                PropId pid = ip.RangeIds[i].PropValue;
                var rng = ip.RangeValues[i];
                var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                if (!ro)
                {
                    var rm = SmallButton("✕", () => commit($"Remove {pid} Range", p =>
                    {
                        p.RangeIds.RemoveAt(idx);
                        p.RangeValues.RemoveAt(idx);
                    }));
                    DockPanel.SetDock(rm, Dock.Right);
                    row.Children.Add(rm);
                }
                var minMax = MakeMinMaxFloatRow(rng.Low.RawFloat, rng.High.RawFloat, !ro, (min, max) =>
                    commit($"Edit {pid} Range", p =>
                    {
                        p.RangeValues[idx].Low = Uni.FromRawFloat(min);
                        p.RangeValues[idx].High = Uni.FromRawFloat(max);
                    }));
                row.Children.Add(LabeledRow(pid.ToString(), minMax, 105));
                rngPanel.Children.Add(row);
            }
            if (!ro)
            {
                var addRngGrid = new Grid { Margin = new Thickness(0, 6, 0, 0) };
                addRngGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                addRngGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var allRangeProps = quickProps.Concat(Enum.GetValues<PropId>().Except(quickProps)).ToList();
                var combo = new ComboBox { ItemsSource = allRangeProps, SelectedIndex = 0 };
                addRngGrid.Children.Add(combo);
                var btn = SmallButton("+ Range", () =>
                {
                    if (combo.SelectedItem is PropId rp)
                        commit($"Add {rp} Range", p => p.AddRange(rp, Uni.FromRawFloat(-1f), Uni.FromRawFloat(1f)));
                });
                Grid.SetColumn(btn, 1);
                addRngGrid.Children.Add(btn);
                rngPanel.Children.Add(addRngGrid);
            }
            rngExp.Content = rngPanel;
            panel.Children.Add(rngExp);
        }

        return card;
    }

    #endregion

    #region Container Inspectors (RandSeq, Switch, ActorMixer, Layer)

    private static void BuildRandSeqInspector(StackPanel root, IWwiseInspectorHost host, RandSeqContainer rs, bool ro)
    {
        uint id = rs.Id;
        void CommitRs(string desc, Action<RandSeqContainer> mutate) =>
            host.CommitEdit(desc, b => { if (WwiseBankOperations.FindItem(b, id, WwiseHircNamespace.AudioNode)?.Item is RandSeqContainer c) mutate(c); });

        var card = MakeSectionCard("Random / Sequence Settings", WwisePalette.ContainerBrush, EFontAwesomeIcon.Solid_Random);
        var panel = (StackPanel)card.Child;

        panel.Children.Add(LabeledRow("Container Mode", MakeEnumCombo(rs.Mode, !ro, v => CommitRs("Set Container Mode", c => c.Mode = v))));
        panel.Children.Add(LabeledRow("Random Mode", MakeEnumCombo(rs.RandomMode, !ro, v => CommitRs("Set Random Mode", c => c.RandomMode = v))));
        panel.Children.Add(LabeledRow("Loop Count (0=∞)", MakeUShortBox(rs.LoopCount, !ro, v => CommitRs("Set LoopCount", c => c.LoopCount = v))));
        panel.Children.Add(LabeledRow("Loop Min / Max", MakeMinMaxUShortRow(rs.LoopModMin, rs.LoopModMax, !ro, (min, max) =>
            CommitRs("Set LoopMod Range", c => { c.LoopModMin = min; c.LoopModMax = max; }))));
        panel.Children.Add(LabeledRow("Avoid Repeat", MakeUShortBox(rs.AvoidRepeatCount, !ro, v => CommitRs("Set AvoidRepeatCount", c => c.AvoidRepeatCount = v))));
        panel.Children.Add(LabeledRow("Transition Mode", MakeEnumCombo(rs.TransitionMode, !ro, v => CommitRs("Set TransitionMode", c => c.TransitionMode = v))));
        panel.Children.Add(LabeledRow("Transition (ms)", MakeFloatBox(rs.TransitionTime.Base, !ro, v => CommitRs("Set TransitionTime", c => c.TransitionTime.Base = v))));
        panel.Children.Add(LabeledRow("Trans Min / Max", MakeMinMaxFloatRow(rs.TransitionTime.Min, rs.TransitionTime.Max, !ro, (min, max) =>
            CommitRs("Set TransitionTime Range", c => { c.TransitionTime.Min = min; c.TransitionTime.Max = max; }))));

        panel.Children.Add(MakeCheckRow("Continuous", rs.RanSeqFlags.IsContinuous, !ro, v => CommitRs("Toggle Continuous", c => c.RanSeqFlags.IsContinuous = v)));
        panel.Children.Add(MakeCheckRow("Reset Playlist Each Play", rs.RanSeqFlags.ResetPlayListAtEachPlay, !ro, v => CommitRs("Toggle ResetPlayListAtEachPlay", c => c.RanSeqFlags.ResetPlayListAtEachPlay = v)));
        panel.Children.Add(MakeCheckRow("Use Weights", rs.RanSeqFlags.IsUsingWeight, !ro, v => CommitRs("Toggle IsUsingWeight", c => c.RanSeqFlags.IsUsingWeight = v)));
        panel.Children.Add(MakeCheckRow("Global Scope", rs.RanSeqFlags.IsGlobal, !ro, v => CommitRs("Toggle IsGlobal", c => c.RanSeqFlags.IsGlobal = v)));
        panel.Children.Add(MakeCheckRow("Restart Backward", rs.RanSeqFlags.IsRestartBackward, !ro, v => CommitRs("Toggle IsRestartBackward", c => c.RanSeqFlags.IsRestartBackward = v)));

        root.Children.Add(card);

        // Playlist Entries (reorderable, editable ID & weight, add/remove independently of Children)
        var plCard = MakeSectionCard($"Playlist ({rs.Playlist.Items.Count})", WwisePalette.ContainerBrush, EFontAwesomeIcon.Solid_ListOl);
        var plPanel = (StackPanel)plCard.Child;
        for (int i = 0; i < rs.Playlist.Items.Count; i++)
        {
            int idx = i;
            var item = rs.Playlist.Items[i];
            var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            row.Children.Add(new TextBlock
            {
                Text = $"{idx + 1}. {host.NameResolver.FormatId(item.Id, WwiseHircNamespace.AudioNode)}",
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = $"Child ID {item.Id}"
            });
            var wtBox = MakeIntBox(item.Weight, !ro, w => CommitRs("Edit Playlist Weight", c => { if (idx < c.Playlist.Items.Count) c.Playlist.Items[idx].Weight = w; }));
            wtBox.ToolTip = "Playlist weight (50000 = standard 50%)";
            Grid.SetColumn(wtBox, 1);
            row.Children.Add(wtBox);

            var btns = new StackPanel { Orientation = Orientation.Horizontal };
            if (WwiseBankOperations.FindItem(host.DraftBank, item.Id, WwiseHircNamespace.AudioNode) != null)
                btns.Children.Add(SmallButton("Go", () => host.SelectHirc(new WwiseHircKey(item.Id, WwiseHircNamespace.AudioNode))));
            if (!ro)
            {
                if (idx > 0)
                    btns.Children.Add(SmallButton("↑", () => CommitRs("Move Playlist Item Up", c =>
                    {
                        if (idx > 0 && idx < c.Playlist.Items.Count)
                            (c.Playlist.Items[idx], c.Playlist.Items[idx - 1]) = (c.Playlist.Items[idx - 1], c.Playlist.Items[idx]);
                    })));
                if (idx < rs.Playlist.Items.Count - 1)
                    btns.Children.Add(SmallButton("↓", () => CommitRs("Move Playlist Item Down", c =>
                    {
                        if (idx >= 0 && idx + 1 < c.Playlist.Items.Count)
                            (c.Playlist.Items[idx], c.Playlist.Items[idx + 1]) = (c.Playlist.Items[idx + 1], c.Playlist.Items[idx]);
                    })));
                btns.Children.Add(SmallButton("✕", () => CommitRs("Remove Playlist Entry", c => { if (idx < c.Playlist.Items.Count) c.Playlist.Items.RemoveAt(idx); })));
            }
            Grid.SetColumn(btns, 2);
            row.Children.Add(btns);
            plPanel.Children.Add(row);
        }
        if (!ro)
        {
            Button addPlBtn = null;
            addPlBtn = MakeActionButton("+ Add Playlist Entry…", EFontAwesomeIcon.Solid_Plus, true, () =>
            {
                var items = rs.Children.ChildrenValues
                    .Select(cid => WwiseBankOperations.FindItem(host.DraftBank, cid, WwiseHircNamespace.AudioNode))
                    .Where(c => c != null)
                    .Select(c => MakePickerItemFromHirc(host, c, "Container Children"))
                    .ToList();
                var dlg = new WwiseObjectPickerDialog("Add Child to Playlist", 0, items,
                    defaultCategory: "Container Children", allowClearToZero: false, allowCustomId: true)
                {
                    Owner = Window.GetWindow(addPlBtn)
                };
                if (dlg.ShowDialog() == true && dlg.SelectedId != 0)
                    CommitRs($"Add {dlg.SelectedId} to Playlist", c => c.Playlist.Items.Add(new PlaylistItem { Id = dlg.SelectedId, Weight = 50000 }));
            });
            addPlBtn.Margin = new Thickness(0, 6, 0, 0);
            addPlBtn.HorizontalAlignment = HorizontalAlignment.Left;
            plPanel.Children.Add(addPlBtn);
        }
        root.Children.Add(plCard);

        root.Children.Add(BuildChildrenCard(host, id, rs.Children.ChildrenValues, WwisePalette.ContainerBrush, ro));
        BuildNodeBaseParametersSections(root, host, id, rs.NodeBaseParameters, ro);
    }

    private static void BuildSwitchContainerInspector(StackPanel root, IWwiseInspectorHost host, SwitchContainer sc, bool ro)
    {
        uint id = sc.Id;
        void CommitSc(string desc, Action<SwitchContainer> mutate) =>
            host.CommitEdit(desc, b => { if (WwiseBankOperations.FindItem(b, id, WwiseHircNamespace.AudioNode)?.Item is SwitchContainer c) mutate(c); });

        var card = MakeSectionCard("Switch Container Settings", WwisePalette.SwitchBrush, EFontAwesomeIcon.Solid_CodeBranch);
        var panel = (StackPanel)card.Child;

        panel.Children.Add(LabeledRow("Group Type", MakeEnumCombo(sc.GroupType.Value, !ro, v => CommitSc("Set Switch GroupType", c => c.GroupType.Value = v))));
        panel.Children.Add(LabeledRow("Group ID", MakeUIntBox(sc.GroupId, !ro, v => CommitSc("Set Switch GroupId", c => c.GroupId = v))));
        panel.Children.Add(LabeledRow("Default Switch", MakeUIntBox(sc.DefaultSwitchId, !ro, v => CommitSc("Set DefaultSwitchId", c => c.DefaultSwitchId = v))));
        panel.Children.Add(MakeCheckRow("Continuous Validation", sc.IsContinuousValidation, !ro, v => CommitSc("Toggle ContinuousValidation", c => c.IsContinuousValidation = v)));
        root.Children.Add(card);

        // Switch Groups (fully editable ID + child assignments)
        var grpExp = MakeExpander($"Switch Assignments ({sc.SwitchGroups.Count})", isExpanded: sc.SwitchGroups.Count > 0);
        var grpPanel = new StackPanel();
        if (sc.SwitchGroups.Count == 0)
        {
            grpPanel.Children.Add(MutedText("No switch-to-child assignments yet."));
        }
        else
        {
            for (int i = 0; i < sc.SwitchGroups.Count; i++)
            {
                int gi = i;
                var grp = sc.SwitchGroups[i];
                var gCard = MakeSubCard(out var gStack);

                var hdr = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
                if (!ro)
                {
                    var rm = SmallButton("✕", () => CommitSc("Remove Switch Group", c => { if (gi < c.SwitchGroups.Count) c.SwitchGroups.RemoveAt(gi); }));
                    DockPanel.SetDock(rm, Dock.Right);
                    hdr.Children.Add(rm);
                }
                hdr.Children.Add(new TextBlock
                {
                    Text = $"Switch: {host.NameResolver.FormatId(grp.Id)} ({grp.ItemIds.Count} item(s))",
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center
                });
                gStack.Children.Add(hdr);

                gStack.Children.Add(LabeledRow("Switch Value", MakeUIntBox(grp.Id, !ro, v =>
                    CommitSc("Set Switch Value ID", c => { if (gi < c.SwitchGroups.Count) c.SwitchGroups[gi].Id = v; })), labelWidth: 88));

                for (int ii = 0; ii < grp.ItemIds.Count; ii++)
                {
                    int itemIdx = ii;
                    uint cid = grp.ItemIds[ii];
                    var iRow = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                    if (!ro)
                    {
                        var rmItem = SmallButton("✕", () => CommitSc("Remove Switch Item", c =>
                        {
                            if (gi < c.SwitchGroups.Count && itemIdx < c.SwitchGroups[gi].ItemIds.Count)
                                c.SwitchGroups[gi].ItemIds.RemoveAt(itemIdx);
                        }));
                        DockPanel.SetDock(rmItem, Dock.Right);
                        iRow.Children.Add(rmItem);
                    }
                    if (WwiseBankOperations.FindItem(host.DraftBank, cid, WwiseHircNamespace.AudioNode) != null)
                    {
                        var go = SmallButton("Go", () => host.SelectHirc(new WwiseHircKey(cid, WwiseHircNamespace.AudioNode)));
                        DockPanel.SetDock(go, Dock.Right);
                        iRow.Children.Add(go);
                    }
                    iRow.Children.Add(new TextBlock
                    {
                        Text = $"→ {host.NameResolver.FormatId(cid, WwiseHircNamespace.AudioNode)}",
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });
                    gStack.Children.Add(iRow);
                }

                if (!ro)
                {
                    Button addChildBtn = null;
                    addChildBtn = SmallButton("+ Assign Child…", () =>
                    {
                        var items = sc.Children.ChildrenValues
                            .Select(cid => WwiseBankOperations.FindItem(host.DraftBank, cid, WwiseHircNamespace.AudioNode))
                            .Where(c => c != null)
                            .Select(c => MakePickerItemFromHirc(host, c, "Container Children"))
                            .ToList();
                        var dlg = new WwiseObjectPickerDialog("Assign Child to Switch Value", 0, items,
                            defaultCategory: "Container Children", allowClearToZero: false, allowCustomId: true)
                        {
                            Owner = Window.GetWindow(addChildBtn)
                        };
                        if (dlg.ShowDialog() == true && dlg.SelectedId != 0)
                            CommitSc($"Assign {dlg.SelectedId} to Switch", c =>
                            {
                                if (gi < c.SwitchGroups.Count && !c.SwitchGroups[gi].ItemIds.Contains(dlg.SelectedId))
                                    c.SwitchGroups[gi].ItemIds.Add(dlg.SelectedId);
                            });
                    });
                    addChildBtn.HorizontalAlignment = HorizontalAlignment.Left;
                    addChildBtn.Margin = new Thickness(0, 4, 0, 0);
                    gStack.Children.Add(addChildBtn);
                }

                grpPanel.Children.Add(gCard);
            }
        }
        if (!ro)
        {
            var addGrpBtn = MakeActionButton("+ Add Switch Assignment", EFontAwesomeIcon.Solid_Plus, true, () =>
                CommitSc("Add Switch Group", c => c.SwitchGroups.Add(new SwitchGroup { Id = c.DefaultSwitchId })));
            addGrpBtn.HorizontalAlignment = HorizontalAlignment.Left;
            addGrpBtn.Margin = new Thickness(0, 4, 0, 2);
            grpPanel.Children.Add(addGrpBtn);
        }
        grpExp.Content = grpPanel;
        root.Children.Add(grpExp);

        // Per-Child Switch Transition Params (SwitchParams)
        var spExp = MakeExpander($"Child Switch Params ({sc.SwitchParams.Count})", isExpanded: sc.SwitchParams.Count > 0);
        var spPanel = new StackPanel();
        if (sc.SwitchParams.Count == 0)
        {
            spPanel.Children.Add(MutedText("No per-child switch transition overrides."));
        }
        else
        {
            for (int i = 0; i < sc.SwitchParams.Count; i++)
            {
                int si = i;
                var sp = sc.SwitchParams[i];
                var sCard = MakeSubCard(out var sStack);

                var hdr = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
                if (!ro)
                {
                    var rm = SmallButton("✕", () => CommitSc("Remove Switch Params", c => { if (si < c.SwitchParams.Count) c.SwitchParams.RemoveAt(si); }));
                    DockPanel.SetDock(rm, Dock.Right);
                    hdr.Children.Add(rm);
                }
                hdr.Children.Add(new TextBlock
                {
                    Text = $"Child: {host.NameResolver.FormatId(sp.Id, WwiseHircNamespace.AudioNode)}",
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center
                });
                sStack.Children.Add(hdr);

                uint childId = sp.Id;
                bool childInBank = childId != 0 && WwiseBankOperations.FindItem(host.DraftBank, childId, WwiseHircNamespace.AudioNode) != null;
                sStack.Children.Add(LabeledRow("Child ID", MakeCompactIdPicker(
                    currentId: childId,
                    pickerTitle: "Select Child for Switch Params",
                    buildItems: () => sc.Children.ChildrenValues
                        .Select(cid => WwiseBankOperations.FindItem(host.DraftBank, cid, WwiseHircNamespace.AudioNode))
                        .Where(c => c != null)
                        .Select(c => MakePickerItemFromHirc(host, c, "Current Bank"))
                        .ToList(),
                    enabled: !ro,
                    onChange: newId => CommitSc("Set SwitchParams Child ID", c => { if (si < c.SwitchParams.Count) c.SwitchParams[si].Id = newId; }),
                    onJump: childInBank ? () => host.SelectHirc(new WwiseHircKey(childId, WwiseHircNamespace.AudioNode)) : null), labelWidth: 88));

                sStack.Children.Add(MakeCheckRow("Play First Only", sp.IsFirstOnly, !ro, v =>
                    CommitSc("Toggle SwitchParams IsFirstOnly", c => { if (si < c.SwitchParams.Count) c.SwitchParams[si].IsFirstOnly = v; })));
                sStack.Children.Add(MakeCheckRow("Continue Playback", sp.ContinuePlayback, !ro, v =>
                    CommitSc("Toggle SwitchParams ContinuePlayback", c => { if (si < c.SwitchParams.Count) c.SwitchParams[si].ContinuePlayback = v; })));
                sStack.Children.Add(LabeledRow("On Switch Mode", MakeEnumCombo(sp.OnSwitchMode, !ro, v =>
                    CommitSc("Set OnSwitchMode", c => { if (si < c.SwitchParams.Count) c.SwitchParams[si].OnSwitchMode = v; })), labelWidth: 88));
                sStack.Children.Add(LabeledRow("Fade In (ms)", MakeFloatBox(sp.FadeInTime, !ro, v =>
                    CommitSc("Set Switch FadeInTime", c => { if (si < c.SwitchParams.Count) c.SwitchParams[si].FadeInTime = v; })), labelWidth: 88));
                sStack.Children.Add(LabeledRow("Fade Out (ms)", MakeFloatBox(sp.FadeOutTime, !ro, v =>
                    CommitSc("Set Switch FadeOutTime", c => { if (si < c.SwitchParams.Count) c.SwitchParams[si].FadeOutTime = v; })), labelWidth: 88));

                spPanel.Children.Add(sCard);
            }
        }
        if (!ro)
        {
            var addSpBtn = SmallButton("+ Add Child Switch Param", () => CommitSc("Add Switch Params", c =>
            {
                uint defChild = c.Children.ChildrenValues.FirstOrDefault(cid => c.SwitchParams.All(x => x.Id != cid));
                c.SwitchParams.Add(new SwitchParams { Id = defChild, OnSwitchMode = OnSwitchMode.PlayToEnd });
            }));
            addSpBtn.HorizontalAlignment = HorizontalAlignment.Left;
            addSpBtn.Margin = new Thickness(0, 4, 0, 2);
            spPanel.Children.Add(addSpBtn);
        }
        spExp.Content = spPanel;
        root.Children.Add(spExp);

        root.Children.Add(BuildChildrenCard(host, id, sc.Children.ChildrenValues, WwisePalette.SwitchBrush, ro));
        BuildNodeBaseParametersSections(root, host, id, sc.NodeBaseParameters, ro);
    }

    private static void BuildActorMixerInspector(StackPanel root, IWwiseInspectorHost host, ActorMixer am, bool ro)
    {
        root.Children.Add(BuildChildrenCard(host, am.Id, am.Children.ChildrenValues, WwisePalette.MixerBrush, ro));
        BuildNodeBaseParametersSections(root, host, am.Id, am.NodeBaseParameters, ro);
    }

    private static void BuildLayerContainerInspector(StackPanel root, IWwiseInspectorHost host, LayerContainer lc, bool ro)
    {
        uint id = lc.Id;
        uint bankVersion = GetBankVersion(host);
        void CommitLc(string desc, Action<LayerContainer> mutate) =>
            host.CommitEdit(desc, b => { if (WwiseBankOperations.FindItem(b, id, WwiseHircNamespace.AudioNode)?.Item is LayerContainer c) mutate(c); });

        var card = MakeSectionCard($"Blend / Layer Container ({lc.Layers.Count} layer(s))", WwisePalette.ContainerBrush, EFontAwesomeIcon.Solid_LayerGroup);
        var panel = (StackPanel)card.Child;
        panel.Children.Add(MakeCheckRow("Continuous Validation", lc.IsContinuousValidation, !ro, val =>
            CommitLc("Toggle IsContinuousValidation", c => c.IsContinuousValidation = val)));

        for (int li = 0; li < lc.Layers.Count; li++)
        {
            int layerIdx = li;
            var layer = lc.Layers[li];
            var lCard = MakeSubCard(out var lStack);

            var hdr = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            if (!ro)
            {
                var rm = SmallButton("✕", () => CommitLc($"Remove Layer {layer.Id}", c => { if (layerIdx < c.Layers.Count) c.Layers.RemoveAt(layerIdx); }));
                DockPanel.SetDock(rm, Dock.Right);
                hdr.Children.Add(rm);
            }
            hdr.Children.Add(new TextBlock
            {
                Text = $"Layer #{li + 1} (ID {layer.Id})",
                FontWeight = FontWeights.SemiBold,
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center
            });
            lStack.Children.Add(hdr);

            lStack.Children.Add(LabeledRow("Layer ID", MakeUIntBox(layer.Id, !ro, v =>
                CommitLc("Set Layer ID", c => { if (layerIdx < c.Layers.Count) c.Layers[layerIdx].Id = v; })), labelWidth: 88));
            lStack.Children.Add(LabeledRow("Crossfade RTPC", MakeUIntBox(layer.RtpcId, !ro, v =>
                CommitLc("Set Layer Crossfade RTPC", c => { if (layerIdx < c.Layers.Count) c.Layers[layerIdx].RtpcId = v; })), labelWidth: 88));

            var validTypes = GetValidRtpcTypes(bankVersion, layer.RtpcType.Value);
            lStack.Children.Add(LabeledRow("RTPC Type", MakeFilteredEnumCombo(validTypes, layer.RtpcType.Value, !ro, v =>
                CommitLc("Set Layer RTPC Type", c => { if (layerIdx < c.Layers.Count) c.Layers[layerIdx].RtpcType.Value = v; })), labelWidth: 88));

            // Layer RTPC curves
            var lRtpcExp = MakeExpander($"Layer RTPC Curves ({layer.Rtpc.Rtpcs.Count})", isExpanded: false);
            var lRtpcPanel = new StackPanel();
            BuildRtpcRows(lRtpcPanel, host, layer.Rtpc, ro,
                (desc, mutate) => CommitLc(desc, c => { if (layerIdx < c.Layers.Count) mutate(c.Layers[layerIdx].Rtpc); }),
                includeSectionHeader: false);
            lRtpcExp.Content = lRtpcPanel;
            lRtpcExp.Margin = new Thickness(0, 4, 0, 4);
            lStack.Children.Add(lRtpcExp);

            // Associated Children & Crossfade Curves
            var assocExp = MakeExpander($"Associated Children ({layer.AssociatedChildren.Count})", isExpanded: layer.AssociatedChildren.Count > 0);
            var assocPanel = new StackPanel();
            for (int ci = 0; ci < layer.AssociatedChildren.Count; ci++)
            {
                int childIdx = ci;
                var assoc = layer.AssociatedChildren[ci];
                var aCard = MakeSubCard(out var aStack);

                var aHdr = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
                if (!ro)
                {
                    var rmC = SmallButton("✕", () => CommitLc("Remove Associated Child", c =>
                    {
                        if (layerIdx < c.Layers.Count && childIdx < c.Layers[layerIdx].AssociatedChildren.Count)
                            c.Layers[layerIdx].AssociatedChildren.RemoveAt(childIdx);
                    }));
                    DockPanel.SetDock(rmC, Dock.Right);
                    aHdr.Children.Add(rmC);
                }
                aHdr.Children.Add(new TextBlock
                {
                    Text = $"Child: {host.NameResolver.FormatId(assoc.Id, WwiseHircNamespace.AudioNode)} ({assoc.Curves.Count} pts)",
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center
                });
                aStack.Children.Add(aHdr);

                uint assocId = assoc.Id;
                bool assocInBank = assocId != 0 && WwiseBankOperations.FindItem(host.DraftBank, assocId, WwiseHircNamespace.AudioNode) != null;
                aStack.Children.Add(LabeledRow("Child ID", MakeCompactIdPicker(
                    currentId: assocId,
                    pickerTitle: "Select Associated Child",
                    buildItems: () => lc.Children.ChildrenValues
                        .Select(cid => WwiseBankOperations.FindItem(host.DraftBank, cid, WwiseHircNamespace.AudioNode))
                        .Where(c => c != null)
                        .Select(c => MakePickerItemFromHirc(host, c, "Current Bank"))
                        .ToList(),
                    enabled: !ro,
                    onChange: newId => CommitLc("Set Associated Child ID", c =>
                    {
                        if (layerIdx < c.Layers.Count && childIdx < c.Layers[layerIdx].AssociatedChildren.Count)
                            c.Layers[layerIdx].AssociatedChildren[childIdx].Id = newId;
                    }),
                    onJump: assocInBank ? () => host.SelectHirc(new WwiseHircKey(assocId, WwiseHircNamespace.AudioNode)) : null), labelWidth: 74));

                BuildCurvePointsEditor(
                    aStack,
                    assoc.Curves,
                    ro,
                    (desc, mutatePts) => CommitLc(desc, c =>
                    {
                        if (layerIdx < c.Layers.Count && childIdx < c.Layers[layerIdx].AssociatedChildren.Count)
                            mutatePts(c.Layers[layerIdx].AssociatedChildren[childIdx].Curves);
                    }),
                    xTooltip: "RTPC Value (X)",
                    yTooltip: "Crossfade Gain (0..1)",
                    minPointsToKeep: 0);

                assocPanel.Children.Add(aCard);
            }
            if (!ro)
            {
                var addAssoc = SmallButton("+ Add Associated Child", () => CommitLc("Add Associated Child", c =>
                {
                    if (layerIdx < c.Layers.Count)
                    {
                        uint defChild = c.Children.ChildrenValues.FirstOrDefault(cid => c.Layers[layerIdx].AssociatedChildren.All(x => x.Id != cid));
                        c.Layers[layerIdx].AssociatedChildren.Add(new AssociatedChild
                        {
                            Id = defChild,
                            Curves =
                            [
                                new RtpcGraphItem { From = 0f, To = 1f, Interp = CurveInterpolation.Linear },
                                new RtpcGraphItem { From = 100f, To = 1f, Interp = CurveInterpolation.Linear }
                            ]
                        });
                    }
                }));
                addAssoc.HorizontalAlignment = HorizontalAlignment.Left;
                addAssoc.Margin = new Thickness(0, 4, 0, 2);
                assocPanel.Children.Add(addAssoc);
            }
            assocExp.Content = assocPanel;
            lStack.Children.Add(assocExp);

            panel.Children.Add(lCard);
        }

        if (!ro)
        {
            var addLayer = MakeActionButton("+ Add Layer", EFontAwesomeIcon.Solid_LayerGroup, true, () => CommitLc("Add Layer", c =>
            {
                c.Layers.Add(new Layer
                {
                    Id = WwiseBankFactory.GenerateUniqueId(host.DraftBank),
                    RtpcId = 0,
                    RtpcType = new RtpcType(RtpcType.RtpcTypeInner.GameParameter)
                });
            }));
            addLayer.HorizontalAlignment = HorizontalAlignment.Left;
            addLayer.Margin = new Thickness(0, 4, 0, 2);
            panel.Children.Add(addLayer);
        }

        root.Children.Add(card);
        root.Children.Add(BuildChildrenCard(host, id, lc.Children.ChildrenValues, WwisePalette.ContainerBrush, ro));
        BuildNodeBaseParametersSections(root, host, id, lc.NodeBaseParameters, ro);
    }

    private static Border BuildChildrenCard(IWwiseInspectorHost host, uint parentId, List<uint> childIds, Brush accent, bool ro)
    {
        var card = MakeSectionCard($"Children ({childIds.Count})", accent, EFontAwesomeIcon.Solid_Sitemap);
        var panel = (StackPanel)card.Child;

        foreach (uint cid in childIds)
        {
            uint childId = cid;
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            if (!ro)
            {
                var rm = SmallButton("✕", () => host.CommitEdit($"Detach child {childId}", b => WwiseBankOperations.SetDirectParent(b, childId, 0)));
                DockPanel.SetDock(rm, Dock.Right);
                row.Children.Add(rm);
            }
            if (WwiseBankOperations.FindItem(host.DraftBank, childId, WwiseHircNamespace.AudioNode) != null)
            {
                var jump = SmallButton("Go", () => host.SelectHirc(new WwiseHircKey(childId, WwiseHircNamespace.AudioNode)));
                DockPanel.SetDock(jump, Dock.Right);
                row.Children.Add(jump);
            }
            row.Children.Add(new TextBlock
            {
                Text = host.NameResolver.FormatId(childId, WwiseHircNamespace.AudioNode),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            panel.Children.Add(row);
        }

        AddChildPickerRow(panel, host, parentId, ro);
        return card;
    }

    private static void AddChildPickerRow(StackPanel panel, IWwiseInspectorHost host, uint parentId, bool ro)
    {
        if (ro) return;
        Button addBtn = null;
        addBtn = MakeActionButton("Attach Existing Child…", EFontAwesomeIcon.Solid_Plus, true, () =>
        {
            var parent = WwiseBankOperations.FindItem(host.DraftBank, parentId, WwiseHircNamespace.AudioNode)?.Item;
            var items = new List<WwisePickerItem>();
            foreach (var item in host.DraftBank.HIRC?.Items ?? [])
            {
                if (item.Item is not IHasNode || item.Item.Id == parentId || parent == null) continue;
                if (!WwiseBankOperations.CanParent(parent, item.Item)) continue;
                if (WwiseBankOperations.WouldCreateCycle(host.DraftBank, item.Item.Id, parentId)) continue;
                items.Add(MakePickerItemFromHirc(host, item, "Current Bank"));
            }
            var dlg = new WwiseObjectPickerDialog("Attach Existing Child to Container", 0, items,
                defaultCategory: "Current Bank", allowClearToZero: false, allowCustomId: false)
            {
                Owner = Window.GetWindow(addBtn)
            };
            if (dlg.ShowDialog() == true && dlg.SelectedId != 0)
                host.CommitEdit($"Attach {dlg.SelectedId} under {parentId}", b => WwiseBankOperations.SetDirectParent(b, dlg.SelectedId, parentId));
        });
        addBtn.Margin = new Thickness(0, 6, 0, 0);
        addBtn.HorizontalAlignment = HorizontalAlignment.Left;
        panel.Children.Add(addBtn);
    }

    #endregion

    #region Bus, Attenuation, State, FX Inspectors

    private static void BuildBusInspector(StackPanel root, IWwiseInspectorHost host, Bus bus, bool isAux, bool ro)
    {
        uint id = bus.Id;
        var busKey = new WwiseHircKey(id, WwiseHircNamespace.Bus);
        void CommitBus(string desc, Action<Bus> mutate) =>
            host.CommitEdit(desc, b => { if (WwiseBankOperations.FindItem(b, busKey)?.Item is Bus target) mutate(target); });

        var card = MakeSectionCard(isAux ? "Auxiliary Bus" : "Audio Bus", WwisePalette.BusBrush, EFontAwesomeIcon.Solid_BroadcastTower);
        var panel = (StackPanel)card.Child;

        bool parentBusInBank = bus.OverrideBusId != 0 && WwiseBankOperations.FindItem(host.DraftBank, bus.OverrideBusId, WwiseHircNamespace.Bus) != null;
        var extParentBusRefs = !parentBusInBank && bus.OverrideBusId != 0
            ? host.CrossBankIndex?.FindOtherBanks(bus.OverrideBusId, host.BankExport)
            : null;
        panel.Children.Add(MakeIdPickerRow(
            label: "Parent Bus",
            currentId: bus.OverrideBusId,
            resolvedSummary: DescribeHircOrBusId(host, bus.OverrideBusId, WwiseHircNamespace.Bus, zeroLabel: "(None / Master)"),
            pickerTitle: "Select Parent Bus (Bank Buses, Known Init Buses, or Custom ID)",
            buildItems: () => BuildBusPickerItems(host, excludeId: id),
            defaultCategory: null,
            enabled: !ro,
            onChange: newParent => CommitBus($"Set Parent Bus to {newParent}", b => b.OverrideBusId = newParent),
            onJump: parentBusInBank
                ? () => host.SelectHirc(new WwiseHircKey(bus.OverrideBusId, WwiseHircNamespace.Bus))
                : extParentBusRefs is { Count: > 0 }
                    ? () => host.OpenExternalHirc(extParentBusRefs[0].BankExport, bus.OverrideBusId)
                    : null));

        if (bus.OverrideBusId == 0)
        {
            bool devInBank = bus.IdDeviceShareset != 0 && WwiseBankOperations.FindItem(host.DraftBank, bus.IdDeviceShareset, WwiseHircNamespace.AudioDevice) != null;
            panel.Children.Add(MakeIdPickerRow(
                label: "Audio Device",
                currentId: bus.IdDeviceShareset,
                resolvedSummary: bus.IdDeviceShareset == 0
                    ? "(Default)"
                    : devInBank
                        ? $"AudioDevice {bus.IdDeviceShareset} (in this bank)"
                        : $"AudioDevice {host.NameResolver.FormatId(bus.IdDeviceShareset)}",
                pickerTitle: "Select Audio Device ShareSet (or Custom ID)",
                buildItems: () => BuildShareSetPickerItems(host, HircType.AudioDevice),
                defaultCategory: "Current Bank",
                enabled: !ro,
                onChange: v => CommitBus("Set DeviceShareset", b => b.IdDeviceShareset = v),
                onJump: devInBank ? () => host.SelectHirc(new WwiseHircKey(bus.IdDeviceShareset, WwiseHircNamespace.AudioDevice)) : null));
        }

        panel.Children.Add(LabeledRow("Max Instances", MakeUShortBox(bus.MaxNumInstance, !ro, v => CommitBus("Set Bus MaxNumInstance", b => b.MaxNumInstance = v))));
        panel.Children.Add(LabeledRow("Channel Config", MakeHexUIntBox(bus.ChannelConfig, !ro, v => CommitBus("Set Bus ChannelConfig", b => b.ChannelConfig = v))));
        panel.Children.Add(LabeledRow("Recovery (ms)", MakeUIntBox(bus.RecoveryTime, !ro, v => CommitBus("Set Bus RecoveryTime", b => b.RecoveryTime = v))));
        panel.Children.Add(LabeledRow("Max Duck (dB)", MakeFloatBox(bus.MaxDuckVolume, !ro, v => CommitBus("Set MaxDuckVolume", b => b.MaxDuckVolume = v))));
        panel.Children.Add(MakeCheckRow("Override Attachment Params", bus.OverrideAttachmentParams, !ro, v =>
            CommitBus("Toggle Bus OverrideAttachmentParams", b => b.OverrideAttachmentParams = v)));

        panel.Children.Add(SectionSubHeader("Voice & HDR Flags"));
        panel.Children.Add(MakeCheckRow("Kill Newest (unchecked = Kill Oldest)", bus.AdvFlags.HasFlag(BusAdvFlags.KillNewest), !ro, v =>
            CommitBus("Toggle Bus KillNewest", b => b.AdvFlags = SetFlag(b.AdvFlags, BusAdvFlags.KillNewest, v))));
        panel.Children.Add(MakeCheckRow("Use Virtual Voice Behavior", bus.AdvFlags.HasFlag(BusAdvFlags.UseVirtualBehavior), !ro, v =>
            CommitBus("Toggle Bus UseVirtualBehavior", b => b.AdvFlags = SetFlag(b.AdvFlags, BusAdvFlags.UseVirtualBehavior, v))));
        panel.Children.Add(MakeCheckRow("Ignore Parent Max Instances", bus.AdvFlags.HasFlag(BusAdvFlags.IgnoreParentMaxNumInst), !ro, v =>
            CommitBus("Toggle Bus IgnoreParentMaxNumInst", b => b.AdvFlags = SetFlag(b.AdvFlags, BusAdvFlags.IgnoreParentMaxNumInst, v))));
        panel.Children.Add(MakeCheckRow("Is Background Music", bus.AdvFlags.HasFlag(BusAdvFlags.IsBackgroundMusic), !ro, v =>
            CommitBus("Toggle Bus IsBackgroundMusic", b => b.AdvFlags = SetFlag(b.AdvFlags, BusAdvFlags.IsBackgroundMusic, v))));
        panel.Children.Add(MakeCheckRow("Enable HDR", bus.HdrFlags.HasFlag(BusHdrFlags.EnableHdr), !ro, v =>
            CommitBus("Toggle Bus EnableHDR", b => b.HdrFlags = SetFlag(b.HdrFlags, BusHdrFlags.EnableHdr, v))));
        panel.Children.Add(MakeCheckRow("HDR Release Mode Exponential", bus.HdrFlags.HasFlag(BusHdrFlags.HdrReleaseModeExponential), !ro, v =>
            CommitBus("Toggle Bus HdrReleaseModeExponential", b => b.HdrFlags = SetFlag(b.HdrFlags, BusHdrFlags.HdrReleaseModeExponential, v))));

        // Bus Properties
        panel.Children.Add(SectionSubHeader($"Bus Properties ({bus.PropBundle.ParameterIds.Count})"));
        for (int i = 0; i < bus.PropBundle.ParameterIds.Count && i < bus.PropBundle.ParameterValues.Count; i++)
        {
            int pi = i;
            var propId = bus.PropBundle.ParameterIds[i].PropValue;
            var val = bus.PropBundle.ParameterValues[i];
            var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(125) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(FieldLabel(propId.ToString()));

            FrameworkElement editor;
            if (propId is PropId.AttenuationID or PropId.AttachedPluginFXID)
            {
                bool isAtt = propId == PropId.AttenuationID;
                uint curRefId = val.RawUInt;
                WwiseHircKey? refKey = isAtt
                    ? (curRefId != 0 && WwiseBankOperations.FindItem(host.DraftBank, curRefId, WwiseHircNamespace.Attenuation) != null
                        ? new WwiseHircKey(curRefId, WwiseHircNamespace.Attenuation) : null)
                    : ResolveFxKeyInBank(host.DraftBank, curRefId, preferShareSet: true);
                editor = MakeCompactIdPicker(
                    currentId: curRefId,
                    pickerTitle: isAtt ? "Select Attenuation ShareSet" : "Select Attached FX Plugin",
                    buildItems: () => BuildShareSetPickerItems(host, isAtt ? HircType.Attenuation : HircType.FxShareSet),
                    enabled: !ro,
                    onChange: newId => CommitBus($"Set Bus {propId}", b => b.PropBundle.ParameterValues[pi] = InitialParamsV62.ParameterValue.FromRawUInt(newId)),
                    onJump: refKey.HasValue ? () => host.SelectHirc(refKey.Value) : null);
            }
            else if (IsIntProp(propId))
            {
                editor = MakeIntBox(val.RawInt, !ro, v => CommitBus($"Set Bus {propId}", b => b.PropBundle.ParameterValues[pi] = InitialParamsV62.ParameterValue.FromRawInt(v)));
            }
            else
            {
                editor = MakeFloatBox(val.RawFloat, !ro, v => CommitBus($"Set Bus {propId}", b => b.PropBundle.ParameterValues[pi] = InitialParamsV62.ParameterValue.FromRawFloat(v)));
            }
            Grid.SetColumn(editor, 1);
            row.Children.Add(editor);
            if (!ro)
            {
                var rm = SmallButton("✕", () => CommitBus($"Remove Bus {propId}", b =>
                {
                    b.PropBundle.ParameterIds.RemoveAt(pi);
                    b.PropBundle.ParameterValues.RemoveAt(pi);
                }));
                Grid.SetColumn(rm, 2);
                row.Children.Add(rm);
            }
            panel.Children.Add(row);
        }

        if (!ro)
        {
            var addGrid = new Grid { Margin = new Thickness(0, 6, 0, 0) };
            addGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            addGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            PropId[] busQuickProps = [PropId.BusVolume, PropId.Volume, PropId.Pitch, PropId.LPF, PropId.HPF, PropId.MakeUpGain, PropId.OutputBusVolume];
            var propCombo = new ComboBox { ItemsSource = busQuickProps.Concat(Enum.GetValues<PropId>().Except(busQuickProps)).ToList(), SelectedIndex = 0 };
            addGrid.Children.Add(propCombo);
            var addBtn = SmallButton("+ Add Prop", () =>
            {
                if (propCombo.SelectedItem is not PropId selectedProp) return;
                CommitBus($"Add Bus {selectedProp}", b =>
                {
                    if (b.PropBundle.ParameterIds.Any(x => x.PropValue == selectedProp)) return;
                    var defVal = IsIntProp(selectedProp)
                        ? InitialParamsV62.ParameterValue.FromRawInt(0)
                        : InitialParamsV62.ParameterValue.FromRawFloat(0f);
                    b.PropBundle.AddParameter(selectedProp, defVal);
                });
            });
            Grid.SetColumn(addBtn, 1);
            addGrid.Children.Add(addBtn);
            panel.Children.Add(addGrid);
        }

        root.Children.Add(card);

        // Auto-Ducking Targets (always shown so targets can be added, edited, or removed)
        var duckExp = MakeExpander($"Auto-Ducking Targets ({bus.Ducks.Count})", isExpanded: bus.Ducks.Count > 0);
        var duckPanel = new StackPanel();
        if (bus.Ducks.Count == 0)
        {
            duckPanel.Children.Add(MutedText("No auto-ducking targets on this Bus."));
        }
        else
        {
            PropId[] duckProps = [PropId.Volume, PropId.BusVolume, PropId.LPF, PropId.HPF];
            var allDuckProps = duckProps.Concat(Enum.GetValues<PropId>().Except(duckProps)).ToArray();
            for (int i = 0; i < bus.Ducks.Count; i++)
            {
                int di = i;
                var duck = bus.Ducks[i];
                bool duckInBank = duck.BusId != 0 && WwiseBankOperations.FindItem(host.DraftBank, duck.BusId, WwiseHircNamespace.Bus) != null;

                var dCard = MakeSubCard(out var dStack);
                var hdr = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
                if (!ro)
                {
                    var rm = SmallButton("✕", () => CommitBus("Remove Duck Target", b => { if (di < b.Ducks.Count) b.Ducks.RemoveAt(di); }));
                    DockPanel.SetDock(rm, Dock.Right);
                    hdr.Children.Add(rm);
                }
                hdr.Children.Add(new TextBlock
                {
                    Text = $"Duck #{i + 1}: {host.NameResolver.FormatId(duck.BusId)}",
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                dStack.Children.Add(hdr);

                uint duckBusId = duck.BusId;
                dStack.Children.Add(LabeledRow("Target Bus", MakeCompactIdPicker(
                    currentId: duckBusId,
                    pickerTitle: "Select Auto-Ducking Target Bus",
                    buildItems: () => BuildBusPickerItems(host, excludeId: id),
                    enabled: !ro,
                    onChange: newBusId => CommitBus("Set Duck Target Bus", b => { if (di < b.Ducks.Count) b.Ducks[di].BusId = newBusId; }),
                    onJump: duckInBank ? () => host.SelectHirc(new WwiseHircKey(duckBusId, WwiseHircNamespace.Bus)) : null), labelWidth: 86));

                dStack.Children.Add(LabeledRow("Duck Vol (dB)", MakeFloatBox(duck.DuckVolume, !ro, v =>
                    CommitBus("Edit Duck Volume", b => { if (di < b.Ducks.Count) b.Ducks[di].DuckVolume = v; })), labelWidth: 86));
                dStack.Children.Add(LabeledRow("Fade Out (ms)", MakeUIntBox(duck.FadeOutTime, !ro, v =>
                    CommitBus("Edit Duck FadeOut", b => { if (di < b.Ducks.Count) b.Ducks[di].FadeOutTime = v; })), labelWidth: 86));
                dStack.Children.Add(LabeledRow("Fade In (ms)", MakeUIntBox(duck.FadeInTime, !ro, v =>
                    CommitBus("Edit Duck FadeIn", b => { if (di < b.Ducks.Count) b.Ducks[di].FadeInTime = v; })), labelWidth: 86));

                var curCurve = Enum.IsDefined(typeof(CurveInterpolation), (uint)duck.FadeCurve)
                    ? (CurveInterpolation)duck.FadeCurve
                    : CurveInterpolation.Linear;
                dStack.Children.Add(LabeledRow("Fade Curve", MakeEnumCombo(curCurve, !ro, v =>
                    CommitBus("Set Duck FadeCurve", b => { if (di < b.Ducks.Count) b.Ducks[di].FadeCurve = (byte)v; })), labelWidth: 86));

                var curTargetProp = duck.TargetProp?.PropValue ?? PropId.Volume;
                dStack.Children.Add(LabeledRow("Target Prop", MakeFilteredEnumCombo(allDuckProps, curTargetProp, !ro, v =>
                    CommitBus("Set Duck TargetProp", b => { if (di < b.Ducks.Count) b.Ducks[di].TargetProp.PropValue = v; })), labelWidth: 86));

                duckPanel.Children.Add(dCard);
            }
        }
        if (!ro)
        {
            var addDuckBtn = MakeActionButton("+ Add Duck Target", EFontAwesomeIcon.Solid_VolumeDown, true, () =>
            {
                CommitBus("Add Duck Target", b => b.Ducks.Add(new DuckInfo
                {
                    BusId = 0,
                    DuckVolume = -6f,
                    FadeOutTime = 200,
                    FadeInTime = 500,
                    FadeCurve = (byte)CurveInterpolation.Linear,
                    TargetProp = new SmartPropId { PropValue = PropId.Volume }
                }));
            });
            addDuckBtn.HorizontalAlignment = HorizontalAlignment.Left;
            addDuckBtn.Margin = new Thickness(0, 4, 0, 2);
            duckPanel.Children.Add(addDuckBtn);
        }
        duckExp.Content = duckPanel;
        root.Children.Add(duckExp);

        // Bus Positioning
        if (bus.PositioningChunk != null)
        {
            root.Children.Add(BuildPositioningSection(bus.PositioningChunk, ro,
                (desc, mutate) => CommitBus(desc, b => mutate(b.PositioningChunk))));
        }

        // Bus Aux Sends (always accessible in an expander)
        if (bus.AuxParams != null)
        {
            bool hasAnyAux = bus.AuxParams.HasAux || bus.AuxParams.OverrideUserAuxSends ||
                             bus.AuxParams.OverrideReflectionsAuxBus || bus.AuxParams.Unk1 || bus.AuxParams.Unk2;
            var auxExp = MakeExpander("Aux Sends", isExpanded: hasAnyAux);
            var auxPanel = new StackPanel();
            BuildAuxParamsRows(auxPanel, host, bus.AuxParams, excludeBusId: id, ro,
                (desc, mutate) => CommitBus(desc, b => mutate(b.AuxParams)));
            auxExp.Content = auxPanel;
            root.Children.Add(auxExp);
        }

        // Bus Insert Effects (FxParams)
        int fxCount = (bus.FxParams?.FxChunks?.Count ?? 0) + (bus.FxParams?.FxId0 is > 0 ? 1 : 0);
        var fxExp = MakeExpander($"Insert Effects ({fxCount})", isExpanded: fxCount > 0);
        var fxPanel = new StackPanel();
        if (bus.FxParams != null)
        {
            if (bus.FxParams.FxChunks.Count == 0 && bus.FxParams.FxId0 == 0)
                fxPanel.Children.Add(MutedText("No insert effects attached to this Bus."));

            BuildFxChunksEditor(
                fxPanel,
                host,
                bus.FxParams.FxChunks,
                bus.FxParams.BitsFxBypass,
                ro,
                (desc, mutate) => CommitBus(desc, b => mutate(b.FxParams.FxChunks)),
                mask => CommitBus("Toggle Bus FX Bypass", b => b.FxParams.BitsFxBypass = mask));

            // Optional Bus FX0 (single-slot metadata / auxiliary FX)
            var fx0Key = ResolveFxKeyInBank(host.DraftBank, bus.FxParams.FxId0, bus.FxParams.IsShareSet0);
            fxPanel.Children.Add(SectionSubHeader("Bus FX0 (Attachment / Primary FX)"));
            fxPanel.Children.Add(MakeIdPickerRow(
                label: "FX0 ID",
                currentId: bus.FxParams.FxId0,
                resolvedSummary: bus.FxParams.FxId0 == 0
                    ? "(None / 0)"
                    : fx0Key.HasValue
                        ? $"{fx0Key.Value.Namespace} {bus.FxParams.FxId0} (in this bank)"
                        : $"FX {bus.FxParams.FxId0}",
                pickerTitle: "Select Bus FX0",
                buildItems: () => BuildShareSetPickerItems(host, bus.FxParams.IsShareSet0 ? HircType.FxShareSet : HircType.FxCustom),
                defaultCategory: "Current Bank",
                enabled: !ro,
                onChange: newId => CommitBus("Set Bus FX0", b => b.FxParams.FxId0 = newId),
                onJump: fx0Key.HasValue ? () => host.SelectHirc(fx0Key.Value) : null));
            fxPanel.Children.Add(MakeCheckRow("FX0 Is ShareSet", bus.FxParams.IsShareSet0, !ro, v =>
                CommitBus("Toggle Bus FX0 IsShareSet", b => b.FxParams.IsShareSet0 = v)));
        }
        fxExp.Content = fxPanel;
        root.Children.Add(fxExp);

        // Bus States (StateChunk)
        int busStateCount = bus.StateChunk?.GroupChunks?.Sum(g => g.StateGroup?.States?.Count ?? 0) ?? 0;
        var statesExp = MakeExpander($"States ({bus.StateChunk?.GroupChunks?.Count ?? 0} group(s), {busStateCount} state(s))",
            isExpanded: (bus.StateChunk?.GroupChunks?.Count ?? 0) > 0 || (bus.StateChunk?.PropertyInfo?.Count ?? 0) > 0);
        var statesPanel = new StackPanel();
        BuildStateChunkRows(statesPanel, host, bus.StateChunk, ro, (desc, mutate) => CommitBus(desc, b => mutate(b.StateChunk)), includeSectionHeader: false);
        statesExp.Content = statesPanel;
        root.Children.Add(statesExp);

        // Bus RTPCs (always editable and addable!)
        int busRtpcCount = bus.Rtpc?.Rtpcs?.Count ?? 0;
        var rtpcExp = MakeExpander($"RTPC Curves ({busRtpcCount})", isExpanded: busRtpcCount > 0);
        var rtpcPanel = new StackPanel();
        BuildRtpcRows(rtpcPanel, host, bus.Rtpc, ro, (desc, mutate) => CommitBus(desc, b => mutate(b.Rtpc)), includeSectionHeader: false);
        rtpcExp.Content = rtpcPanel;
        root.Children.Add(rtpcExp);
    }

    private static void BuildAttenuationInspector(StackPanel root, IWwiseInspectorHost host, Attenuation att, bool ro)
    {
        uint id = att.Id;
        var attKey = new WwiseHircKey(id, WwiseHircNamespace.Attenuation);
        uint bankVersion = GetBankVersion(host);
        void CommitAtt(string desc, Action<Attenuation> mutate) =>
            host.CommitEdit(desc, b => { if (WwiseBankOperations.FindItem(b, attKey)?.Item is Attenuation a) mutate(a); });

        var card = MakeSectionCard("Attenuation & Cone", WwisePalette.ShareSetBrush, EFontAwesomeIcon.Solid_Bullseye);
        var panel = (StackPanel)card.Child;

        panel.Children.Add(MakeCheckRow("Cone Attenuation Enabled", att.IsConeEnabled, !ro, v => CommitAtt("Toggle Cone Attenuation", a => a.IsConeEnabled = v)));
        if (att.IsConeEnabled)
        {
            panel.Children.Add(LabeledRow("Inside Degrees", MakeFloatBox(att.ConeParams.InsideDegrees, !ro, v => CommitAtt("Set Cone InsideDegrees", a => a.ConeParams.InsideDegrees = v))));
            panel.Children.Add(LabeledRow("Outside Degrees", MakeFloatBox(att.ConeParams.OutsideDegrees, !ro, v => CommitAtt("Set Cone OutsideDegrees", a => a.ConeParams.OutsideDegrees = v))));
            panel.Children.Add(LabeledRow("Outside Volume", MakeFloatBox(att.ConeParams.OutsideVolume, !ro, v => CommitAtt("Set Cone OutsideVolume", a => a.ConeParams.OutsideVolume = v))));
            panel.Children.Add(LabeledRow("Low Pass", MakeFloatBox(att.ConeParams.LowPass, !ro, v => CommitAtt("Set Cone LowPass", a => a.ConeParams.LowPass = v))));
            panel.Children.Add(LabeledRow("High Pass", MakeFloatBox(att.ConeParams.HighPass, !ro, v => CommitAtt("Set Cone HighPass", a => a.ConeParams.HighPass = v))));
        }

        // Curve-to-Parameter Routing Map (CurveToUse)
        int slotCount = CurveToUse.GetCurveCount(bankVersion);
        string[] slotNames =
        [
            "Output Volume (Dry)", "Aux Send (Game)", "Aux Send (User)",
            "Low-Pass Filter", "High-Pass Filter", "Spread", "Focus"
        ];
        var mapExp = MakeExpander($"Curve Routing Map ({slotCount} slots)", isExpanded: false);
        var mapPanel = new StackPanel();
        mapPanel.Children.Add(MutedText("Maps each attenuation property to a curve index (0..N-1), -1 = None, or -2 = Use Output Volume curve."));
        for (int si = 0; si < slotCount && si < att.CurveToUse.CurveMap.Length; si++)
        {
            int slotIdx = si;
            string slotLabel = si < slotNames.Length ? slotNames[si] : $"Slot {si}";
            mapPanel.Children.Add(LabeledRow(slotLabel, MakeSByteBox(att.CurveToUse.CurveMap[si], !ro, v =>
                CommitAtt($"Set Attenuation {slotLabel} Curve", a => a.CurveToUse.CurveMap[slotIdx] = v)), labelWidth: 130));
        }
        mapExp.Content = mapPanel;
        mapExp.Margin = new Thickness(0, 6, 0, 6);
        panel.Children.Add(mapExp);

        // Distance Curves
        panel.Children.Add(SectionSubHeader($"Distance Curves ({att.Curves.Count})"));
        for (int ci = 0; ci < att.Curves.Count; ci++)
        {
            int curveIdx = ci;
            var curve = att.Curves[ci];
            var cCard = MakeSubCard(out var cStack);

            var hdr = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            if (!ro)
            {
                var rm = SmallButton("✕", () => CommitAtt($"Remove Distance Curve #{curveIdx}", a =>
                {
                    if (curveIdx >= a.Curves.Count) return;
                    a.Curves.RemoveAt(curveIdx);
                    var map = a.CurveToUse?.CurveMap;
                    if (map != null)
                    {
                        for (int s = 0; s < map.Length; s++)
                        {
                            if (map[s] == curveIdx) map[s] = -1;
                            else if (map[s] > curveIdx) map[s]--;
                        }
                    }
                }));
                DockPanel.SetDock(rm, Dock.Right);
                hdr.Children.Add(rm);
            }
            hdr.Children.Add(new TextBlock
            {
                Text = $"Distance Curve #{ci} ({curve.Graph.Count} points)",
                FontWeight = FontWeights.SemiBold,
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center
            });
            cStack.Children.Add(hdr);

            var validScalings = GetValidCurveScalings(bankVersion, curve.Scaling.Value);
            cStack.Children.Add(LabeledRow("Scaling", MakeFilteredEnumCombo(validScalings, curve.Scaling.Value, !ro, v =>
                CommitAtt($"Set Curve #{curveIdx} Scaling", a => { if (curveIdx < a.Curves.Count) a.Curves[curveIdx].Scaling.Value = v; })), labelWidth: 74));

            BuildCurvePointsEditor(
                cStack,
                curve.Graph,
                ro,
                (desc, mutatePts) => CommitAtt(desc, a => { if (curveIdx < a.Curves.Count) mutatePts(a.Curves[curveIdx].Graph); }),
                xTooltip: "Distance (X)",
                yTooltip: "Value / dB (Y)",
                minPointsToKeep: 1);

            panel.Children.Add(cCard);
        }

        if (!ro)
        {
            var addCurveBtn = MakeActionButton("+ Add Distance Curve", EFontAwesomeIcon.Solid_Plus, true, () =>
            {
                CommitAtt("Add Distance Curve", a => a.Curves.Add(new RtpcConversionTable
                {
                    Scaling = new CurveScaling { Value = CurveScaling.CurveScalingInner.dB_96_3 },
                    Graph =
                    [
                        new RtpcGraphItem { From = 0f, To = 0f, Interp = CurveInterpolation.Linear },
                        new RtpcGraphItem { From = 100f, To = -200f, Interp = CurveInterpolation.Linear }
                    ]
                }));
            });
            addCurveBtn.HorizontalAlignment = HorizontalAlignment.Left;
            addCurveBtn.Margin = new Thickness(0, 4, 0, 2);
            panel.Children.Add(addCurveBtn);
        }

        root.Children.Add(card);

        // Attenuation RTPC Curves (att.Rtcp)
        int attRtpcCount = att.Rtcp?.Rtpcs?.Count ?? 0;
        var rtpcExp = MakeExpander($"RTPC Curves ({attRtpcCount})", isExpanded: attRtpcCount > 0);
        var rtpcPanel = new StackPanel();
        BuildRtpcRows(rtpcPanel, host, att.Rtcp, ro, (desc, mutate) => CommitAtt(desc, a => mutate(a.Rtcp)), includeSectionHeader: false);
        rtpcExp.Content = rtpcPanel;
        root.Children.Add(rtpcExp);
    }

    private static Border BuildCurvePreview(List<RtpcGraphItem> points)
    {
        const double width = 290;
        const double height = 74;
        var canvas = new Canvas { Width = width, Height = height, ClipToBounds = true };

        if (points.Count >= 2)
        {
            float minX = points.Min(p => p.From);
            float maxX = points.Max(p => p.From);
            float minY = points.Min(p => p.To);
            float maxY = points.Max(p => p.To);
            if (Math.Abs(maxX - minX) < 0.001f) maxX = minX + 1f;
            if (Math.Abs(maxY - minY) < 0.001f) { minY -= 1f; maxY += 1f; }

            var poly = new Polyline
            {
                Stroke = WwisePalette.SoundBrush,
                StrokeThickness = 2
            };

            RtpcGraphItem prev = null;
            Point prevPos = default;
            foreach (var p in points.OrderBy(pt => pt.From))
            {
                var pos = new Point(
                    8 + (p.From - minX) / (maxX - minX) * (width - 16),
                    (height - 8) - (p.To - minY) / (maxY - minY) * (height - 16));

                // A point's Interp shapes the segment that starts at it.
                if (prev != null && prev.Interp != CurveInterpolation.Linear)
                {
                    int steps = prev.Interp == CurveInterpolation.Constant ? 1 : Math.Max(1, (int)Math.Ceiling((pos.X - prevPos.X) / 2));
                    for (int i = 1; i <= steps; i++)
                    {
                        double t = (double)i / steps;
                        poly.Points.Add(new Point(
                            prevPos.X + (pos.X - prevPos.X) * t,
                            prevPos.Y + (pos.Y - prevPos.Y) * EvaluateCurveShape(prev.Interp, t)));
                    }
                }
                poly.Points.Add(pos);
                prev = p;
                prevPos = pos;

                var dot = new Ellipse { Width = 6, Height = 6, Fill = WwisePalette.ActionBrush };
                Canvas.SetLeft(dot, pos.X - 3);
                Canvas.SetTop(dot, pos.Y - 3);
                canvas.Children.Add(dot);
            }
            canvas.Children.Insert(0, poly);
        }

        return new Border
        {
            Background = Res("EditorInput"),
            BorderBrush = Res("EditorBorder"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(2),
            Margin = new Thickness(0, 2, 0, 6),
            Child = canvas
        };
    }

    /// <summary>
    /// How far a curve segment has moved from its start value to its end value (0..1) at fraction <paramref name="t"/>
    /// of its length. Matches Wwise's graph evaluation (LE3 RVA 0xC86F30), which uses polynomial approximations of the sines.
    /// </summary>
    internal static double EvaluateCurveShape(CurveInterpolation interp, double t) => interp switch
    {
        CurveInterpolation.Log3 => 1 - Math.Pow(1 - t, 3),
        CurveInterpolation.Sine => Math.Sin(t * Math.PI / 2),
        CurveInterpolation.Log1 => t * (3 - t) / 2,
        CurveInterpolation.InvSCurve => t <= 0.5 ? Math.Sin(t * Math.PI) / 2 : 1 - Math.Sin(t * Math.PI) / 2,
        CurveInterpolation.SCurve => (1 - Math.Cos(t * Math.PI)) / 2,
        CurveInterpolation.Exp1 => t * (t + 1) / 2,
        CurveInterpolation.SineRecip => 1 - Math.Cos(t * Math.PI / 2),
        CurveInterpolation.Exp3 => t * t * t,
        CurveInterpolation.Constant => 0, // holds the start value until the next point
        _ => t
    };

    private static void BuildStateInspector(StackPanel root, IWwiseInspectorHost host, State state, bool ro)
    {
        uint id = state.Id;
        var stateKey = new WwiseHircKey(id, WwiseHircNamespace.State);
        uint bankVersion = GetBankVersion(host);
        void CommitState(string desc, Action<State> mutate) =>
            host.CommitEdit(desc, b => { if (WwiseBankOperations.FindItem(b, stateKey)?.Item is State s) mutate(s); });

        var card = MakeSectionCard($"State Properties ({state.Prop.PropIds.Count})", WwisePalette.ShareSetBrush, EFontAwesomeIcon.Solid_ToggleOn);
        var panel = (StackPanel)card.Child;

        if (state.Prop.PropIds.Count == 0)
        {
            panel.Children.Add(MutedText("No property offsets defined on this State."));
        }
        else
        {
            for (int i = 0; i < state.Prop.PropIds.Count && i < state.Prop.PropValues.Count; i++)
            {
                int idx = i;
                var curParam = state.Prop.PropIds[i].ParamId ?? ParameterId.RtpcParameterId.Volume;
                var validParams = GetValidRtpcParamIds(bankVersion, curParam);

                var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(135) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var pidCombo = MakeFilteredEnumCombo(validParams, curParam, !ro, newPid => CommitState($"Change State Param to {newPid}", s =>
                {
                    if (idx < s.Prop.PropIds.Count)
                    {
                        if (newPid == ParameterId.RtpcParameterId.UnknownCustom1)
                            s.Prop.PropIds[idx].CustomValue = s.Prop.PropIds[idx].CustomValue ?? 0;
                        else
                            s.Prop.PropIds[idx].ParamId = newPid;
                    }
                }));
                pidCombo.Margin = new Thickness(0, 0, 4, 0);
                row.Children.Add(pidCombo);

                var valBox = MakeFloatBox(state.Prop.PropValues[i], !ro, v => CommitState($"Set State {curParam}", s =>
                {
                    if (idx < s.Prop.PropValues.Count) s.Prop.PropValues[idx] = v;
                }));
                Grid.SetColumn(valBox, 1);
                row.Children.Add(valBox);

                if (!ro)
                {
                    var rm = SmallButton("✕", () => CommitState($"Remove State {curParam}", s =>
                    {
                        if (idx < s.Prop.PropIds.Count) s.Prop.PropIds.RemoveAt(idx);
                        if (idx < s.Prop.PropValues.Count) s.Prop.PropValues.RemoveAt(idx);
                    }));
                    Grid.SetColumn(rm, 2);
                    row.Children.Add(rm);
                }
                panel.Children.Add(row);

                if (curParam == ParameterId.RtpcParameterId.UnknownCustom1)
                {
                    panel.Children.Add(LabeledRow("  Custom #", MakeByteBox(state.Prop.PropIds[i].CustomValue ?? 0, !ro, v =>
                        CommitState("Set State Custom Param #", s => { if (idx < s.Prop.PropIds.Count) s.Prop.PropIds[idx].CustomValue = v; })), labelWidth: 135));
                }
            }
        }

        if (!ro)
        {
            var addGrid = new Grid { Margin = new Thickness(0, 6, 0, 0) };
            addGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            addGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var validAddParams = GetValidRtpcParamIds(bankVersion).Where(p => p != ParameterId.RtpcParameterId.UnknownCustom1).ToArray();
            var combo = new ComboBox { ItemsSource = validAddParams, SelectedIndex = 0 };
            addGrid.Children.Add(combo);
            var addBtn = SmallButton("+ Prop", () =>
            {
                if (combo.SelectedItem is ParameterId.RtpcParameterId pid)
                    CommitState($"Add State {pid}", s =>
                    {
                        s.Prop.PropIds.Add(new StateParameterId { ParamId = pid });
                        s.Prop.PropValues.Add(0f);
                    });
            });
            Grid.SetColumn(addBtn, 1);
            addGrid.Children.Add(addBtn);
            panel.Children.Add(addGrid);
        }

        root.Children.Add(card);
    }

    private static void BuildFxInspector(StackPanel root, IWwiseInspectorHost host, FxBase fx, bool ro)
    {
        uint id = fx.Id;
        var fxKey = new WwiseHircKey(id, WwiseBankOperations.GetHircNamespace(fx.HircType));
        uint bankVersion = GetBankVersion(host);
        void CommitFx(string desc, Action<FxBase> mutate) =>
            host.CommitEdit(desc, b => { if (WwiseBankOperations.FindItem(b, fxKey)?.Item is FxBase f) mutate(f); });

        var card = MakeSectionCard(fx.HircType.ToString(), WwisePalette.FxBrush, EFontAwesomeIcon.Solid_Magic);
        var panel = (StackPanel)card.Child;

        panel.Children.Add(LabeledRow("Plugin", MakePluginIdPicker(fx.Plugin.PluginId, PluginParamRegistry.KnownEffectPlugins, host.BankExport?.Game ?? MEGame.Unknown, !ro, v =>
            CommitFx($"Change FX Plugin to {PluginParamRegistry.GetKnownPluginName(v) ?? $"0x{v:X8}"}", f =>
            {
                f.Plugin.PluginId = v;
                f.PluginParameters ??= new PluginParameters();
                var def = PluginParamRegistry.CreateDefault(v);
                if (def != null)
                {
                    f.PluginParameters.PluginParams = def;
                    f.PluginParameters.ParamSize = (uint)f.PluginParameters.GetRawBytes(bankVersion).Length;
                }
                else
                {
                    f.PluginParameters.PluginParams = new EmptyPluginParams();
                    f.PluginParameters.ParamSize = 0;
                }
            }))));
        string typeName = fx.Plugin.PluginType switch
        {
            1 => "Codec",
            2 => "Source",
            3 => "Effect",
            4 => "Motion Device",
            5 => "Motion Source",
            6 => "Mixer",
            7 => "Sink",
            _ => fx.Plugin.PluginType.ToString()
        };
        panel.Children.Add(KeyValueRow("Plugin Info", $"0x{fx.Plugin.PluginId:X8} · Company {fx.Plugin.CompanyId} · {typeName}"));

        // Typed Plugin Parameters editor (with raw hex fallback for third-party/unknown plugins)
        panel.Children.Add(BuildPluginParamsEditor(host, "Plugin Parameters", fx.Plugin.PluginId, fx.PluginParameters, ro,
            (desc, mutate) => CommitFx(desc, f => mutate(f.PluginParameters))));

        root.Children.Add(card);

        // FX Media Map (always editable & addable)
        var mediaExp = MakeExpander($"FX Media Map ({fx.Media.Count})", isExpanded: fx.Media.Count > 0);
        var mediaPanel = new StackPanel();
        if (fx.Media.Count == 0)
        {
            mediaPanel.Children.Add(MutedText("No media map entries on this FX plugin."));
        }
        else
        {
            for (int i = 0; i < fx.Media.Count; i++)
            {
                int mi = i;
                var m = fx.Media[i];
                var mCard = MakeSubCard(out var mStack);
                var hdr = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
                if (!ro)
                {
                    var rm = SmallButton("✕", () => CommitFx("Remove FX Media Item", f => { if (mi < f.Media.Count) f.Media.RemoveAt(mi); }));
                    DockPanel.SetDock(rm, Dock.Right);
                    hdr.Children.Add(rm);
                }
                if (m.SourceId != 0 && host.DraftBank.EmbeddedFiles.Any(f => f.Id == m.SourceId))
                {
                    uint msid = m.SourceId;
                    var playBtn = SmallButton("Play", () => host.PlayMediaSource(msid, $"FX Media 0x{msid:X8}"));
                    DockPanel.SetDock(playBtn, Dock.Right);
                    hdr.Children.Add(playBtn);
                }
                hdr.Children.Add(new TextBlock
                {
                    Text = $"Media #{i}: Index {m.Index} → 0x{m.SourceId:X8}",
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center
                });
                mStack.Children.Add(hdr);

                mStack.Children.Add(LabeledRow("Index", MakeByteBox(m.Index, !ro, v =>
                    CommitFx("Set FX Media Index", f => { if (mi < f.Media.Count) f.Media[mi].Index = v; })), labelWidth: 72));
                mStack.Children.Add(LabeledRow("Source ID", MakeCompactIdPicker(
                    currentId: m.SourceId,
                    pickerTitle: "Select FX Media Source ID",
                    buildItems: () => BuildSourceIdPickerItems(host),
                    enabled: !ro,
                    onChange: newId => CommitFx("Set FX Media SourceId", f => { if (mi < f.Media.Count) f.Media[mi].SourceId = newId; }),
                    onJump: null), labelWidth: 72));

                mediaPanel.Children.Add(mCard);
            }
        }
        if (!ro)
        {
            var addMediaBtn = SmallButton("+ Add Media Map Item", () => CommitFx("Add FX Media Item", f =>
            {
                byte nextIdx = (byte)(f.Media.Count > 0 ? f.Media.Max(x => x.Index) + 1 : 0);
                f.Media.Add(new MediaMapItem { Index = nextIdx, SourceId = 0 });
            }));
            addMediaBtn.HorizontalAlignment = HorizontalAlignment.Left;
            addMediaBtn.Margin = new Thickness(0, 4, 0, 2);
            mediaPanel.Children.Add(addMediaBtn);
        }
        mediaExp.Content = mediaPanel;
        root.Children.Add(mediaExp);

        // FX States
        int fxStateCount = fx.StateChunk?.GroupChunks?.Sum(g => g.StateGroup?.States?.Count ?? 0) ?? 0;
        var statesExp = MakeExpander($"States ({fx.StateChunk?.GroupChunks?.Count ?? 0} group(s), {fxStateCount} state(s))",
            isExpanded: fxStateCount > 0 || (fx.StateChunk?.PropertyInfo?.Count ?? 0) > 0);
        var statesPanel = new StackPanel();
        BuildStateChunkRows(statesPanel, host, fx.StateChunk, ro, (desc, mutate) => CommitFx(desc, f => mutate(f.StateChunk)), includeSectionHeader: false, isFxContext: true);
        statesExp.Content = statesPanel;
        root.Children.Add(statesExp);

        // FX RTPC Curves (always shown & addable)
        int fxRtpcCount = fx.RtpcParameterNodeBase?.Rtpcs?.Count ?? 0;
        var rtpcExp = MakeExpander($"RTPC Curves ({fxRtpcCount})", isExpanded: fxRtpcCount > 0);
        var rtpcPanel = new StackPanel();
        BuildRtpcRows(rtpcPanel, host, fx.RtpcParameterNodeBase, ro, (desc, mutate) => CommitFx(desc, f => mutate(f.RtpcParameterNodeBase)),
            includeSectionHeader: false, defaultCustomParam: true);
        rtpcExp.Content = rtpcPanel;
        root.Children.Add(rtpcExp);

        // FX RTPC Initial Values (RtpcInitValues)
        var initExp = MakeExpander($"RTPC Initial Values ({fx.RtpcInitValues.Count})", isExpanded: fx.RtpcInitValues.Count > 0);
        var initPanel = new StackPanel();
        if (fx.RtpcInitValues.Count == 0)
        {
            initPanel.Children.Add(MutedText("No RTPC initial values on this FX plugin."));
        }
        else
        {
            for (int i = 0; i < fx.RtpcInitValues.Count; i++)
            {
                int ii = i;
                var iv = fx.RtpcInitValues[i];
                var ivCard = MakeSubCard(out var ivStack);
                var hdr = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
                if (!ro)
                {
                    var rm = SmallButton("✕", () => CommitFx("Remove FX RTPC Init Value", f => { if (ii < f.RtpcInitValues.Count) f.RtpcInitValues.RemoveAt(ii); }));
                    DockPanel.SetDock(rm, Dock.Right);
                    hdr.Children.Add(rm);
                }
                hdr.Children.Add(new TextBlock
                {
                    Text = $"Param #{iv.ParameterId.Value} = {iv.InitValue:0.###}",
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center
                });
                ivStack.Children.Add(hdr);

                ivStack.Children.Add(LabeledRow("Param ID", MakeUIntBox(iv.ParameterId.Value, !ro, v =>
                    CommitFx("Set FX RTPC Init ParamId", f => { if (ii < f.RtpcInitValues.Count) f.RtpcInitValues[ii].ParameterId.Value = v; })), labelWidth: 80));

                var curAccum = Enum.IsDefined(typeof(AccumType.AccumTypeInner), iv.RtpcAccum)
                    ? (AccumType.AccumTypeInner)iv.RtpcAccum
                    : AccumType.AccumTypeInner.Additive;
                var validAccums = GetValidAccumTypes(bankVersion, curAccum);
                ivStack.Children.Add(LabeledRow("Accum Type", MakeFilteredEnumCombo(validAccums, curAccum, !ro, v =>
                    CommitFx("Set FX RTPC Init Accum", f => { if (ii < f.RtpcInitValues.Count) f.RtpcInitValues[ii].RtpcAccum = (byte)v; })), labelWidth: 80));

                ivStack.Children.Add(LabeledRow("Init Value", MakeFloatBox(iv.InitValue, !ro, v =>
                    CommitFx("Set FX RTPC Init Value", f => { if (ii < f.RtpcInitValues.Count) f.RtpcInitValues[ii].InitValue = v; })), labelWidth: 80));

                initPanel.Children.Add(ivCard);
            }
        }
        if (!ro)
        {
            var addIvBtn = SmallButton("+ Add Initial Value", () => CommitFx("Add FX RTPC Init Value", f =>
            {
                f.RtpcInitValues.Add(new FxBase.RtpcInitValue
                {
                    ParameterId = new ME3Tweaks.Wwiser.Formats.VarCount { Value = 0 },
                    RtpcAccum = (byte)AccumType.AccumTypeInner.Additive,
                    InitValue = 0f
                });
            }));
            addIvBtn.HorizontalAlignment = HorizontalAlignment.Left;
            addIvBtn.Margin = new Thickness(0, 4, 0, 2);
            initPanel.Children.Add(addIvBtn);
        }
        initExp.Content = initPanel;
        root.Children.Add(initExp);
    }

    private static WwiseHircKey? ResolveFxKeyInBank(WwiserBank bank, uint fxId, bool preferShareSet)
    {
        if (bank == null || fxId == 0) return null;
        var primary = new WwiseHircKey(fxId, preferShareSet ? WwiseHircNamespace.FxShareSet : WwiseHircNamespace.FxCustom);
        if (WwiseBankOperations.FindItem(bank, primary) != null) return primary;
        var fallback = new WwiseHircKey(fxId, preferShareSet ? WwiseHircNamespace.FxCustom : WwiseHircNamespace.FxShareSet);
        return WwiseBankOperations.FindItem(bank, fallback) != null ? fallback : null;
    }

    #endregion

    #region Raw Binary Hex Fallback

    private static Expander BuildRawHexSection(IWwiseInspectorHost host, HircItemContainer container, bool expandedByDefault)
    {
        var exp = MakeExpander("Advanced: Raw HIRC Binary (Hex)", expandedByDefault);
        var panel = new StackPanel();

        byte[] rawBytes;
        try
        {
            var serializer = new BinarySerializer();
            var ctx = new BankSerializationContext(host.DraftBank.BKHD.BankGeneratorVersion, false, host.DraftBank.BKHD.FeedbackInBank);
            using var ms = new MemoryStream();
            serializer.Serialize(ms, container, ctx);
            rawBytes = ms.ToArray();
        }
        catch (Exception ex)
        {
            panel.Children.Add(MutedText($"Unable to serialize HIRC bytes: {ex.Message}"));
            exp.Content = panel;
            return exp;
        }

        panel.Children.Add(MutedText($"{rawBytes.Length} bytes (header + payload). Edit hex bytes separated by spaces and click Apply Hex to patch directly."));
        var hexBox = new TextBox
        {
            Text = FormatHex(rawBytes),
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            MinHeight = 90,
            MaxHeight = 200,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalContentAlignment = VerticalAlignment.Top,
            IsReadOnly = host.IsReadOnly,
            Margin = new Thickness(0, 4, 0, 6)
        };
        panel.Children.Add(hexBox);

        if (!host.IsReadOnly)
        {
            var originalKey = WwiseBankOperations.GetHircKey(container);
            var applyBtn = MakeActionButton("Apply Raw Hex Patch", EFontAwesomeIcon.Solid_Wrench, true, () =>
            {
                if (!TryParseHex(hexBox.Text, out byte[] patched))
                {
                    MessageBox.Show("Invalid hex bytes. Enter space-separated 2-digit hex pairs.", "Raw Hex Patch", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                try
                {
                    var serializer = new BinarySerializer();
                    var ctx = new BankSerializationContext(host.DraftBank.BKHD.BankGeneratorVersion, false, host.DraftBank.BKHD.FeedbackInBank);
                    using var ms = new MemoryStream(patched);
                    var deserialized = serializer.Deserialize<HircItemContainer>(ms, ctx);
                    if (host.CommitEdit($"Patch raw hex on HIRC {originalKey.Id}", b =>
                    {
                        int index = b.HIRC.Items.FindIndex(x => WwiseBankOperations.GetHircKey(x) == originalKey);
                        if (index >= 0) b.HIRC.Items[index] = deserialized;
                    }))
                        host.SelectHirc(WwiseBankOperations.GetHircKey(deserialized));
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Failed to deserialize patched HIRC bytes:\n{ex.Message}", "Raw Hex Patch", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            });
            panel.Children.Add(applyBtn);
        }

        exp.Content = panel;
        return exp;
    }

    private static string FormatHex(byte[] data)
    {
        var sb = new StringBuilder(data.Length * 3);
        for (int i = 0; i < data.Length; i++)
        {
            if (i > 0) sb.Append(i % 16 == 0 ? '\n' : ' ');
            sb.Append(data[i].ToString("X2"));
        }
        return sb.ToString();
    }

    private static bool TryParseHex(string text, out byte[] bytes)
    {
        var clean = new StringBuilder();
        foreach (char c in text ?? "")
        {
            if (Uri.IsHexDigit(c)) clean.Append(c);
            else if (!char.IsWhiteSpace(c)) { bytes = null; return false; }
        }
        if (clean.Length == 0 || clean.Length % 2 != 0) { bytes = null; return false; }
        bytes = new byte[clean.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
            bytes[i] = Convert.ToByte(clean.ToString(i * 2, 2), 16);
        return true;
    }

    #endregion

    #region UI Helper Primitives

    private static WwisePickerItem MakePickerItemFromHirc(IWwiseInspectorHost host, HircItemContainer c, string category)
    {
        var (typeLabel, brush, icon) = WwiseGraphNode.GetPresentation(c.Type.Value);
        string name = host.NameResolver.TryResolve(WwiseBankOperations.GetHircKey(c), out string rn) ? rn : $"{typeLabel} {c.Item.Id}";
        string subtitle = category;
        if (c.Item is Action a)
            subtitle = $"{a.Type.Value} → {host.NameResolver.FormatId(a.TargetId, WwiseBankOperations.ActionTargetNamespace(a))}";
        else if (c.Item is Sound s && WwiseBankOperations.IsSourcePlugin(s.BankSourceData))
            subtitle = WwiseBankOperations.GetKnownPluginName(s.BankSourceData.Plugin) ?? "Source Plugin";
        else if (c.Item is FxBase fx)
            subtitle = WwiseBankOperations.GetKnownPluginName(fx.Plugin) ?? $"Plugin 0x{fx.Plugin.PluginId:X8}";
        return WwisePickerItem.Create(c.Item.Id, name, category, typeLabel, subtitle, icon, brush);
    }

    private static WwisePickerItem MakePickerItemFromExternal(IWwiseInspectorHost host, WwiseExternalHircRef ext)
    {
        var (typeLabel, brush, icon) = WwiseGraphNode.GetPresentation(ext.Type);
        var key = new WwiseHircKey(ext.HircId, WwiseBankOperations.GetHircNamespace(ext.Type));
        string name = host.NameResolver.TryResolveSharedName(key, out string rn) ? rn : $"{typeLabel} {ext.HircId}";
        string subtitle = $"Bank: {ext.BankExport.ObjectName.Instanced} (#{ext.BankExport.UIndex})";
        return WwisePickerItem.Create(ext.HircId, name, "Other Banks", typeLabel, subtitle, icon, brush);
    }

    private static List<WwisePickerItem> BuildActionPickerItems(IWwiseInspectorHost host)
    {
        var list = new List<WwisePickerItem>();
        foreach (var item in host.DraftBank.HIRC?.Items ?? [])
        {
            if (item.Item is Action)
                list.Add(MakePickerItemFromHirc(host, item, "Current Bank"));
        }
        return list;
    }

    private static List<WwisePickerItem> BuildActionTargetPickerItems(IWwiseInspectorHost host)
    {
        var list = new List<WwisePickerItem>();
        foreach (var item in host.DraftBank.HIRC?.Items ?? [])
        {
            if (item.Item is Event or Action) continue;
            list.Add(MakePickerItemFromHirc(host, item, "Current Bank"));
        }

        if (host.CrossBankIndex != null)
        {
            foreach (var ext in host.CrossBankIndex.GetAllOtherBankRefs(host.BankExport))
            {
                if (ext.Type is HircType.Event or HircType.Action or HircType.Attenuation or HircType.State) continue;
                list.Add(MakePickerItemFromExternal(host, ext));
            }
        }

        foreach (var kv in host.NameResolver.BusNames.OrderBy(k => k.Value, StringComparer.OrdinalIgnoreCase))
        {
            list.Add(WwisePickerItem.Create(kv.Key, kv.Value, "Known Buses", "Audio Bus",
                "Init.bnk / Known Bus", EFontAwesomeIcon.Solid_BroadcastTower, WwisePalette.BusBrush));
        }

        return list;
    }

    private static List<WwisePickerItem> BuildDirectParentPickerItems(IWwiseInspectorHost host, uint selfId, HircItem self)
    {
        var list = new List<WwisePickerItem>();
        foreach (var item in host.DraftBank.HIRC?.Items ?? [])
        {
            if (item.Item.Id == selfId || self == null) continue;
            if (!WwiseBankOperations.CanParent(item.Item, self)) continue;
            if (WwiseBankOperations.WouldCreateCycle(host.DraftBank, selfId, item.Item.Id)) continue;
            list.Add(MakePickerItemFromHirc(host, item, "Current Bank"));
        }

        if (host.CrossBankIndex != null)
        {
            foreach (var ext in host.CrossBankIndex.GetAllOtherBankRefs(host.BankExport))
            {
                if (ext.Type is HircType.ActorMixer or HircType.RandomSequenceContainer or HircType.SwitchContainer
                    or HircType.LayerContainer or HircType.MusicSegment or HircType.MusicRandomSequence or HircType.MusicSwitch)
                {
                    list.Add(MakePickerItemFromExternal(host, ext));
                }
            }
        }
        return list;
    }

    private static List<WwisePickerItem> BuildBusPickerItems(IWwiseInspectorHost host, uint excludeId = 0)
    {
        var list = new List<WwisePickerItem>();
        var seenBank = new HashSet<uint> { 0, excludeId };

        foreach (var item in host.DraftBank.HIRC?.Items.Where(x => x.Item is Bus) ?? [])
        {
            if (seenBank.Add(item.Item.Id))
                list.Add(MakePickerItemFromHirc(host, item, "Current Bank"));
        }

        foreach (var kv in host.NameResolver.BusNames.OrderBy(k => k.Value, StringComparer.OrdinalIgnoreCase))
        {
            if (kv.Key == 0 || kv.Key == excludeId) continue;
            list.Add(WwisePickerItem.Create(kv.Key, kv.Value, "Known Buses", "Audio Bus",
                "Init.bnk / Known Bus", EFontAwesomeIcon.Solid_BroadcastTower, WwisePalette.BusBrush));
        }

        if (host.CrossBankIndex != null)
        {
            foreach (var ext in host.CrossBankIndex.GetAllOtherBankRefs(host.BankExport))
            {
                if (ext.HircId != excludeId && ext.Type is HircType.Bus or HircType.AuxiliaryBus)
                    list.Add(MakePickerItemFromExternal(host, ext));
            }
        }
        return list;
    }

    private static List<WwisePickerItem> BuildSourceIdPickerItems(IWwiseInspectorHost host)
    {
        var list = new List<WwisePickerItem>();
        foreach (var f in host.DraftBank.EmbeddedFiles)
        {
            list.Add(WwisePickerItem.Create(f.Id, $"Embedded WEM 0x{f.Id:X8}", "Embedded WEM", "WEM",
                $"{f.Data.Length:N0} bytes (in this bank)", EFontAwesomeIcon.Solid_FileAudio, WwisePalette.SoundBrush));
        }

        foreach (var stream in host.Exports.Streams.Values)
        {
            list.Add(WwisePickerItem.Create(stream.Id, stream.Name, "Package Stream", "Stream",
                $"{stream.Label} · {stream.Storage}", EFontAwesomeIcon.Solid_FileAudio, WwisePalette.StreamBrush));
        }

        foreach (var item in host.DraftBank.HIRC?.Items ?? [])
        {
            if (item.Item is FxBase)
                list.Add(MakePickerItemFromHirc(host, item, "Source Plugin FX"));
        }

        return list;
    }

    private static List<WwisePickerItem> BuildShareSetPickerItems(IWwiseInspectorHost host, HircType preferredType)
    {
        var list = new List<WwisePickerItem>();
        bool wantFx = preferredType is HircType.FxShareSet or HircType.FxCustom;
        foreach (var item in host.DraftBank.HIRC?.Items ?? [])
        {
            bool match = wantFx ? item.Item is FxBase : item.Type.Value == preferredType;
            if (match)
                list.Add(MakePickerItemFromHirc(host, item, "Current Bank"));
        }

        if (host.CrossBankIndex != null)
        {
            foreach (var ext in host.CrossBankIndex.GetAllOtherBankRefs(host.BankExport))
            {
                bool match = wantFx ? ext.Type is HircType.FxShareSet or HircType.FxCustom : ext.Type == preferredType;
                if (match)
                    list.Add(MakePickerItemFromExternal(host, ext));
            }
        }
        return list;
    }

    private static string DescribeHircOrBusId(IWwiseInspectorHost host, uint id, WwiseHircNamespace ns, string zeroLabel = "(None / 0)")
    {
        if (id == 0) return zeroLabel;
        var local = WwiseBankOperations.FindItem(host.DraftBank, id, ns)
                    ?? WwiseBankOperations.FindItem(host.DraftBank, id);
        if (local != null)
        {
            var (lbl, _, _) = WwiseGraphNode.GetPresentation(local.Type.Value);
            return host.NameResolver.TryResolve(WwiseBankOperations.GetHircKey(local), out string rn)
                ? $"{rn} [{lbl}]"
                : $"{lbl} {id} (in this bank)";
        }

        string extSummary = host.CrossBankIndex?.FormatExternalSummary(id, host.BankExport, host.NameResolver);
        if (!string.IsNullOrEmpty(extSummary))
            return extSummary;

        if (host.NameResolver.TryResolve(id, out string resolved))
            return ns == WwiseHircNamespace.Bus ? $"{resolved} (Known Bus)" : $"{resolved} (External)";

        return $"External / Custom ID (0x{id:X8})";
    }

    private static FrameworkElement MakeIdPickerRow(
        string label,
        uint currentId,
        string resolvedSummary,
        string pickerTitle,
        Func<List<WwisePickerItem>> buildItems,
        string defaultCategory,
        bool enabled,
        Action<uint> onChange,
        System.Action onJump)
    {
        var stack = new StackPanel { Margin = new Thickness(0, 2, 0, 5) };
        var top = new Grid();
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(94) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        top.Children.Add(FieldLabel(label));

        var idBox = MakeUIntBox(currentId, enabled, onChange);
        idBox.FontFamily = new FontFamily("Consolas");
        idBox.ToolTip = "Type any decimal or 0xHex Wwise ID (Enter to apply), or click Pick… to search";
        Grid.SetColumn(idBox, 1);
        top.Children.Add(idBox);

        if (enabled)
        {
            Button pickBtn = null;
            pickBtn = SmallButton("Pick…", () =>
            {
                var dlg = new WwiseObjectPickerDialog(pickerTitle, currentId, buildItems(),
                    defaultCategory: defaultCategory, allowClearToZero: true, allowCustomId: true)
                {
                    Owner = Window.GetWindow(pickBtn)
                };
                if (dlg.ShowDialog() == true && dlg.SelectedId != currentId)
                    onChange(dlg.SelectedId);
            });
            pickBtn.ToolTip = "Search current bank, sibling banks, known buses, or enter/hash a custom ID";
            Grid.SetColumn(pickBtn, 2);
            top.Children.Add(pickBtn);

            if (currentId != 0)
            {
                var clearBtn = SmallButton("×", () => onChange(0));
                clearBtn.ToolTip = "Clear to 0 (None)";
                Grid.SetColumn(clearBtn, 3);
                top.Children.Add(clearBtn);
            }
        }

        if (onJump != null)
        {
            var go = SmallButton("Go", onJump);
            go.ToolTip = "Jump to target object";
            Grid.SetColumn(go, 4);
            top.Children.Add(go);
        }

        stack.Children.Add(top);

        if (!string.IsNullOrEmpty(resolvedSummary))
        {
            stack.Children.Add(new TextBlock
            {
                Text = resolvedSummary,
                Foreground = Res("EditorMuted"),
                FontSize = 11,
                Margin = new Thickness(94, 2, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = resolvedSummary
            });
        }

        return stack;
    }

    private static FrameworkElement MakeCompactIdPicker(
        uint currentId,
        string pickerTitle,
        Func<List<WwisePickerItem>> buildItems,
        bool enabled,
        Action<uint> onChange,
        System.Action onJump)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var idBox = MakeUIntBox(currentId, enabled, onChange);
        idBox.FontFamily = new FontFamily("Consolas");
        idBox.ToolTip = "Enter a decimal or 0xHex ID, or click … to search";
        grid.Children.Add(idBox);

        if (enabled)
        {
            Button pickBtn = null;
            pickBtn = SmallButton("…", () =>
            {
                var dlg = new WwiseObjectPickerDialog(pickerTitle, currentId, buildItems(),
                    defaultCategory: "Current Bank", allowClearToZero: true, allowCustomId: true)
                {
                    Owner = Window.GetWindow(pickBtn)
                };
                if (dlg.ShowDialog() == true && dlg.SelectedId != currentId)
                    onChange(dlg.SelectedId);
            });
            pickBtn.ToolTip = pickerTitle;
            Grid.SetColumn(pickBtn, 1);
            grid.Children.Add(pickBtn);
        }

        if (onJump != null)
        {
            var go = SmallButton("Go", onJump);
            Grid.SetColumn(go, 2);
            grid.Children.Add(go);
        }

        return grid;
    }

    private static ComboBox MakeEnumCombo<TEnum>(TEnum current, bool enabled, Action<TEnum> onChange) where TEnum : struct, Enum
    {
        var combo = new ComboBox
        {
            ItemsSource = Enum.GetValues<TEnum>(),
            SelectedItem = current,
            IsEnabled = enabled
        };
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is TEnum next && !EqualityComparer<TEnum>.Default.Equals(next, current))
                onChange(next);
        };
        return combo;
    }

    private static TextBox MakeUIntBox(uint current, bool enabled, Action<uint> onCommit)
    {
        var tb = new TextBox { Text = current.ToString(CultureInfo.InvariantCulture), IsEnabled = enabled };
        void Commit()
        {
            string s = tb.Text?.Trim();
            bool ok = s != null && s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? uint.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint v)
                : uint.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v);
            if (ok && v != current) onCommit(v);
            else if (!ok) tb.Text = current.ToString(CultureInfo.InvariantCulture);
        }
        tb.LostFocus += (_, _) => Commit();
        tb.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) { Commit(); e.Handled = true; } };
        return tb;
    }

    private static TextBox MakeHexUIntBox(uint current, bool enabled, Action<uint> onCommit)
    {
        var tb = new TextBox { Text = $"0x{current:X8}", FontFamily = new FontFamily("Consolas"), IsEnabled = enabled };
        void Commit()
        {
            string s = tb.Text?.Trim();
            if (s != null && s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
            if (uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint v) && v != current)
                onCommit(v);
            else
                tb.Text = $"0x{current:X8}";
        }
        tb.LostFocus += (_, _) => Commit();
        tb.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) { Commit(); e.Handled = true; } };
        return tb;
    }

    private static TextBox MakeUShortBox(ushort current, bool enabled, Action<ushort> onCommit)
    {
        var tb = new TextBox { Text = current.ToString(CultureInfo.InvariantCulture), IsEnabled = enabled };
        void Commit()
        {
            if (ushort.TryParse(tb.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out ushort v) && v != current)
                onCommit(v);
            else
                tb.Text = current.ToString(CultureInfo.InvariantCulture);
        }
        tb.LostFocus += (_, _) => Commit();
        tb.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) { Commit(); e.Handled = true; } };
        return tb;
    }

    private static TextBox MakeShortBox(short current, bool enabled, Action<short> onCommit)
    {
        var tb = new TextBox { Text = current.ToString(CultureInfo.InvariantCulture), IsEnabled = enabled };
        void Commit()
        {
            if (short.TryParse(tb.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out short v) && v != current)
                onCommit(v);
            else
                tb.Text = current.ToString(CultureInfo.InvariantCulture);
        }
        tb.LostFocus += (_, _) => Commit();
        tb.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) { Commit(); e.Handled = true; } };
        return tb;
    }

    private static TextBox MakeIntBox(int current, bool enabled, Action<int> onCommit)
    {
        var tb = new TextBox { Text = current.ToString(CultureInfo.InvariantCulture), IsEnabled = enabled };
        void Commit()
        {
            if (int.TryParse(tb.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) && v != current)
                onCommit(v);
            else
                tb.Text = current.ToString(CultureInfo.InvariantCulture);
        }
        tb.LostFocus += (_, _) => Commit();
        tb.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) { Commit(); e.Handled = true; } };
        return tb;
    }

    private static string FormatFloatDisplay(float v) =>
        v != 0f && Math.Abs(v) < 1e-6f
            ? v.ToString("G7", CultureInfo.InvariantCulture)
            : v.ToString("0.######", CultureInfo.InvariantCulture);

    private static string FormatDoubleDisplay(double v) =>
        v != 0d && Math.Abs(v) < 1e-6d
            ? v.ToString("G15", CultureInfo.InvariantCulture)
            : v.ToString("0.######", CultureInfo.InvariantCulture);

    private static TextBox MakeFloatBox(float current, bool enabled, Action<float> onCommit)
    {
        string initial = FormatFloatDisplay(current);
        var tb = new TextBox { Text = initial, IsEnabled = enabled };
        void Commit()
        {
            string txt = tb.Text?.Trim();
            if (txt == initial) return;
            if (float.TryParse(txt, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && float.IsFinite(v) &&
                (!float.IsFinite(current) || Math.Abs(v - current) > 1e-7f))
                onCommit(v);
            else
                tb.Text = initial;
        }
        tb.LostFocus += (_, _) => Commit();
        tb.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) { Commit(); e.Handled = true; } };
        return tb;
    }

    private static TextBox MakeDoubleBox(double current, bool enabled, Action<double> onCommit)
    {
        string initial = FormatDoubleDisplay(current);
        var tb = new TextBox { Text = initial, IsEnabled = enabled };
        void Commit()
        {
            string txt = tb.Text?.Trim();
            if (txt == initial) return;
            if (double.TryParse(txt, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v) &&
                (!double.IsFinite(current) || Math.Abs(v - current) > 1e-9))
                onCommit(v);
            else
                tb.Text = initial;
        }
        tb.LostFocus += (_, _) => Commit();
        tb.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) { Commit(); e.Handled = true; } };
        return tb;
    }

    private static TextBox MakeNullableDoubleBox(double? current, bool enabled, Action<double> onCommit)
    {
        string initial = current.HasValue ? FormatDoubleDisplay(current.Value) : "";
        var tb = new TextBox { Text = initial, IsEnabled = enabled };
        void Commit()
        {
            string txt = tb.Text?.Trim();
            if (txt == initial) return;
            if (double.TryParse(txt, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v) &&
                (!current.HasValue || !double.IsFinite(current.Value) || Math.Abs(v - current.Value) > 1e-9))
                onCommit(v);
            else
                tb.Text = initial;
        }
        tb.LostFocus += (_, _) => Commit();
        tb.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) { Commit(); e.Handled = true; } };
        return tb;
    }

    private sealed class PluginChoiceItem(uint pluginId, string display)
    {
        public uint PluginId { get; } = pluginId;
        public string Display { get; } = display;
        public override string ToString() => Display;
    }

    private static ComboBox MakePluginIdPicker(
        uint currentPluginId,
        IReadOnlyList<PluginDescriptor> knownPlugins,
        MEGame game,
        bool enabled,
        Action<uint> onCommit)
    {
        // Offer only what the game's sound engine can create; a plugin it lacks stays listed while in use
        knownPlugins = WwiseGamePlugins.ForGame(game, knownPlugins);
        var items = new List<PluginChoiceItem>(knownPlugins.Count + 1);
        PluginChoiceItem selected = null;

        foreach (var d in knownPlugins)
        {
            var item = new PluginChoiceItem(d.PluginId, d.Name);
            items.Add(item);
            if (d.PluginId == currentPluginId)
                selected = item;
        }

        if (selected == null)
        {
            string fallbackName = PluginParamRegistry.GetKnownPluginName(currentPluginId) is { } known
                ? WwiseGamePlugins.IsRegistered(game, currentPluginId) ? known : $"{known} (not in {game})"
                : $"Unknown Plugin (0x{currentPluginId:X8})";
            selected = new PluginChoiceItem(currentPluginId, fallbackName);
            items.Insert(0, selected);
        }

        var cb = new ComboBox
        {
            ItemsSource = items,
            SelectedItem = selected,
            IsEnabled = enabled,
            ToolTip = $"Plugin ID: 0x{currentPluginId:X8}"
        };
        cb.SelectionChanged += (_, _) =>
        {
            if (cb.SelectedItem is PluginChoiceItem picked && picked.PluginId != currentPluginId)
                onCommit(picked.PluginId);
        };
        return cb;
    }

    private static Grid MakeMinMaxFloatRow(float min, float max, bool enabled, Action<float, float> onCommit)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var minBox = MakeFloatBox(min, enabled, v => onCommit(v, max));
        var maxBox = MakeFloatBox(max, enabled, v => onCommit(min, v));
        g.Children.Add(minBox);
        Grid.SetColumn(maxBox, 2);
        g.Children.Add(maxBox);
        return g;
    }

    private static CheckBox MakeCheckRow(string label, bool isChecked, bool enabled, Action<bool> onChange)
    {
        var cb = new CheckBox { Content = label, IsChecked = isChecked, IsEnabled = enabled, Margin = new Thickness(0, 3, 0, 3) };
        cb.Checked += (_, _) => { if (!isChecked) onChange(true); };
        cb.Unchecked += (_, _) => { if (isChecked) onChange(false); };
        return cb;
    }

    private static Grid LabeledRow(string label, UIElement control, double labelWidth = 94)
    {
        var g = new Grid { Margin = new Thickness(0, 2, 0, 4) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(labelWidth) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.Children.Add(FieldLabel(label));
        Grid.SetColumn(control, 1);
        g.Children.Add(control);
        return g;
    }

    private static Grid KeyValueRow(string key, string value)
    {
        var g = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.Children.Add(FieldLabel(key));
        var val = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(val, 1);
        g.Children.Add(val);
        return g;
    }

    private static TextBlock FieldLabel(string text) => new()
    {
        Text = text,
        Foreground = Res("EditorMuted"),
        FontSize = 12,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 0, 6, 0),
        TextTrimming = TextTrimming.CharacterEllipsis,
        ToolTip = text
    };

    private static TextBlock SectionSubHeader(string text) => new()
    {
        Text = text,
        FontWeight = FontWeights.SemiBold,
        FontSize = 12,
        Foreground = Res("EditorText"),
        Margin = new Thickness(0, 8, 0, 4)
    };

    private static TextBlock MutedText(string text) => new()
    {
        Text = text,
        Foreground = Res("EditorMuted"),
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 2, 0, 4)
    };

    private static Border InfoBanner(string text) => new()
    {
        Background = Res("EditorInput"),
        BorderBrush = Res("EditorBorder"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(2),
        Padding = new Thickness(8, 5, 8, 5),
        Child = new TextBlock { Text = text, Foreground = Res("EditorMuted"), FontSize = 12, TextWrapping = TextWrapping.Wrap }
    };

    private static Border MakeSectionCard(string title, Brush accent, EFontAwesomeIcon? icon = null)
    {
        var panel = new StackPanel();
        var hdr = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        if (icon.HasValue)
        {
            hdr.Children.Add(new ImageAwesome
            {
                Icon = icon.Value,
                Width = 13,
                Height = 13,
                Foreground = accent,
                Margin = new Thickness(0, 0, 7, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        hdr.Children.Add(new TextBlock
        {
            Text = title,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            Foreground = Res("EditorText"),
            VerticalAlignment = VerticalAlignment.Center
        });
        panel.Children.Add(hdr);

        return new Border
        {
            Background = Res("EditorPanel"),
            BorderBrush = Res("EditorBorder"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(10, 8, 10, 10),
            Margin = new Thickness(0, 0, 0, 8),
            Child = panel
        };
    }

    private static Expander MakeExpander(string header, bool isExpanded) => new()
    {
        Header = new TextBlock { Text = header, FontWeight = FontWeights.SemiBold, FontSize = 12.5 },
        IsExpanded = isExpanded,
        Background = Res("EditorPanel"),
        BorderBrush = Res("EditorBorder"),
        BorderThickness = new Thickness(1),
        Padding = new Thickness(8, 6, 8, 8),
        Margin = new Thickness(0, 0, 0, 8)
    };

    private static Button MakeActionButton(string label, EFontAwesomeIcon icon, bool enabled, System.Action onClick, bool accent = false)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(new ImageAwesome { Icon = icon, Width = 11, Height = 11, Margin = new Thickness(0, 0, 6, 0), Foreground = Res("EditorText") });
        sp.Children.Add(new TextBlock { Text = label, FontSize = 12 });
        var btn = new Button
        {
            Content = sp,
            IsEnabled = enabled,
            Padding = new Thickness(9, 4, 9, 4),
            Margin = new Thickness(0, 0, 6, 4),
            Background = accent ? Res("EditorAccent") : Res("EditorRaised")
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Button SmallButton(string label, System.Action onClick)
    {
        var btn = new Button
        {
            Content = label,
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(4, 0, 0, 0),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static TEnum SetFlag<TEnum>(TEnum current, TEnum flag, bool on) where TEnum : struct, Enum
    {
        ulong c = Convert.ToUInt64(current);
        ulong f = Convert.ToUInt64(flag);
        c = on ? (c | f) : (c & ~f);
        return (TEnum)Enum.ToObject(typeof(TEnum), c);
    }

    private static Brush Res(string key) => Application.Current?.TryFindResource(key) as Brush ?? FallbackBrush(key);

    private static Brush FallbackBrush(string key) => key switch
    {
        "EditorPanel" => new SolidColorBrush(Color.FromRgb(0x2D, 0x2D, 0x2D)),
        "EditorRaised" => new SolidColorBrush(Color.FromRgb(0x38, 0x38, 0x38)),
        "EditorInput" => new SolidColorBrush(Color.FromRgb(0x1D, 0x1D, 0x1D)),
        "EditorBorder" => new SolidColorBrush(Color.FromRgb(0x45, 0x45, 0x45)),
        "EditorText" => new SolidColorBrush(Color.FromRgb(0xE2, 0xE2, 0xE2)),
        "EditorMuted" => new SolidColorBrush(Color.FromRgb(0xAD, 0xAD, 0xAD)),
        "EditorAccent" => new SolidColorBrush(Color.FromRgb(0x28, 0x6D, 0xA8)),
        _ => Brushes.Gray
    };

    #endregion
}
