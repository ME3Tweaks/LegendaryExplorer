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
using ME3Tweaks.Wwiser.Model.RTPC;
using Action = ME3Tweaks.Wwiser.Model.Hierarchy.Action;
using Sound = ME3Tweaks.Wwiser.Model.Hierarchy.Sound;
using WwiserBank = ME3Tweaks.Wwiser.WwiseBank;

namespace LegendaryExplorer.Tools.WwiseEditor;

public interface IWwiseInspectorHost
{
    WwiserBank DraftBank { get; }
    IMEPackage Package { get; }
    ExportEntry BankExport { get; }
    WwiseNameResolver NameResolver { get; }
    WwiseBusRouting BusRouting { get; }
    WwisePackageCrossBankIndex CrossBankIndex { get; }
    bool IsReadOnly { get; }

    /// <summary>Records an undoable edit; false when it failed or changed nothing.</summary>
    bool CommitEdit(string description, Action<WwiserBank> edit);
    void SelectHircById(uint id);
    void OpenExternalHirc(ExportEntry bankExport, uint hircId);
    void PlayMediaSource(uint sourceId, string label);
    void ImportWavForHirc(uint hircId, int musicTrackSourceIndex = -1);
    void CreateOrSyncUeEvent(uint eventId, string suggestedName);
    void CreateActionForEvent(uint eventId);
    void CreateEventForNode(uint targetId, ActionTypeValue actionType);
    void CloneHirc(uint hircId, bool deepSubtree);
    void DeleteHirc(uint hircId);
    void SetUserLabel(uint id, string label);
    void OpenExportInPackageEditor(ExportEntry export);
}

