using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FontAwesome5;
using LegendaryExplorerCore.Sound.Wwise;
using ME3Tweaks.Wwiser.Formats;
using ME3Tweaks.Wwiser.Model.Action;
using ME3Tweaks.Wwiser.Model.Hierarchy;
using ME3Tweaks.Wwiser.Model.Hierarchy.Enums;
using ME3Tweaks.Wwiser.Model.ParameterNode;
using ME3Tweaks.Wwiser.Model.ParameterNode.Positioning;
using ME3Tweaks.Wwiser.Model.Plugins;
using ME3Tweaks.Wwiser.Model.RTPC;
using ME3Tweaks.Wwiser.Model.State;

namespace LegendaryExplorer.Tools.WwiseEditor;

public static partial class WwiseInspectorBuilder
{
    #region Version-Safe Enum Helpers & Extra Input Primitives

    private static uint GetBankVersion(IWwiseInspectorHost host) => host?.DraftBank?.BKHD?.BankGeneratorVersion ?? 134u;

    private static ParameterId.RtpcParameterId[] GetValidRtpcParamIds(uint bankVersion, ParameterId.RtpcParameterId? includeCurrent = null)
    {
        var list = new List<ParameterId.RtpcParameterId>();
        foreach (var pid in Enum.GetValues<ParameterId.RtpcParameterId>())
        {
            if (pid == ParameterId.RtpcParameterId.UnknownCustom1)
            {
                list.Add(pid);
                continue;
            }
            if (pid == includeCurrent || new ParameterId { ParamId = pid }.IsValidOnVersion(bankVersion))
                list.Add(pid);
        }
        return list.ToArray();
    }

    private static RtpcType.RtpcTypeInner[] GetValidRtpcTypes(uint bankVersion, RtpcType.RtpcTypeInner current)
    {
        if (bankVersion <= 140)
        {
            var valid = new List<RtpcType.RtpcTypeInner>
            {
                RtpcType.RtpcTypeInner.GameParameter,
                RtpcType.RtpcTypeInner.MIDIParameter,
                RtpcType.RtpcTypeInner.Modulator
            };
            if (!valid.Contains(current)) valid.Add(current);
            return valid.ToArray();
        }
        return Enum.GetValues<RtpcType.RtpcTypeInner>();
    }

    private static AccumType.AccumTypeInner[] GetValidAccumTypes(uint bankVersion, AccumType.AccumTypeInner current)
    {
        if (bankVersion <= 125)
        {
            var valid = new List<AccumType.AccumTypeInner>
            {
                AccumType.AccumTypeInner.Exclusive,
                AccumType.AccumTypeInner.Additive,
                AccumType.AccumTypeInner.Multiply
            };
            if (!valid.Contains(current)) valid.Add(current);
            return valid.ToArray();
        }
        return Enum.GetValues<AccumType.AccumTypeInner>();
    }

    private static CurveScaling.CurveScalingInner[] GetValidCurveScalings(uint bankVersion, CurveScaling.CurveScalingInner current)
    {
        var valid = new List<CurveScaling.CurveScalingInner>
        {
            CurveScaling.CurveScalingInner.None,
            CurveScaling.CurveScalingInner.dB_96_3,
            CurveScaling.CurveScalingInner.Log,
            CurveScaling.CurveScalingInner.dBToLin
        };
        if (bankVersion is >= 46 and <= 62 || current == CurveScaling.CurveScalingInner.dB_255)
            valid.Insert(1, CurveScaling.CurveScalingInner.dB_255);
        if (!valid.Contains(current)) valid.Add(current);
        return valid.ToArray();
    }

