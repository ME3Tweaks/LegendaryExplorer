using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using FontAwesome5;
using LegendaryExplorerCore.Sound.Wwise;
using ME3Tweaks.Wwiser.Model.Hierarchy;
using ME3Tweaks.Wwiser.Model.Hierarchy.Enums;
using ME3Tweaks.Wwiser.Model.RTPC;

namespace LegendaryExplorer.Tools.WwiseEditor;

public static partial class WwiseInspectorBuilder
{
    #region Music Inspectors (MusicTrack, MusicSegment, MusicRandomSequence, MusicSwitch)

    private static void BuildMusicTrackInspector(StackPanel root, IWwiseInspectorHost host, MusicTrack mt, bool ro)
    {
        uint id = mt.Id;
        void CommitMt(string desc, Action<MusicTrack> mutate) =>
            host.CommitEdit(desc, b => { if (WwiseBankOperations.FindItem(b, id, WwiseHircNamespace.AudioNode)?.Item is MusicTrack t) mutate(t); });

        var card = MakeSectionCard("Music Track Settings", WwisePalette.MusicBrush, EFontAwesomeIcon.Solid_Music);
        var panel = (StackPanel)card.Child;

        panel.Children.Add(LabeledRow("Track Type", MakeEnumCombo(mt.TrackType, !ro, v => CommitMt("Set MusicTrack Type", t =>
        {
            t.TrackType = v;
            if (v == MusicTrackType.Switch)
                t.SwitchParams ??= new MusicTrackSwitchParams();
        }))));
        panel.Children.Add(LabeledRow("Track Flags", MakeHexByteBox(mt.Flags, !ro, v => CommitMt("Set MusicTrack Flags", t => t.Flags = v))));
        panel.Children.Add(LabeledRow("LookAhead (ms)", MakeIntBox(mt.LookAheadTime, !ro, v => CommitMt("Set LookAheadTime", t => t.LookAheadTime = v))));
        var subTracksBox = MakeUIntBox(mt.NumSubTrack, !ro && mt.Playlist.Count > 0, v => CommitMt("Set NumSubTrack", t => t.NumSubTrack = v));
        if (mt.Playlist.Count == 0)
            subTracksBox.ToolTip = "Wwise only serializes Sub-Tracks when this track has at least one playlist clip.";
        panel.Children.Add(LabeledRow("Sub-Tracks", subTracksBox));
        root.Children.Add(card);

        // MusicTrack SwitchParams (serialized when TrackType == Switch)
        if (mt.TrackType == MusicTrackType.Switch && mt.SwitchParams != null)
        {
            var swCard = MakeSectionCard("Music Track Switch Params", WwisePalette.SwitchBrush, EFontAwesomeIcon.Solid_CodeBranch);
            var swPanel = (StackPanel)swCard.Child;
            var sp = mt.SwitchParams;

            swPanel.Children.Add(LabeledRow("Group Type", MakeEnumCombo(
                sp.GroupType == 1 ? GroupType.GroupTypeInner.State : GroupType.GroupTypeInner.Switch, !ro,
                v => CommitMt("Set Track Switch GroupType", t => t.SwitchParams.GroupType = (byte)(v == GroupType.GroupTypeInner.State ? 1 : 0)))));
            swPanel.Children.Add(LabeledRow("Group ID", MakeUIntBox(sp.GroupId, !ro, v => CommitMt("Set Track Switch GroupId", t => t.SwitchParams.GroupId = v))));
            swPanel.Children.Add(LabeledRow("Default Switch", MakeUIntBox(sp.DefaultSwitch, !ro, v => CommitMt("Set Track DefaultSwitch", t => t.SwitchParams.DefaultSwitch = v))));

            swPanel.Children.Add(SectionSubHeader($"Sub-Track Switch Associations ({sp.SwitchAssocs.Count})"));
            for (int i = 0; i < sp.SwitchAssocs.Count; i++)
            {
                int ai = i;
                var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(FieldLabel($"Sub-Track {i}"));
                var box = MakeUIntBox(sp.SwitchAssocs[i], !ro, v => CommitMt("Set Track Switch Assoc", t => { if (ai < t.SwitchParams.SwitchAssocs.Count) t.SwitchParams.SwitchAssocs[ai] = v; }));
                Grid.SetColumn(box, 1);
                row.Children.Add(box);
                if (!ro)
                {
                    var rm = SmallButton("✕", () => CommitMt("Remove Track Switch Assoc", t => { if (ai < t.SwitchParams.SwitchAssocs.Count) t.SwitchParams.SwitchAssocs.RemoveAt(ai); }));
                    Grid.SetColumn(rm, 2);
                    row.Children.Add(rm);
                }
                swPanel.Children.Add(row);
            }
            if (!ro)
            {
                var addAssoc = SmallButton("+ Add Switch Assoc", () => CommitMt("Add Track Switch Assoc", t => t.SwitchParams.SwitchAssocs.Add(0)));
                addAssoc.HorizontalAlignment = HorizontalAlignment.Left;
                addAssoc.Margin = new Thickness(0, 4, 0, 0);
                swPanel.Children.Add(addAssoc);
            }
            root.Children.Add(swCard);
        }

        // Sources (with Add / Remove Source)
        var srcExp = MakeExpander($"Track Sources ({mt.Sources.Count})", isExpanded: mt.Sources.Count > 0);
        var srcPanel = new StackPanel();
        if (mt.Sources.Count == 0)
        {
            srcPanel.Children.Add(MutedText("No audio sources on this Music Track."));
        }
        else
        {
            for (int i = 0; i < mt.Sources.Count; i++)
            {
                int si = i;
                var srcCard = BuildMediaSourceCard(host, $"Track Source #{si}", mt.Sources[si], id, si, ro,
                    (desc, mutate) => CommitMt(desc, t => { if (si < t.Sources.Count) mutate(t.Sources[si]); }));
                if (!ro && srcCard.Child is StackPanel sp)
                {
                    var rmSrc = SmallButton("Remove Source", () => CommitMt($"Remove Track Source #{si}", t => { if (si < t.Sources.Count) t.Sources.RemoveAt(si); }));
                    rmSrc.HorizontalAlignment = HorizontalAlignment.Right;
                    rmSrc.Margin = new Thickness(0, 4, 0, 0);
                    sp.Children.Add(rmSrc);
                }
                srcPanel.Children.Add(srcCard);
            }
        }
        if (!ro)
        {
            var addSrcBtn = MakeActionButton("+ Add Track Source", EFontAwesomeIcon.Solid_Plus, true, () =>
                CommitMt("Add Track Source", t => t.Sources.Add(WwiseBankFactory.CreateMediaSource(0))));
            addSrcBtn.HorizontalAlignment = HorizontalAlignment.Left;
            addSrcBtn.Margin = new Thickness(0, 4, 0, 2);
            srcPanel.Children.Add(addSrcBtn);
        }
        srcExp.Content = srcPanel;
        root.Children.Add(srcExp);

        // Playlist Clips (full fields + Add / Remove Clip)
        var plExp = MakeExpander($"Track Clips ({mt.Playlist.Count})", isExpanded: mt.Playlist.Count > 0);
        var plPanel = new StackPanel();
        if (mt.Playlist.Count == 0)
        {
            plPanel.Children.Add(MutedText("No timeline clips on this Music Track."));
        }
        else
        {
            for (int i = 0; i < mt.Playlist.Count; i++)
            {
                int ci = i;
                var clip = mt.Playlist[i];
                var cCard = MakeSubCard(out var cStack);

                var hdr = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
                if (!ro)
                {
                    var rm = SmallButton("✕", () => CommitMt($"Remove Track Clip #{ci}", t => { if (ci < t.Playlist.Count) t.Playlist.RemoveAt(ci); }));
                    DockPanel.SetDock(rm, Dock.Right);
                    hdr.Children.Add(rm);
                }
                hdr.Children.Add(new TextBlock
                {
                    Text = $"Clip #{ci} · Sub-Track {clip.TrackId} · Source 0x{clip.SourceId:X8}",
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center
                });
                cStack.Children.Add(hdr);

                cStack.Children.Add(LabeledRow("Sub-Track ID", MakeUIntBox(clip.TrackId, !ro, v => CommitMt("Set Clip TrackId", t => { if (ci < t.Playlist.Count) t.Playlist[ci].TrackId = v; })), labelWidth: 96));
                cStack.Children.Add(LabeledRow("Source ID", MakeCompactIdPicker(
                    currentId: clip.SourceId,
                    pickerTitle: "Select Clip Source ID",
                    buildItems: () => BuildSourceIdPickerItems(host),
                    enabled: !ro,
                    onChange: v => CommitMt("Set Clip SourceId", t => { if (ci < t.Playlist.Count) t.Playlist[ci].SourceId = v; }),
                    onJump: null), labelWidth: 96));
                cStack.Children.Add(LabeledRow("Event ID", MakeUIntBox(clip.EventId, !ro, v => CommitMt("Set Clip EventId", t => { if (ci < t.Playlist.Count) t.Playlist[ci].EventId = v; })), labelWidth: 96));
                var playAtBox = MakeDoubleBox(clip.PlayAt, !ro, v => CommitMt("Set Clip PlayAt", t => { if (ci < t.Playlist.Count) t.Playlist[ci].PlayAt = v; }));
                playAtBox.ToolTip = "Timeline offset where the un-trimmed source starts (may be negative when Begin Trim > 0). Audible clip starts at Play At + Begin Trim.";
                cStack.Children.Add(LabeledRow("Play At (ms)", playAtBox, labelWidth: 96));

                var beginTrimBox = MakeDoubleBox(clip.BeginTrimOffset, !ro, v => CommitMt("Set BeginTrim", t => { if (ci < t.Playlist.Count) t.Playlist[ci].BeginTrimOffset = v; }));
                beginTrimBox.ToolTip = "Audio skipped from the start of the source (positive trims leading audio).";
                cStack.Children.Add(LabeledRow("Begin Trim (ms)", beginTrimBox, labelWidth: 96));

                var endTrimBox = MakeDoubleBox(clip.EndTrimOffset, !ro, v => CommitMt("Set EndTrim", t => { if (ci < t.Playlist.Count) t.Playlist[ci].EndTrimOffset = v; }));
                endTrimBox.ToolTip = "Offset from the end of the source (negative trims trailing audio; positive extends/loops the source). Audible clip ends at Play At + Src Duration + End Trim.";
                cStack.Children.Add(LabeledRow("End Trim (ms)", endTrimBox, labelWidth: 96));

                var srcDurBox = MakeDoubleBox(clip.SrcDuration, !ro, v => CommitMt("Set SrcDuration", t => { if (ci < t.Playlist.Count) t.Playlist[ci].SrcDuration = v; }));
                srcDurBox.ToolTip = "Un-trimmed duration of the source audio file in milliseconds.";
                cStack.Children.Add(LabeledRow("Src Duration (ms)", srcDurBox, labelWidth: 96));

                plPanel.Children.Add(cCard);
            }
        }
        if (!ro)
        {
            var addClipBtn = MakeActionButton("+ Add Track Clip", EFontAwesomeIcon.Solid_Plus, true, () => CommitMt("Add Track Clip", t =>
            {
                uint defSrc = t.Sources.FirstOrDefault()?.MediaInformation?.SourceId ?? 0;
                t.Playlist.Add(new MusicTrackPlaylistItem { TrackId = 0, SourceId = defSrc, SrcDuration = 1000.0 });
                if (t.NumSubTrack == 0) t.NumSubTrack = 1;
            }));
            addClipBtn.HorizontalAlignment = HorizontalAlignment.Left;
            addClipBtn.Margin = new Thickness(0, 4, 0, 2);
            plPanel.Children.Add(addClipBtn);
        }
        plExp.Content = plPanel;
        root.Children.Add(plExp);

        // Parent Music Segment Cue Summary (Entry Cue / Exit Cue live on the parent Music Segment)
        uint parentSegId = mt.NodeBaseParameters.DirectParentId;
        if (parentSegId != 0 &&
            GetBankVersion(host) >= 126 &&
            WwiseBankOperations.FindItem(host.DraftBank, parentSegId, WwiseHircNamespace.AudioNode)?.Item is MusicSegment parentSeg &&
            parentSeg.RawFallbackData is not { Length: > 0 })
        {
            var segCard = MakeSectionCard("Parent Music Segment Cues", WwisePalette.MusicBrush, EFontAwesomeIcon.Solid_Stream);
            var segPanel = (StackPanel)segCard.Child;
            double? parentEntry = WwiseBankOperations.GetMusicSegmentEntryCue(parentSeg);
            double? parentExit = WwiseBankOperations.GetMusicSegmentExitCue(parentSeg);

            var hdr = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            var goSeg = SmallButton(ro ? "View Segment" : "Edit Segment", () => host.SelectHirc(new WwiseHircKey(parentSegId, WwiseHircNamespace.AudioNode)));
            DockPanel.SetDock(goSeg, Dock.Right);
            hdr.Children.Add(goSeg);
            hdr.Children.Add(new TextBlock
            {
                Text = host.NameResolver.FormatId(parentSegId, WwiseHircNamespace.AudioNode),
                FontWeight = FontWeights.SemiBold,
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            segPanel.Children.Add(hdr);

            string entryText = parentEntry.HasValue ? $"{FormatDoubleDisplay(parentEntry.Value)} ms" : "Missing";
            string exitText = parentExit.HasValue ? $"{FormatDoubleDisplay(parentExit.Value)} ms" : "Missing";
            segPanel.Children.Add(MutedText($"Duration: {FormatDoubleDisplay(parentSeg.Duration)} ms · Entry Cue: {entryText} · Exit Cue: {exitText}"));
            segPanel.Children.Add(MutedText("Entry Cue and Exit Cue belong to the parent Music Segment and mark where loops start and hand off."));
            root.Children.Add(segCard);
        }

        // Clip Automations
        var autoExp = MakeExpander($"Clip Automations ({mt.ClipAutomations.Count})", isExpanded: mt.ClipAutomations.Count > 0);
        var autoPanel = new StackPanel();
        if (mt.ClipAutomations.Count == 0)
        {
            autoPanel.Children.Add(MutedText("No clip automation curves on this Music Track."));
        }
        else
        {
            for (int i = 0; i < mt.ClipAutomations.Count; i++)
            {
                int ai = i;
                var ca = mt.ClipAutomations[i];
                var aCard = MakeSubCard(out var aStack);

                var hdr = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
                if (!ro)
                {
                    var rm = SmallButton("✕", () => CommitMt("Remove Clip Automation", t => { if (ai < t.ClipAutomations.Count) t.ClipAutomations.RemoveAt(ai); }));
                    DockPanel.SetDock(rm, Dock.Right);
                    hdr.Children.Add(rm);
                }
                string autoTypeName = ca.AutoType switch
                {
                    0 => "Volume",
                    1 => "LPF",
                    2 => "HPF",
                    3 => "Fade In",
                    4 => "Fade Out",
                    _ => $"Type {ca.AutoType}"
                };
                hdr.Children.Add(new TextBlock
                {
                    Text = $"Clip #{ca.ClipIndex} · {autoTypeName} ({ca.Points.Count} pts)",
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center
                });
                aStack.Children.Add(hdr);

                aStack.Children.Add(LabeledRow("Clip Index", MakeUIntBox(ca.ClipIndex, !ro, v => CommitMt("Set ClipAutomation ClipIndex", t => { if (ai < t.ClipAutomations.Count) t.ClipAutomations[ai].ClipIndex = v; })), labelWidth: 84));
                aStack.Children.Add(LabeledRow("Auto Type", MakeUIntBox(ca.AutoType, !ro, v => CommitMt("Set ClipAutomation AutoType", t => { if (ai < t.ClipAutomations.Count) t.ClipAutomations[ai].AutoType = v; })), labelWidth: 84));

                BuildCurvePointsEditor(
                    aStack,
                    ca.Points,
                    ro,
                    (desc, mutatePts) => CommitMt(desc, t => { if (ai < t.ClipAutomations.Count) mutatePts(t.ClipAutomations[ai].Points); }),
                    xTooltip: "Time (s)",
                    yTooltip: "Value",
                    minPointsToKeep: 1);

                autoPanel.Children.Add(aCard);
            }
        }
        if (!ro)
        {
            var addAutoBtn = SmallButton("+ Add Clip Automation", () => CommitMt("Add Clip Automation", t =>
            {
                t.ClipAutomations.Add(new ClipAutomation
                {
                    ClipIndex = 0,
                    AutoType = 0,
                    Points =
                    [
                        new RtpcGraphItem { From = 0f, To = 0f, Interp = CurveInterpolation.Linear },
                        new RtpcGraphItem { From = 1f, To = 0f, Interp = CurveInterpolation.Linear }
                    ]
                });
            }));
            addAutoBtn.HorizontalAlignment = HorizontalAlignment.Left;
            addAutoBtn.Margin = new Thickness(0, 4, 0, 2);
            autoPanel.Children.Add(addAutoBtn);
        }
        autoExp.Content = autoPanel;
        root.Children.Add(autoExp);

        BuildNodeBaseParametersSections(root, host, id, mt.NodeBaseParameters, ro);
    }

    private static void BuildMusicSegmentInspector(StackPanel root, IWwiseInspectorHost host, MusicSegment seg, bool ro)
    {
        uint id = seg.Id;
        void CommitSeg(string desc, Action<MusicSegment> mutate) =>
            host.CommitEdit(desc, b => { if (WwiseBankOperations.FindItem(b, id, WwiseHircNamespace.AudioNode)?.Item is MusicSegment s) mutate(s); });

        var card = MakeSectionCard("Music Segment", WwisePalette.MusicBrush, EFontAwesomeIcon.Solid_Stream);
        var panel = (StackPanel)card.Child;

        uint bankVersion = GetBankVersion(host);
        if (bankVersion < 126 || seg.RawFallbackData is { Length: > 0 })
        {
            panel.Children.Add(MutedText(
                $"Music Segment parameters and cues are stored as raw binary ({seg.RawFallbackData?.Length ?? 0} bytes) on Wwise v{bankVersion} banks."));
            root.Children.Add(card);
            return;
        }

        var markers = seg.Markers ?? [];
        var durBox = MakeDoubleBox(seg.Duration, !ro, v => CommitSeg("Set Segment Duration", s => s.Duration = v));
        durBox.ToolTip = "Total timeline length of the segment (Pre-Entry + Active + Post-Exit).";
        panel.Children.Add(LabeledRow("Duration (ms)", durBox));

        int entryIdx = WwiseBankOperations.FindEntryCueIndex(seg);
        int exitIdx = WwiseBankOperations.FindExitCueIndex(seg);
        double? entryPos = entryIdx >= 0 ? markers[entryIdx].Position : null;
        double? exitPos = exitIdx >= 0 ? markers[exitIdx].Position : null;

        var entryBox = MakeNullableDoubleBox(entryPos, !ro, v => CommitSeg("Set Entry Cue", s => WwiseBankOperations.SetMusicSegmentEntryCue(s, v)));
        entryBox.ToolTip = $"Where playback and musical loops begin (Pre-Entry plays before this point). Stored as marker ID {WwiseBankFactory.EntryCueMarkerId} (Entry Cue).";
        panel.Children.Add(LabeledRow("Entry Cue (ms)", entryBox));

        var exitBox = MakeNullableDoubleBox(exitPos, !ro, v => CommitSeg("Set Exit Cue", s => WwiseBankOperations.SetMusicSegmentExitCue(s, v)));
        exitBox.ToolTip = $"Where musical loops restart and transitions exit (Post-Exit tail plays after this point). Stored as marker ID {WwiseBankFactory.ExitCueMarkerId} (Exit Cue).";
        panel.Children.Add(LabeledRow("Exit Cue (ms)", exitBox));

        if (entryPos.HasValue && exitPos.HasValue &&
            double.IsFinite(entryPos.Value) && double.IsFinite(exitPos.Value) && double.IsFinite(seg.Duration))
        {
            double activeMs = exitPos.Value - entryPos.Value;
            double postExitMs = seg.Duration - exitPos.Value;
            string activeSec = FormattableString.Invariant($"{activeMs / 1000.0:0.##}s");
            panel.Children.Add(MutedText(
                $"Active (loop): {FormatDoubleDisplay(activeMs)} ms ({activeSec}) · Pre-Entry: {FormatDoubleDisplay(entryPos.Value)} ms · Post-Exit: {FormatDoubleDisplay(postExitMs)} ms"));
        }

        bool hasStandardCues = WwiseBankOperations.HasStandardEntryAndExitCues(seg);
        bool customCuesOrdered = !hasStandardCues || WwiseBankOperations.AreCustomCuesChronological(seg);
        if (!hasStandardCues || !customCuesOrdered)
        {
            var warnRow = new DockPanel { Margin = new Thickness(0, 2, 0, 4) };
            if (!ro)
            {
                var fixBtn = SmallButton(hasStandardCues ? "Sort Custom Cues" : "Fix Entry/Exit Cues",
                    () => CommitSeg("Fix Music Segment Cues", s => WwiseBankOperations.NormalizeMusicSegmentCues(s)));
                DockPanel.SetDock(fixBtn, Dock.Right);
                warnRow.Children.Add(fixBtn);
            }
            warnRow.Children.Add(new TextBlock
            {
                Text = hasStandardCues
                    ? "Custom cue markers are not in chronological order."
                    : "Entry/Exit cue markers are missing, misordered, or use non-standard/duplicate IDs.",
                Foreground = WwisePalette.ActionBrush,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            });
            panel.Children.Add(warnRow);
        }

        var rangeWarnings = new List<string>();
        if (!double.IsFinite(seg.Duration) || seg.Duration < 0)
            rangeWarnings.Add("Segment Duration is invalid or negative.");
        if (entryPos.HasValue)
        {
            if (!double.IsFinite(entryPos.Value)) rangeWarnings.Add("Entry Cue is not a finite number.");
            else if (entryPos.Value < -0.01) rangeWarnings.Add("Entry Cue is negative.");
        }
        if (exitPos.HasValue)
        {
            if (!double.IsFinite(exitPos.Value)) rangeWarnings.Add("Exit Cue is not a finite number.");
            else
            {
                if (entryPos.HasValue && double.IsFinite(entryPos.Value) && exitPos.Value < entryPos.Value - 0.01)
                    rangeWarnings.Add("Exit Cue is earlier than Entry Cue.");
                if (double.IsFinite(seg.Duration) && seg.Duration >= 0 && exitPos.Value > seg.Duration + 0.01)
                    rangeWarnings.Add("Exit Cue exceeds Segment Duration.");
            }
        }
        for (int i = 0; i < markers.Count; i++)
        {
            if (i == entryIdx || i == exitIdx) continue;
            if (!double.IsFinite(markers[i].Position))
            {
                rangeWarnings.Add("One or more custom cue markers have a non-finite position.");
                break;
            }
        }
        foreach (string warn in rangeWarnings)
        {
            panel.Children.Add(new TextBlock
            {
                Text = $"Warning: {warn}",
                Foreground = WwisePalette.ActionBrush,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 4)
            });
        }

        BuildMusicNodeParamsFields(panel, seg.MusicNodeParams, ro, (desc, m) => CommitSeg(desc, s => m(s.MusicNodeParams)));

        // Custom Cue Markers (Entry Cue and Exit Cue are managed above)
        var customIndices = new List<int>();
        for (int i = 0; i < markers.Count; i++)
        {
            if (i == entryIdx || i == exitIdx) continue;
            customIndices.Add(i);
        }

        panel.Children.Add(SectionSubHeader($"Custom Cue Markers ({customIndices.Count})"));
        if (customIndices.Count == 0)
        {
            panel.Children.Add(MutedText("No custom cue markers. Entry Cue and Exit Cue are edited above."));
        }
        else
        {
            for (int ci = 0; ci < customIndices.Count; ci++)
            {
                int mi = customIndices[ci];
                var mk = markers[mi];
                var mCard = MakeSubCard(out var mStack);

                var hdr = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
                if (!ro)
                {
                    var rm = SmallButton("✕", () => CommitSeg("Remove Marker", s => { if (mi < s.Markers.Count) s.Markers.RemoveAt(mi); }));
                    DockPanel.SetDock(rm, Dock.Right);
                    hdr.Children.Add(rm);
                }
                string displayTitle = string.IsNullOrEmpty(mk.Name) ? $"Custom Cue #{ci + 1} (ID {mk.Id})" : $"{mk.Name} (ID {mk.Id})";
                hdr.Children.Add(new TextBlock
                {
                    Text = displayTitle,
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                mStack.Children.Add(hdr);

                uint prevId = mk.Id;
                TextBox idBox = null;
                idBox = MakeUIntBox(prevId, !ro, v =>
                {
                    if (WwiseBankOperations.IsReservedMusicCueId(v))
                    {
                        idBox.Text = prevId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        return;
                    }
                    CommitSeg("Set Marker ID", s => { if (mi < s.Markers.Count) s.Markers[mi].Id = v; });
                });
                mStack.Children.Add(LabeledRow("Marker ID", idBox, labelWidth: 80));

                string prevName = mk.Name ?? "";
                var nameBox = new TextBox { Text = prevName, IsEnabled = !ro };
                void CommitName()
                {
                    string next = nameBox.Text ?? "";
                    if (next == prevName) return;
                    if (!string.IsNullOrWhiteSpace(next) &&
                        WwiseBankOperations.IsReservedMusicCueId(WwiseHelper.GetId(next.Trim())))
                    {
                        nameBox.Text = prevName;
                        return;
                    }
                    string capturedPrevName = prevName;
                    uint capturedPrevId = prevId;
                    bool committed = host.CommitEdit("Rename Marker", b =>
                    {
                        if (WwiseBankOperations.FindItem(b, id, WwiseHircNamespace.AudioNode)?.Item is not MusicSegment s ||
                            mi >= s.Markers.Count)
                            return;
                        var target = s.Markers[mi];
                        bool autoId = capturedPrevId == 0 ||
                            (!string.IsNullOrWhiteSpace(capturedPrevName) && capturedPrevId == WwiseHelper.GetId(capturedPrevName.Trim()));
                        target.Name = next;
                        if (autoId)
                        {
                            uint nextId = string.IsNullOrWhiteSpace(next) ? 0u : WwiseHelper.GetId(next.Trim());
                            target.Id = nextId;
                            prevId = nextId;
                        }
                    });
                    if (committed) prevName = next;
                    else nameBox.Text = prevName;
                }
                nameBox.LostFocus += (_, _) => CommitName();
                nameBox.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) { CommitName(); e.Handled = true; } };
                mStack.Children.Add(LabeledRow("Cue Name", nameBox, labelWidth: 80));

                mStack.Children.Add(LabeledRow("Position (ms)", MakeDoubleBox(mk.Position, !ro, v => CommitSeg("Move Marker", s =>
                {
                    if (mi >= s.Markers.Count) return;
                    s.Markers[mi].Position = v;
                    if (WwiseBankOperations.HasStandardEntryAndExitCues(s))
                        WwiseBankOperations.NormalizeMusicSegmentCues(s);
                })), labelWidth: 80));

                panel.Children.Add(mCard);
            }
        }
        if (!ro)
        {
            var addMk = MakeActionButton("+ Add Cue Marker", EFontAwesomeIcon.Solid_Plus, true, () =>
                CommitSeg("Add Cue Marker", s =>
                {
                    double pos = WwiseBankOperations.GetMusicSegmentEntryCue(s) is double ep && double.IsFinite(ep) ? ep : 0.0;
                    WwiseBankOperations.AddMusicSegmentCustomCue(s, pos, "CustomCue");
                }));
            addMk.HorizontalAlignment = HorizontalAlignment.Left;
            addMk.Margin = new Thickness(0, 4, 0, 0);
            panel.Children.Add(addMk);
        }
        root.Children.Add(card);

        root.Children.Add(BuildMusicStingersSection(host, seg.MusicNodeParams.Stingers, ro,
            (desc, mutate) => CommitSeg(desc, s => mutate(s.MusicNodeParams.Stingers))));
        root.Children.Add(BuildChildrenCard(host, id, seg.MusicNodeParams.Children.ChildrenValues, WwisePalette.MusicBrush, ro));
        BuildNodeBaseParametersSections(root, host, id, seg.NodeBaseParameters, ro);
    }

    private static void BuildMusicRanSeqInspector(StackPanel root, IWwiseInspectorHost host, MusicRandomSequence mrs, bool ro)
    {
        uint id = mrs.Id;
        void CommitMrs(string desc, Action<MusicRandomSequence> mutate) =>
            host.CommitEdit(desc, b => { if (WwiseBankOperations.FindItem(b, id, WwiseHircNamespace.AudioNode)?.Item is MusicRandomSequence m) mutate(m); });

        var card = MakeSectionCard("Music Playlist Container", WwisePalette.MusicBrush, EFontAwesomeIcon.Solid_ListOl);
        var panel = (StackPanel)card.Child;
        BuildMusicNodeParamsFields(panel, mrs.MusicTransNodeParams.MusicNodeParams, ro,
            (desc, m) => CommitMrs(desc, x => m(x.MusicTransNodeParams.MusicNodeParams)));
        root.Children.Add(card);

        // Full Playlist Entries editor
        var plExp = MakeExpander($"Playlist Entries ({mrs.Playlist.Count})", isExpanded: mrs.Playlist.Count > 0);
        var plPanel = new StackPanel();
        if (mrs.Playlist.Count == 0)
        {
            plPanel.Children.Add(MutedText("No playlist entries in this Music Playlist Container."));
        }
        else
        {
            for (int i = 0; i < mrs.Playlist.Count; i++)
            {
                int pi = i;
                var item = mrs.Playlist[i];
                var pCard = MakeSubCard(out var pStack);

                string label = item.SegmentId == 0
                    ? $"#{i} Group (Item {item.PlaylistItemId}, {item.NumChildren} child(ren))"
                    : $"#{i} {host.NameResolver.FormatId(item.SegmentId, WwiseHircNamespace.AudioNode)}";

                var hdr = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
                if (!ro)
                {
                    var rm = SmallButton("✕", () => CommitMrs("Remove Playlist Entry", x => RemoveMusicPlaylistEntryMaintainingTree(x.Playlist, pi)));
                    DockPanel.SetDock(rm, Dock.Right);
                    hdr.Children.Add(rm);
                    if (pi < mrs.Playlist.Count - 1)
                    {
                        var dn = SmallButton("↓", () => CommitMrs("Move Playlist Entry Down", x =>
                        {
                            if (pi >= 0 && pi + 1 < x.Playlist.Count)
                                (x.Playlist[pi], x.Playlist[pi + 1]) = (x.Playlist[pi + 1], x.Playlist[pi]);
                        }));
                        DockPanel.SetDock(dn, Dock.Right);
                        hdr.Children.Add(dn);
                    }
                    if (pi > 0)
                    {
                        var up = SmallButton("↑", () => CommitMrs("Move Playlist Entry Up", x =>
                        {
                            if (pi > 0 && pi < x.Playlist.Count)
                                (x.Playlist[pi], x.Playlist[pi - 1]) = (x.Playlist[pi - 1], x.Playlist[pi]);
                        }));
                        DockPanel.SetDock(up, Dock.Right);
                        hdr.Children.Add(up);
                    }
                }
                hdr.Children.Add(new TextBlock
                {
                    Text = label,
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                pStack.Children.Add(hdr);

                uint segId = item.SegmentId;
                bool segInBank = segId != 0 && WwiseBankOperations.FindItem(host.DraftBank, segId, WwiseHircNamespace.AudioNode) != null;
                pStack.Children.Add(LabeledRow("Segment ID", MakeCompactIdPicker(
                    currentId: segId,
                    pickerTitle: "Select Music Segment (0 = Group Node)",
                    buildItems: () => BuildMusicNodePickerItems(host, HircType.MusicSegment),
                    enabled: !ro,
                    onChange: v => CommitMrs("Set Playlist SegmentId", x => { if (pi < x.Playlist.Count) x.Playlist[pi].SegmentId = v; }),
                    onJump: segInBank ? () => host.SelectHirc(new WwiseHircKey(segId, WwiseHircNamespace.AudioNode)) : null), labelWidth: 92));

                pStack.Children.Add(LabeledRow("Item ID", MakeUIntBox(item.PlaylistItemId, !ro, v => CommitMrs("Set PlaylistItemId", x => { if (pi < x.Playlist.Count) x.Playlist[pi].PlaylistItemId = v; })), labelWidth: 92));
                pStack.Children.Add(LabeledRow("Num Children", MakeUIntBox(item.NumChildren, !ro, v => CommitMrs("Set Playlist NumChildren", x => { if (pi < x.Playlist.Count) x.Playlist[pi].NumChildren = v; })), labelWidth: 92));
                pStack.Children.Add(LabeledRow("Group Type", MakeUIntBox(item.RstType, !ro, v => CommitMrs("Set Playlist RstType", x => { if (pi < x.Playlist.Count) x.Playlist[pi].RstType = v; })), labelWidth: 92));
                pStack.Children.Add(LabeledRow("Loop (0=∞)", MakeShortBox(item.Loop, !ro, v => CommitMrs("Edit Playlist Loop", x => { if (pi < x.Playlist.Count) x.Playlist[pi].Loop = v; })), labelWidth: 92));
                pStack.Children.Add(LabeledRow("Loop Min/Max", MakeMinMaxShortRow(item.LoopMin, item.LoopMax, !ro, (min, max) =>
                    CommitMrs("Edit Playlist Loop Range", x => { if (pi < x.Playlist.Count) { x.Playlist[pi].LoopMin = min; x.Playlist[pi].LoopMax = max; } })), labelWidth: 92));
                pStack.Children.Add(LabeledRow("Weight", MakeUIntBox(item.Weight, !ro, v => CommitMrs("Edit Playlist Weight", x => { if (pi < x.Playlist.Count) x.Playlist[pi].Weight = v; })), labelWidth: 92));
                pStack.Children.Add(LabeledRow("Avoid Repeat", MakeUShortBox(item.AvoidRepeatCount, !ro, v => CommitMrs("Set Playlist AvoidRepeat", x => { if (pi < x.Playlist.Count) x.Playlist[pi].AvoidRepeatCount = v; })), labelWidth: 92));

                var flagsWrap = new WrapPanel();
                var wtCb = MakeCheckRow("Use Weights", item.IsUsingWeight, !ro, v => CommitMrs("Toggle Playlist IsUsingWeight", x => { if (pi < x.Playlist.Count) x.Playlist[pi].IsUsingWeight = v; }));
                wtCb.Margin = new Thickness(0, 2, 12, 2);
                flagsWrap.Children.Add(wtCb);
                flagsWrap.Children.Add(MakeCheckRow("Shuffle", item.IsShuffle, !ro, v => CommitMrs("Toggle Playlist IsShuffle", x => { if (pi < x.Playlist.Count) x.Playlist[pi].IsShuffle = v; })));
                pStack.Children.Add(flagsWrap);

                plPanel.Children.Add(pCard);
            }
        }
        if (!ro)
        {
            var addPlBtn = MakeActionButton("+ Add Playlist Entry", EFontAwesomeIcon.Solid_Plus, true, () => CommitMrs("Add Playlist Entry", x =>
            {
                uint defaultSeg = x.MusicTransNodeParams.MusicNodeParams.Children.ChildrenValues.FirstOrDefault();
                if (x.Playlist.Count == 0)
                {
                    // Wwise MusicRanSeq playlists use a flattened pre-order tree rooted at a group node (SegmentId == 0).
                    uint rootId = WwiseBankFactory.GenerateUniqueId(host.DraftBank);
                    uint leafId = rootId + 1;
                    x.Playlist.Add(new MusicRanSeqPlaylistItem
                    {
                        SegmentId = 0,
                        PlaylistItemId = rootId,
                        NumChildren = 1,
                        Loop = 1,
                        Weight = 1000
                    });
                    x.Playlist.Add(new MusicRanSeqPlaylistItem
                    {
                        SegmentId = defaultSeg,
                        PlaylistItemId = leafId,
                        NumChildren = 0,
                        Loop = 1,
                        Weight = 1000
                    });
                }
                else
                {
                    if (x.Playlist[0].SegmentId == 0)
                        x.Playlist[0].NumChildren++;
                    x.Playlist.Add(new MusicRanSeqPlaylistItem
                    {
                        SegmentId = defaultSeg,
                        PlaylistItemId = WwiseBankFactory.GenerateUniqueId(host.DraftBank),
                        NumChildren = 0,
                        Loop = 1,
                        Weight = 1000
                    });
                }
            }));
            addPlBtn.HorizontalAlignment = HorizontalAlignment.Left;
            addPlBtn.Margin = new Thickness(0, 4, 0, 2);
            plPanel.Children.Add(addPlBtn);
        }
        plExp.Content = plPanel;
        root.Children.Add(plExp);

        root.Children.Add(BuildMusicTransitionRulesSection(host, mrs.MusicTransNodeParams.Rules, ro,
            (desc, mutate) => CommitMrs(desc, x => mutate(x.MusicTransNodeParams.Rules))));
        root.Children.Add(BuildMusicStingersSection(host, mrs.MusicTransNodeParams.MusicNodeParams.Stingers, ro,
            (desc, mutate) => CommitMrs(desc, x => mutate(x.MusicTransNodeParams.MusicNodeParams.Stingers))));
        root.Children.Add(BuildChildrenCard(host, id, mrs.MusicTransNodeParams.MusicNodeParams.Children.ChildrenValues, WwisePalette.MusicBrush, ro));
        BuildNodeBaseParametersSections(root, host, id, mrs.NodeBaseParameters, ro);
    }

    internal static void RemoveMusicPlaylistEntryMaintainingTree(List<MusicRanSeqPlaylistItem> playlist, int index)
    {
        if (playlist == null || index < 0 || index >= playlist.Count) return;

        // Walk the flattened pre-order tree to find the immediate owning group of `index`.
        var groupStack = new Stack<(int GroupIdx, uint Remaining)>();
        int parentGroupIdx = -1;
        for (int i = 0; i < playlist.Count; i++)
        {
            if (i == index)
            {
                if (groupStack.Count > 0)
                    parentGroupIdx = groupStack.Peek().GroupIdx;
                break;
            }

            if (groupStack.Count > 0)
            {
                var top = groupStack.Pop();
                if (top.Remaining > 1)
                    groupStack.Push((top.GroupIdx, top.Remaining - 1));
            }

            if (playlist[i].NumChildren > 0)
                groupStack.Push((i, playlist[i].NumChildren));
        }

        uint promotedChildren = playlist[index].NumChildren;
        if (parentGroupIdx >= 0)
        {
            // Removing a leaf decrements parent's NumChildren by 1; removing a group promotes its children to parent.
            uint cur = playlist[parentGroupIdx].NumChildren;
            playlist[parentGroupIdx].NumChildren = cur > 0 ? cur - 1 + promotedChildren : promotedChildren;
        }
        playlist.RemoveAt(index);
    }

    private static void BuildMusicSwitchInspector(StackPanel root, IWwiseInspectorHost host, MusicSwitch ms, bool ro)
    {
        uint id = ms.Id;
        void CommitMs(string desc, Action<MusicSwitch> mutate) =>
            host.CommitEdit(desc, b => { if (WwiseBankOperations.FindItem(b, id, WwiseHircNamespace.AudioNode)?.Item is MusicSwitch m) mutate(m); });

        var card = MakeSectionCard("Music Switch Container", WwisePalette.MusicBrush, EFontAwesomeIcon.Solid_Sitemap);
        var panel = (StackPanel)card.Child;
        panel.Children.Add(MakeCheckRow("Continue Playback", ms.IsContinuePlayback, !ro, v => CommitMs("Toggle ContinuePlayback", m => m.IsContinuePlayback = v)));
        panel.Children.Add(LabeledRow("Tree Mode", MakeByteBox(ms.Mode, !ro, v => CommitMs("Set MusicSwitch Mode", m => m.Mode = v))));
        BuildMusicNodeParamsFields(panel, ms.MusicTransNodeParams.MusicNodeParams, ro,
            (desc, m) => CommitMs(desc, x => m(x.MusicTransNodeParams.MusicNodeParams)));
        root.Children.Add(card);

        // Switch / State Arguments (Arguments + GroupTypes kept in strict 1:1 lockstep!)
        var argExp = MakeExpander($"Switch / State Arguments ({ms.Arguments.Count})", isExpanded: ms.Arguments.Count > 0);
        var argPanel = new StackPanel();
        if (ms.Arguments.Count == 0)
        {
            argPanel.Children.Add(MutedText("No switch or state arguments defined."));
        }
        else
        {
            for (int i = 0; i < ms.Arguments.Count; i++)
            {
                int ai = i;
                byte gt = i < ms.GroupTypes.Count ? ms.GroupTypes[i] : (byte)0;
                var aCard = MakeSubCard(out var aStack);

                var hdr = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
                if (!ro)
                {
                    var rm = SmallButton("✕", () => CommitMs("Remove MusicSwitch Argument", m =>
                    {
                        if (ai < m.Arguments.Count) m.Arguments.RemoveAt(ai);
                        if (ai < m.GroupTypes.Count) m.GroupTypes.RemoveAt(ai);
                    }));
                    DockPanel.SetDock(rm, Dock.Right);
                    hdr.Children.Add(rm);
                }
                hdr.Children.Add(new TextBlock
                {
                    Text = $"Arg #{i} ({(gt == 1 ? "State" : "Switch")}): {host.NameResolver.FormatId(ms.Arguments[i])}",
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                aStack.Children.Add(hdr);

                aStack.Children.Add(LabeledRow("Group Type", MakeEnumCombo(
                    gt == 1 ? GroupType.GroupTypeInner.State : GroupType.GroupTypeInner.Switch, !ro,
                    v => CommitMs("Set MusicSwitch Arg GroupType", m =>
                    {
                        while (m.GroupTypes.Count <= ai) m.GroupTypes.Add(0);
                        m.GroupTypes[ai] = (byte)(v == GroupType.GroupTypeInner.State ? 1 : 0);
                    })), labelWidth: 84));
                aStack.Children.Add(LabeledRow("Group ID", MakeUIntBox(ms.Arguments[i], !ro, v =>
                    CommitMs("Set MusicSwitch Arg ID", m => { if (ai < m.Arguments.Count) m.Arguments[ai] = v; })), labelWidth: 84));

                argPanel.Children.Add(aCard);
            }
        }
        if (!ro)
        {
            var addArgBtn = SmallButton("+ Add Argument", () => CommitMs("Add MusicSwitch Argument", m =>
            {
                m.Arguments.Add(0);
                m.GroupTypes.Add(0);
            }));
            addArgBtn.HorizontalAlignment = HorizontalAlignment.Left;
            addArgBtn.Margin = new Thickness(0, 4, 0, 2);
            argPanel.Children.Add(addArgBtn);
        }
        argExp.Content = argPanel;
        root.Children.Add(argExp);

        // Decision Tree Nodes
        var dtExp = MakeExpander($"Decision Tree Nodes ({ms.DecisionTree.Count})", isExpanded: ms.DecisionTree.Count is > 0 and <= 8);
        var dtPanel = new StackPanel();
        if (ms.DecisionTree.Count == 0)
        {
            dtPanel.Children.Add(MutedText("Decision tree is empty."));
        }
        else
        {
            dtPanel.Children.Add(MutedText("Key 0 = Any (*). For leaf nodes, Value = target AudioNode ID; for branch nodes, low 16 bits = ChildrenIdx, high 16 bits = ChildrenCount."));
            for (int i = 0; i < ms.DecisionTree.Count; i++)
            {
                int ni = i;
                var node = ms.DecisionTree[i];
                bool isLeafTarget = node.AudioNodeIdOrChildren != 0 &&
                    WwiseBankOperations.FindItem(host.DraftBank, node.AudioNodeIdOrChildren, WwiseHircNamespace.AudioNode) != null;

                var nCard = MakeSubCard(out var nStack);
                var hdr = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
                if (!ro)
                {
                    var rm = SmallButton("✕", () => CommitMs("Remove Decision Tree Node", m => { if (ni < m.DecisionTree.Count) m.DecisionTree.RemoveAt(ni); }));
                    DockPanel.SetDock(rm, Dock.Right);
                    hdr.Children.Add(rm);
                }
                if (isLeafTarget)
                {
                    uint targetId = node.AudioNodeIdOrChildren;
                    var go = SmallButton("Go", () => host.SelectHirc(new WwiseHircKey(targetId, WwiseHircNamespace.AudioNode)));
                    DockPanel.SetDock(go, Dock.Right);
                    hdr.Children.Add(go);
                }
                string nodeDesc = isLeafTarget
                    ? $"Node #{i} · Key {(node.Key == 0 ? "*" : host.NameResolver.FormatId(node.Key))} → {host.NameResolver.FormatId(node.AudioNodeIdOrChildren, WwiseHircNamespace.AudioNode)}"
                    : $"Node #{i} · Key {(node.Key == 0 ? "*" : host.NameResolver.FormatId(node.Key))} · Branch [{node.ChildrenIdx}..+{node.ChildrenCount}]";
                hdr.Children.Add(new TextBlock
                {
                    Text = nodeDesc,
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                nStack.Children.Add(hdr);

                nStack.Children.Add(LabeledRow("Key (0=*)", MakeUIntBox(node.Key, !ro, v => CommitMs("Set DecisionTree Key", m => { if (ni < m.DecisionTree.Count) m.DecisionTree[ni].Key = v; })), labelWidth: 92));
                nStack.Children.Add(LabeledRow("Target / Pack", MakeUIntBox(node.AudioNodeIdOrChildren, !ro, v => CommitMs("Set DecisionTree Value", m => { if (ni < m.DecisionTree.Count) m.DecisionTree[ni].AudioNodeIdOrChildren = v; })), labelWidth: 92));
                nStack.Children.Add(LabeledRow("Weight", MakeUShortBox(node.Weight, !ro, v => CommitMs("Set DecisionTree Weight", m => { if (ni < m.DecisionTree.Count) m.DecisionTree[ni].Weight = v; })), labelWidth: 92));
                nStack.Children.Add(LabeledRow("Probability", MakeUShortBox(node.Probability, !ro, v => CommitMs("Set DecisionTree Probability", m => { if (ni < m.DecisionTree.Count) m.DecisionTree[ni].Probability = v; })), labelWidth: 92));

                dtPanel.Children.Add(nCard);
            }
        }
        if (!ro)
        {
            var addNodeBtn = SmallButton("+ Add Tree Node", () => CommitMs("Add Decision Tree Node", m =>
            {
                m.DecisionTree.Add(new MusicDecisionTreeNode { Key = 0, AudioNodeIdOrChildren = 0, Weight = 50, Probability = 100 });
            }));
            addNodeBtn.HorizontalAlignment = HorizontalAlignment.Left;
            addNodeBtn.Margin = new Thickness(0, 4, 0, 2);
            dtPanel.Children.Add(addNodeBtn);
        }
        dtExp.Content = dtPanel;
        root.Children.Add(dtExp);

        root.Children.Add(BuildMusicTransitionRulesSection(host, ms.MusicTransNodeParams.Rules, ro,
            (desc, mutate) => CommitMs(desc, x => mutate(x.MusicTransNodeParams.Rules))));
        root.Children.Add(BuildMusicStingersSection(host, ms.MusicTransNodeParams.MusicNodeParams.Stingers, ro,
            (desc, mutate) => CommitMs(desc, x => mutate(x.MusicTransNodeParams.MusicNodeParams.Stingers))));
        root.Children.Add(BuildChildrenCard(host, id, ms.MusicTransNodeParams.MusicNodeParams.Children.ChildrenValues, WwisePalette.MusicBrush, ro));
        BuildNodeBaseParametersSections(root, host, id, ms.NodeBaseParameters, ro);
    }

    private static void BuildMusicNodeParamsFields(
        StackPanel panel,
        MusicNodeParams mnp,
        bool ro,
        Action<string, Action<MusicNodeParams>> commit)
    {
        panel.Children.Add(LabeledRow("Music Flags", MakeHexByteBox(mnp.Flags, !ro, v => commit("Set MusicNode Flags", m => m.Flags = v))));

        var meter = mnp.MeterInfo;
        panel.Children.Add(LabeledRow("Tempo (BPM)", MakeFloatBox(meter.Tempo, !ro, v => commit("Set Tempo", m => m.MeterInfo.Tempo = v))));
        panel.Children.Add(LabeledRow("Grid Period (ms)", MakeDoubleBox(meter.GridPeriod, !ro, v => commit("Set GridPeriod", m => m.MeterInfo.GridPeriod = v))));
        panel.Children.Add(LabeledRow("Grid Offset (ms)", MakeDoubleBox(meter.GridOffset, !ro, v => commit("Set GridOffset", m => m.MeterInfo.GridOffset = v))));

        var tsGrid = new Grid();
        tsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        tsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var numBox = MakeByteBox(meter.TimeSigNumBeatsBar, !ro, v => commit("Set TimeSig Beats/Bar", m => m.MeterInfo.TimeSigNumBeatsBar = v));
        numBox.ToolTip = "Beats per bar (numerator)";
        tsGrid.Children.Add(numBox);
        var slash = new TextBlock { Text = " / ", VerticalAlignment = VerticalAlignment.Center, Foreground = Res("EditorMuted") };
        Grid.SetColumn(slash, 1);
        tsGrid.Children.Add(slash);
        var denBox = MakeByteBox(meter.TimeSigBeatValue, !ro, v => commit("Set TimeSig Beat Value", m => m.MeterInfo.TimeSigBeatValue = v));
        denBox.ToolTip = "Beat value (denominator, e.g. 4)";
        Grid.SetColumn(denBox, 2);
        tsGrid.Children.Add(denBox);
        panel.Children.Add(LabeledRow("Time Signature", tsGrid));

        panel.Children.Add(LabeledRow("Meter Flags", MakeHexByteBox(meter.MeterInfoFlag, !ro, v => commit("Set MeterInfoFlag", m => m.MeterInfo.MeterInfoFlag = v))));
    }

    private static Expander BuildMusicStingersSection(
        IWwiseInspectorHost host,
        List<MusicStinger> stingers,
        bool ro,
        Action<string, Action<List<MusicStinger>>> commit)
    {
        var exp = MakeExpander($"Stingers ({stingers.Count})", isExpanded: stingers.Count > 0);
        var panel = new StackPanel();
        if (stingers.Count == 0)
        {
            panel.Children.Add(MutedText("No music stingers configured."));
        }
        else
        {
            for (int i = 0; i < stingers.Count; i++)
            {
                int si = i;
                var st = stingers[i];
                var sCard = MakeSubCard(out var sStack);

                var hdr = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
                if (!ro)
                {
                    var rm = SmallButton("✕", () => commit("Remove Stinger", list => { if (si < list.Count) list.RemoveAt(si); }));
                    DockPanel.SetDock(rm, Dock.Right);
                    hdr.Children.Add(rm);
                }
                hdr.Children.Add(new TextBlock
                {
                    Text = $"Stinger #{i + 1} · Trigger {host.NameResolver.FormatId(st.TriggerId)}",
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center
                });
                sStack.Children.Add(hdr);

                sStack.Children.Add(LabeledRow("Trigger ID", MakeUIntBox(st.TriggerId, !ro, v => commit("Set Stinger TriggerId", list => { if (si < list.Count) list[si].TriggerId = v; })), labelWidth: 96));

                uint segId = st.SegmentId;
                bool segInBank = segId != 0 && WwiseBankOperations.FindItem(host.DraftBank, segId, WwiseHircNamespace.AudioNode) != null;
                sStack.Children.Add(LabeledRow("Segment ID", MakeCompactIdPicker(
                    currentId: segId,
                    pickerTitle: "Select Stinger Music Segment",
                    buildItems: () => BuildMusicNodePickerItems(host, HircType.MusicSegment),
                    enabled: !ro,
                    onChange: v => commit("Set Stinger SegmentId", list => { if (si < list.Count) list[si].SegmentId = v; }),
                    onJump: segInBank ? () => host.SelectHirc(new WwiseHircKey(segId, WwiseHircNamespace.AudioNode)) : null), labelWidth: 96));

                sStack.Children.Add(LabeledRow("Sync Play At", MakeUIntBox(st.SyncPlayAt, !ro, v => commit("Set Stinger SyncPlayAt", list => { if (si < list.Count) list[si].SyncPlayAt = v; })), labelWidth: 96));
                sStack.Children.Add(LabeledRow("Cue Filter Hash", MakeUIntBox(st.CueFilterHash, !ro, v => commit("Set Stinger CueFilterHash", list => { if (si < list.Count) list[si].CueFilterHash = v; })), labelWidth: 96));
                sStack.Children.Add(LabeledRow("Don't Repeat (ms)", MakeIntBox(st.DontRepeatTime, !ro, v => commit("Set Stinger DontRepeatTime", list => { if (si < list.Count) list[si].DontRepeatTime = v; })), labelWidth: 96));
                sStack.Children.Add(LabeledRow("LookAhead Segs", MakeUIntBox(st.NumSegmentLookAhead, !ro, v => commit("Set Stinger LookAhead", list => { if (si < list.Count) list[si].NumSegmentLookAhead = v; })), labelWidth: 96));

                panel.Children.Add(sCard);
            }
        }
        if (!ro)
        {
            var addBtn = SmallButton("+ Add Stinger", () => commit("Add Stinger", list => list.Add(new MusicStinger())));
            addBtn.HorizontalAlignment = HorizontalAlignment.Left;
            addBtn.Margin = new Thickness(0, 4, 0, 2);
            panel.Children.Add(addBtn);
        }
        exp.Content = panel;
        return exp;
    }

    private static Expander BuildMusicTransitionRulesSection(
        IWwiseInspectorHost host,
        List<MusicTransitionRule> rules,
        bool ro,
        Action<string, Action<List<MusicTransitionRule>>> commit)
    {
        var exp = MakeExpander($"Transition Rules ({rules.Count})", isExpanded: rules.Count is > 0 and <= 3);
        var panel = new StackPanel();
        if (rules.Count == 0)
        {
            panel.Children.Add(MutedText("No music transition rules configured."));
        }
        else
        {
            for (int i = 0; i < rules.Count; i++)
            {
                int ri = i;
                var rule = rules[i];
                var rCard = MakeSubCard(out var rStack);

                string FormatMusicRuleIds(List<uint> ids) =>
                    ids.Count == 0 ? "(None)" : string.Join(", ", ids.Select(x => x == uint.MaxValue ? "Any" : host.NameResolver.FormatId(x)));

                var hdr = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
                if (!ro)
                {
                    var rm = SmallButton("✕", () => commit($"Remove Transition Rule #{ri + 1}", list => { if (ri < list.Count) list.RemoveAt(ri); }));
                    DockPanel.SetDock(rm, Dock.Right);
                    hdr.Children.Add(rm);
                }
                hdr.Children.Add(new TextBlock
                {
                    Text = $"Rule #{i + 1}: {FormatMusicRuleIds(rule.SrcIds)} → {FormatMusicRuleIds(rule.DstIds)}",
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                rStack.Children.Add(hdr);

                // Source & Destination ID lists
                BuildRuleIdList(rStack, host, "Source IDs (4294967295 = Any)", rule.SrcIds, ro,
                    (desc, mutateIds) => commit(desc, list => { if (ri < list.Count) mutateIds(list[ri].SrcIds); }));
                BuildRuleIdList(rStack, host, "Dest IDs (4294967295 = Any)", rule.DstIds, ro,
                    (desc, mutateIds) => commit(desc, list => { if (ri < list.Count) mutateIds(list[ri].DstIds); }));

                // Source Rule
                var srcExp = MakeExpander("Source Rule (Exit / Fade Out)", isExpanded: false);
                var srcPanel = new StackPanel();
                var sr = rule.SrcRule;
                srcPanel.Children.Add(LabeledRow("Trans Time (ms)", MakeIntBox(sr.TransitionTime, !ro, v => commit("Set SrcRule TransitionTime", list => { if (ri < list.Count) list[ri].SrcRule.TransitionTime = v; })), labelWidth: 98));
                srcPanel.Children.Add(LabeledRow("Fade Curve", MakeCurveUIntCombo(sr.FadeCurve, !ro, v => commit("Set SrcRule FadeCurve", list => { if (ri < list.Count) list[ri].SrcRule.FadeCurve = v; })), labelWidth: 98));
                srcPanel.Children.Add(LabeledRow("Fade Offset (ms)", MakeIntBox(sr.FadeOffset, !ro, v => commit("Set SrcRule FadeOffset", list => { if (ri < list.Count) list[ri].SrcRule.FadeOffset = v; })), labelWidth: 98));
                srcPanel.Children.Add(LabeledRow("Sync Type", MakeUIntBox(sr.SyncType, !ro, v => commit("Set SrcRule SyncType", list => { if (ri < list.Count) list[ri].SrcRule.SyncType = v; })), labelWidth: 98));
                srcPanel.Children.Add(LabeledRow("Cue Filter Hash", MakeUIntBox(sr.CueFilterHash, !ro, v => commit("Set SrcRule CueFilterHash", list => { if (ri < list.Count) list[ri].SrcRule.CueFilterHash = v; })), labelWidth: 98));
                srcPanel.Children.Add(MakeCheckRow("Play Post-Exit", sr.PlayPostExit != 0, !ro, v => commit("Toggle SrcRule PlayPostExit", list => { if (ri < list.Count) list[ri].SrcRule.PlayPostExit = (byte)(v ? 1 : 0); })));
                srcExp.Content = srcPanel;
                srcExp.Margin = new Thickness(0, 4, 0, 4);
                rStack.Children.Add(srcExp);

                // Destination Rule
                var dstExp = MakeExpander("Destination Rule (Entry / Fade In)", isExpanded: false);
                var dstPanel = new StackPanel();
                var dr = rule.DstRule;
                dstPanel.Children.Add(LabeledRow("Trans Time (ms)", MakeIntBox(dr.TransitionTime, !ro, v => commit("Set DstRule TransitionTime", list => { if (ri < list.Count) list[ri].DstRule.TransitionTime = v; })), labelWidth: 98));
                dstPanel.Children.Add(LabeledRow("Fade Curve", MakeCurveUIntCombo(dr.FadeCurve, !ro, v => commit("Set DstRule FadeCurve", list => { if (ri < list.Count) list[ri].DstRule.FadeCurve = v; })), labelWidth: 98));
                dstPanel.Children.Add(LabeledRow("Fade Offset (ms)", MakeIntBox(dr.FadeOffset, !ro, v => commit("Set DstRule FadeOffset", list => { if (ri < list.Count) list[ri].DstRule.FadeOffset = v; })), labelWidth: 98));
                dstPanel.Children.Add(LabeledRow("Cue Filter Hash", MakeUIntBox(dr.CueFilterHash, !ro, v => commit("Set DstRule CueFilterHash", list => { if (ri < list.Count) list[ri].DstRule.CueFilterHash = v; })), labelWidth: 98));
                dstPanel.Children.Add(LabeledRow("Jump To ID", MakeUIntBox(dr.JumpToId, !ro, v => commit("Set DstRule JumpToId", list => { if (ri < list.Count) list[ri].DstRule.JumpToId = v; })), labelWidth: 98));
                dstPanel.Children.Add(LabeledRow("Jump To Type", MakeUShortBox(dr.JumpToType, !ro, v => commit("Set DstRule JumpToType", list => { if (ri < list.Count) list[ri].DstRule.JumpToType = v; })), labelWidth: 98));
                dstPanel.Children.Add(LabeledRow("Entry Type", MakeUShortBox(dr.EntryType, !ro, v => commit("Set DstRule EntryType", list => { if (ri < list.Count) list[ri].DstRule.EntryType = v; })), labelWidth: 98));
                dstPanel.Children.Add(MakeCheckRow("Play Pre-Entry", dr.PlayPreEntry != 0, !ro, v => commit("Toggle DstRule PlayPreEntry", list => { if (ri < list.Count) list[ri].DstRule.PlayPreEntry = (byte)(v ? 1 : 0); })));
                dstPanel.Children.Add(MakeCheckRow("Match Source Cue Name", dr.DestMatchSourceCueName != 0, !ro, v => commit("Toggle DstRule MatchSourceCue", list => { if (ri < list.Count) list[ri].DstRule.DestMatchSourceCueName = (byte)(v ? 1 : 0); })));
                dstExp.Content = dstPanel;
                dstExp.Margin = new Thickness(0, 0, 0, 4);
                rStack.Children.Add(dstExp);

                // Transition Segment Object
                rStack.Children.Add(MakeCheckRow("Use Transition Segment", rule.AllocTransObjectFlag != 0, !ro, v => commit("Toggle Transition Segment", list =>
                {
                    if (ri < list.Count)
                    {
                        list[ri].AllocTransObjectFlag = (byte)(v ? 1 : 0);
                        list[ri].TransObject ??= new MusicTransObject { FadeInCurve = 4, FadeOutCurve = 4 };
                    }
                })));

                if (rule.AllocTransObjectFlag != 0 && rule.TransObject != null)
                {
                    var to = rule.TransObject;
                    var toExp = MakeExpander($"Transition Segment ({host.NameResolver.FormatId(to.SegmentId)})", isExpanded: true);
                    var toPanel = new StackPanel();
                    uint toSegId = to.SegmentId;
                    bool toSegInBank = toSegId != 0 && WwiseBankOperations.FindItem(host.DraftBank, toSegId, WwiseHircNamespace.AudioNode) != null;
                    toPanel.Children.Add(LabeledRow("Segment ID", MakeCompactIdPicker(
                        currentId: toSegId,
                        pickerTitle: "Select Transition Segment",
                        buildItems: () => BuildMusicNodePickerItems(host, HircType.MusicSegment),
                        enabled: !ro,
                        onChange: v => commit("Set TransObject SegmentId", list => { if (ri < list.Count) list[ri].TransObject.SegmentId = v; }),
                        onJump: toSegInBank ? () => host.SelectHirc(new WwiseHircKey(toSegId, WwiseHircNamespace.AudioNode)) : null), labelWidth: 98));
                    toPanel.Children.Add(LabeledRow("Fade In (ms)", MakeIntBox(to.FadeInTime, !ro, v => commit("Set TransObject FadeInTime", list => { if (ri < list.Count) list[ri].TransObject.FadeInTime = v; })), labelWidth: 98));
                    toPanel.Children.Add(LabeledRow("Fade In Curve", MakeCurveUIntCombo(to.FadeInCurve, !ro, v => commit("Set TransObject FadeInCurve", list => { if (ri < list.Count) list[ri].TransObject.FadeInCurve = v; })), labelWidth: 98));
                    toPanel.Children.Add(LabeledRow("Fade In Offset", MakeIntBox(to.FadeInOffset, !ro, v => commit("Set TransObject FadeInOffset", list => { if (ri < list.Count) list[ri].TransObject.FadeInOffset = v; })), labelWidth: 98));
                    toPanel.Children.Add(LabeledRow("Fade Out (ms)", MakeIntBox(to.FadeOutTime, !ro, v => commit("Set TransObject FadeOutTime", list => { if (ri < list.Count) list[ri].TransObject.FadeOutTime = v; })), labelWidth: 98));
                    toPanel.Children.Add(LabeledRow("Fade Out Curve", MakeCurveUIntCombo(to.FadeOutCurve, !ro, v => commit("Set TransObject FadeOutCurve", list => { if (ri < list.Count) list[ri].TransObject.FadeOutCurve = v; })), labelWidth: 98));
                    toPanel.Children.Add(LabeledRow("Fade Out Offset", MakeIntBox(to.FadeOutOffset, !ro, v => commit("Set TransObject FadeOutOffset", list => { if (ri < list.Count) list[ri].TransObject.FadeOutOffset = v; })), labelWidth: 98));
                    toPanel.Children.Add(MakeCheckRow("Play Pre-Entry", to.PlayPreEntry != 0, !ro, v => commit("Toggle TransObject PlayPreEntry", list => { if (ri < list.Count) list[ri].TransObject.PlayPreEntry = (byte)(v ? 1 : 0); })));
                    toPanel.Children.Add(MakeCheckRow("Play Post-Exit", to.PlayPostExit != 0, !ro, v => commit("Toggle TransObject PlayPostExit", list => { if (ri < list.Count) list[ri].TransObject.PlayPostExit = (byte)(v ? 1 : 0); })));
                    toExp.Content = toPanel;
                    toExp.Margin = new Thickness(0, 2, 0, 2);
                    rStack.Children.Add(toExp);
                }

                panel.Children.Add(rCard);
            }
        }
        if (!ro)
        {
            var addRuleBtn = MakeActionButton("+ Add Transition Rule", EFontAwesomeIcon.Solid_Plus, true, () =>
                commit("Add Music Transition Rule", list => list.Add(WwiseBankFactory.CreateDefaultMusicTransitionRule())));
            addRuleBtn.HorizontalAlignment = HorizontalAlignment.Left;
            addRuleBtn.Margin = new Thickness(0, 4, 0, 2);
            panel.Children.Add(addRuleBtn);
        }
        exp.Content = panel;
        return exp;
    }

    private static void BuildRuleIdList(
        StackPanel parent,
        IWwiseInspectorHost host,
        string header,
        List<uint> ids,
        bool ro,
        Action<string, Action<List<uint>>> commit)
    {
        parent.Children.Add(new TextBlock { Text = header, Foreground = Res("EditorMuted"), FontSize = 11, Margin = new Thickness(0, 3, 0, 2) });
        for (int i = 0; i < ids.Count; i++)
        {
            int idx = i;
            uint cur = ids[i];
            bool inBank = cur != 0 && cur != uint.MaxValue && WwiseBankOperations.FindItem(host.DraftBank, cur, WwiseHircNamespace.AudioNode) != null;
            var row = new Grid { Margin = new Thickness(0, 1, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var picker = MakeCompactIdPicker(
                currentId: cur,
                pickerTitle: "Select Music Object (4294967295 = Any)",
                buildItems: () => BuildMusicNodePickerItems(host, null),
                enabled: !ro,
                onChange: v => commit("Set Transition Rule ID", list => { if (idx < list.Count) list[idx] = v; }),
                onJump: inBank ? () => host.SelectHirc(new WwiseHircKey(cur, WwiseHircNamespace.AudioNode)) : null);
            row.Children.Add(picker);

            if (!ro && ids.Count > 1)
            {
                var rm = SmallButton("✕", () => commit("Remove Transition Rule ID", list => { if (idx < list.Count) list.RemoveAt(idx); }));
                Grid.SetColumn(rm, 1);
                row.Children.Add(rm);
            }
            parent.Children.Add(row);
        }
        if (!ro)
        {
            var addBtn = SmallButton("+ Add ID", () => commit("Add Transition Rule ID", list => list.Add(uint.MaxValue)));
            addBtn.HorizontalAlignment = HorizontalAlignment.Left;
            addBtn.Margin = new Thickness(0, 2, 0, 3);
            parent.Children.Add(addBtn);
        }
    }

    private static ComboBox MakeCurveUIntCombo(uint current, bool enabled, Action<uint> onChange)
    {
        var curEnum = Enum.IsDefined(typeof(CurveInterpolation), current)
            ? (CurveInterpolation)current
            : CurveInterpolation.Linear;
        return MakeEnumCombo(curEnum, enabled, v => onChange((uint)v));
    }

    private static List<WwisePickerItem> BuildMusicNodePickerItems(IWwiseInspectorHost host, HircType? onlyType)
    {
        var list = new List<WwisePickerItem>();
        foreach (var item in host.DraftBank.HIRC?.Items ?? [])
        {
            bool match = onlyType.HasValue
                ? item.Type.Value == onlyType.Value
                : item.Type.Value is HircType.MusicSegment or HircType.MusicRandomSequence or HircType.MusicSwitch or HircType.MusicTrack;
            if (match)
                list.Add(MakePickerItemFromHirc(host, item, "Current Bank"));
        }
        return list;
    }

    #endregion
}