/// <summary>
/// Dynamically builds rich, dark-themed WPF property inspector views for every Wwise HIRC object type.
/// All mutations flow through <see cref="IWwiseInspectorHost.CommitEdit"/> so every change is Undo/Redo-tracked.
/// </summary>
public static class WwiseInspectorBuilder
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

    public static UIElement BuildExportInspector(IWwiseInspectorHost host, ExportEntry export)
    {
        var root = new StackPanel { Margin = new Thickness(8) };
        bool isEvent = export.ClassName == "WwiseEvent";
        var card = MakeSectionCard($"{export.ClassName} Export #{export.UIndex}", isEvent ? WwisePalette.UeEventBrush : WwisePalette.UeStreamBrush);
        var body = (StackPanel)card.Child;

        body.Children.Add(KeyValueRow("Object Name", export.ObjectName.Instanced));
        body.Children.Add(KeyValueRow("Full Path", export.InstancedFullPath));
        uint id = unchecked((uint)(export.GetProperty<IntProperty>("Id")?.Value ?? 0));
        body.Children.Add(KeyValueRow("Wwise ID", $"{id} (0x{id:X8})"));

        if (!isEvent)
        {
            try
            {
                var ws = export.GetBinaryData<WwiseStream>();
                body.Children.Add(KeyValueRow("Storage", ws.IsPCCStored ? "Embedded in PCC" : $"{ws.Filename}.afc @ 0x{ws.DataOffset:X8}"));
                body.Children.Add(KeyValueRow("Size", $"{ws.DataSize:N0} bytes"));
            }
            catch { }

            var playBtn = MakeActionButton("Play Stream Audio", EFontAwesomeIcon.Solid_Play, true, () => host.PlayMediaSource(id, export.ObjectName.Instanced));
            playBtn.Margin = new Thickness(0, 8, 0, 0);
            body.Children.Add(playBtn);
        }
        else
        {
            var dur = export.GetProperty<FloatProperty>("DurationSeconds")?.Value;
            if (dur.HasValue) body.Children.Add(KeyValueRow("Duration", $"{dur.Value:0.000} s"));
            if (WwiseBankOperations.FindItem(host.DraftBank, id) != null)
            {
                var jump = MakeActionButton("Select HIRC Event in Bank", EFontAwesomeIcon.Solid_Crosshairs, true, () => host.SelectHircById(id));
                jump.Margin = new Thickness(0, 8, 0, 0);
                body.Children.Add(jump);
            }
        }

        var openBtn = MakeActionButton("Open in Package Editor", EFontAwesomeIcon.Solid_ExternalLinkAlt, true, () => host.OpenExportInPackageEditor(export));
        openBtn.Margin = new Thickness(0, 6, 0, 0);
        body.Children.Add(openBtn);

        root.Children.Add(card);
        return root;
    }

    #region Header & Identity

    private static Border BuildHeaderCard(IWwiseInspectorHost host, HircItemContainer container)
    {
        uint id = container.Item.Id;
        var (typeLabel, brush, icon) = WwiseGraphNode.GetPresentation(container.Type.Value);
        bool ro = host.IsReadOnly;

        var card = MakeSectionCard($"{typeLabel}", brush, icon);
        var panel = (StackPanel)card.Child;

        // Top quick-action bar
        var btnBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        if (container.Item is Sound snd && !WwiseBankOperations.IsSourcePlugin(snd.BankSourceData) && snd.BankSourceData.MediaInformation.SourceId != 0)
        {
            btnBar.Children.Add(MakeActionButton("Play", EFontAwesomeIcon.Solid_Play, true,
                () => host.PlayMediaSource(snd.BankSourceData.MediaInformation.SourceId, $"Sound {id}"), accent: true));
        }
        else if (container.Item is MusicTrack mt && mt.Sources.FirstOrDefault(s => !WwiseBankOperations.IsSourcePlugin(s))?.MediaInformation.SourceId is uint msid and > 0)
        {
            btnBar.Children.Add(MakeActionButton("Play", EFontAwesomeIcon.Solid_Play, true,
                () => host.PlayMediaSource(msid, $"MusicTrack {id}"), accent: true));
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
            btnBar.Children.Add(MakeActionButton("Clone", EFontAwesomeIcon.Solid_Clone, true, () => host.CloneHirc(id, false)));
            if (container.Item is Event or Action || WwiseBankOperations.CanHaveChildren(container.Item))
                btnBar.Children.Add(MakeActionButton("Clone Subtree", EFontAwesomeIcon.Solid_Sitemap, true, () => host.CloneHirc(id, true)));
            btnBar.Children.Add(MakeActionButton("Delete", EFontAwesomeIcon.Solid_TrashAlt, true, () => host.DeleteHirc(id)));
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
            host.CommitEdit($"Change ID {id} → {newId}", b =>
            {
                var target = WwiseBankOperations.FindItem(b, id);
                if (target != null) target.Item.Id = newId;
            });
            host.SelectHircById(newId);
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
        host.NameResolver.TryResolve(id, out string resolvedName);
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
        labelBtn.Click += (_, _) => host.SetUserLabel(id, nameBox.Text);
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
            hashBtn.Click += (_, _) =>
            {
                string n = nameBox.Text?.Trim();
                if (string.IsNullOrEmpty(n)) return;
                uint hashed = WwiseHelper.GetId(n);
                host.SetUserLabel(hashed, n);
                if (hashed != id)
                {
                    host.CommitEdit($"Hash '{n}' → ID {hashed}", b =>
                    {
                        var target = WwiseBankOperations.FindItem(b, id);
                        if (target != null) target.Item.Id = hashed;
                    });
                    host.SelectHircById(hashed);
                }
            };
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

        var pairedExports = host.Package != null ? WwisePackageSync.FindWwiseEventExports(host.Package, eventId) : [];
        if (pairedExports.Count > 0)
        {
            foreach (var exp in pairedExports)
            {
                var row = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
                var openBtn = SmallButton("Package Ed", () => host.OpenExportInPackageEditor(exp));
                DockPanel.SetDock(openBtn, Dock.Right);
                row.Children.Add(openBtn);
                row.Children.Add(new TextBlock
                {
                    Text = $"#{exp.UIndex} {exp.ObjectName.Instanced}",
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

        if (!ro && host.Package != null && WwisePackageSync.IsSupportedGame(host.Package.Game))
        {
            host.NameResolver.TryResolve(eventId, out string resolved);
            var syncBtn = MakeActionButton(
                pairedExports.Count > 0 ? "Sync UE WwiseEvent Streams & Duration" : "Create Paired UE WwiseEvent Export",
                EFontAwesomeIcon.Solid_Sync, true,
                () => host.CreateOrSyncUeEvent(eventId, resolved ?? pairedExports.FirstOrDefault()?.ObjectName.Instanced),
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
            var actItem = WwiseBankOperations.FindItem(host.DraftBank, aid)?.Item as Action;
            string desc;
            if (actItem != null)
            {
                string targetLabel = host.NameResolver.FormatId(actItem.TargetId);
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
                    if (WwiseBankOperations.FindItem(b, eventId)?.Item is Event e2 && idx < e2.ActionIds.Count)
                        e2.ActionIds.RemoveAt(idx);
                }));
                DockPanel.SetDock(rm, Dock.Right);
                row.Children.Add(rm);

                if (idx < ev.ActionIds.Count - 1)
                {
                    var dn = SmallButton("↓", () => host.CommitEdit("Move Action down", b =>
                    {
                        if (WwiseBankOperations.FindItem(b, eventId)?.Item is Event e2 && idx + 1 < e2.ActionIds.Count)
                            (e2.ActionIds[idx], e2.ActionIds[idx + 1]) = (e2.ActionIds[idx + 1], e2.ActionIds[idx]);
                    }));
                    DockPanel.SetDock(dn, Dock.Right);
                    row.Children.Add(dn);
                }
                if (idx > 0)
                {
                    var up = SmallButton("↑", () => host.CommitEdit("Move Action up", b =>
                    {
                        if (WwiseBankOperations.FindItem(b, eventId)?.Item is Event e2 && idx > 0)
                            (e2.ActionIds[idx], e2.ActionIds[idx - 1]) = (e2.ActionIds[idx - 1], e2.ActionIds[idx]);
                    }));
                    DockPanel.SetDock(up, Dock.Right);
                    row.Children.Add(up);
                }
            }
            if (actItem != null)
            {
                var jump = SmallButton("Go", () => host.SelectHircById(aid));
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
                    if (WwiseBankOperations.FindItem(b, actId)?.Item is Action a)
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
                if (WwiseBankOperations.FindItem(b, actId)?.Item is Action a)
                    a.Type.Data = WwiseBankFactory.ScopeToFlags(newScope);
            });
        })));

        // TargetId: inline editable ID + searchable picker (Current Bank / Other Banks / Known Buses / Custom ID) + Jump
        bool targetInBank = act.TargetId != 0 && WwiseBankOperations.FindItem(host.DraftBank, act.TargetId) != null;
        var extTargetRefs = !targetInBank && act.TargetId != 0
            ? host.CrossBankIndex?.FindOtherBanks(act.TargetId, host.BankExport)
            : null;
        panel.Children.Add(MakeIdPickerRow(
            label: "Target",
            currentId: act.TargetId,
            resolvedSummary: DescribeHircOrBusId(host, act.TargetId, act.IsBus),
            pickerTitle: "Select Action Target (Current Bank, Other Banks, Buses, or Custom ID)",
            buildItems: () => BuildActionTargetPickerItems(host),
            defaultCategory: act.IsBus ? "Known Buses" : "Current Bank",
            enabled: !ro,
            onChange: newId => host.CommitEdit($"Set Action Target to {newId}", b =>
            {
                if (WwiseBankOperations.FindItem(b, actId)?.Item is Action a) a.TargetId = newId;
            }),
            onJump: targetInBank
                ? () => host.SelectHircById(act.TargetId)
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
                if (WwiseBankOperations.FindItem(b, actId)?.Item is Action a) a.IsBus = val;
            });
        }));

        if (HasBankData(act.Type.Value))
        {
            panel.Children.Add(LabeledRow("Bank ID", MakeUIntBox(act.BankData.BankId, !ro, val =>
            {
                host.CommitEdit($"Set Action BankId to {val}", b =>
                {
                    if (WwiseBankOperations.FindItem(b, actId)?.Item is Action a) a.BankData.BankId = val;
                });
            })));
        }

        root.Children.Add(card);

        // Action Timing / PropBundle
        root.Children.Add(BuildInitialParamsSection(host, "Action Properties (Delay / Fade)", act.PropBundle, ro,
            (desc, mutate) => host.CommitEdit(desc, b =>
            {
                if (WwiseBankOperations.FindItem(b, actId)?.Item is Action a) mutate(a.PropBundle);
            }),
            quickProps: [PropId.DelayTime, PropId.TransitionTime]));

        // Action-Specific Parameters
        var specCard = MakeSectionCard($"Parameters ({act.ActionParams.GetType().Name})", WwisePalette.ActionBrush);
        var specPanel = (StackPanel)specCard.Child;
        switch (act.ActionParams)
        {
            case Active active:
                specPanel.Children.Add(LabeledRow("Fade Curve", MakeEnumCombo(active.CurveInterpolation, !ro, val =>
                {
                    host.CommitEdit("Change Fade Curve", b =>
                    {
                        if (WwiseBankOperations.FindItem(b, actId)?.Item is Action { ActionParams: Active ap })
                            ap.CurveInterpolation = val;
                    });
                })));

                if (active.SpecificParams is SetAkProp akProp)
                {
                    specPanel.Children.Add(LabeledRow("Value Meaning", MakeEnumCombo(akProp.ValueMeaning.Value, !ro, val =>
                    {
                        host.CommitEdit("Change ValueMeaning", b =>
                        {
                            if (WwiseBankOperations.FindItem(b, actId)?.Item is Action { ActionParams: Active { SpecificParams: SetAkProp p } })
                                p.ValueMeaning.Value = val;
                        });
                    })));
                    specPanel.Children.Add(LabeledRow("Base Value", MakeFloatBox(akProp.RandomizerModifier.Base, !ro, val =>
                    {
                        host.CommitEdit("Edit Action Value", b =>
                        {
                            if (WwiseBankOperations.FindItem(b, actId)?.Item is Action { ActionParams: Active { SpecificParams: SetAkProp p } })
                                p.RandomizerModifier.Base = val;
                        });
                    })));
                    specPanel.Children.Add(LabeledRow("Random Min / Max", MakeMinMaxFloatRow(akProp.RandomizerModifier.Min, akProp.RandomizerModifier.Max, !ro,
                        (min, max) => host.CommitEdit("Edit Action Value Range", b =>
                        {
                            if (WwiseBankOperations.FindItem(b, actId)?.Item is Action { ActionParams: Active { SpecificParams: SetAkProp p } })
                            {
                                p.RandomizerModifier.Min = min;
                                p.RandomizerModifier.Max = max;
                            }
                        }))));
                }
                else if (active.SpecificParams is SetGameParameter gp)
                {
                    specPanel.Children.Add(MakeCheckRow("Bypass Transition", gp.BypassTransition, !ro, val =>
                    {
                        host.CommitEdit("Toggle BypassTransition", b =>
                        {
                            if (WwiseBankOperations.FindItem(b, actId)?.Item is Action { ActionParams: Active { SpecificParams: SetGameParameter p } })
                                p.BypassTransition = val;
                        });
                    }));
                    specPanel.Children.Add(LabeledRow("Value", MakeFloatBox(gp.RandomizerModifier.Base, !ro, val =>
                    {
                        host.CommitEdit("Edit GameParameter Value", b =>
                        {
                            if (WwiseBankOperations.FindItem(b, actId)?.Item is Action { ActionParams: Active { SpecificParams: SetGameParameter p } })
                                p.RandomizerModifier.Base = val;
                        });
                    })));
                }
                else if (active.SpecificParams is PauseResume pr)
                {
                    specPanel.Children.Add(MakeCheckRow("Include Pending Resume", pr.Flags.IncludePendingResume, !ro, val =>
                        host.CommitEdit("Toggle IncludePendingResume", b => { if (WwiseBankOperations.FindItem(b, actId)?.Item is Action { ActionParams: Active { SpecificParams: PauseResume p } }) p.Flags.IncludePendingResume = val; })));
                    specPanel.Children.Add(MakeCheckRow("Apply to State Transitions", pr.Flags.ApplyToStateTransitions, !ro, val =>
                        host.CommitEdit("Toggle ApplyToStateTransitions", b => { if (WwiseBankOperations.FindItem(b, actId)?.Item is Action { ActionParams: Active { SpecificParams: PauseResume p } }) p.Flags.ApplyToStateTransitions = val; })));
                    specPanel.Children.Add(MakeCheckRow("Apply to Dynamic Sequence", pr.Flags.ApplyToDynamicSequence, !ro, val =>
                        host.CommitEdit("Toggle ApplyToDynamicSequence", b => { if (WwiseBankOperations.FindItem(b, actId)?.Item is Action { ActionParams: Active { SpecificParams: PauseResume p } }) p.Flags.ApplyToDynamicSequence = val; })));
                }
                break;

            case SetState ss:
                specPanel.Children.Add(LabeledRow("State Group ID", MakeUIntBox(ss.StateGroupId, !ro, val =>
                    host.CommitEdit("Set StateGroupId", b => { if (WwiseBankOperations.FindItem(b, actId)?.Item is Action { ActionParams: SetState p }) p.StateGroupId = val; }))));
                specPanel.Children.Add(LabeledRow("Target State ID", MakeUIntBox(ss.TargetStateId, !ro, val =>
                    host.CommitEdit("Set TargetStateId", b => { if (WwiseBankOperations.FindItem(b, actId)?.Item is Action { ActionParams: SetState p }) p.TargetStateId = val; }))));
                break;

            case SetSwitch sw:
                specPanel.Children.Add(LabeledRow("Switch Group ID", MakeUIntBox(sw.SwitchGroupId, !ro, val =>
                    host.CommitEdit("Set SwitchGroupId", b => { if (WwiseBankOperations.FindItem(b, actId)?.Item is Action { ActionParams: SetSwitch p }) p.SwitchGroupId = val; }))));
                specPanel.Children.Add(LabeledRow("Switch State ID", MakeUIntBox(sw.SwitchStateId, !ro, val =>
                    host.CommitEdit("Set SwitchStateId", b => { if (WwiseBankOperations.FindItem(b, actId)?.Item is Action { ActionParams: SetSwitch p }) p.SwitchStateId = val; }))));
                break;

            case SetRTPC rtpc:
                specPanel.Children.Add(LabeledRow("RTPC ID", MakeUIntBox(rtpc.RTPCId, !ro, val =>
                    host.CommitEdit("Set RTPCId", b => { if (WwiseBankOperations.FindItem(b, actId)?.Item is Action { ActionParams: SetRTPC p }) p.RTPCId = val; }))));
                specPanel.Children.Add(LabeledRow("RTPC Value", MakeFloatBox(rtpc.RTPCValue, !ro, val =>
                    host.CommitEdit("Set RTPCValue", b => { if (WwiseBankOperations.FindItem(b, actId)?.Item is Action { ActionParams: SetRTPC p }) p.RTPCValue = val; }))));
                break;

            case Seek seek:
                specPanel.Children.Add(MakeCheckRow("Relative to Duration", seek.IsSeekRelativeToDuration, !ro, val =>
                    host.CommitEdit("Toggle Seek Relative", b => { if (WwiseBankOperations.FindItem(b, actId)?.Item is Action { ActionParams: Seek p }) p.IsSeekRelativeToDuration = val; })));
                specPanel.Children.Add(LabeledRow("Seek Value", MakeFloatBox(seek.SeekValue.Base, !ro, val =>
                    host.CommitEdit("Edit Seek Value", b => { if (WwiseBankOperations.FindItem(b, actId)?.Item is Action { ActionParams: Seek p }) p.SeekValue.Base = val; }))));
                specPanel.Children.Add(MakeCheckRow("Snap to Nearest Marker", seek.SnapToNearestMarker, !ro, val =>
                    host.CommitEdit("Toggle SnapToNearestMarker", b => { if (WwiseBankOperations.FindItem(b, actId)?.Item is Action { ActionParams: Seek p }) p.SnapToNearestMarker = val; })));
                break;

            default:
                specPanel.Children.Add(MutedText("No additional parameters for this action type."));
                break;
        }
        root.Children.Add(specCard);
    }

    private static bool HasBankData(ActionTypeValue t) => t is ActionTypeValue.Play or ActionTypeValue.PlayAndContinue;

    #endregion

    #region Sound Inspector

    private static void BuildSoundInspector(StackPanel root, IWwiseInspectorHost host, Sound snd, bool ro)
    {
        uint sndId = snd.Id;
        var mediaCard = BuildMediaSourceCard(host, "Audio Source", snd.BankSourceData, sndId, -1, ro,
            (desc, mutate) => host.CommitEdit(desc, b =>
            {
                if (WwiseBankOperations.FindItem(b, sndId)?.Item is Sound s) mutate(s.BankSourceData);
            }));
        var mediaPanel = (StackPanel)mediaCard.Child;
        mediaPanel.Children.Add(MakeCheckRow("Loop Indefinitely (Loop = 0)", WwiseBankOperations.IsLoopingIndefinitely(snd), !ro, val =>
            host.CommitEdit(val ? "Enable Infinite Loop" : "Disable Infinite Loop", b =>
            {
                if (WwiseBankOperations.FindItem(b, sndId)?.Item is Sound s)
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
        var sourcePluginHirc = isSourcePlugin && sid != 0 ? WwiseBankOperations.FindItem(host.DraftBank, sid) : null;
        var extSourcePluginRefs = isSourcePlugin && sourcePluginHirc == null && sid != 0
            ? host.CrossBankIndex?.FindOtherBanks(sid, host.BankExport)
            : null;
        var embFile = !isSourcePlugin ? host.DraftBank.EmbeddedFiles.FirstOrDefault(f => f.Id == sid) : null;
        var streamExp = !isSourcePlugin && host.Package != null ? WwisePackageSync.FindWwiseStreamExport(host.Package, sid) : null;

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
            infoText = $"Embedded WEM: {embFile.Data.Length:N0} bytes ({fmt})";
        }
        else if (streamExp != null)
        {
            infoText = $"Package WwiseStream: #{streamExp.UIndex} {streamExp.ObjectName.Instanced}";
        }
        panel.Children.Add(InfoBanner(infoText));

        var btns = new WrapPanel { Margin = new Thickness(0, 6, 0, 8) };
        if (sourcePluginHirc != null)
        {
            btns.Children.Add(MakeActionButton("Go to Source Plugin FX", EFontAwesomeIcon.Solid_Magic, true,
                () => host.SelectHircById(sid)));
        }
        else if (extSourcePluginRefs is { Count: > 0 })
        {
            var extBank = extSourcePluginRefs[0].BankExport;
            btns.Children.Add(MakeActionButton($"Open FX in {extBank.ObjectName.Instanced}", EFontAwesomeIcon.Solid_ExternalLinkAlt, true,
                () => host.OpenExternalHirc(extBank, sid)));
        }
        if (embFile != null || streamExp != null)
        {
            btns.Children.Add(MakeActionButton("Play Audio", EFontAwesomeIcon.Solid_Play, true,
                () => host.PlayMediaSource(sid, $"Source 0x{sid:X8}"), accent: true));
        }
        if (!ro)
        {
            btns.Children.Add(MakeActionButton("Import WAV & Assign…", EFontAwesomeIcon.Solid_FileImport, true,
                () => host.ImportWavForHirc(ownerHircId, musicTrackSourceIndex)));
        }
        panel.Children.Add(btns);

        // StreamType
        panel.Children.Add(LabeledRow("Stream Type", MakeEnumCombo(src.StreamType.Value, !ro, newType =>
        {
            commit($"Change StreamType to {newType}", s =>
            {
                s.StreamType.Value = newType;
                if (newType == StreamType.StreamTypeInner.PrefetchStreaming)
                    s.MediaInformation.Flags |= MediaInformation.MediaInformationFlags.Prefetch;
                else
                    s.MediaInformation.Flags &= ~MediaInformation.MediaInformationFlags.Prefetch;
            });
        })));

        // SourceId: inline editable ID + searchable picker (Embedded WEMs / Package Streams / Source Plugin FX / Custom ID)
        string sourceSummary = sid == 0
            ? "(None / 0)"
            : isSourcePlugin
                ? infoText
                : embFile != null
                    ? $"Embedded WEM · {embFile.Data.Length:N0} B (0x{sid:X8})"
                    : streamExp != null
                        ? $"WwiseStream #{streamExp.UIndex} · {streamExp.ObjectName.Instanced}"
                        : $"External / Custom Source ID (0x{sid:X8})";

        panel.Children.Add(MakeIdPickerRow(
            label: "Source ID",
            currentId: sid,
            resolvedSummary: sourceSummary,
            pickerTitle: "Select Audio Source ID (Embedded WEM, WwiseStream, Source Plugin FX, or Custom ID)",
            buildItems: () => BuildSourceIdPickerItems(host),
            defaultCategory: isSourcePlugin ? "Source Plugin FX" : null,
            enabled: !ro,
            onChange: newId =>
            {
                commit($"Set SourceId to 0x{newId:X8}", s =>
                {
                    s.MediaInformation.SourceId = newId;
                    var emb = host.DraftBank.EmbeddedFiles.FirstOrDefault(f => f.Id == newId);
                    if (emb != null && !WwiseBankOperations.IsSourcePlugin(s) && s.StreamType.Value != StreamType.StreamTypeInner.Streaming)
                        s.MediaInformation.InMemoryMediaSize = (uint)emb.Data.Length;
                });
            },
            onJump: sourcePluginHirc != null
                ? () => host.SelectHircById(sid)
                : extSourcePluginRefs is { Count: > 0 }
                    ? () => host.OpenExternalHirc(extSourcePluginRefs[0].BankExport, sid)
                    : null));

        panel.Children.Add(LabeledRow("In-Memory Size", MakeUIntBox(src.MediaInformation.InMemoryMediaSize, !ro, val =>
            commit("Set InMemoryMediaSize", s => s.MediaInformation.InMemoryMediaSize = val))));

        panel.Children.Add(LabeledRow("Plugin ID (Hex)", MakeHexUIntBox(src.Plugin.PluginId, !ro, val =>
            commit("Set PluginId", s => s.Plugin.PluginId = val))));

        var flags = src.MediaInformation.Flags;
        panel.Children.Add(MakeCheckRow("Language Specific", flags.HasFlag(MediaInformation.MediaInformationFlags.IsLanguageSpecific), !ro, val =>
            commit("Toggle IsLanguageSpecific", s => s.MediaInformation.Flags = SetFlag(s.MediaInformation.Flags, MediaInformation.MediaInformationFlags.IsLanguageSpecific, val))));
        panel.Children.Add(MakeCheckRow("Prefetch Flag", flags.HasFlag(MediaInformation.MediaInformationFlags.Prefetch), !ro, val =>
            commit("Toggle Prefetch", s => s.MediaInformation.Flags = SetFlag(s.MediaInformation.Flags, MediaInformation.MediaInformationFlags.Prefetch, val))));
        panel.Children.Add(MakeCheckRow("Non-Cachable", flags.HasFlag(MediaInformation.MediaInformationFlags.NonCachable), !ro, val =>
            commit("Toggle NonCachable", s => s.MediaInformation.Flags = SetFlag(s.MediaInformation.Flags, MediaInformation.MediaInformationFlags.NonCachable, val))));

        return card;
    }

    #endregion

    #region Shared NodeBaseParameters Inspector

    private static void BuildNodeBaseParametersSections(StackPanel root, IWwiseInspectorHost host, uint hircId, NodeBaseParameters nbp, bool ro)
    {
        void CommitNode(string desc, Action<NodeBaseParameters> mutate) =>
            host.CommitEdit(desc, b =>
            {
                if (WwiseBankOperations.FindItem(b, hircId)?.Item is IHasNode hasNode)
                    mutate(hasNode.NodeBaseParameters);
            });

        // 1. Routing & Hierarchy
        var routeCard = MakeSectionCard("Hierarchy & Bus Routing", WwisePalette.BusBrush, EFontAwesomeIcon.Solid_BroadcastTower);
        var routePanel = (StackPanel)routeCard.Child;

        var self = WwiseBankOperations.FindItem(host.DraftBank, hircId)?.Item;
        bool parentInBank = nbp.DirectParentId != 0 && WwiseBankOperations.FindItem(host.DraftBank, nbp.DirectParentId) != null;
        var extParentRefs = !parentInBank && nbp.DirectParentId != 0
            ? host.CrossBankIndex?.FindOtherBanks(nbp.DirectParentId, host.BankExport)
            : null;
        routePanel.Children.Add(MakeIdPickerRow(
            label: "Direct Parent",
            currentId: nbp.DirectParentId,
            resolvedSummary: DescribeHircOrBusId(host, nbp.DirectParentId, isBusHint: false),
            pickerTitle: "Select Direct Parent Container (or Custom ID)",
            buildItems: () => BuildDirectParentPickerItems(host, hircId, self),
            defaultCategory: "Current Bank",
            enabled: !ro,
            onChange: newParentId => host.CommitEdit($"Reparent {hircId} → {newParentId}", b => WwiseBankOperations.SetDirectParent(b, hircId, newParentId)),
            onJump: parentInBank
                ? () => host.SelectHircById(nbp.DirectParentId)
                : extParentRefs is { Count: > 0 }
                    ? () => host.OpenExternalHirc(extParentRefs[0].BankExport, nbp.DirectParentId)
                    : null));

        bool busInBank = nbp.OverrideBusId != 0 && WwiseBankOperations.FindItem(host.DraftBank, nbp.OverrideBusId) != null;
        var extBusRefs = !busInBank && nbp.OverrideBusId != 0
            ? host.CrossBankIndex?.FindOtherBanks(nbp.OverrideBusId, host.BankExport)
            : null;
        routePanel.Children.Add(MakeIdPickerRow(
            label: "Override Bus",
            currentId: nbp.OverrideBusId,
            resolvedSummary: DescribeHircOrBusId(host, nbp.OverrideBusId, isBusHint: true, zeroLabel: "(None / Inherit)"),
            pickerTitle: "Select Override Bus (Bank Buses, Known Init Buses, or Custom ID)",
            buildItems: () => BuildBusPickerItems(host),
            defaultCategory: null,
            enabled: !ro,
            onChange: newBusId => CommitNode($"Set OverrideBusId to {newBusId}", n => n.OverrideBusId = newBusId),
            onJump: busInBank
                ? () => host.SelectHircById(nbp.OverrideBusId)
                : extBusRefs is { Count: > 0 }
                    ? () => host.OpenExternalHirc(extBusRefs[0].BankExport, nbp.OverrideBusId)
                    : null));

        if (host.BusRouting != null)
        {
            var (effBus, isOwn) = host.BusRouting.ResolveBus(hircId);
            string effLabel = effBus == 0 ? "Master Audio Bus (default)" : host.NameResolver.FormatId(effBus);
            routePanel.Children.Add(MutedText($"Effective Bus: {effLabel} ({(isOwn ? "overridden here" : "inherited")})"));
        }
        root.Children.Add(routeCard);

        // 2. Audio Parameters (InitialParamsV62)
        root.Children.Add(BuildInitialParamsSection(host, "Audio Properties (Volume, Pitch, Filter, Attenuation)", nbp.InitialParams62, ro,
            (desc, mutate) => CommitNode(desc, n => mutate(n.InitialParams62)),
            quickProps: [PropId.Volume, PropId.Pitch, PropId.LPF, PropId.HPF, PropId.BusVolume, PropId.MakeUpGain, PropId.InitialDelay, PropId.Loop, PropId.AttenuationID]));

        // 3. Positioning
        var posExp = MakeExpander("Positioning & 3D Spatialization", isExpanded: nbp.PositioningChunk.HasPositioning || nbp.PositioningChunk.Has3DPositioning);
        var posPanel = new StackPanel();
        var pos = nbp.PositioningChunk;
        posPanel.Children.Add(MakeCheckRow("Override Parent Positioning", pos.HasPositioning, !ro, val =>
            CommitNode("Toggle Positioning Override", n => n.PositioningChunk.HasPositioning = val)));
        posPanel.Children.Add(MakeCheckRow("Enable 3D Spatialization", pos.Has3DPositioning, !ro, val =>
            CommitNode("Toggle 3D Spatialization", n => n.PositioningChunk.Has3DPositioning = val)));
        posPanel.Children.Add(LabeledRow("Speaker Panning", MakeEnumCombo(pos.PanningType, !ro, val =>
            CommitNode("Set Speaker Panning", n => n.PositioningChunk.PanningType = val))));
        posPanel.Children.Add(LabeledRow("3D Position Type", MakeEnumCombo(pos.PositionType, !ro, val =>
            CommitNode("Set 3D Position Type", n =>
            {
                n.PositioningChunk.PositionType = val;
                n.PositioningChunk.HasAutomation = val != PositioningChunk.PositionType3D.Emitter;
            }))));
        if (pos.Has3DPositioning)
        {
            posPanel.Children.Add(MakeCheckRow("Enable Attenuation", pos.Mode.HasFlag(SpatializationMode.EnableAttenuation), !ro, val =>
                CommitNode("Toggle EnableAttenuation", n => n.PositioningChunk.Mode = SetFlag(n.PositioningChunk.Mode, SpatializationMode.EnableAttenuation, val))));
            posPanel.Children.Add(MakeCheckRow("Hold Emitter Pos/Orient", pos.Mode.HasFlag(SpatializationMode.HoldEmitterPosAndOrient), !ro, val =>
                CommitNode("Toggle HoldEmitterPosAndOrient", n => n.PositioningChunk.Mode = SetFlag(n.PositioningChunk.Mode, SpatializationMode.HoldEmitterPosAndOrient, val))));
            posPanel.Children.Add(MakeCheckRow("Hold Listener Orient", pos.Mode.HasFlag(SpatializationMode.HoldListenerOrient), !ro, val =>
                CommitNode("Toggle HoldListenerOrient", n => n.PositioningChunk.Mode = SetFlag(n.PositioningChunk.Mode, SpatializationMode.HoldListenerOrient, val))));
            posPanel.Children.Add(MakeCheckRow("Enable Diffraction", pos.Mode.HasFlag(SpatializationMode.EnableDiffraction), !ro, val =>
                CommitNode("Toggle EnableDiffraction", n => n.PositioningChunk.Mode = SetFlag(n.PositioningChunk.Mode, SpatializationMode.EnableDiffraction, val))));
        }
        posExp.Content = posPanel;
        root.Children.Add(posExp);

        // 4. Advanced Settings (Voice Limiting / Virtual Voice / HDR)
        var advExp = MakeExpander("Advanced Settings (Voices & Priority)", isExpanded: false);
        var advPanel = new StackPanel();
        var adv = nbp.AdvSettingsParams;
        advPanel.Children.Add(LabeledRow("Max Instances", MakeUShortBox(adv.MaxNumInstance, !ro, val =>
            CommitNode("Set MaxNumInstance", n => n.AdvSettingsParams.MaxNumInstance = val))));
        advPanel.Children.Add(MakeCheckRow("Override Parent Max Instances", adv.IsMaxNumInstOverrideParent, !ro, val =>
            CommitNode("Toggle OverrideParentMaxInstances", n => n.AdvSettingsParams.IsMaxNumInstOverrideParent = val)));
        advPanel.Children.Add(MakeCheckRow("Kill Newest (unchecked = Kill Oldest)", adv.KillNewest, !ro, val =>
            CommitNode("Toggle KillNewest", n => n.AdvSettingsParams.KillNewest = val)));
        advPanel.Children.Add(MakeCheckRow("Use Virtual Voice Behavior", adv.UseVirtualBehavior, !ro, val =>
            CommitNode("Toggle UseVirtualBehavior", n => n.AdvSettingsParams.UseVirtualBehavior = val)));
        advPanel.Children.Add(LabeledRow("Virtual Queue", MakeEnumCombo(adv.QueueBehavior, !ro, val =>
            CommitNode("Set VirtualQueueBehavior", n => n.AdvSettingsParams.QueueBehavior = val))));
        advPanel.Children.Add(LabeledRow("Below Threshold", MakeEnumCombo(adv.ThresholdBehavior, !ro, val =>
            CommitNode("Set BelowThresholdBehavior", n => n.AdvSettingsParams.ThresholdBehavior = val))));
        advPanel.Children.Add(MakeCheckRow("Normalize Loudness", adv.NormalizeLoudness, !ro, val =>
            CommitNode("Toggle NormalizeLoudness", n => n.AdvSettingsParams.NormalizeLoudness = val)));
        advPanel.Children.Add(MakeCheckRow("Enable Envelope", adv.EnableEnvelope, !ro, val =>
            CommitNode("Toggle EnableEnvelope", n => n.AdvSettingsParams.EnableEnvelope = val)));
        advExp.Content = advPanel;
        root.Children.Add(advExp);

        // 5. Aux Sends, FX, States & RTPCs
        var auxExp = MakeExpander($"Aux Sends ({(nbp.AuxParams.HasAux ? 4 : 0)}), FX ({nbp.FxParams.FxChunks.Count}), States ({nbp.StateChunk.GroupChunks.Count}), RTPCs ({nbp.Rtpc.Rtpcs.Count})", isExpanded: false);
        var auxPanel = new StackPanel();
        auxPanel.Children.Add(MakeCheckRow("Override User Aux Sends", nbp.AuxParams.OverrideUserAuxSends, !ro, val =>
            CommitNode("Toggle OverrideUserAuxSends", n => n.AuxParams.OverrideUserAuxSends = val)));
        auxPanel.Children.Add(MakeCheckRow("Has Aux Bus Sends", nbp.AuxParams.HasAux, !ro, val =>
            CommitNode("Toggle HasAux", n => n.AuxParams.HasAux = val)));
        if (nbp.AuxParams.HasAux)
        {
            for (int i = 0; i < 4; i++)
            {
                int slot = i;
                uint auxId = i < nbp.AuxParams.AuxId.Length ? nbp.AuxParams.AuxId[i] : 0;
                bool auxInBank = auxId != 0 && WwiseBankOperations.FindItem(host.DraftBank, auxId) != null;
                auxPanel.Children.Add(MakeIdPickerRow(
                    label: $"Aux Bus {slot}",
                    currentId: auxId,
                    resolvedSummary: DescribeHircOrBusId(host, auxId, isBusHint: true, zeroLabel: "(None / 0)"),
                    pickerTitle: $"Select Aux Bus {slot}",
                    buildItems: () => BuildBusPickerItems(host),
                    defaultCategory: null,
                    enabled: !ro,
                    onChange: val => CommitNode($"Set AuxBus {slot}", n =>
                    {
                        if (n.AuxParams.AuxId.Length < 4) n.AuxParams.AuxId = new uint[4];
                        n.AuxParams.AuxId[slot] = val;
                    }),
                    onJump: auxInBank ? () => host.SelectHircById(auxId) : null));
            }
        }
        auxPanel.Children.Add(MakeCheckRow("Override Parent FX", nbp.FxParams.IsOverrideParentFx, !ro, val =>
            CommitNode("Toggle OverrideParentFx", n => n.FxParams.IsOverrideParentFx = val)));
        for (int i = 0; i < nbp.FxParams.FxChunks.Count; i++)
        {
            int fi = i;
            var fx = nbp.FxParams.FxChunks[i];
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            if (!ro)
            {
                var rm = SmallButton("✕", () => CommitNode("Remove FX Slot", n => n.FxParams.FxChunks.RemoveAt(fi)));
                DockPanel.SetDock(rm, Dock.Right);
                row.Children.Add(rm);
            }
            row.Children.Add(new TextBlock { Text = $"FX Slot {fx.FxIndex}: {host.NameResolver.FormatId(fx.Id)} ({(fx.IsShareSet ? "ShareSet" : "Custom")})", VerticalAlignment = VerticalAlignment.Center });
            auxPanel.Children.Add(row);
        }
        if (nbp.Rtpc.Rtpcs.Count > 0)
        {
            auxPanel.Children.Add(SectionSubHeader($"RTPC Curves ({nbp.Rtpc.Rtpcs.Count})"));
            for (int i = 0; i < nbp.Rtpc.Rtpcs.Count; i++)
            {
                int ri = i;
                var r = nbp.Rtpc.Rtpcs[i];
                var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                if (!ro)
                {
                    var rm = SmallButton("✕", () => CommitNode("Remove RTPC", n => n.Rtpc.Rtpcs.RemoveAt(ri)));
                    DockPanel.SetDock(rm, Dock.Right);
                    row.Children.Add(rm);
                }
                row.Children.Add(new TextBlock
                {
                    Text = $"{r.ParamId.ParamId?.ToString() ?? r.ParamId.ModParamId?.ToString() ?? $"Param {r.ParamId.CustomValue}"} ← RTPC {host.NameResolver.FormatId(r.RtpcId)} ({r.RtpcConversionTable.Graph.Count} pts)",
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                });
                auxPanel.Children.Add(row);
            }
        }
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
                    bool inBank = curRefId != 0 && WwiseBankOperations.FindItem(host.DraftBank, curRefId) != null;
                    editor = MakeCompactIdPicker(
                        currentId: curRefId,
                        pickerTitle: isAtt ? "Select Attenuation ShareSet (or Custom ID)" : "Select Attached FX Plugin (or Custom ID)",
                        buildItems: () => BuildShareSetPickerItems(host, isAtt ? HircType.Attenuation : HircType.FxShareSet),
                        enabled: !ro,
                        onChange: newId => commit($"Set {pid}", p => p.ParameterValues[idx] = InitialParamsV62.ParameterValue.FromRawUInt(newId)),
                        onJump: inBank ? () => host.SelectHircById(curRefId) : null);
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
                var combo = new ComboBox { ItemsSource = quickProps, SelectedIndex = 0 };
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
            host.CommitEdit(desc, b => { if (WwiseBankOperations.FindItem(b, id)?.Item is RandSeqContainer c) mutate(c); });

        var card = MakeSectionCard("Random / Sequence Settings", WwisePalette.ContainerBrush, EFontAwesomeIcon.Solid_Random);
        var panel = (StackPanel)card.Child;

        panel.Children.Add(LabeledRow("Container Mode", MakeEnumCombo(rs.Mode, !ro, v => CommitRs("Set Container Mode", c => c.Mode = v))));
        panel.Children.Add(LabeledRow("Random Mode", MakeEnumCombo(rs.RandomMode, !ro, v => CommitRs("Set Random Mode", c => c.RandomMode = v))));
        panel.Children.Add(LabeledRow("Loop Count (0=∞)", MakeUShortBox(rs.LoopCount, !ro, v => CommitRs("Set LoopCount", c => c.LoopCount = v))));
        panel.Children.Add(LabeledRow("Avoid Repeat", MakeUShortBox(rs.AvoidRepeatCount, !ro, v => CommitRs("Set AvoidRepeatCount", c => c.AvoidRepeatCount = v))));
        panel.Children.Add(LabeledRow("Transition Mode", MakeEnumCombo(rs.TransitionMode, !ro, v => CommitRs("Set TransitionMode", c => c.TransitionMode = v))));
        panel.Children.Add(LabeledRow("Transition (ms)", MakeFloatBox(rs.TransitionTime.Base, !ro, v => CommitRs("Set TransitionTime", c => c.TransitionTime.Base = v))));

        panel.Children.Add(MakeCheckRow("Continuous", rs.RanSeqFlags.IsContinuous, !ro, v => CommitRs("Toggle Continuous", c => c.RanSeqFlags.IsContinuous = v)));
        panel.Children.Add(MakeCheckRow("Reset Playlist Each Play", rs.RanSeqFlags.ResetPlayListAtEachPlay, !ro, v => CommitRs("Toggle ResetPlayListAtEachPlay", c => c.RanSeqFlags.ResetPlayListAtEachPlay = v)));
        panel.Children.Add(MakeCheckRow("Use Weights", rs.RanSeqFlags.IsUsingWeight, !ro, v => CommitRs("Toggle IsUsingWeight", c => c.RanSeqFlags.IsUsingWeight = v)));
        panel.Children.Add(MakeCheckRow("Global Scope", rs.RanSeqFlags.IsGlobal, !ro, v => CommitRs("Toggle IsGlobal", c => c.RanSeqFlags.IsGlobal = v)));
        panel.Children.Add(MakeCheckRow("Restart Backward", rs.RanSeqFlags.IsRestartBackward, !ro, v => CommitRs("Toggle IsRestartBackward", c => c.RanSeqFlags.IsRestartBackward = v)));

        root.Children.Add(card);

        // Playlist & Children
        var plCard = MakeSectionCard($"Children ({rs.Children.ChildrenValues.Count}) & Playlist ({rs.Playlist.Items.Count})", WwisePalette.ContainerBrush);
        var plPanel = (StackPanel)plCard.Child;
        for (int i = 0; i < rs.Playlist.Items.Count; i++)
        {
            int idx = i;
            var item = rs.Playlist.Items[i];
            var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            row.Children.Add(new TextBlock
            {
                Text = host.NameResolver.FormatId(item.Id),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            var wtBox = MakeIntBox(item.Weight, !ro, w => CommitRs("Edit Playlist Weight", c => c.Playlist.Items[idx].Weight = w));
            wtBox.ToolTip = "Playlist weight (50000 = standard 50%)";
            Grid.SetColumn(wtBox, 1);
            row.Children.Add(wtBox);

            var btns = new StackPanel { Orientation = Orientation.Horizontal };
            if (WwiseBankOperations.FindItem(host.DraftBank, item.Id) != null)
                btns.Children.Add(SmallButton("Go", () => host.SelectHircById(item.Id)));
            if (!ro)
                btns.Children.Add(SmallButton("✕", () => host.CommitEdit($"Remove child {item.Id}", b => WwiseBankOperations.SetDirectParent(b, item.Id, 0))));
            Grid.SetColumn(btns, 2);
            row.Children.Add(btns);
            plPanel.Children.Add(row);
        }
        AddChildPickerRow(plPanel, host, id, ro);
        root.Children.Add(plCard);

        BuildNodeBaseParametersSections(root, host, id, rs.NodeBaseParameters, ro);
    }

    private static void BuildSwitchContainerInspector(StackPanel root, IWwiseInspectorHost host, SwitchContainer sc, bool ro)
    {
        uint id = sc.Id;
        void CommitSc(string desc, Action<SwitchContainer> mutate) =>
            host.CommitEdit(desc, b => { if (WwiseBankOperations.FindItem(b, id)?.Item is SwitchContainer c) mutate(c); });

        var card = MakeSectionCard("Switch Container Settings", WwisePalette.SwitchBrush, EFontAwesomeIcon.Solid_CodeBranch);
        var panel = (StackPanel)card.Child;

        panel.Children.Add(LabeledRow("Group Type", MakeEnumCombo(sc.GroupType.Value, !ro, v => CommitSc("Set Switch GroupType", c => c.GroupType.Value = v))));
        panel.Children.Add(LabeledRow("Group ID", MakeUIntBox(sc.GroupId, !ro, v => CommitSc("Set Switch GroupId", c => c.GroupId = v))));
        panel.Children.Add(LabeledRow("Default Switch", MakeUIntBox(sc.DefaultSwitchId, !ro, v => CommitSc("Set DefaultSwitchId", c => c.DefaultSwitchId = v))));
        panel.Children.Add(MakeCheckRow("Continuous Validation", sc.IsContinuousValidation, !ro, v => CommitSc("Toggle ContinuousValidation", c => c.IsContinuousValidation = v)));

        // Switch Groups
        panel.Children.Add(SectionSubHeader($"Switch Assignments ({sc.SwitchGroups.Count})"));
        for (int i = 0; i < sc.SwitchGroups.Count; i++)
        {
            int gi = i;
            var grp = sc.SwitchGroups[i];
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            if (!ro)
            {
                var rm = SmallButton("✕", () => CommitSc("Remove Switch Group", c => c.SwitchGroups.RemoveAt(gi)));
                DockPanel.SetDock(rm, Dock.Right);
                row.Children.Add(rm);
            }
            string itemsDesc = string.Join(", ", grp.ItemIds.Select(cid => host.NameResolver.FormatId(cid)));
            row.Children.Add(new TextBlock
            {
                Text = $"Switch {host.NameResolver.FormatId(grp.Id)} → [{itemsDesc}]",
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            });
            panel.Children.Add(row);
        }

        if (!ro)
        {
            var addGrpBtn = MakeActionButton("Add Switch Assignment…", EFontAwesomeIcon.Solid_Plus, true, () =>
            {
                CommitSc("Add Switch Group", c => c.SwitchGroups.Add(new SwitchGroup { Id = c.DefaultSwitchId }));
            });
            addGrpBtn.Margin = new Thickness(0, 4, 0, 0);
            panel.Children.Add(addGrpBtn);
        }
        root.Children.Add(card);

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
        var card = MakeSectionCard($"Blend / Layer Container ({lc.Layers.Count} layers)", WwisePalette.ContainerBrush, EFontAwesomeIcon.Solid_LayerGroup);
        var panel = (StackPanel)card.Child;
        panel.Children.Add(MakeCheckRow("Continuous Validation", lc.IsContinuousValidation, !ro, val =>
            host.CommitEdit("Toggle IsContinuousValidation", b => { if (WwiseBankOperations.FindItem(b, id)?.Item is LayerContainer c) c.IsContinuousValidation = val; })));

        foreach (var layer in lc.Layers)
        {
            panel.Children.Add(KeyValueRow($"Layer {layer.Id}", $"RTPC {host.NameResolver.FormatId(layer.RtpcId)} · {layer.AssociatedChildren.Count} children"));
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
            if (WwiseBankOperations.FindItem(host.DraftBank, childId) != null)
            {
                var jump = SmallButton("Go", () => host.SelectHircById(childId));
                DockPanel.SetDock(jump, Dock.Right);
                row.Children.Add(jump);
            }
            row.Children.Add(new TextBlock
            {
                Text = host.NameResolver.FormatId(childId),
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
            var parent = WwiseBankOperations.FindItem(host.DraftBank, parentId)?.Item;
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

    #region Music Inspectors (MusicTrack, MusicSegment, MusicRandomSequence, MusicSwitch)

    private static void BuildMusicTrackInspector(StackPanel root, IWwiseInspectorHost host, MusicTrack mt, bool ro)
    {
        uint id = mt.Id;
        void CommitMt(string desc, Action<MusicTrack> mutate) =>
            host.CommitEdit(desc, b => { if (WwiseBankOperations.FindItem(b, id)?.Item is MusicTrack t) mutate(t); });

        var card = MakeSectionCard("Music Track Settings", WwisePalette.MusicBrush, EFontAwesomeIcon.Solid_Music);
        var panel = (StackPanel)card.Child;

        panel.Children.Add(LabeledRow("Track Type", MakeEnumCombo(mt.TrackType, !ro, v => CommitMt("Set MusicTrack Type", t => t.TrackType = v))));
        panel.Children.Add(LabeledRow("LookAhead (ms)", MakeIntBox(mt.LookAheadTime, !ro, v => CommitMt("Set LookAheadTime", t => t.LookAheadTime = v))));
        panel.Children.Add(LabeledRow("Sub-Tracks", MakeUIntBox(mt.NumSubTrack, !ro, v => CommitMt("Set NumSubTrack", t => t.NumSubTrack = v))));
        root.Children.Add(card);

        // Sources
        for (int i = 0; i < mt.Sources.Count; i++)
        {
            int si = i;
            root.Children.Add(BuildMediaSourceCard(host, $"Track Source #{si}", mt.Sources[si], id, si, ro,
                (desc, mutate) => CommitMt(desc, t => { if (si < t.Sources.Count) mutate(t.Sources[si]); })));
        }

        // Playlist Clips
        var plCard = MakeSectionCard($"Track Clips ({mt.Playlist.Count})", WwisePalette.MusicBrush);
        var plPanel = (StackPanel)plCard.Child;
        for (int i = 0; i < mt.Playlist.Count; i++)
        {
            int ci = i;
            var clip = mt.Playlist[i];
            plPanel.Children.Add(SectionSubHeader($"Clip #{ci} (Source 0x{clip.SourceId:X8})"));
            plPanel.Children.Add(LabeledRow("Source ID", MakeUIntBox(clip.SourceId, !ro, v => CommitMt("Set Clip SourceId", t => t.Playlist[ci].SourceId = v))));
            plPanel.Children.Add(LabeledRow("Play At (ms)", MakeDoubleBox(clip.PlayAt, !ro, v => CommitMt("Set Clip PlayAt", t => t.Playlist[ci].PlayAt = v))));
            plPanel.Children.Add(LabeledRow("Begin Trim (ms)", MakeDoubleBox(clip.BeginTrimOffset, !ro, v => CommitMt("Set BeginTrim", t => t.Playlist[ci].BeginTrimOffset = v))));
            plPanel.Children.Add(LabeledRow("End Trim (ms)", MakeDoubleBox(clip.EndTrimOffset, !ro, v => CommitMt("Set EndTrim", t => t.Playlist[ci].EndTrimOffset = v))));
            plPanel.Children.Add(LabeledRow("Src Duration (ms)", MakeDoubleBox(clip.SrcDuration, !ro, v => CommitMt("Set SrcDuration", t => t.Playlist[ci].SrcDuration = v))));
        }
        root.Children.Add(plCard);

        BuildNodeBaseParametersSections(root, host, id, mt.NodeBaseParameters, ro);
    }

    private static void BuildMusicSegmentInspector(StackPanel root, IWwiseInspectorHost host, MusicSegment seg, bool ro)
    {
        uint id = seg.Id;
        void CommitSeg(string desc, Action<MusicSegment> mutate) =>
            host.CommitEdit(desc, b => { if (WwiseBankOperations.FindItem(b, id)?.Item is MusicSegment s) mutate(s); });

        var card = MakeSectionCard("Music Segment", WwisePalette.MusicBrush, EFontAwesomeIcon.Solid_Stream);
        var panel = (StackPanel)card.Child;

        panel.Children.Add(LabeledRow("Duration (ms)", MakeDoubleBox(seg.Duration, !ro, v => CommitSeg("Set Segment Duration", s => s.Duration = v))));
        BuildMeterInfoFields(panel, seg.MusicNodeParams.MeterInfo, ro, (desc, m) => CommitSeg(desc, s => m(s.MusicNodeParams.MeterInfo)));

        // Markers
        panel.Children.Add(SectionSubHeader($"Cue Markers ({seg.Markers.Count})"));
        for (int i = 0; i < seg.Markers.Count; i++)
        {
            int mi = i;
            var mk = seg.Markers[i];
            var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var nameBox = new TextBox { Text = string.IsNullOrEmpty(mk.Name) ? $"Cue {mk.Id}" : mk.Name, IsEnabled = !ro };
            nameBox.LostFocus += (_, _) =>
            {
                if (nameBox.Text != mk.Name && !nameBox.Text.StartsWith("Cue ", StringComparison.Ordinal))
                    CommitSeg("Rename Marker", s => s.Markers[mi].Name = nameBox.Text);
            };
            row.Children.Add(nameBox);

            var posBox = MakeDoubleBox(mk.Position, !ro, v => CommitSeg("Move Marker", s => s.Markers[mi].Position = v));
            Grid.SetColumn(posBox, 1);
            row.Children.Add(posBox);

            if (!ro)
            {
                var rm = SmallButton("✕", () => CommitSeg("Remove Marker", s => s.Markers.RemoveAt(mi)));
                Grid.SetColumn(rm, 2);
                row.Children.Add(rm);
            }
            panel.Children.Add(row);
        }
        if (!ro)
        {
            var addMk = MakeActionButton("Add Cue Marker", EFontAwesomeIcon.Solid_Plus, true, () =>
                CommitSeg("Add Cue Marker", s => s.Markers.Add(new MusicMarker { Id = WwiseBankFactory.GenerateUniqueId(host.DraftBank), Position = 0, Name = "CustomCue" })));
            addMk.Margin = new Thickness(0, 6, 0, 0);
            panel.Children.Add(addMk);
        }

        root.Children.Add(card);
        root.Children.Add(BuildChildrenCard(host, id, seg.MusicNodeParams.Children.ChildrenValues, WwisePalette.MusicBrush, ro));
        BuildNodeBaseParametersSections(root, host, id, seg.NodeBaseParameters, ro);
    }

    private static void BuildMusicRanSeqInspector(StackPanel root, IWwiseInspectorHost host, MusicRandomSequence mrs, bool ro)
    {
        uint id = mrs.Id;
        void CommitMrs(string desc, Action<MusicRandomSequence> mutate) =>
            host.CommitEdit(desc, b => { if (WwiseBankOperations.FindItem(b, id)?.Item is MusicRandomSequence m) mutate(m); });

        var card = MakeSectionCard("Music Playlist Container", WwisePalette.MusicBrush, EFontAwesomeIcon.Solid_ListOl);
        var panel = (StackPanel)card.Child;
        BuildMeterInfoFields(panel, mrs.MusicTransNodeParams.MusicNodeParams.MeterInfo, ro,
            (desc, m) => CommitMrs(desc, x => m(x.MusicTransNodeParams.MusicNodeParams.MeterInfo)));

        panel.Children.Add(SectionSubHeader($"Playlist Entries ({mrs.Playlist.Count})"));
        for (int i = 0; i < mrs.Playlist.Count; i++)
        {
            int pi = i;
            var item = mrs.Playlist[i];
            string label = item.SegmentId == 0 ? $"Group #{pi} ({item.NumChildren} items)" : host.NameResolver.FormatId(item.SegmentId);
            var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            var loopBox = MakeShortBox(item.Loop, !ro, v => CommitMrs("Edit Playlist Loop", x => x.Playlist[pi].Loop = v));
            loopBox.ToolTip = "Loop count (0 = infinite)";
            Grid.SetColumn(loopBox, 1);
            row.Children.Add(loopBox);

            var wtBox = MakeUIntBox(item.Weight, !ro, v => CommitMrs("Edit Playlist Weight", x => x.Playlist[pi].Weight = v));
            wtBox.ToolTip = "Weight";
            Grid.SetColumn(wtBox, 2);
            row.Children.Add(wtBox);

            if (item.SegmentId != 0 && WwiseBankOperations.FindItem(host.DraftBank, item.SegmentId) != null)
            {
                var go = SmallButton("Go", () => host.SelectHircById(item.SegmentId));
                Grid.SetColumn(go, 3);
                row.Children.Add(go);
            }
            panel.Children.Add(row);
        }
        panel.Children.Add(MutedText($"Transition Rules: {mrs.MusicTransNodeParams.Rules.Count}"));
        root.Children.Add(card);

        root.Children.Add(BuildChildrenCard(host, id, mrs.MusicTransNodeParams.MusicNodeParams.Children.ChildrenValues, WwisePalette.MusicBrush, ro));
        BuildNodeBaseParametersSections(root, host, id, mrs.NodeBaseParameters, ro);
    }

    private static void BuildMusicSwitchInspector(StackPanel root, IWwiseInspectorHost host, MusicSwitch ms, bool ro)
    {
        uint id = ms.Id;
        void CommitMs(string desc, Action<MusicSwitch> mutate) =>
            host.CommitEdit(desc, b => { if (WwiseBankOperations.FindItem(b, id)?.Item is MusicSwitch m) mutate(m); });

        var card = MakeSectionCard("Music Switch Container", WwisePalette.MusicBrush, EFontAwesomeIcon.Solid_Sitemap);
        var panel = (StackPanel)card.Child;
        panel.Children.Add(MakeCheckRow("Continue Playback", ms.IsContinuePlayback, !ro, v => CommitMs("Toggle ContinuePlayback", m => m.IsContinuePlayback = v)));
        BuildMeterInfoFields(panel, ms.MusicTransNodeParams.MusicNodeParams.MeterInfo, ro,
            (desc, m) => CommitMs(desc, x => m(x.MusicTransNodeParams.MusicNodeParams.MeterInfo)));

        panel.Children.Add(SectionSubHeader($"Switch/State Arguments ({ms.Arguments.Count})"));
        for (int i = 0; i < ms.Arguments.Count; i++)
        {
            string kind = i < ms.GroupTypes.Count && ms.GroupTypes[i] == 1 ? "State" : "Switch";
            panel.Children.Add(KeyValueRow($"Arg {i} ({kind})", host.NameResolver.FormatId(ms.Arguments[i])));
        }
        panel.Children.Add(KeyValueRow("Decision Tree Nodes", $"{ms.DecisionTree.Count} ({ms.MusicTransNodeParams.Rules.Count} transition rules)"));
        root.Children.Add(card);

        root.Children.Add(BuildChildrenCard(host, id, ms.MusicTransNodeParams.MusicNodeParams.Children.ChildrenValues, WwisePalette.MusicBrush, ro));
        BuildNodeBaseParametersSections(root, host, id, ms.NodeBaseParameters, ro);
    }

    private static void BuildMeterInfoFields(StackPanel panel, MusicMeterInfo meter, bool ro, Action<string, Action<MusicMeterInfo>> commit)
    {
        panel.Children.Add(LabeledRow("Tempo (BPM)", MakeFloatBox(meter.Tempo, !ro, v => commit("Set Tempo", m => m.Tempo = v))));
        panel.Children.Add(LabeledRow("Grid Period (ms)", MakeDoubleBox(meter.GridPeriod, !ro, v => commit("Set GridPeriod", m => m.GridPeriod = v))));
        panel.Children.Add(LabeledRow("Time Signature", new TextBlock { Text = $"{meter.TimeSigNumBeatsBar} / {meter.TimeSigBeatValue}", VerticalAlignment = VerticalAlignment.Center }));
    }

    #endregion

    #region Bus, Attenuation, State, FX Inspectors

    private static void BuildBusInspector(StackPanel root, IWwiseInspectorHost host, Bus bus, bool isAux, bool ro)
    {
        uint id = bus.Id;
        void CommitBus(string desc, Action<Bus> mutate) =>
            host.CommitEdit(desc, b => { if (WwiseBankOperations.FindItem(b, id)?.Item is Bus target) mutate(target); });

        var card = MakeSectionCard(isAux ? "Auxiliary Bus" : "Audio Bus", WwisePalette.BusBrush, EFontAwesomeIcon.Solid_BroadcastTower);
        var panel = (StackPanel)card.Child;

        bool parentBusInBank = bus.OverrideBusId != 0 && WwiseBankOperations.FindItem(host.DraftBank, bus.OverrideBusId) != null;
        var extParentBusRefs = !parentBusInBank && bus.OverrideBusId != 0
            ? host.CrossBankIndex?.FindOtherBanks(bus.OverrideBusId, host.BankExport)
            : null;
        panel.Children.Add(MakeIdPickerRow(
            label: "Parent Bus",
            currentId: bus.OverrideBusId,
            resolvedSummary: DescribeHircOrBusId(host, bus.OverrideBusId, isBusHint: true, zeroLabel: "(None / Master)"),
            pickerTitle: "Select Parent Bus (Bank Buses, Known Init Buses, or Custom ID)",
            buildItems: () => BuildBusPickerItems(host, excludeId: id),
            defaultCategory: null,
            enabled: !ro,
            onChange: newParent => CommitBus($"Set Parent Bus to {newParent}", b => b.OverrideBusId = newParent),
            onJump: parentBusInBank
                ? () => host.SelectHircById(bus.OverrideBusId)
                : extParentBusRefs is { Count: > 0 }
                    ? () => host.OpenExternalHirc(extParentBusRefs[0].BankExport, bus.OverrideBusId)
                    : null));

        if (bus.OverrideBusId == 0)
            panel.Children.Add(LabeledRow("Device Shareset", MakeUIntBox(bus.IdDeviceShareset, !ro, v => CommitBus("Set DeviceShareset", b => b.IdDeviceShareset = v))));

        panel.Children.Add(LabeledRow("Max Instances", MakeUShortBox(bus.MaxNumInstance, !ro, v => CommitBus("Set Bus MaxNumInstance", b => b.MaxNumInstance = v))));
        panel.Children.Add(LabeledRow("Recovery (ms)", MakeUIntBox(bus.RecoveryTime, !ro, v => CommitBus("Set Bus RecoveryTime", b => b.RecoveryTime = v))));
        panel.Children.Add(LabeledRow("Max Duck (dB)", MakeFloatBox(bus.MaxDuckVolume, !ro, v => CommitBus("Set MaxDuckVolume", b => b.MaxDuckVolume = v))));
        panel.Children.Add(MakeCheckRow("Enable HDR", bus.HdrFlags.HasFlag(BusHdrFlags.EnableHdr), !ro, v =>
            CommitBus("Toggle Bus EnableHDR", b => b.HdrFlags = SetFlag(b.HdrFlags, BusHdrFlags.EnableHdr, v))));
        panel.Children.Add(MakeCheckRow("Kill Newest", bus.AdvFlags.HasFlag(BusAdvFlags.KillNewest), !ro, v =>
            CommitBus("Toggle Bus KillNewest", b => b.AdvFlags = SetFlag(b.AdvFlags, BusAdvFlags.KillNewest, v))));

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
            var editor = MakeFloatBox(val.RawFloat, !ro, v => CommitBus($"Set Bus {propId}", b => b.PropBundle.ParameterValues[pi] = InitialParamsV62.ParameterValue.FromRawFloat(v)));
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

        // Ducking List
        if (bus.Ducks.Count > 0 || !ro)
        {
            panel.Children.Add(SectionSubHeader($"Auto-Ducking Targets ({bus.Ducks.Count})"));
            for (int i = 0; i < bus.Ducks.Count; i++)
            {
                int di = i;
                var duck = bus.Ducks[i];
                var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                if (!ro)
                {
                    var rm = SmallButton("✕", () => CommitBus("Remove Duck Target", b => b.Ducks.RemoveAt(di)));
                    DockPanel.SetDock(rm, Dock.Right);
                    row.Children.Add(rm);
                }
                var volBox = MakeFloatBox(duck.DuckVolume, !ro, v => CommitBus("Edit Duck Volume", b => b.Ducks[di].DuckVolume = v));
                volBox.Width = 65;
                volBox.ToolTip = "Duck Volume (dB)";
                DockPanel.SetDock(volBox, Dock.Right);
                row.Children.Add(volBox);

                row.Children.Add(new TextBlock
                {
                    Text = $"{host.NameResolver.FormatId(duck.BusId)} ({duck.FadeOutTime}/{duck.FadeInTime}ms)",
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                panel.Children.Add(row);
            }
        }

        root.Children.Add(card);
    }

    private static void BuildAttenuationInspector(StackPanel root, IWwiseInspectorHost host, Attenuation att, bool ro)
    {
        uint id = att.Id;
        void CommitAtt(string desc, Action<Attenuation> mutate) =>
            host.CommitEdit(desc, b => { if (WwiseBankOperations.FindItem(b, id)?.Item is Attenuation a) mutate(a); });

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

        for (int ci = 0; ci < att.Curves.Count; ci++)
        {
            int curveIdx = ci;
            var curve = att.Curves[ci];
            panel.Children.Add(SectionSubHeader($"Distance Curve #{ci} ({curve.Graph.Count} points, {curve.Scaling.Value})"));

            // Visual curve preview
            panel.Children.Add(BuildCurvePreview(curve.Graph));

            for (int pi = 0; pi < curve.Graph.Count; pi++)
            {
                int ptIdx = pi;
                var pt = curve.Graph[pi];
                var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(95) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var fromBox = MakeFloatBox(pt.From, !ro, v => CommitAtt("Edit Curve Distance", a => a.Curves[curveIdx].Graph[ptIdx].From = v));
                fromBox.ToolTip = "Distance (X)";
                row.Children.Add(fromBox);

                var toBox = MakeFloatBox(pt.To, !ro, v => CommitAtt("Edit Curve Value", a => a.Curves[curveIdx].Graph[ptIdx].To = v));
                toBox.ToolTip = "Value / dB (Y)";
                toBox.Margin = new Thickness(4, 0, 4, 0);
                Grid.SetColumn(toBox, 1);
                row.Children.Add(toBox);

                var interpBox = MakeEnumCombo(pt.Interp, !ro, v => CommitAtt("Edit Curve Interp", a => a.Curves[curveIdx].Graph[ptIdx].Interp = v));
                Grid.SetColumn(interpBox, 2);
                row.Children.Add(interpBox);

                if (!ro && curve.Graph.Count > 2)
                {
                    var rm = SmallButton("✕", () => CommitAtt("Remove Curve Point", a => a.Curves[curveIdx].Graph.RemoveAt(ptIdx)));
                    Grid.SetColumn(rm, 3);
                    row.Children.Add(rm);
                }
                panel.Children.Add(row);
            }

            if (!ro)
            {
                var addPt = SmallButton("+ Add Point", () => CommitAtt("Add Curve Point", a =>
                {
                    var last = a.Curves[curveIdx].Graph.LastOrDefault();
                    a.Curves[curveIdx].Graph.Add(new RtpcGraphItem
                    {
                        From = (last?.From ?? 0f) + 25f,
                        To = last?.To ?? -24f,
                        Interp = CurveInterpolation.Linear
                    });
                }));
                addPt.HorizontalAlignment = HorizontalAlignment.Left;
                addPt.Margin = new Thickness(0, 4, 0, 6);
                panel.Children.Add(addPt);
            }
        }

        root.Children.Add(card);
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

            foreach (var p in points.OrderBy(pt => pt.From))
            {
                double x = 8 + (p.From - minX) / (maxX - minX) * (width - 16);
                double y = (height - 8) - (p.To - minY) / (maxY - minY) * (height - 16);
                poly.Points.Add(new Point(x, y));

                var dot = new Ellipse { Width = 6, Height = 6, Fill = WwisePalette.ActionBrush };
                Canvas.SetLeft(dot, x - 3);
                Canvas.SetTop(dot, y - 3);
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

    private static void BuildStateInspector(StackPanel root, IWwiseInspectorHost host, State state, bool ro)
    {
        uint id = state.Id;
        void CommitState(string desc, Action<State> mutate) =>
            host.CommitEdit(desc, b => { if (WwiseBankOperations.FindItem(b, id)?.Item is State s) mutate(s); });

        var card = MakeSectionCard($"State Properties ({state.Prop.PropIds.Count})", WwisePalette.ShareSetBrush, EFontAwesomeIcon.Solid_ToggleOn);
        var panel = (StackPanel)card.Child;

        for (int i = 0; i < state.Prop.PropIds.Count && i < state.Prop.PropValues.Count; i++)
        {
            int idx = i;
            var propId = state.Prop.PropIds[i].ParamId;
            var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            row.Children.Add(FieldLabel(propId?.ToString() ?? $"Custom {state.Prop.PropIds[i].CustomValue}"));
            var valBox = MakeFloatBox(state.Prop.PropValues[i], !ro, v => CommitState($"Set State {propId}", s => s.Prop.PropValues[idx] = v));
            Grid.SetColumn(valBox, 1);
            row.Children.Add(valBox);

            if (!ro)
            {
                var rm = SmallButton("✕", () => CommitState($"Remove State {propId}", s =>
                {
                    s.Prop.PropIds.RemoveAt(idx);
                    s.Prop.PropValues.RemoveAt(idx);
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
            var combo = new ComboBox { ItemsSource = Enum.GetValues<ParameterId.RtpcParameterId>(), SelectedIndex = 0 };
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
        var card = MakeSectionCard(fx.HircType.ToString(), WwisePalette.FxBrush, EFontAwesomeIcon.Solid_Magic);
        var panel = (StackPanel)card.Child;

        string knownName = WwiseBankOperations.GetKnownPluginName(fx.Plugin);
        if (!string.IsNullOrEmpty(knownName))
            panel.Children.Add(KeyValueRow("Plugin", knownName));
        panel.Children.Add(LabeledRow("Plugin ID (Hex)", MakeHexUIntBox(fx.Plugin.PluginId, !ro, v =>
            host.CommitEdit("Edit FX PluginId", b => { if (WwiseBankOperations.FindItem(b, id)?.Item is FxBase f) f.Plugin.PluginId = v; }))));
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
        panel.Children.Add(KeyValueRow("Company / Type", $"Company {fx.Plugin.CompanyId} · {typeName} ({fx.Plugin.PluginType})"));
        panel.Children.Add(KeyValueRow("Parameter Bytes", $"{fx.PluginParameters.ParamSize} bytes"));
        panel.Children.Add(KeyValueRow("Media Map Items", fx.Media.Count.ToString()));
        panel.Children.Add(KeyValueRow("RTPCs", fx.RtpcParameterNodeBase.Rtpcs.Count.ToString()));
        root.Children.Add(card);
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
            uint originalId = container.Item.Id;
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
                    host.CommitEdit($"Patch raw hex on HIRC {originalId}", b =>
                    {
                        int index = b.HIRC.Items.FindIndex(x => x.Item.Id == originalId);
                        if (index >= 0) b.HIRC.Items[index] = deserialized;
                    });
                    host.SelectHircById(deserialized.Item.Id);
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
        string name = host.NameResolver.TryResolve(c.Item.Id, out string rn) ? rn : $"{typeLabel} {c.Item.Id}";
        string subtitle = category;
        if (c.Item is Action a)
            subtitle = $"{a.Type.Value} → {host.NameResolver.FormatId(a.TargetId)}";
        else if (c.Item is Sound s && WwiseBankOperations.IsSourcePlugin(s.BankSourceData))
            subtitle = WwiseBankOperations.GetKnownPluginName(s.BankSourceData.Plugin) ?? "Source Plugin";
        else if (c.Item is FxBase fx)
            subtitle = WwiseBankOperations.GetKnownPluginName(fx.Plugin) ?? $"Plugin 0x{fx.Plugin.PluginId:X8}";
        return WwisePickerItem.Create(c.Item.Id, name, category, typeLabel, subtitle, icon, brush);
    }

    private static WwisePickerItem MakePickerItemFromExternal(IWwiseInspectorHost host, WwiseExternalHircRef ext)
    {
        var (typeLabel, brush, icon) = WwiseGraphNode.GetPresentation(ext.Type);
        string name = host.NameResolver.TryResolve(ext.HircId, out string rn) ? rn : $"{typeLabel} {ext.HircId}";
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

        if (host.Package != null)
        {
            var seenStreams = new HashSet<uint>();
            foreach (var exp in host.Package.Exports)
            {
                if (exp.IsDefaultObject || exp.ClassName != "WwiseStream") continue;
                uint expId = unchecked((uint)(exp.GetProperty<IntProperty>("Id")?.Value ?? 0));
                if (expId == 0 || !seenStreams.Add(expId)) continue;
                string fn = exp.GetProperty<NameProperty>("Filename")?.Value.Instanced;
                string storage = string.IsNullOrEmpty(fn) ? "PCC-stored" : $"{fn}.afc";
                list.Add(WwisePickerItem.Create(expId, exp.ObjectName.Instanced, "Package Stream", "Stream",
                    $"Export #{exp.UIndex} · {storage}", EFontAwesomeIcon.Solid_FileAudio, WwisePalette.StreamBrush));
            }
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

    private static string DescribeHircOrBusId(IWwiseInspectorHost host, uint id, bool isBusHint, string zeroLabel = "(None / 0)")
    {
        if (id == 0) return zeroLabel;
        var local = WwiseBankOperations.FindItem(host.DraftBank, id);
        if (local != null)
        {
            var (lbl, _, _) = WwiseGraphNode.GetPresentation(local.Type.Value);
            return host.NameResolver.TryResolve(id, out string rn)
                ? $"{rn} [{lbl}]"
                : $"{lbl} {id} (in this bank)";
        }

        string extSummary = host.CrossBankIndex?.FormatExternalSummary(id, host.BankExport, host.NameResolver);
        if (!string.IsNullOrEmpty(extSummary))
            return extSummary;

        if (host.NameResolver.TryResolve(id, out string resolved))
            return isBusHint ? $"{resolved} (Known Bus)" : $"{resolved} (External)";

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

    private static TextBox MakeFloatBox(float current, bool enabled, Action<float> onCommit)
    {
        var tb = new TextBox { Text = current.ToString("0.###", CultureInfo.InvariantCulture), IsEnabled = enabled };
        void Commit()
        {
            if (float.TryParse(tb.Text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && Math.Abs(v - current) > 1e-6f)
                onCommit(v);
            else
                tb.Text = current.ToString("0.###", CultureInfo.InvariantCulture);
        }
        tb.LostFocus += (_, _) => Commit();
        tb.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) { Commit(); e.Handled = true; } };
        return tb;
    }

    private static TextBox MakeDoubleBox(double current, bool enabled, Action<double> onCommit)
    {
        var tb = new TextBox { Text = current.ToString("0.###", CultureInfo.InvariantCulture), IsEnabled = enabled };
        void Commit()
        {
            if (double.TryParse(tb.Text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && Math.Abs(v - current) > 1e-6)
                onCommit(v);
            else
                tb.Text = current.ToString("0.###", CultureInfo.InvariantCulture);
        }
        tb.LostFocus += (_, _) => Commit();
        tb.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) { Commit(); e.Handled = true; } };
        return tb;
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