    private static TextBox MakeByteBox(byte current, bool enabled, Action<byte> onCommit)
    {
        var tb = new TextBox { Text = current.ToString(CultureInfo.InvariantCulture), IsEnabled = enabled };
        void Commit()
        {
            string s = tb.Text?.Trim();
            bool ok = s != null && s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? byte.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte v)
                : byte.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v);
            if (ok && v != current) onCommit(v);
            else if (!ok) tb.Text = current.ToString(CultureInfo.InvariantCulture);
        }
        tb.LostFocus += (_, _) => Commit();
        tb.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) { Commit(); e.Handled = true; } };
        return tb;
    }

    private static TextBox MakeHexByteBox(byte current, bool enabled, Action<byte> onCommit)
    {
        var tb = new TextBox { Text = $"0x{current:X2}", FontFamily = new FontFamily("Consolas"), IsEnabled = enabled };
        void Commit()
        {
            string s = tb.Text?.Trim();
            if (s != null && s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
            if (byte.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte v) && v != current)
                onCommit(v);
            else
                tb.Text = $"0x{current:X2}";
        }
        tb.LostFocus += (_, _) => Commit();
        tb.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) { Commit(); e.Handled = true; } };
        return tb;
    }

    private static TextBox MakeSByteBox(sbyte current, bool enabled, Action<sbyte> onCommit)
    {
        var tb = new TextBox { Text = current.ToString(CultureInfo.InvariantCulture), IsEnabled = enabled };
        void Commit()
        {
            if (sbyte.TryParse(tb.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out sbyte v) && v != current)
                onCommit(v);
            else
                tb.Text = current.ToString(CultureInfo.InvariantCulture);
        }
        tb.LostFocus += (_, _) => Commit();
        tb.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) { Commit(); e.Handled = true; } };
        return tb;
    }

    private static Grid MakeMinMaxUShortRow(ushort min, ushort max, bool enabled, Action<ushort, ushort> onCommit)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var minBox = MakeUShortBox(min, enabled, v => onCommit(v, max));
        minBox.ToolTip = "Min offset";
        var maxBox = MakeUShortBox(max, enabled, v => onCommit(min, v));
        maxBox.ToolTip = "Max offset";
        g.Children.Add(minBox);
        Grid.SetColumn(maxBox, 2);
        g.Children.Add(maxBox);
        return g;
    }

    private static Grid MakeMinMaxShortRow(short min, short max, bool enabled, Action<short, short> onCommit)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var minBox = MakeShortBox(min, enabled, v => onCommit(v, max));
        minBox.ToolTip = "Min";
        var maxBox = MakeShortBox(max, enabled, v => onCommit(min, v));
        maxBox.ToolTip = "Max";
        g.Children.Add(minBox);
        Grid.SetColumn(maxBox, 2);
        g.Children.Add(maxBox);
        return g;
    }

    private static Border MakeSubCard(out StackPanel content)
    {
        content = new StackPanel();
        return new Border
        {
            Background = Res("EditorInput"),
            BorderBrush = Res("EditorBorder"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(7, 5, 7, 6),
            Margin = new Thickness(0, 3, 0, 5),
            Child = content
        };
    }

    private static ComboBox MakeFilteredEnumCombo<TEnum>(TEnum[] options, TEnum current, bool enabled, Action<TEnum> onChange) where TEnum : struct, Enum
    {
        var combo = new ComboBox
        {
            ItemsSource = options,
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

    #endregion

    #region Shared Curve Points Editor

    private static void BuildCurvePointsEditor(
        StackPanel panel,
        List<RtpcGraphItem> points,
        bool ro,
        Action<string, Action<List<RtpcGraphItem>>> commit,
        string xTooltip = "Input / X",
        string yTooltip = "Output / Y",
        int minPointsToKeep = 1)
    {
        panel.Children.Add(BuildCurvePreview(points));

        for (int pi = 0; pi < points.Count; pi++)
        {
            int ptIdx = pi;
            var pt = points[pi];
            var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(95) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var fromBox = MakeFloatBox(pt.From, !ro, v => commit("Edit Curve X", pts => { if (ptIdx < pts.Count) pts[ptIdx].From = v; }));
            fromBox.ToolTip = xTooltip;
            row.Children.Add(fromBox);

            var toBox = MakeFloatBox(pt.To, !ro, v => commit("Edit Curve Y", pts => { if (ptIdx < pts.Count) pts[ptIdx].To = v; }));
            toBox.ToolTip = yTooltip;
            toBox.Margin = new Thickness(4, 0, 4, 0);
            Grid.SetColumn(toBox, 1);
            row.Children.Add(toBox);

            var interpBox = MakeEnumCombo(pt.Interp, !ro, v => commit("Edit Curve Interpolation", pts => { if (ptIdx < pts.Count) pts[ptIdx].Interp = v; }));
            Grid.SetColumn(interpBox, 2);
            row.Children.Add(interpBox);

            if (!ro && points.Count > minPointsToKeep)
            {
                var rm = SmallButton("✕", () => commit("Remove Curve Point", pts => { if (ptIdx < pts.Count) pts.RemoveAt(ptIdx); }));
                Grid.SetColumn(rm, 3);
                row.Children.Add(rm);
            }
            panel.Children.Add(row);
        }

        if (!ro)
        {
            var addPt = SmallButton("+ Add Point", () => commit("Add Curve Point", pts =>
            {
                var last = pts.LastOrDefault();
                pts.Add(new RtpcGraphItem
                {
                    From = (last?.From ?? 0f) + 25f,
                    To = last?.To ?? 0f,
                    Interp = CurveInterpolation.Linear
                });
            }));
            addPt.HorizontalAlignment = HorizontalAlignment.Left;
            addPt.Margin = new Thickness(0, 4, 0, 4);
            panel.Children.Add(addPt);
        }
    }

    #endregion

    #region Shared RTPC Curves Editor

    private static void BuildRtpcRows(
        StackPanel panel,
        IWwiseInspectorHost host,
        RtpcParameterNodeBase rtpcNode,
        bool ro,
        Action<string, Action<RtpcParameterNodeBase>> commit,
        bool includeSectionHeader = true,
        bool defaultCustomParam = false)
    {
        if (rtpcNode == null) return;
        int count = rtpcNode.Rtpcs?.Count ?? 0;
        uint bankVersion = GetBankVersion(host);

        if (includeSectionHeader && (count > 0 || !ro))
            panel.Children.Add(SectionSubHeader($"RTPC Curves ({count})"));

        if (count == 0)
        {
            if (!includeSectionHeader)
                panel.Children.Add(MutedText("No RTPC curves on this object."));
        }
        else
        {
            for (int i = 0; i < rtpcNode.Rtpcs.Count; i++)
            {
                int ri = i;
                var r = rtpcNode.Rtpcs[i];
                string paramName = r.ParamId.ParamId == ParameterId.RtpcParameterId.UnknownCustom1 && r.ParamId.CustomValue.HasValue
                    ? $"Custom Param {r.ParamId.CustomValue.Value}"
                    : r.ParamId.ParamId?.ToString() ?? r.ParamId.ModParamId?.ToString() ?? $"Param {r.ParamId.CustomValue}";
                string summary = $"{paramName} ← RTPC {host.NameResolver.FormatId(r.RtpcId)} ({r.RtpcConversionTable.Graph.Count} pts)";

                var card = MakeSubCard(out var rStack);
                var hdr = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
                if (!ro)
                {
                    var rm = SmallButton("✕", () => commit("Remove RTPC Curve", n =>
                    {
                        if (ri < n.Rtpcs.Count) n.Rtpcs.RemoveAt(ri);
                    }));
                    DockPanel.SetDock(rm, Dock.Right);
                    hdr.Children.Add(rm);
                }
                hdr.Children.Add(new TextBlock
                {
                    Text = summary,
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 11.5,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = summary
                });
                rStack.Children.Add(hdr);

                rStack.Children.Add(LabeledRow("RTPC ID", MakeUIntBox(r.RtpcId, !ro, v => commit("Set RTPC ID", n =>
                {
                    if (ri < n.Rtpcs.Count) n.Rtpcs[ri].RtpcId = v;
                })), labelWidth: 84));

                var validRtpcTypes = GetValidRtpcTypes(bankVersion, r.RtpcType.Value);
                rStack.Children.Add(LabeledRow("RTPC Type", MakeFilteredEnumCombo(validRtpcTypes, r.RtpcType.Value, !ro, v => commit("Set RTPC Type", n =>
                {
                    if (ri < n.Rtpcs.Count) n.Rtpcs[ri].RtpcType.Value = v;
                })), labelWidth: 84));

                var validAccums = GetValidAccumTypes(bankVersion, r.RtpcAccum.Value);
                rStack.Children.Add(LabeledRow("Accum Type", MakeFilteredEnumCombo(validAccums, r.RtpcAccum.Value, !ro, v => commit("Set RTPC Accum", n =>
                {
                    if (ri < n.Rtpcs.Count) n.Rtpcs[ri].RtpcAccum.Value = v;
                })), labelWidth: 84));

                var currentParam = r.ParamId.ParamId ?? ParameterId.RtpcParameterId.UnknownCustom1;
                var validParams = GetValidRtpcParamIds(bankVersion, currentParam);
                rStack.Children.Add(LabeledRow("Param ID", MakeFilteredEnumCombo(validParams, currentParam, !ro, v => commit("Set RTPC ParamId", n =>
                {
                    if (ri < n.Rtpcs.Count)
                    {
                        if (v == ParameterId.RtpcParameterId.UnknownCustom1)
                            n.Rtpcs[ri].ParamId.CustomValue = n.Rtpcs[ri].ParamId.CustomValue ?? 0;
                        else
                            n.Rtpcs[ri].ParamId.ParamId = v;
                    }
                })), labelWidth: 84));

                if (currentParam == ParameterId.RtpcParameterId.UnknownCustom1)
                {
                    rStack.Children.Add(LabeledRow("Custom #", MakeByteBox(r.ParamId.CustomValue ?? 0, !ro, v => commit("Set RTPC Custom Param", n =>
                    {
                        if (ri < n.Rtpcs.Count) n.Rtpcs[ri].ParamId.CustomValue = v;
                    })), labelWidth: 84));
                }

                rStack.Children.Add(LabeledRow("Curve ID", MakeUIntBox(r.RtpcCurveId, !ro, v => commit("Set RTPC CurveId", n =>
                {
                    if (ri < n.Rtpcs.Count) n.Rtpcs[ri].RtpcCurveId = v;
                })), labelWidth: 84));

                var validScalings = GetValidCurveScalings(bankVersion, r.RtpcConversionTable.Scaling.Value);
                rStack.Children.Add(LabeledRow("Scaling", MakeFilteredEnumCombo(validScalings, r.RtpcConversionTable.Scaling.Value, !ro, v => commit("Set RTPC Scaling", n =>
                {
                    if (ri < n.Rtpcs.Count) n.Rtpcs[ri].RtpcConversionTable.Scaling.Value = v;
                })), labelWidth: 84));

                var ptsExp = MakeExpander($"Curve Points ({r.RtpcConversionTable.Graph.Count})", isExpanded: false);
                var ptsPanel = new StackPanel();
                BuildCurvePointsEditor(
                    ptsPanel,
                    r.RtpcConversionTable.Graph,
                    ro,
                    (desc, mutatePts) => commit(desc, n => { if (ri < n.Rtpcs.Count) mutatePts(n.Rtpcs[ri].RtpcConversionTable.Graph); }),
                    xTooltip: "RTPC Value (X)",
                    yTooltip: "Property Value (Y)",
                    minPointsToKeep: 1);
                ptsExp.Content = ptsPanel;
                ptsExp.Margin = new Thickness(0, 4, 0, 0);
                rStack.Children.Add(ptsExp);

                panel.Children.Add(card);
            }
        }

        if (!ro)
        {
            var addBtn = MakeActionButton("+ Add RTPC Curve", EFontAwesomeIcon.Solid_ChartLine, true, () =>
            {
                commit("Add RTPC Curve", n =>
                {
                    var paramId = defaultCustomParam
                        ? new ParameterId { CustomValue = 0 }
                        : new ParameterId { ParamId = ParameterId.RtpcParameterId.Volume };
                    n.Rtpcs.Add(new Rtpc
                    {
                        RtpcId = 0,
                        RtpcType = new RtpcType(RtpcType.RtpcTypeInner.GameParameter),
                        RtpcAccum = new AccumType(AccumType.AccumTypeInner.Additive),
                        ParamId = paramId,
                        RtpcCurveId = WwiseBankFactory.GenerateUniqueId(host.DraftBank),
                        RtpcConversionTable = new RtpcConversionTable
                        {
                            Scaling = new CurveScaling { Value = CurveScaling.CurveScalingInner.None },
                            Graph =
                            [
                                new RtpcGraphItem { From = 0f, To = 0f, Interp = CurveInterpolation.Linear },
                                new RtpcGraphItem { From = 100f, To = 0f, Interp = CurveInterpolation.Linear }
                            ]
                        }
                    });
                });
            });
            addBtn.HorizontalAlignment = HorizontalAlignment.Left;
            addBtn.Margin = new Thickness(0, 4, 0, 2);
            panel.Children.Add(addBtn);
        }
    }

    #endregion

    #region Shared StateChunk Editor

    private static void BuildStateChunkRows(
        StackPanel panel,
        IWwiseInspectorHost host,
        StateChunk stateChunk,
        bool ro,
        Action<string, Action<StateChunk>> commit,
        bool includeSectionHeader = true,
        bool isFxContext = false)
    {
        if (stateChunk == null) return;
        int groupCount = stateChunk.GroupChunks?.Count ?? 0;
        int totalStates = stateChunk.GroupChunks?.Sum(g => g.StateGroup?.States?.Count ?? 0) ?? 0;
        uint bankVersion = GetBankVersion(host);

        if (includeSectionHeader && (groupCount > 0 || (stateChunk.PropertyInfo?.Count ?? 0) > 0 || !ro))
            panel.Children.Add(SectionSubHeader($"States ({groupCount} group(s), {totalStates} state(s))"));

        // Editable StateChunk.PropertyInfo (StateProp)
        int propInfoCount = stateChunk.PropertyInfo?.Count ?? 0;
        if (propInfoCount > 0 || !ro)
        {
            var spExp = MakeExpander($"State Properties ({propInfoCount})", isExpanded: propInfoCount > 0 && propInfoCount <= 4);
            var spPanel = new StackPanel();
            if (propInfoCount == 0)
            {
                spPanel.Children.Add(MutedText("No State property accumulation rules."));
            }
            else
            {
                for (int pi = 0; pi < stateChunk.PropertyInfo.Count; pi++)
                {
                    int propIdx = pi;
                    var sp = stateChunk.PropertyInfo[pi];
                    var spCard = MakeSubCard(out var spStack);

                    var spHdr = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
                    if (!ro)
                    {
                        var rm = SmallButton("✕", () => commit("Remove State Property", sc =>
                        {
                            if (propIdx < sc.PropertyInfo.Count) sc.PropertyInfo.RemoveAt(propIdx);
                        }));
                        DockPanel.SetDock(rm, Dock.Right);
                        spHdr.Children.Add(rm);
                    }
                    ParameterId.RtpcParameterId? decodedParam = !isFxContext && sp.PropertyId.Value <= byte.MaxValue
                        ? ParameterId.DecodeRtpcParameterId((byte)sp.PropertyId.Value, bankVersion)
                        : null;
                    string propName = isFxContext
                        ? $"Plugin Param #{sp.PropertyId.Value}"
                        : (decodedParam.HasValue ? $"{decodedParam.Value} (#{sp.PropertyId.Value})" : $"Prop #{sp.PropertyId.Value}");
                    spHdr.Children.Add(new TextBlock
                    {
                        Text = propName,
                        FontWeight = FontWeights.SemiBold,
                        FontSize = 11.5,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    spStack.Children.Add(spHdr);

                    if (!isFxContext && decodedParam.HasValue)
                    {
                        var validStateParams = GetValidRtpcParamIds(bankVersion, decodedParam.Value)
                            .Where(p => p != ParameterId.RtpcParameterId.UnknownCustom1)
                            .ToArray();
                        spStack.Children.Add(LabeledRow("Property", MakeFilteredEnumCombo(validStateParams, decodedParam.Value, !ro, v => commit("Set State Property", sc =>
                        {
                            if (propIdx < sc.PropertyInfo.Count)
                                sc.PropertyInfo[propIdx].PropertyId.Value = ParameterId.EncodeRtpcParameterId(v, bankVersion);
                        })), labelWidth: 82));
                    }
                    else
                    {
                        spStack.Children.Add(LabeledRow(isFxContext ? "Param Index" : "Property ID", MakeUIntBox(sp.PropertyId.Value, !ro, v => commit("Set State Property ID", sc =>
                        {
                            if (propIdx < sc.PropertyInfo.Count) sc.PropertyInfo[propIdx].PropertyId.Value = v;
                        })), labelWidth: 82));
                    }

                    var validAccums = GetValidAccumTypes(bankVersion, sp.AccumType.Value);
                    spStack.Children.Add(LabeledRow("Accum Type", MakeFilteredEnumCombo(validAccums, sp.AccumType.Value, !ro, v => commit("Set State Prop Accum", sc =>
                    {
                        if (propIdx < sc.PropertyInfo.Count) sc.PropertyInfo[propIdx].AccumType.Value = v;
                    })), labelWidth: 82));

                    spStack.Children.Add(MakeCheckRow("In dB", sp.InDb, !ro, v => commit("Toggle State Prop InDb", sc =>
                    {
                        if (propIdx < sc.PropertyInfo.Count) sc.PropertyInfo[propIdx].InDb = v;
                    })));

                    spPanel.Children.Add(spCard);
                }
            }

            if (!ro)
            {
                if (isFxContext)
                {
                    var addSpBtn = SmallButton("+ State Prop", () => commit("Add FX State Prop", sc =>
                    {
                        uint nextIdx = sc.PropertyInfo.Count > 0 ? sc.PropertyInfo.Max(x => x.PropertyId.Value) + 1 : 0u;
                        sc.PropertyInfo.Add(new StateProp
                        {
                            PropertyId = new VarCount { Value = nextIdx },
                            AccumType = new AccumType(AccumType.AccumTypeInner.Additive),
                            InDb = false
                        });
                    }));
                    addSpBtn.HorizontalAlignment = HorizontalAlignment.Left;
                    addSpBtn.Margin = new Thickness(0, 4, 0, 0);
                    spPanel.Children.Add(addSpBtn);
                }
                else
                {
                    var addSpGrid = new Grid { Margin = new Thickness(0, 4, 0, 0) };
                    addSpGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    addSpGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    ParameterId.RtpcParameterId[] quickStateProps =
                    [
                        ParameterId.RtpcParameterId.Volume,
                        ParameterId.RtpcParameterId.Pitch,
                        ParameterId.RtpcParameterId.LPF,
                        ParameterId.RtpcParameterId.HPF,
                        ParameterId.RtpcParameterId.BusVolume,
                        ParameterId.RtpcParameterId.MakeUpGain,
                        ParameterId.RtpcParameterId.OutputBusVolume
                    ];
                    var allValid = GetValidRtpcParamIds(bankVersion)
                        .Where(p => p != ParameterId.RtpcParameterId.UnknownCustom1)
                        .ToList();
                    var ordered = quickStateProps.Where(allValid.Contains).Concat(allValid.Except(quickStateProps)).ToList();
                    var combo = new ComboBox { ItemsSource = ordered, SelectedIndex = 0 };
                    addSpGrid.Children.Add(combo);
                    var addSpBtn = SmallButton("+ State Prop", () =>
                    {
                        if (combo.SelectedItem is ParameterId.RtpcParameterId pid)
                        {
                            byte wireId = ParameterId.EncodeRtpcParameterId(pid, bankVersion);
                            commit($"Add State Prop {pid}", sc => sc.PropertyInfo.Add(new StateProp
                            {
                                PropertyId = new VarCount { Value = wireId },
                                AccumType = new AccumType(AccumType.AccumTypeInner.Additive),
                                InDb = pid is ParameterId.RtpcParameterId.Volume
                                    or ParameterId.RtpcParameterId.BusVolume
                                    or ParameterId.RtpcParameterId.MakeUpGain
                                    or ParameterId.RtpcParameterId.OutputBusVolume
                            }));
                        }
                    });
                    Grid.SetColumn(addSpBtn, 1);
                    addSpGrid.Children.Add(addSpBtn);
                    spPanel.Children.Add(addSpGrid);
                }
            }
            spExp.Content = spPanel;
            spExp.Margin = new Thickness(0, 2, 0, 6);
            panel.Children.Add(spExp);
        }

        if (groupCount == 0)
        {
            if (!includeSectionHeader)
                panel.Children.Add(MutedText("No State references on this object."));
        }
        else
        {
            for (int gi = 0; gi < stateChunk.GroupChunks.Count; gi++)
            {
                int groupIdx = gi;
                var gc = stateChunk.GroupChunks[gi];
                var grpBorder = MakeSubCard(out var grpStack);

                var hdr = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
                if (!ro)
                {
                    var rmGrp = SmallButton("✕", () => commit($"Remove State Group {gc.Id}", sc =>
                    {
                        if (groupIdx < sc.GroupChunks.Count) sc.GroupChunks.RemoveAt(groupIdx);
                    }));
                    DockPanel.SetDock(rmGrp, Dock.Right);
                    hdr.Children.Add(rmGrp);
                }
                hdr.Children.Add(new TextBlock
                {
                    Text = $"State Group: {host.NameResolver.FormatId(gc.Id)}",
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                grpStack.Children.Add(hdr);

                grpStack.Children.Add(LabeledRow("Group ID", MakeUIntBox(gc.Id, !ro, v => commit("Set StateGroup ID", sc =>
                {
                    if (groupIdx < sc.GroupChunks.Count) sc.GroupChunks[groupIdx].Id = v;
                })), labelWidth: 82));

                if (gc.StateGroup != null)
                {
                    grpStack.Children.Add(LabeledRow("Sync Type", MakeEnumCombo(gc.StateGroup.StateSyncType.Value, !ro, v =>
                        commit("Set State SyncType", sc =>
                        {
                            if (groupIdx < sc.GroupChunks.Count) sc.GroupChunks[groupIdx].StateGroup.StateSyncType.Value = v;
                        })), labelWidth: 82));

                    var states = gc.StateGroup.States ?? [];
                    for (int si = 0; si < states.Count; si++)
                    {
                        int stateIdx = si;
                        var st = states[si];
                        bool instInBank = st.StateInstanceId != 0 &&
                            WwiseBankOperations.FindItem(host.DraftBank, st.StateInstanceId, WwiseHircNamespace.State) != null;

                        var stHdr = new DockPanel { Margin = new Thickness(0, 4, 0, 2) };
                        if (!ro)
                        {
                            var rmSt = SmallButton("✕", () => commit("Remove State Entry", sc =>
                            {
                                if (groupIdx < sc.GroupChunks.Count && stateIdx < sc.GroupChunks[groupIdx].StateGroup.States.Count)
                                    sc.GroupChunks[groupIdx].StateGroup.States.RemoveAt(stateIdx);
                            }));
                            DockPanel.SetDock(rmSt, Dock.Right);
                            stHdr.Children.Add(rmSt);
                        }
                        stHdr.Children.Add(new TextBlock
                        {
                            Text = $"State Value: {host.NameResolver.FormatId(st.Id)}",
                            Foreground = Res("EditorMuted"),
                            FontSize = 11,
                            VerticalAlignment = VerticalAlignment.Center,
                            TextTrimming = TextTrimming.CharacterEllipsis
                        });
                        grpStack.Children.Add(stHdr);

                        grpStack.Children.Add(LabeledRow("Value ID", MakeUIntBox(st.Id, !ro, v => commit("Set State Value ID", sc =>
                        {
                            if (groupIdx < sc.GroupChunks.Count && stateIdx < sc.GroupChunks[groupIdx].StateGroup.States.Count)
                                sc.GroupChunks[groupIdx].StateGroup.States[stateIdx].Id = v;
                        })), labelWidth: 82));

                        uint instId = st.StateInstanceId;
                        grpStack.Children.Add(LabeledRow("State Obj", MakeCompactIdPicker(
                            currentId: instId,
                            pickerTitle: "Select State HIRC Object (or Custom ID)",
                            buildItems: () => BuildShareSetPickerItems(host, HircType.State),
                            enabled: !ro,
                            onChange: newInstId => commit("Set State Instance ID", sc =>
                            {
                                if (groupIdx < sc.GroupChunks.Count && stateIdx < sc.GroupChunks[groupIdx].StateGroup.States.Count)
                                    sc.GroupChunks[groupIdx].StateGroup.States[stateIdx].StateInstanceId = newInstId;
                            }),
                            onJump: instInBank ? () => host.SelectHirc(new WwiseHircKey(instId, WwiseHircNamespace.State)) : null), labelWidth: 82));
                    }

                    if (!ro)
                    {
                        var addSt = SmallButton("+ Add State", () => commit("Add State Entry", sc =>
                        {
                            if (groupIdx < sc.GroupChunks.Count)
                                sc.GroupChunks[groupIdx].StateGroup.States.Add(new ME3Tweaks.Wwiser.Model.State.State());
                        }));
                        addSt.HorizontalAlignment = HorizontalAlignment.Left;
                        addSt.Margin = new Thickness(0, 5, 0, 0);
                        grpStack.Children.Add(addSt);
                    }
                }

                panel.Children.Add(grpBorder);
            }
        }

        if (!ro)
        {
            var addGrp = MakeActionButton("+ Add State Group", EFontAwesomeIcon.Solid_ToggleOn, true, () =>
                commit("Add State Group", sc => sc.GroupChunks.Add(new StateGroupChunk())));
            addGrp.HorizontalAlignment = HorizontalAlignment.Left;
            addGrp.Margin = new Thickness(0, 4, 0, 2);
            panel.Children.Add(addGrp);
        }
    }

    #endregion

    #region Shared Positioning, Aux Sends, FX Chunks, Plugin Params, and ExceptParams Editors

    private static Expander BuildPositioningSection(
        PositioningChunk pos,
        bool ro,
        Action<string, Action<PositioningChunk>> commit)
    {
        var posExp = MakeExpander("Positioning & 3D Spatialization", isExpanded: pos.HasPositioning || pos.Has3DPositioning);
        var posPanel = new StackPanel();

        posPanel.Children.Add(MakeCheckRow("Override Parent Positioning", pos.HasPositioning, !ro, val =>
            commit("Toggle Positioning Override", p => p.HasPositioning = val)));
        posPanel.Children.Add(MakeCheckRow("Enable 3D Spatialization", pos.Has3DPositioning, !ro, val =>
            commit("Toggle 3D Spatialization", p => p.Has3DPositioning = val)));
        posPanel.Children.Add(LabeledRow("Speaker Panning", MakeEnumCombo(pos.PanningType, !ro, val =>
            commit("Set Speaker Panning", p => p.PanningType = val))));
        posPanel.Children.Add(LabeledRow("3D Position Type", MakeEnumCombo(pos.PositionType, !ro, val =>
            commit("Set 3D Position Type", p =>
            {
                p.PositionType = val;
                p.HasAutomation = val != PositioningChunk.PositionType3D.Emitter;
                if (p.HasAutomation) p.AutomationData ??= new Automation();
            }))));

        if (pos.Has3DPositioning)
        {
            posPanel.Children.Add(SectionSubHeader("3D Spatialization Mode"));
            posPanel.Children.Add(MakeCheckRow("Position Only (3D)", pos.Mode.HasFlag(SpatializationMode.PositionOnly), !ro, val =>
                commit("Toggle PositionOnly", p => p.Mode = SetFlag(p.Mode, SpatializationMode.PositionOnly, val))));
            posPanel.Children.Add(MakeCheckRow("Position + Orientation (3D)", pos.Mode.HasFlag(SpatializationMode.PositionAndOrientation), !ro, val =>
                commit("Toggle PositionAndOrientation", p => p.Mode = SetFlag(p.Mode, SpatializationMode.PositionAndOrientation, val))));
            posPanel.Children.Add(MakeCheckRow("Enable Attenuation", pos.Mode.HasFlag(SpatializationMode.EnableAttenuation), !ro, val =>
                commit("Toggle EnableAttenuation", p => p.Mode = SetFlag(p.Mode, SpatializationMode.EnableAttenuation, val))));
            posPanel.Children.Add(MakeCheckRow("Hold Emitter Pos/Orient", pos.Mode.HasFlag(SpatializationMode.HoldEmitterPosAndOrient), !ro, val =>
                commit("Toggle HoldEmitterPosAndOrient", p => p.Mode = SetFlag(p.Mode, SpatializationMode.HoldEmitterPosAndOrient, val))));
            posPanel.Children.Add(MakeCheckRow("Hold Listener Orient", pos.Mode.HasFlag(SpatializationMode.HoldListenerOrient), !ro, val =>
                commit("Toggle HoldListenerOrient", p => p.Mode = SetFlag(p.Mode, SpatializationMode.HoldListenerOrient, val))));
            posPanel.Children.Add(MakeCheckRow("Enable Diffraction", pos.Mode.HasFlag(SpatializationMode.EnableDiffraction), !ro, val =>
                commit("Toggle EnableDiffraction", p => p.Mode = SetFlag(p.Mode, SpatializationMode.EnableDiffraction, val))));
            posPanel.Children.Add(MakeCheckRow("Do Not Loop Automation", pos.Mode.HasFlag(SpatializationMode.IsNotLooping), !ro, val =>
                commit("Toggle IsNotLooping", p => p.Mode = SetFlag(p.Mode, SpatializationMode.IsNotLooping, val))));

            if (pos.HasAutomation)
            {
                static Automation EnsureAuto(PositioningChunk p) => p.AutomationData ??= new Automation();
                var auto = pos.AutomationData ?? new Automation();
                var autoExp = MakeExpander($"3D Automation ({auto.Vertices.Count} vertices, {auto.PathList.Count} paths)",
                    isExpanded: auto.Vertices.Count > 0 || auto.PathList.Count > 0);
                var autoPanel = new StackPanel();

                autoPanel.Children.Add(LabeledRow("Path Mode", MakeEnumCombo(auto.PathMode.Value, !ro, val =>
                    commit("Set Automation PathMode", p => EnsureAuto(p).PathMode.Value = val)), labelWidth: 96));
                autoPanel.Children.Add(LabeledRow("Transition (ms)", MakeIntBox(auto.TransitionTime, !ro, val =>
                    commit("Set Automation TransitionTime", p => EnsureAuto(p).TransitionTime = val)), labelWidth: 96));

                // Vertices
                autoPanel.Children.Add(SectionSubHeader($"Path Vertices ({auto.Vertices.Count})"));
                for (int vi = 0; vi < auto.Vertices.Count; vi++)
                {
                    int vIdx = vi;
                    var vtx = auto.Vertices[vi];
                    var vRow = new Grid { Margin = new Thickness(0, 2, 0, 2) };
                    vRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    vRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    vRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    vRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    vRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var xBox = MakeFloatBox(vtx.X, !ro, v => commit("Edit Vertex X", p => { var a = EnsureAuto(p); if (vIdx < a.Vertices.Count) a.Vertices[vIdx].X = v; }));
                    xBox.ToolTip = "X";
                    vRow.Children.Add(xBox);

                    var yBox = MakeFloatBox(vtx.Y, !ro, v => commit("Edit Vertex Y", p => { var a = EnsureAuto(p); if (vIdx < a.Vertices.Count) a.Vertices[vIdx].Y = v; }));
                    yBox.ToolTip = "Y";
                    yBox.Margin = new Thickness(3, 0, 0, 0);
                    Grid.SetColumn(yBox, 1);
                    vRow.Children.Add(yBox);

                    var zBox = MakeFloatBox(vtx.Z, !ro, v => commit("Edit Vertex Z", p => { var a = EnsureAuto(p); if (vIdx < a.Vertices.Count) a.Vertices[vIdx].Z = v; }));
                    zBox.ToolTip = "Z";
                    zBox.Margin = new Thickness(3, 0, 0, 0);
                    Grid.SetColumn(zBox, 2);
                    vRow.Children.Add(zBox);

                    var dBox = MakeFloatBox(vtx.Duration, !ro, v => commit("Edit Vertex Duration", p => { var a = EnsureAuto(p); if (vIdx < a.Vertices.Count) a.Vertices[vIdx].Duration = v; }));
                    dBox.ToolTip = "Duration (ms)";
                    dBox.Margin = new Thickness(3, 0, 0, 0);
                    Grid.SetColumn(dBox, 3);
                    vRow.Children.Add(dBox);

                    if (!ro)
                    {
                        var rm = SmallButton("✕", () => commit("Remove Path Vertex", p => { var a = EnsureAuto(p); if (vIdx < a.Vertices.Count) a.Vertices.RemoveAt(vIdx); }));
                        Grid.SetColumn(rm, 4);
                        vRow.Children.Add(rm);
                    }
                    autoPanel.Children.Add(vRow);
                }
                if (!ro)
                {
                    var addVtx = SmallButton("+ Add Vertex", () => commit("Add Path Vertex", p => EnsureAuto(p).Vertices.Add(new PathVertex())));
                    addVtx.HorizontalAlignment = HorizontalAlignment.Left;
                    addVtx.Margin = new Thickness(0, 3, 0, 4);
                    autoPanel.Children.Add(addVtx);
                }

                // PathList + paired AutomationParams3D (always kept in 1:1 lockstep!)
                autoPanel.Children.Add(SectionSubHeader($"Paths & 3D Ranges ({auto.PathList.Count})"));
                for (int pi = 0; pi < auto.PathList.Count; pi++)
                {
                    int pIdx = pi;
                    var pl = auto.PathList[pi];
                    var ap = pi < auto.AutomationParams.Count ? auto.AutomationParams[pi] : new AutomationParams3D();
                    var pCard = MakeSubCard(out var pStack);
                    var pHdr = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
                    if (!ro)
                    {
                        var rm = SmallButton("✕", () => commit("Remove Automation Path", p =>
                        {
                            var a = EnsureAuto(p);
                            if (pIdx < a.PathList.Count) a.PathList.RemoveAt(pIdx);
                            if (pIdx < a.AutomationParams.Count) a.AutomationParams.RemoveAt(pIdx);
                        }));
                        DockPanel.SetDock(rm, Dock.Right);
                        pHdr.Children.Add(rm);
                    }
                    pHdr.Children.Add(new TextBlock { Text = $"Path #{pi}", FontWeight = FontWeights.SemiBold, FontSize = 11.5 });
                    pStack.Children.Add(pHdr);

                    pStack.Children.Add(LabeledRow("Vertex Offset", MakeUIntBox(pl.VerticesOffset, !ro, v =>
                        commit("Set Path Offset", p => { var a = EnsureAuto(p); if (pIdx < a.PathList.Count) a.PathList[pIdx].VerticesOffset = v; })), labelWidth: 92));
                    pStack.Children.Add(LabeledRow("Vertex Count", MakeUIntBox(pl.NumVertices, !ro, v =>
                        commit("Set Path Vertex Count", p => { var a = EnsureAuto(p); if (pIdx < a.PathList.Count) a.PathList[pIdx].NumVertices = v; })), labelWidth: 92));
                    pStack.Children.Add(LabeledRow("X / Y / Z Range", MakeXyzFloatRow(ap.XRange, ap.YRange, ap.ZRange, !ro, (x, y, z) =>
                        commit("Edit Path 3D Range", p =>
                        {
                            var a = EnsureAuto(p);
                            while (a.AutomationParams.Count <= pIdx)
                                a.AutomationParams.Add(new AutomationParams3D());
                            a.AutomationParams[pIdx].XRange = x;
                            a.AutomationParams[pIdx].YRange = y;
                            a.AutomationParams[pIdx].ZRange = z;
                        })), labelWidth: 92));
                    autoPanel.Children.Add(pCard);
                }
                if (!ro)
                {
                    var addPath = SmallButton("+ Add Path", () => commit("Add Automation Path", p =>
                    {
                        var a = EnsureAuto(p);
                        a.PathList.Add(new PathListItemOffset());
                        a.AutomationParams.Add(new AutomationParams3D());
                    }));
                    addPath.HorizontalAlignment = HorizontalAlignment.Left;
                    addPath.Margin = new Thickness(0, 3, 0, 2);
                    autoPanel.Children.Add(addPath);
                }

                autoExp.Content = autoPanel;
                autoExp.Margin = new Thickness(0, 6, 0, 0);
                posPanel.Children.Add(autoExp);
            }
        }

        posExp.Content = posPanel;
        return posExp;
    }

    private static Grid MakeXyzFloatRow(float x, float y, float z, bool enabled, Action<float, float, float> onCommit)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var xb = MakeFloatBox(x, enabled, v => onCommit(v, y, z)); xb.ToolTip = "X Range";
        var yb = MakeFloatBox(y, enabled, v => onCommit(x, v, z)); yb.ToolTip = "Y Range";
        var zb = MakeFloatBox(z, enabled, v => onCommit(x, y, v)); zb.ToolTip = "Z Range";
        g.Children.Add(xb);
        Grid.SetColumn(yb, 2); g.Children.Add(yb);
        Grid.SetColumn(zb, 4); g.Children.Add(zb);
        return g;
    }

    private static void BuildAuxParamsRows(
        StackPanel panel,
        IWwiseInspectorHost host,
        AuxParams aux,
        uint excludeBusId,
        bool ro,
        Action<string, Action<AuxParams>> commit)
    {
        if (aux == null) return;
        panel.Children.Add(MakeCheckRow("Override Game Aux Sends", aux.Unk1, !ro, val =>
            commit("Toggle OverrideGameAuxSends", a => a.Unk1 = val)));
        panel.Children.Add(MakeCheckRow("Use Game Aux Sends", aux.Unk2, !ro, val =>
            commit("Toggle UseGameAuxSends", a => a.Unk2 = val)));
        panel.Children.Add(MakeCheckRow("Override User Aux Sends", aux.OverrideUserAuxSends, !ro, val =>
            commit("Toggle OverrideUserAuxSends", a => a.OverrideUserAuxSends = val)));
        panel.Children.Add(MakeCheckRow("Override Reflections Aux", aux.OverrideReflectionsAuxBus, !ro, val =>
            commit("Toggle OverrideReflectionsAuxBus", a => a.OverrideReflectionsAuxBus = val)));
        panel.Children.Add(MakeCheckRow("Has User Aux Bus Sends", aux.HasAux, !ro, val =>
            commit("Toggle HasAux", a => a.HasAux = val)));

        if (aux.HasAux)
        {
            for (int i = 0; i < 4; i++)
            {
                int slot = i;
                uint auxId = i < aux.AuxId.Length ? aux.AuxId[i] : 0;
                bool auxInBank = auxId != 0 && WwiseBankOperations.FindItem(host.DraftBank, auxId, WwiseHircNamespace.Bus) != null;
                panel.Children.Add(MakeIdPickerRow(
                    label: $"Aux Bus {slot}",
                    currentId: auxId,
                    resolvedSummary: DescribeHircOrBusId(host, auxId, WwiseHircNamespace.Bus, zeroLabel: "(None / 0)"),
                    pickerTitle: $"Select Aux Bus {slot}",
                    buildItems: () => BuildBusPickerItems(host, excludeId: excludeBusId),
                    defaultCategory: null,
                    enabled: !ro,
                    onChange: val => commit($"Set AuxBus {slot}", a =>
                    {
                        if (a.AuxId.Length < 4) a.AuxId = new uint[4];
                        a.AuxId[slot] = val;
                    }),
                    onJump: auxInBank ? () => host.SelectHirc(new WwiseHircKey(auxId, WwiseHircNamespace.Bus)) : null));
            }
        }
    }

    private static FrameworkElement BuildFxBypassBar(byte currentMask, bool ro, Action<byte> onChange)
    {
        var wrap = new WrapPanel { Margin = new Thickness(0, 2, 0, 4) };
        string[] labels = ["Slot 0", "Slot 1", "Slot 2", "Slot 3", "All"];
        for (int bit = 0; bit < 5; bit++)
        {
            int b = bit;
            bool isSet = (currentMask & (1 << b)) != 0;
            var cb = new CheckBox
            {
                Content = labels[b],
                IsChecked = isSet,
                IsEnabled = !ro,
                Margin = new Thickness(0, 2, 10, 2)
            };
            cb.Checked += (_, _) => { if (!isSet) onChange((byte)(currentMask | (1 << b))); };
            cb.Unchecked += (_, _) => { if (isSet) onChange((byte)(currentMask & ~(1 << b))); };
            wrap.Children.Add(cb);
        }
        return wrap;
    }

    private static Border BuildDialogueEffectCard(IWwiseInspectorHost host, HircItemContainer container)
    {
        var card = MakeSectionCard("Voice effect", WwisePalette.FxBrush, EFontAwesomeIcon.Solid_Magic);
        var panel = (StackPanel)card.Child;
        var node = ((IHasNode)container.Item).NodeBaseParameters;
        var presets = WwiseDialogueEffect.ForGame(host.BankExport.Game).ToList();
        var fx = node.FxParams;
        var current = presets.FirstOrDefault(p => p.Matches(fx));
        var picker = new ComboBox { IsEnabled = !host.IsReadOnly, Margin = new Thickness(0, 0, 6, 0) };
        picker.Items.Add("Inherit parent FX");
        picker.Items.Add("Dry · No insert FX");
        foreach (var preset in presets) picker.Items.Add(preset.Name);
        int original = current != null ? presets.IndexOf(current) + 2 :
            fx.FxChunks.Count == 0 ? (fx.IsOverrideParentFx ? 1 : 0) : -1;
        if (original < 0)
            original = picker.Items.Add(new ComboBoxItem { Content = "Custom FX", IsEnabled = false });

        var row = new DockPanel();
        var apply = new Button { Content = "Apply FX", Padding = new Thickness(9, 4, 9, 4) };
        var preview = new Button { Content = "Preview", Padding = new Thickness(9, 4, 9, 4), Margin = new Thickness(0, 0, 6, 0) };
        ToolTipService.SetShowOnDisabled(preview, true);
        DockPanel.SetDock(apply, Dock.Right);
        DockPanel.SetDock(preview, Dock.Right);
        row.Children.Add(apply);
        row.Children.Add(preview);
        row.Children.Add(picker);
        panel.Children.Add(row);
        var hint = MutedText("");
        panel.Children.Add(hint);
        WwiseDialogueEffect Selected() => picker.SelectedIndex >= 2 ? presets.ElementAtOrDefault(picker.SelectedIndex - 2) : null;
        var key = WwiseBankOperations.GetHircKey(container);
        // Previews play this Sound, or a mixer's first Sound
        uint PreviewSource()
        {
            if (host.DraftBank == null) return 0;
            var nodes = host.DraftBank.HIRC.Items.Select(c => c.Item).OfType<IHasNode>()
                .GroupBy(n => ((HircItem)n).Id).ToDictionary(g => g.Key, g => g.First());
            bool Under(IHasNode n)
            {
                for (int depth = 0; n != null && depth < 64; depth++)
                {
                    if (((HircItem)n).Id == key.Id) return true;
                    n = nodes.GetValueOrDefault(n.NodeBaseParameters.DirectParentId);
                }
                return false;
            }
            return host.DraftBank.HIRC.Items.Select(c => c.Item).OfType<Sound>()
                .FirstOrDefault(s => !WwiseBankOperations.IsSourcePlugin(s.BankSourceData) &&
                    s.BankSourceData.MediaInformation.SourceId != 0 && Under(s))?.BankSourceData.MediaInformation.SourceId ?? 0;
        }
        int previewGeneration = 0;
        void UpdatePreview()
        {
            var preset = Selected();
            bool sound = PreviewSource() != 0;
            preview.IsEnabled = preset != null && sound;
            preview.ToolTip = preset == null ? "Choose an effect preset to preview."
                : sound ? $"Play {(container.Item is Sound ? "this Sound" : "this mixer’s first Sound")} through {preset.Name}."
                : container.Item is Sound ? "This Sound has no audio." : "No Sound with audio under this mixer.";
        }
        picker.SelectionChanged += (_, _) =>
        {
            previewGeneration++;
            bool changed = picker.SelectedIndex >= 0 && picker.SelectedIndex != original;
            apply.IsEnabled = changed && !host.IsReadOnly;
            UpdatePreview();
            string description = Selected()?.Chain ?? picker.SelectedIndex switch
            {
                0 => "Use the parent’s insert effects.",
                1 => "Suppress inherited insert effects.",
                _ => "Edit individual slots under Insert Effects."
            };
            hint.Text = changed ? $"{description} · Replaces local slots and bypass flags. Keeps bus and gain." : description;
        };
        picker.SelectedIndex = original;
        if (container.Item is ActorMixer)
            panel.Children.Add(MutedText("Affects all voices inheriting from this mixer. Use a local mixer for changes specific to this bank."));
        if (node.Rtpc.Rtpcs.Any(r => r.ParamId.ParamId is ParameterId.RtpcParameterId.BypassFX0 or
                ParameterId.RtpcParameterId.BypassFX1 or ParameterId.RtpcParameterId.BypassFX2 or
                ParameterId.RtpcParameterId.BypassFX3 or ParameterId.RtpcParameterId.BypassAllFX))
            panel.Children.Add(InfoBanner("Existing RTPCs can bypass slots during playback. They will be kept."));

        preview.Click += async (_, _) =>
        {
            var draft = host.DraftBank;
            var preset = Selected();
            uint source = PreviewSource();
            if (preset == null || source == 0) return;
            int generation = ++previewGeneration;
            preview.IsEnabled = false;
            try
            {
                var chain = await VoiceEffectSamples.LoadAsync(preset);
                if (card.IsLoaded && draft == host.DraftBank && generation == previewGeneration && Selected() == preset)
                    host.PlayMediaSource(source, $"{host.NameResolver.FormatId(key.Id)} · {preset.Name}", chain);
            }
            catch (Exception ex)
            {
                if (card.IsLoaded && draft == host.DraftBank && generation == previewGeneration && Selected() == preset)
                    MessageBox.Show($"Could not load the voice effect.\n{ex.Message}", "Voice effect", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                if (card.IsLoaded && host.DraftBank != null && generation == previewGeneration)
                    UpdatePreview();
            }
        };

        apply.Click += async (_, _) =>
        {
            var draft = host.DraftBank;
            var preset = Selected();
            bool dry = picker.SelectedIndex == 1;
            apply.IsEnabled = picker.IsEnabled = false;
            try
            {
                var install = preset == null ? null : await Task.Run(preset.Prepare);
                if (!card.IsLoaded || draft != host.DraftBank || host.IsReadOnly) return;
                string label = preset?.Name ?? (dry ? "Dry" : "Inherit parent FX");
                host.CommitEdit($"Set voice effect on {key.Id} to {label}", bank =>
                {
                    var target = (IHasNode)WwiseBankOperations.FindItem(bank, key).Item;
                    if (install != null) install(bank, target.NodeBaseParameters);
                    else target.NodeBaseParameters.FxParams = new InitialFxParams { IsOverrideParentFx = dry };
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not load the voice effect.\n{ex.Message}", "Voice effect", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                apply.IsEnabled = picker.IsEnabled = true;
            }
        };
        return card;
    }

    private static void BuildFxChunksEditor(
        StackPanel panel,
        IWwiseInspectorHost host,
        List<FxChunk> fxChunks,
        byte bitsFxBypass,
        bool ro,
        Action<string, Action<List<FxChunk>>> commitChunks,
        Action<byte> commitBypass)
    {
        if (fxChunks.Count > 0)
        {
            panel.Children.Add(LabeledRow("Bypass FX", BuildFxBypassBar(bitsFxBypass, ro, commitBypass), labelWidth: 74));
        }

        for (int i = 0; i < fxChunks.Count; i++)
        {
            int fi = i;
            var fx = fxChunks[i];
            var fxKey = ResolveFxKeyInBank(host.DraftBank, fx.Id, fx.IsShareSet);
            string pluginLabel = fxKey.HasValue && WwiseBankOperations.FindItem(host.DraftBank, fxKey.Value)?.Item is FxBase fxObj
                ? (WwiseBankOperations.GetKnownPluginName(fxObj.Plugin) is { } kn ? $" · {kn}" : "")
                : "";

            if (fxKey.HasValue && host.NameResolver.TryResolve(fxKey.Value, out string effectName))
                pluginLabel = $" · {effectName}";
            var slotCard = MakeSubCard(out var slotStack);
            var hdr = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
            if (!ro)
            {
                var rm = SmallButton("✕", () => commitChunks("Remove FX Slot", list => { if (fi < list.Count) list.RemoveAt(fi); }));
                DockPanel.SetDock(rm, Dock.Right);
                hdr.Children.Add(rm);
            }
            hdr.Children.Add(new TextBlock
            {
                Text = $"FX Slot {fx.FxIndex}{pluginLabel}",
                TextWrapping = TextWrapping.Wrap,
                FontWeight = FontWeights.SemiBold,
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center
            });
            slotStack.Children.Add(hdr);

            slotStack.Children.Add(LabeledRow("Slot Index", MakeByteBox(fx.FxIndex, !ro, v =>
                commitChunks("Set FX Slot Index", list => { if (fi < list.Count) list[fi].FxIndex = v; })), labelWidth: 78));

            slotStack.Children.Add(LabeledRow("FX Object", MakeCompactIdPicker(
                currentId: fx.Id,
                pickerTitle: "Select Effect FX (ShareSet or Custom)",
                buildItems: () => BuildShareSetPickerItems(host, fx.IsShareSet ? HircType.FxShareSet : HircType.FxCustom),
                enabled: !ro,
                onChange: newFxId => commitChunks($"Set FX Slot {fx.FxIndex} ID", list => { if (fi < list.Count) list[fi].Id = newFxId; }),
                onJump: fxKey.HasValue ? () => host.SelectHirc(fxKey.Value) : null), labelWidth: 78));

            var flagWrap = new WrapPanel();
            var ssCb = MakeCheckRow("ShareSet", fx.IsShareSet, !ro, v =>
                commitChunks("Toggle FX IsShareSet", list => { if (fi < list.Count) list[fi].IsShareSet = v; }));
            ssCb.Margin = new Thickness(0, 2, 12, 2);
            flagWrap.Children.Add(ssCb);
            flagWrap.Children.Add(MakeCheckRow("Rendered", fx.IsRendered, !ro, v =>
                commitChunks("Toggle FX IsRendered", list => { if (fi < list.Count) list[fi].IsRendered = v; })));
            slotStack.Children.Add(flagWrap);

            panel.Children.Add(slotCard);
        }

        if (!ro)
        {
            var addFxBtn = MakeActionButton("+ Add FX Slot", EFontAwesomeIcon.Solid_Magic, true, () =>
            {
                commitChunks("Add FX Slot", list =>
                {
                    byte nextSlot = (byte)(list.Count > 0 ? list.Max(x => x.FxIndex) + 1 : 0);
                    list.Add(new FxChunk { FxIndex = nextSlot, Id = 0, IsShareSet = true });
                });
            });
            addFxBtn.HorizontalAlignment = HorizontalAlignment.Left;
            addFxBtn.Margin = new Thickness(0, 4, 0, 2);
            panel.Children.Add(addFxBtn);
        }
    }

    private sealed record PluginPropBinding(
        string Group,
        string Label,
        string Unit,
        bool IsHex,
        Type PropType,
        Func<IPluginParams, object> Getter,
        Action<IPluginParams, object> Setter);

    private static List<PluginPropBinding> CollectPluginParamBindings(IPluginParams typed)
    {
        var bindings = new List<PluginPropBinding>();

        static void AddNestedGroup(
            List<PluginPropBinding> target,
            string groupName,
            Type elemType,
            Func<IPluginParams, object> elemGetter)
        {
            foreach (var prop in elemType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                var attr = prop.GetCustomAttribute<PluginParamAttribute>();
                if (attr == null) continue;
                var p = prop;
                target.Add(new PluginPropBinding(
                    groupName,
                    attr.Label,
                    attr.Unit,
                    attr.IsHex,
                    p.PropertyType,
                    root => p.GetValue(elemGetter(root)),
                    (root, val) => p.SetValue(elemGetter(root), val)));
            }
        }

        // Handle leading nested arrays first where Wwise places them before scalar fields
        if (typed is ParametricEqPluginParams)
        {
            for (int i = 0; i < 3; i++)
            {
                int idx = i;
                AddNestedGroup(bindings, $"Band {i + 1}", typeof(ParametricEqBandParams),
                    root => ((ParametricEqPluginParams)root).Bands[idx]);
            }
        }
        else if (typed is GuitarDistortionPluginParams)
        {
            for (int i = 0; i < 3; i++)
            {
                int idx = i;
                AddNestedGroup(bindings, $"Pre-EQ Band {i + 1}", typeof(GuitarDistortionBandParams),
                    root => ((GuitarDistortionPluginParams)root).PreEq[idx]);
            }
            for (int i = 0; i < 3; i++)
            {
                int idx = i;
                AddNestedGroup(bindings, $"Post-EQ Band {i + 1}", typeof(GuitarDistortionBandParams),
                    root => ((GuitarDistortionPluginParams)root).PostEq[idx]);
            }
        }
        else if (typed is StereoDelayPluginParams)
        {
            AddNestedGroup(bindings, "Left Channel", typeof(StereoDelayChannelParams), root => ((StereoDelayPluginParams)root).Channels[0]);
            AddNestedGroup(bindings, "Right Channel", typeof(StereoDelayChannelParams), root => ((StereoDelayPluginParams)root).Channels[1]);
        }
        else if (typed is HarmonizerPluginParams)
        {
            AddNestedGroup(bindings, "Voice 1", typeof(HarmonizerVoiceParams), root => ((HarmonizerPluginParams)root).Voices[0]);
            AddNestedGroup(bindings, "Voice 2", typeof(HarmonizerVoiceParams), root => ((HarmonizerPluginParams)root).Voices[1]);
        }

        // Top-level [PluginParam] properties on the typed IPluginParams model
        foreach (var prop in typed.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var attr = prop.GetCustomAttribute<PluginParamAttribute>();
            if (attr == null) continue;
            var p = prop;
            bindings.Add(new PluginPropBinding(
                attr.Group,
                attr.Label,
                attr.Unit,
                attr.IsHex,
                p.PropertyType,
                root => p.GetValue(root),
                (root, val) => p.SetValue(root, val)));
        }

        // Trailing dynamic custom delay lines for Wwise Matrix Reverb
        if (typed is MatrixReverbPluginParams mr && mr.DelayLengthsMode == AkMatrixReverbDelayMode.Custom)
        {
            int count = (int)Math.Min(mr.NumberOfDelays, PluginParamRegistry.MaxMatrixReverbDelays);
            for (int i = 0; i < count; i++)
            {
                int idx = i;
                bindings.Add(new PluginPropBinding(
                    "Custom Delay Times",
                    $"Delay #{i + 1}",
                    "ms",
                    false,
                    typeof(float),
                    root =>
                    {
                        var list = ((MatrixReverbPluginParams)root).CustomDelayTimes;
                        return idx < list.Count ? list[idx] : 10f + idx * 5f;
                    },
                    (root, val) =>
                    {
                        var list = ((MatrixReverbPluginParams)root).CustomDelayTimes;
                        while (list.Count <= idx) list.Add(10f + list.Count * 5f);
                        list[idx] = Convert.ToSingle(val);
                    }));
            }
        }

        return bindings;
    }

    private static FrameworkElement BuildPluginParamsEditor(
        IWwiseInspectorHost host,
        string title,
        uint pluginId,
        PluginParameters pluginParams,
        bool ro,
        Action<string, Action<PluginParameters>> commit)
    {
        var container = new StackPanel { Margin = new Thickness(0, 4, 0, 2) };
        uint bankVersion = GetBankVersion(host);
        byte[] rawBytes = pluginParams?.GetRawBytes(bankVersion) ?? [];

        // Use the strongly-typed IPluginParams only when its runtime type actually matches pluginId
        IPluginParams typedParams = PluginParamRegistry.MatchesPluginId(pluginId, pluginParams?.PluginParams)
            ? pluginParams.PluginParams
            : (rawBytes.Length > 0 ? PluginParamRegistry.Deserialize(pluginId, rawBytes, bankVersion) : null);

        if (typedParams != null)
        {
            string pluginName = PluginParamRegistry.GetKnownPluginName(pluginId) ?? typedParams.GetType().Name;
            var bindings = CollectPluginParamBindings(typedParams);

            var groupOrder = new List<string>();
            var grouped = new Dictionary<string, List<PluginPropBinding>>();
            foreach (var b in bindings)
            {
                if (!grouped.TryGetValue(b.Group, out var list))
                {
                    list = new List<PluginPropBinding>();
                    grouped[b.Group] = list;
                    groupOrder.Add(b.Group);
                }
                list.Add(b);
            }

            void CommitBinding(PluginPropBinding binding, object newValue)
            {
                commit($"Edit {pluginName} {binding.Label}", pp =>
                {
                    if (!PluginParamRegistry.MatchesPluginId(pluginId, pp.PluginParams))
                    {
                        var parsed = PluginParamRegistry.Deserialize(pluginId, pp.GetRawBytes(bankVersion), bankVersion);
                        if (parsed != null) pp.PluginParams = parsed;
                    }
                    if (PluginParamRegistry.MatchesPluginId(pluginId, pp.PluginParams) && pp.PluginParams is { } target)
                    {
                        binding.Setter(target, newValue);
                        pp.ParamSize = (uint)pp.GetRawBytes(bankVersion).Length;
                    }
                });
            }

            void PopulateGroup(StackPanel target, List<PluginPropBinding> items)
            {
                foreach (var b in items)
                {
                    var binding = b;
                    string label = string.IsNullOrEmpty(binding.Unit) ? binding.Label : $"{binding.Label} ({binding.Unit})";
                    object cur = binding.Getter(typedParams);

                    if (binding.PropType == typeof(float))
                    {
                        target.Children.Add(LabeledRow(label, MakeFloatBox(Convert.ToSingle(cur), !ro,
                            v => CommitBinding(binding, v)), labelWidth: 132));
                    }
                    else if (binding.PropType == typeof(uint))
                    {
                        if (typedParams is MatrixReverbPluginParams && binding.Label == "Number of Delays")
                        {
                            uint curDelays = Math.Min(Convert.ToUInt32(cur), PluginParamRegistry.MaxMatrixReverbDelays);
                            var options = new List<uint> { 4, 8, 12, 16 };
                            if (!options.Contains(curDelays)) options.Add(curDelays);
                            options.Sort();
                            var combo = new ComboBox { ItemsSource = options, SelectedItem = curDelays, IsEnabled = !ro };
                            combo.SelectionChanged += (_, _) =>
                            {
                                if (combo.SelectedItem is uint picked && picked != curDelays)
                                    CommitBinding(binding, picked);
                            };
                            target.Children.Add(LabeledRow(label, combo, labelWidth: 132));
                        }
                        else
                        {
                            var box = binding.IsHex
                                ? MakeHexUIntBox(Convert.ToUInt32(cur), !ro, v => CommitBinding(binding, v))
                                : MakeUIntBox(Convert.ToUInt32(cur), !ro, v => CommitBinding(binding, v));
                            target.Children.Add(LabeledRow(label, box, labelWidth: 132));
                        }
                    }
                    else if (binding.PropType == typeof(int))
                    {
                        target.Children.Add(LabeledRow(label, MakeIntBox(Convert.ToInt32(cur), !ro,
                            v => CommitBinding(binding, v)), labelWidth: 132));
                    }
                    else if (binding.PropType == typeof(ushort))
                    {
                        target.Children.Add(LabeledRow(label, MakeUShortBox(Convert.ToUInt16(cur), !ro,
                            v => CommitBinding(binding, v)), labelWidth: 132));
                    }
                    else if (binding.PropType == typeof(short))
                    {
                        target.Children.Add(LabeledRow(label, MakeShortBox(Convert.ToInt16(cur), !ro,
                            v => CommitBinding(binding, v)), labelWidth: 132));
                    }
                    else if (binding.PropType == typeof(bool))
                    {
                        target.Children.Add(MakeCheckRow(binding.Label, Convert.ToBoolean(cur), !ro,
                            v => CommitBinding(binding, v)));
                    }
                    else if (binding.PropType.IsEnum)
                    {
                        var values = Enum.GetValues(binding.PropType).Cast<object>().ToList();
                        if (!values.Contains(cur)) values.Add(cur);
                        var combo = new ComboBox
                        {
                            ItemsSource = values,
                            SelectedItem = cur,
                            IsEnabled = !ro
                        };
                        combo.SelectionChanged += (_, _) =>
                        {
                            if (combo.SelectedItem != null && !Equals(combo.SelectedItem, cur))
                                CommitBinding(binding, combo.SelectedItem);
                        };
                        target.Children.Add(LabeledRow(label, combo, labelWidth: 132));
                    }
                }
            }

            if (groupOrder.Count == 1)
            {
                container.Children.Add(SectionSubHeader($"{pluginName} Parameters"));
                PopulateGroup(container, grouped[groupOrder[0]]);
            }
            else
            {
                container.Children.Add(SectionSubHeader($"{pluginName} Parameters ({rawBytes.Length} bytes)"));
                for (int gi = 0; gi < groupOrder.Count; gi++)
                {
                    string grpName = groupOrder[gi];
                    bool expandByDefault = gi < 2 && grpName is not ("Algorithm Tunings" or "Custom Delay Times");
                    var grpExp = MakeExpander(grpName, isExpanded: expandByDefault);
                    var grpPanel = new StackPanel();
                    PopulateGroup(grpPanel, grouped[grpName]);
                    grpExp.Content = grpPanel;
                    grpExp.Margin = new Thickness(0, 2, 0, 4);
                    container.Children.Add(grpExp);
                }
            }

            if (typedParams is SoundSeedWindPluginParams windParams)
            {
                BuildSoundSeedWindCollectionsEditor(container, windParams, ro, (desc, mutate) =>
                    commit(desc, pp =>
                    {
                        if (pp.PluginParams is SoundSeedWindPluginParams w)
                        {
                            mutate(w);
                            pp.ParamSize = (uint)pp.GetRawBytes(bankVersion).Length;
                        }
                    }));
            }
            else if (typedParams is SoundSeedWooshPluginParams wooshParams)
            {
                BuildSoundSeedWooshCollectionsEditor(container, wooshParams, ro, (desc, mutate) =>
                    commit(desc, pp =>
                    {
                        if (pp.PluginParams is SoundSeedWooshPluginParams w)
                        {
                            mutate(w);
                            pp.ParamSize = (uint)pp.GetRawBytes(bankVersion).Length;
                        }
                    }));
            }
        }
        else if (rawBytes.Length == 0 && PluginParamRegistry.IsSupported(pluginId))
        {
            container.Children.Add(MutedText("Plugin parameter block is currently empty (0 bytes)."));
            if (!ro)
            {
                var initBtn = MakeActionButton("Initialize Default Plugin Parameters", EFontAwesomeIcon.Solid_Magic, true, () =>
                {
                    var defaults = PluginParamRegistry.CreateDefault(pluginId);
                    if (defaults == null) return;
                    commit("Initialize Default Plugin Parameters", pp =>
                    {
                        pp.PluginParams = defaults;
                        pp.ParamSize = (uint)pp.GetRawBytes(bankVersion).Length;
                    });
                });
                initBtn.HorizontalAlignment = HorizontalAlignment.Left;
                initBtn.Margin = new Thickness(0, 2, 0, 4);
                container.Children.Add(initBtn);
            }
        }
        else if (rawBytes.Length > 0)
        {
            container.Children.Add(MutedText("Third-party or variable-curve plugin payload (no fixed parameter schema) — edit raw bytes below."));
        }

        // Always keep raw hex fallback available (collapsed when typed schema succeeded)
        container.Children.Add(BuildPluginParamsHexEditor(
            host,
            typedParams != null ? $"Raw {title} (Hex)" : title,
            pluginId,
            pluginParams,
            ro,
            commit,
            expandedByDefault: typedParams == null && rawBytes.Length > 0));

        return container;
    }

    private static Expander BuildPluginParamsHexEditor(
        IWwiseInspectorHost host,
        string title,
        uint pluginId,
        PluginParameters pluginParams,
        bool ro,
        Action<string, Action<PluginParameters>> commit,
        bool expandedByDefault = false)
    {
        uint bankVersion = GetBankVersion(host);
        byte[] data = pluginParams?.GetRawBytes(bankVersion) ?? [];
        var exp = MakeExpander($"{title} ({data.Length} bytes)", isExpanded: expandedByDefault);
        var panel = new StackPanel();

        panel.Children.Add(MutedText("Raw plugin parameter payload (hex bytes). Applying updates ParamSize automatically."));
        var hexBox = new TextBox
        {
            Text = data.Length > 0 ? FormatHex(data) : "",
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            MinHeight = 64,
            MaxHeight = 160,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalContentAlignment = VerticalAlignment.Top,
            IsReadOnly = ro,
            Margin = new Thickness(0, 3, 0, 5)
        };
        panel.Children.Add(hexBox);

        if (!ro)
        {
            var applyBtn = MakeActionButton("Apply Plugin Params Hex", EFontAwesomeIcon.Solid_Wrench, true, () =>
            {
                string trimmed = hexBox.Text?.Trim() ?? "";
                byte[] parsed;
                if (trimmed.Length == 0)
                {
                    parsed = [];
                }
                else if (!TryParseHex(trimmed, out parsed))
                {
                    MessageBox.Show("Invalid hex bytes. Enter space-separated 2-digit hex pairs (or leave empty for 0 bytes).",
                        "Plugin Parameters", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                commit("Edit Plugin Parameters", pp =>
                {
                    pp.ParamSize = (uint)parsed.Length;
                    pp.PluginParams = PluginParamRegistry.Deserialize(pluginId, parsed, bankVersion)
                                      ?? new EmptyPluginParams { Data = parsed };
                });
            });
            applyBtn.HorizontalAlignment = HorizontalAlignment.Left;
            panel.Children.Add(applyBtn);
        }

        exp.Content = panel;
        exp.Margin = new Thickness(0, 6, 0, 4);
        return exp;
    }

    private static void BuildExceptParamsEditor(
        StackPanel panel,
        IWwiseInspectorHost host,
        ExceptParams exceptParams,
        bool ro,
        Action<string, Action<ExceptParams>> commit)
    {
        if (exceptParams == null) return;
        var list = exceptParams.Exceptions ?? [];
        var exp = MakeExpander($"Exceptions ({list.Count})", isExpanded: list.Count > 0);
        var expPanel = new StackPanel();

        if (list.Count == 0)
        {
            expPanel.Children.Add(MutedText("No target exceptions on this Action."));
        }
        else
        {
            for (int i = 0; i < list.Count; i++)
            {
                int ei = i;
                var ex = list[i];
                var target = ex.Id != 0
                    ? (WwiseBankOperations.FindItem(host.DraftBank, ex.Id, ex.IsBus ? WwiseHircNamespace.Bus : WwiseHircNamespace.AudioNode)
                       ?? WwiseBankOperations.FindItem(host.DraftBank, ex.Id))
                    : null;

                var card = MakeSubCard(out var eStack);
                var hdr = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
                if (!ro)
                {
                    var rm = SmallButton("✕", () => commit("Remove Action Exception", ep =>
                    {
                        if (ei < ep.Exceptions.Count) ep.Exceptions.RemoveAt(ei);
                    }));
                    DockPanel.SetDock(rm, Dock.Right);
                    hdr.Children.Add(rm);
                }
                hdr.Children.Add(new TextBlock
                {
                    Text = $"Exception #{i + 1}: {host.NameResolver.FormatId(ex.Id)}",
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                });
                eStack.Children.Add(hdr);

                eStack.Children.Add(LabeledRow("Target ID", MakeCompactIdPicker(
                    currentId: ex.Id,
                    pickerTitle: "Select Exception Object or Bus",
                    buildItems: () => ex.IsBus ? BuildBusPickerItems(host) : BuildActionTargetPickerItems(host),
                    enabled: !ro,
                    onChange: newId => commit("Set Exception Target ID", ep => { if (ei < ep.Exceptions.Count) ep.Exceptions[ei].Id = newId; }),
                    onJump: target != null ? () => host.SelectHirc(WwiseBankOperations.GetHircKey(target)) : null), labelWidth: 74));

                eStack.Children.Add(MakeCheckRow("Is Bus", ex.IsBus, !ro, v => commit("Toggle Exception IsBus", ep =>
                {
                    if (ei < ep.Exceptions.Count) ep.Exceptions[ei].IsBus = v;
                })));

                expPanel.Children.Add(card);
            }
        }

        if (!ro)
        {
            var addBtn = SmallButton("+ Add Exception", () => commit("Add Action Exception", ep =>
            {
                ep.Exceptions.Add(new ElementException { Id = 0, IsBus = false });
            }));
            addBtn.HorizontalAlignment = HorizontalAlignment.Left;
            addBtn.Margin = new Thickness(0, 4, 0, 2);
            expPanel.Children.Add(addBtn);
        }

        exp.Content = expPanel;
        exp.Margin = new Thickness(0, 6, 0, 2);
        panel.Children.Add(exp);
    }

    private static string GetSoundSeedCurveName(uint curveId, bool isWind) => curveId switch
    {
        0 => isWind ? "Average Velocity" : "Object Speed",
        3 => "Direction",
        6 => "Variability",
        9 => "Gustiness",
        20 => "Frequency Scale",
        23 => "Q Factor Scale",
        26 => "Gain Offset",
        _ => $"Curve #{curveId}"
    };

    private static void BuildSoundSeedCurvesExpander(
        StackPanel parent,
        List<SoundSeedAutomationCurve> curves,
        bool isWind,
        bool ro,
        Action<string, Action<List<SoundSeedAutomationCurve>>> commitCurves)
    {
        var exp = MakeExpander($"Automation Curves ({curves.Count})", isExpanded: false);
        var panel = new StackPanel();
        if (curves.Count == 0)
        {
            panel.Children.Add(MutedText("No internal automation curves."));
        }
        else
        {
            for (int ci = 0; ci < curves.Count; ci++)
            {
                int cIdx = ci;
                var curve = curves[ci];
                var cCard = MakeSubCard(out var cStack);
                var hdr = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
                if (!ro)
                {
                    var rm = SmallButton("✕", () => commitCurves("Remove SoundSeed Curve", list => { if (cIdx < list.Count) list.RemoveAt(cIdx); }));
                    DockPanel.SetDock(rm, Dock.Right);
                    hdr.Children.Add(rm);
                }
                hdr.Children.Add(new TextBlock
                {
                    Text = $"{GetSoundSeedCurveName(curve.CurveId, isWind)} ({curve.Points.Count} pts)",
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center
                });
                cStack.Children.Add(hdr);

                for (int pi = 0; pi < curve.Points.Count; pi++)
                {
                    int pIdx = pi;
                    var pt = curve.Points[pi];
                    var row = new Grid { Margin = new Thickness(0, 1, 0, 1) };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var xBox = MakeFloatBox(pt.From, !ro, v => commitCurves("Edit Curve Point X", list => { if (cIdx < list.Count && pIdx < list[cIdx].Points.Count) list[cIdx].Points[pIdx].From = v; }));
                    xBox.ToolTip = "Time / X";
                    row.Children.Add(xBox);

                    var yBox = MakeFloatBox(pt.To, !ro, v => commitCurves("Edit Curve Point Y", list => { if (cIdx < list.Count && pIdx < list[cIdx].Points.Count) list[cIdx].Points[pIdx].To = v; }));
                    yBox.ToolTip = "Value / Y";
                    yBox.Margin = new Thickness(3, 0, 0, 0);
                    Grid.SetColumn(yBox, 1);
                    row.Children.Add(yBox);

                    var interpCombo = MakeEnumCombo((CurveInterpolation)pt.Interp, !ro, v => commitCurves("Edit Curve Point Interp", list => { if (cIdx < list.Count && pIdx < list[cIdx].Points.Count) list[cIdx].Points[pIdx].Interp = (uint)v; }));
                    interpCombo.Margin = new Thickness(3, 0, 0, 0);
                    Grid.SetColumn(interpCombo, 2);
                    row.Children.Add(interpCombo);

                    if (!ro)
                    {
                        var rmPt = SmallButton("✕", () => commitCurves("Remove Curve Point", list => { if (cIdx < list.Count && pIdx < list[cIdx].Points.Count) list[cIdx].Points.RemoveAt(pIdx); }));
                        Grid.SetColumn(rmPt, 3);
                        row.Children.Add(rmPt);
                    }
                    cStack.Children.Add(row);
                }

                if (!ro)
                {
                    var addPt = SmallButton("+ Add Point", () => commitCurves("Add Curve Point", list =>
                    {
                        if (cIdx >= list.Count) return;
                        float lastX = list[cIdx].Points.Count > 0 ? list[cIdx].Points[^1].From + 1f : 0f;
                        list[cIdx].Points.Add(new SoundSeedCurvePoint { From = lastX, To = 0f, Interp = (uint)CurveInterpolation.Linear });
                    }));
                    addPt.HorizontalAlignment = HorizontalAlignment.Left;
                    addPt.Margin = new Thickness(0, 3, 0, 0);
                    cStack.Children.Add(addPt);
                }
                panel.Children.Add(cCard);
            }
        }
        exp.Content = panel;
        exp.Margin = new Thickness(0, 2, 0, 4);
        parent.Children.Add(exp);
    }

    private static void BuildSoundSeedWindCollectionsEditor(
        StackPanel parent,
        SoundSeedWindPluginParams wind,
        bool ro,
        Action<string, Action<SoundSeedWindPluginParams>> commit)
    {
        var defExp = MakeExpander($"Deflectors ({wind.Deflectors.Count})", isExpanded: false);
        var defPanel = new StackPanel();
        if (wind.Deflectors.Count == 0)
        {
            defPanel.Children.Add(MutedText("No deflectors defined."));
        }
        else
        {
            for (int i = 0; i < wind.Deflectors.Count; i++)
            {
                int idx = i;
                var d = wind.Deflectors[i];
                var card = MakeSubCard(out var st);
                var hdr = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
                if (!ro)
                {
                    var rm = SmallButton("✕", () => commit("Remove Wind Deflector", w => { if (idx < w.Deflectors.Count) w.Deflectors.RemoveAt(idx); }));
                    DockPanel.SetDock(rm, Dock.Right);
                    hdr.Children.Add(rm);
                }
                hdr.Children.Add(new TextBlock { Text = $"Deflector #{i + 1} ({d.Frequency:0.#} Hz)", FontWeight = FontWeights.SemiBold, FontSize = 11.5 });
                st.Children.Add(hdr);
                st.Children.Add(LabeledRow("Distance (m)", MakeFloatBox(d.Distance, !ro, v => commit("Edit Deflector Distance", w => { if (idx < w.Deflectors.Count) w.Deflectors[idx].Distance = v; })), labelWidth: 96));
                st.Children.Add(LabeledRow("Angle (°)", MakeFloatBox(d.Angle, !ro, v => commit("Edit Deflector Angle", w => { if (idx < w.Deflectors.Count) w.Deflectors[idx].Angle = v; })), labelWidth: 96));
                st.Children.Add(LabeledRow("Frequency (Hz)", MakeFloatBox(d.Frequency, !ro, v => commit("Edit Deflector Frequency", w => { if (idx < w.Deflectors.Count) w.Deflectors[idx].Frequency = v; })), labelWidth: 96));
                st.Children.Add(LabeledRow("Q Factor", MakeFloatBox(d.QFactor, !ro, v => commit("Edit Deflector QFactor", w => { if (idx < w.Deflectors.Count) w.Deflectors[idx].QFactor = v; })), labelWidth: 96));
                st.Children.Add(LabeledRow("Gain (dB)", MakeFloatBox(d.Gain, !ro, v => commit("Edit Deflector Gain", w => { if (idx < w.Deflectors.Count) w.Deflectors[idx].Gain = v; })), labelWidth: 96));
                defPanel.Children.Add(card);
            }
        }
        if (!ro)
        {
            var addBtn = SmallButton("+ Add Deflector", () => commit("Add Wind Deflector", w => w.Deflectors.Add(new SoundSeedWindDeflector())));
            addBtn.HorizontalAlignment = HorizontalAlignment.Left;
            addBtn.Margin = new Thickness(0, 3, 0, 2);
            defPanel.Children.Add(addBtn);
        }
        defExp.Content = defPanel;
        defExp.Margin = new Thickness(0, 2, 0, 4);
        parent.Children.Add(defExp);

        BuildSoundSeedCurvesExpander(parent, wind.Curves, isWind: true, ro, (desc, mutate) => commit(desc, w => mutate(w.Curves)));
    }

    private static void BuildSoundSeedWooshCollectionsEditor(
        StackPanel parent,
        SoundSeedWooshPluginParams woosh,
        bool ro,
        Action<string, Action<SoundSeedWooshPluginParams>> commit)
    {
        var defExp = MakeExpander($"Deflectors ({woosh.Deflectors.Count})", isExpanded: false);
        var defPanel = new StackPanel();
        if (woosh.Deflectors.Count == 0)
        {
            defPanel.Children.Add(MutedText("No deflectors defined."));
        }
        else
        {
            for (int i = 0; i < woosh.Deflectors.Count; i++)
            {
                int idx = i;
                var d = woosh.Deflectors[i];
                var card = MakeSubCard(out var st);
                var hdr = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
                if (!ro)
                {
                    var rm = SmallButton("✕", () => commit("Remove Woosh Deflector", w => { if (idx < w.Deflectors.Count) w.Deflectors.RemoveAt(idx); }));
                    DockPanel.SetDock(rm, Dock.Right);
                    hdr.Children.Add(rm);
                }
                hdr.Children.Add(new TextBlock { Text = $"Deflector #{i + 1} ({d.Frequency:0.#} Hz)", FontWeight = FontWeights.SemiBold, FontSize = 11.5 });
                st.Children.Add(hdr);
                st.Children.Add(LabeledRow("Frequency (Hz)", MakeFloatBox(d.Frequency, !ro, v => commit("Edit Deflector Frequency", w => { if (idx < w.Deflectors.Count) w.Deflectors[idx].Frequency = v; })), labelWidth: 96));
                st.Children.Add(LabeledRow("Q Factor", MakeFloatBox(d.QFactor, !ro, v => commit("Edit Deflector QFactor", w => { if (idx < w.Deflectors.Count) w.Deflectors[idx].QFactor = v; })), labelWidth: 96));
                st.Children.Add(LabeledRow("Gain (dB)", MakeFloatBox(d.Gain, !ro, v => commit("Edit Deflector Gain", w => { if (idx < w.Deflectors.Count) w.Deflectors[idx].Gain = v; })), labelWidth: 96));
                defPanel.Children.Add(card);
            }
        }
        if (!ro)
        {
            var addBtn = SmallButton("+ Add Deflector", () => commit("Add Woosh Deflector", w => w.Deflectors.Add(new SoundSeedWooshDeflector())));
            addBtn.HorizontalAlignment = HorizontalAlignment.Left;
            addBtn.Margin = new Thickness(0, 3, 0, 2);
            defPanel.Children.Add(addBtn);
        }
        defExp.Content = defPanel;
        defExp.Margin = new Thickness(0, 2, 0, 4);
        parent.Children.Add(defExp);

        BuildSoundSeedCurvesExpander(parent, woosh.Curves, isWind: false, ro, (desc, mutate) => commit(desc, w => mutate(w.Curves)));

        var pathExp = MakeExpander($"Object Path Points ({woosh.PathPoints.Count})", isExpanded: false);
        var pathPanel = new StackPanel();
        if (woosh.PathPoints.Count == 0)
        {
            pathPanel.Children.Add(MutedText("No path points defined."));
        }
        else
        {
            for (int i = 0; i < woosh.PathPoints.Count; i++)
            {
                int idx = i;
                var pt = woosh.PathPoints[i];
                var row = new Grid { Margin = new Thickness(0, 1, 0, 1) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(MakeXyzFloatRow(pt.X, pt.Y, pt.Z, !ro, (x, y, z) => commit("Edit Woosh Path Point", w =>
                {
                    if (idx < w.PathPoints.Count) { w.PathPoints[idx].X = x; w.PathPoints[idx].Y = y; w.PathPoints[idx].Z = z; }
                })));
                if (!ro)
                {
                    var rm = SmallButton("✕", () => commit("Remove Woosh Path Point", w => { if (idx < w.PathPoints.Count) w.PathPoints.RemoveAt(idx); }));
                    Grid.SetColumn(rm, 1);
                    row.Children.Add(rm);
                }
                pathPanel.Children.Add(row);
            }
        }
        if (!ro)
        {
            var addPt = SmallButton("+ Add Path Point", () => commit("Add Woosh Path Point", w => w.PathPoints.Add(new SoundSeedPathPoint())));
            addPt.HorizontalAlignment = HorizontalAlignment.Left;
            addPt.Margin = new Thickness(0, 3, 0, 2);
            pathPanel.Children.Add(addPt);
        }
        pathExp.Content = pathPanel;
        pathExp.Margin = new Thickness(0, 2, 0, 4);
        parent.Children.Add(pathExp);
    }

    #endregion
}
