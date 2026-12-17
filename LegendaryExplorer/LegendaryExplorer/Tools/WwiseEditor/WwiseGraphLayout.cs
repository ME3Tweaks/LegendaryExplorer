using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using ME3Tweaks.Wwiser.Model.Hierarchy.Enums;

namespace LegendaryExplorer.Tools.WwiseEditor;

/// <summary>
/// Sugiyama-style layered DAG auto-layout tailored for Wwise SoundBank graphs:
/// 1. Weakly connected component partitioning with semantic ordering.
/// 2. Feedback-arc cycle breaking for malformed/cyclic graphs.
/// 3. Minimum-weighted-edge-span layering (longest-path + tight-block & single-node rank tightening).
/// 4. Virtual (dummy) node insertion so long edges route cleanly between clusters.
/// 5. Two-sided weighted barycenter + adjacent-pair transpose crossing minimization.
/// 6. Exact 1D constrained quadratic vertical alignment via Pool-Adjacent-Violators (PAV).
/// 7. Variable-width column placement and balanced multi-component packing.
/// </summary>
public static class WwiseGraphLayout
{
    private const double MinNodeWidth = 200;
    internal const double MaxNodeWidth = 270;
    private const double MinVarNodeWidth = 156;
    internal const double MaxVarNodeWidth = 220;
    private const double ColumnGap = 110;
    private const double RowGap = 28;
    private const double VariableVerticalGap = 44;
    private const double VariableHorizontalGap = 14;
    private const int MaxVarsPerRow = 3;
    private const double DummyNodeHeight = 14;
    private const double DummyRowGap = 10;
    private const double BusDummyNodeHeight = 6;
    private const double BusDummyRowGap = 6;
    private const double ComponentRowGap = 72;
    private const double ComponentColGap = 130;
    private const double CanvasMargin = 40;

    private sealed class LayoutNode
    {
        public int Id;
        public WwiseGraphNode GraphNode; // null for dummy nodes
        public bool IsDummy => GraphNode == null;
        public bool IsLowPriorityDummy;
        public double Width;
        public double SatelliteWidth;
        public double Height;
        public double GapAfter;
        public int Rank;
        public int Order;
        public double Y;
        public List<LayoutEdge> OutEdges = [];
        public List<LayoutEdge> InEdges = [];
    }

    private sealed class LayoutEdge
    {
        public LayoutNode From;
        public LayoutNode To;
        public double Weight;
        public double FromPinOffsetY;
        public double ToPinOffsetY;
        public bool Reversed;
        public bool IsLowPriority;
    }

    private sealed class ComponentLayout
    {
        public List<WwiseGraphNode> Nodes;
        public Dictionary<WwiseGraphNode, Point> RelativePositions;
        public double Width;
        public double Height;
        public int CategoryPriority;
        public string SortKey;
    }

    /// <summary>
    /// Computes clean, crossing-minimized, vertically-aligned positions for all nodes in the graph.
    /// </summary>
    public static void Arrange(
        IReadOnlyList<WwiseGraphNode> nodes,
        IReadOnlyList<WwiseGraphConnection> connections,
        IReadOnlyDictionary<WwiseGraphNode, Size> measuredSizes = null)
    {
        if (nodes == null || nodes.Count == 0) return;

        var nodeSizes = new Dictionary<WwiseGraphNode, Size>(nodes.Count);
        foreach (var n in nodes)
        {
            if (measuredSizes != null && measuredSizes.TryGetValue(n, out var sz) && sz.Width > 10 && sz.Height > 10)
                nodeSizes[n] = sz;
            else
                nodeSizes[n] = EstimateNodeSize(n);
        }

        // Group connections by endpoints (ignore self-loops)
        var nodeSet = new HashSet<WwiseGraphNode>(nodes);
        var validConns = (connections ?? [])
            .Where(c => c?.From?.Owner != null && c.To?.Owner != null
                        && c.From.Owner != c.To.Owner
                        && nodeSet.Contains(c.From.Owner)
                        && nodeSet.Contains(c.To.Owner))
            .ToList();

        var adjUndirected = new Dictionary<WwiseGraphNode, List<WwiseGraphNode>>(nodes.Count);
        foreach (var n in nodes) adjUndirected[n] = [];
        foreach (var c in validConns)
        {
            adjUndirected[c.From.Owner].Add(c.To.Owner);
            adjUndirected[c.To.Owner].Add(c.From.Owner);
        }

        // Partition into weakly connected components
        var visited = new HashSet<WwiseGraphNode>(nodes.Count);
        var connectedComps = new List<List<WwiseGraphNode>>();
        var looseNodes = new List<WwiseGraphNode>();

        foreach (var n in nodes)
        {
            if (!visited.Add(n)) continue;
            var comp = new List<WwiseGraphNode>();
            var queue = new Queue<WwiseGraphNode>();
            queue.Enqueue(n);
            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                comp.Add(cur);
                foreach (var nb in adjUndirected[cur])
                {
                    if (visited.Add(nb))
                        queue.Enqueue(nb);
                }
            }

            if (comp.Count == 1)
                looseNodes.Add(comp[0]);
            else
                connectedComps.Add(comp);
        }

        // Lay out each connected component independently
        var connByNode = validConns.ToLookup(c => c.From.Owner);
        var layouts = new List<ComponentLayout>(connectedComps.Count);
        foreach (var comp in connectedComps)
        {
            var compSet = new HashSet<WwiseGraphNode>(comp);
            var compConns = comp.SelectMany(n => connByNode[n]).Where(c => compSet.Contains(c.To.Owner)).ToList();
            layouts.Add(LayoutComponent(comp, compConns, nodeSizes));
        }

        // Sort components: primary audio/event flows first, bus hierarchies next, then others;
        // within each category, larger components first, then alphabetical by primary root title.
        layouts.Sort((a, b) =>
        {
            int cmp = a.CategoryPriority.CompareTo(b.CategoryPriority);
            if (cmp != 0) return cmp;
            cmp = b.Nodes.Count.CompareTo(a.Nodes.Count);
            if (cmp != 0) return cmp;
            return StringComparer.OrdinalIgnoreCase.Compare(a.SortKey, b.SortKey);
        });

        // Pack connected components onto canvas
        double bottomY = PackComponents(layouts);

        // Lay out unlinked singletons in a tidy type-grouped grid below connected components
        if (looseNodes.Count > 0)
        {
            LayoutLooseNodes(looseNodes, nodeSizes, bottomY);
        }
    }

    public static Size EstimateNodeSize(WwiseGraphNode node)
    {
        int titleLen = node.Title?.Length ?? 0;
        int badgeLen = node.BadgeText?.Length ?? 0;
        int subtitleLen = node.Subtitle?.Length ?? 0;

        // The initial layout runs before Nodify has measured the wrapped dialogue label.
        double dialogueHeight = 0;
        if (node.DialogueLine != null)
        {
            var text = new FormattedText(node.DialogueLine, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), 12, Brushes.White, 1) { MaxTextWidth = node.DialogueWidth };
            dialogueHeight = Math.Ceiling(text.Height) + 6;
        }

        if (node.IsVariableNode)
        {
            double varTitleWidth = 34 + titleLen * 6.8 + badgeLen * 5.8 + (node.CanPlayAudio ? 24 : 0);
            double varSubWidth = 20 + subtitleLen * 5.6;
            double varBottomWidth = node.HasBottomOutputs ? node.BottomOutputs.Count * 54 + 20 : 0;
            double varW = Math.Clamp(Math.Max(Math.Max(varTitleWidth, varSubWidth), varBottomWidth), MinVarNodeWidth, MaxVarNodeWidth);
            double varH = 92 + (node.HasBottomOutputs ? 42 : 0);
            return new Size(dialogueHeight > 0 ? node.DialogueWidth : varW, varH + dialogueHeight);
        }

        double titleWidth = 36 + titleLen * 7.0 + badgeLen * 6.2 + (node.CanPlayAudio ? 24 : 0);
        double subWidth = 20 + subtitleLen * 5.8;
        double bottomTrayWidth = node.HasBottomOutputs ? node.BottomOutputs.Count * 52 + 20 : 0;
        double width = Math.Clamp(Math.Max(Math.Max(titleWidth, subWidth), bottomTrayWidth), MinNodeWidth, MaxNodeWidth);

        int sidePinRows = Math.Max(1, Math.Max(node.SideInputs.Count, node.SideOutputs.Count));
        double topTrayH = node.HasTopInputs ? 42 : 0;
        double bottomTrayH = node.HasBottomOutputs ? 42 : 0;
        double height = topTrayH + 58 + sidePinRows * 22 + bottomTrayH;
        return new Size(dialogueHeight > 0 ? node.DialogueWidth : width, height + dialogueHeight);
    }

    private static double EstimatePinOffsetY(WwiseGraphNode node, WwiseGraphPin pin, double nodeHeight)
    {
        if (node == null || pin == null) return nodeHeight * 0.5;
        if (node.DialogueLine != null && !node.IsVariableNode) return nodeHeight - 15;
        if (pin.Category == WwiseLinkCategory.Variable)
            return pin.IsInput ? 6 : nodeHeight - 6;

        var list = pin.IsInput ? node.SideInputs : node.SideOutputs;
        int idx = list.IndexOf(pin);
        if (idx < 0) return nodeHeight * 0.5;
        double topTrayH = node.HasTopInputs ? 42 : 0;
        // Top tray (if any) + Header (~28px) + Subtitle (~22px) + Margin (~4px) + pin row center (22px per row)
        return Math.Min(nodeHeight - 10, topTrayH + 54 + idx * 22 + 11);
    }

    private static double GetEdgeWeight(WwiseGraphConnection c, int targetVarInDegree) => c.Kind switch
    {
        // Flow links: highest priority so playback chains stay straight and horizontally aligned
        WwiseConnectionKind.ExportLink => 2.6,
        WwiseConnectionKind.EventToAction => 2.4,
        WwiseConnectionKind.PlaybackChild => 2.3,
        WwiseConnectionKind.ActionToTarget => 2.1,

        // Hierarchy links: strong structural alignment, slightly subordinate to primary Flow
        WwiseConnectionKind.BusHierarchy => 2.1,
        WwiseConnectionKind.HierarchyParent => 1.9,

        // Variable links: tuck dedicated ShareSets beside their owner, keep heavily shared hubs lightweight
        WwiseConnectionKind.EffectFx => targetVarInDegree > 2 ? 0.55 : 1.25,
        WwiseConnectionKind.AttenuationLink => targetVarInDegree > 2 ? 0.55 : 1.25,
        WwiseConnectionKind.StateLink => targetVarInDegree > 2 ? 0.50 : 1.15,
        WwiseConnectionKind.AudioDeviceLink => 1.2,
        WwiseConnectionKind.AuxBusRoute => 0.50,
        WwiseConnectionKind.DuckTarget => 0.50,
        _ => 1.0
    };

    private static bool IsLowPriorityEdge(WwiseGraphConnection c, int targetVarInDegree) => c.Kind switch
    {
        WwiseConnectionKind.AuxBusRoute or WwiseConnectionKind.DuckTarget => true,
        WwiseConnectionKind.EffectFx or WwiseConnectionKind.AttenuationLink or WwiseConnectionKind.StateLink => targetVarInDegree > 2,
        _ => false
    };

    private static int GetNodeSemanticPriority(WwiseGraphNode n)
    {
        if (n.ExportReference?.IsEvent == true) return 0;
        return n.HircType switch
        {
            HircType.Event => 1,
            HircType.Action => 2,
            HircType.MusicSwitch or HircType.MusicRandomSequence or HircType.MusicSegment => 3,
            HircType.ActorMixer or HircType.SwitchContainer or HircType.RandomSequenceContainer or HircType.LayerContainer => 4,
            HircType.Sound or HircType.MusicTrack => 5,
            HircType.Bus or HircType.AuxiliaryBus => 7,
            _ => 6
        };
    }

    private static ComponentLayout LayoutComponent(
        List<WwiseGraphNode> compNodes,
        List<WwiseGraphConnection> compConns,
        Dictionary<WwiseGraphNode, Size> nodeSizes)
    {
        // Partition into primary horizontal nodes (Flow / Hierarchy) and vertical Variable satellite nodes
        // (WwiseStream, Effect FX, Attenuation, State, Audio Device) so Variable links drop cleanly top-to-bottom.
        var varNodeSet = new HashSet<WwiseGraphNode>(compNodes.Where(n => n.IsVariableNode));
        var primaryNodes = compNodes.Where(n => !varNodeSet.Contains(n)).ToList();

        // Degenerate case: component contains only Variable nodes (e.g., standalone Effect FX -> State)
        if (primaryNodes.Count == 0)
            return LayoutVerticalVariableOnlyComponent(compNodes, compConns, nodeSizes);

        // Identify incoming owners for every Variable node
        var varOwners = new Dictionary<WwiseGraphNode, List<WwiseGraphConnection>>();
        foreach (var v in varNodeSet) varOwners[v] = [];
        foreach (var c in compConns)
        {
            if (varNodeSet.Contains(c.To.Owner))
                varOwners[c.To.Owner].Add(c);
        }

        // Privately dock single-owner Variable nodes (and multi-hop chains like Bus -> FX -> State) directly below their owner.
        var privateParent = new Dictionary<WwiseGraphNode, WwiseGraphNode>();
        var dockedPinOrder = new Dictionary<WwiseGraphNode, int>();
        foreach (var v in varNodeSet)
        {
            var distinctOwners = varOwners[v].Select(c => c.From.Owner).Distinct().ToList();
            if (distinctOwners.Count == 1)
            {
                var owner = distinctOwners[0];
                privateParent[v] = owner;
                var firstConn = varOwners[v][0];
                int pinIdx = owner.BottomOutputs.IndexOf(firstConn.From);
                dockedPinOrder[v] = pinIdx >= 0 ? pinIdx : int.MaxValue;
            }
        }

        // Break any hypothetical cycles in privateParent while allowing private children to dock under either
        // a primary node OR a non-cyclic shared Variable root (e.g. Shared FX -> private State).
        var sharedVars = new List<WwiseGraphNode>();
        var dockedChildren = new Dictionary<WwiseGraphNode, List<WwiseGraphNode>>();
        foreach (var v in varNodeSet)
        {
            if (!privateParent.ContainsKey(v))
            {
                sharedVars.Add(v);
                continue;
            }

            bool hasCycle = false;
            var seen = new HashSet<WwiseGraphNode> { v };
            var cur = v;
            while (privateParent.TryGetValue(cur, out var p))
            {
                if (!varNodeSet.Contains(p))
                    break;
                if (!seen.Add(p))
                {
                    hasCycle = true;
                    break;
                }
                cur = p;
            }

            if (!hasCycle)
            {
                var p = privateParent[v];
                if (!dockedChildren.TryGetValue(p, out var list))
                    dockedChildren[p] = list = [];
                list.Add(v);
            }
            else
            {
                privateParent.Remove(v);
                sharedVars.Add(v);
            }
        }

        // Sort each owner's docked Variable pills to match the left-to-right order of its bottom Variable pins
        foreach (var list in dockedChildren.Values)
        {
            list.Sort((a, b) =>
            {
                int cmp = dockedPinOrder.GetValueOrDefault(a).CompareTo(dockedPinOrder.GetValueOrDefault(b));
                if (cmp != 0) return cmp;
                return StringComparer.OrdinalIgnoreCase.Compare(a.Title, b.Title);
            });
        }

        // Recursively compute satellite shelf dimensions for every node that has docked Variable children
        var satBounds = new Dictionary<WwiseGraphNode, Size>();
        Size GetSatelliteBounds(WwiseGraphNode parent)
        {
            if (satBounds.TryGetValue(parent, out var cached)) return cached;
            if (!dockedChildren.TryGetValue(parent, out var kids) || kids.Count == 0)
                return satBounds[parent] = new Size(0, 0);

            double maxRowW = 0;
            double totalH = 0;
            int rows = (int)Math.Ceiling(kids.Count / (double)MaxVarsPerRow);
            for (int r = 0; r < rows; r++)
            {
                double rowW = 0;
                double rowH = 0;
                int start = r * MaxVarsPerRow;
                int end = Math.Min(kids.Count, start + MaxVarsPerRow);
                for (int i = start; i < end; i++)
                {
                    var kid = kids[i];
                    var ksz = nodeSizes[kid];
                    var sub = GetSatelliteBounds(kid);
                    double effW = Math.Max(ksz.Width, sub.Width);
                    double effH = ksz.Height + (sub.Height > 0 ? VariableVerticalGap + sub.Height : 0);
                    if (i > start) rowW += VariableHorizontalGap;
                    rowW += effW;
                    if (effH > rowH) rowH = effH;
                }
                if (rowW > maxRowW) maxRowW = rowW;
                if (r > 0) totalH += VariableVerticalGap;
                totalH += rowH;
            }
            return satBounds[parent] = new Size(maxRowW, totalH);
        }

        foreach (var p in primaryNodes) GetSatelliteBounds(p);
        foreach (var sv in sharedVars) GetSatelliteBounds(sv);

        // Build internal graph nodes for Primary nodes only (reserving GapAfter + SatelliteWidth for docked Variables)
        var lNodes = new List<LayoutNode>(primaryNodes.Count);
        var map = new Dictionary<WwiseGraphNode, LayoutNode>(primaryNodes.Count);
        for (int i = 0; i < primaryNodes.Count; i++)
        {
            var gn = primaryNodes[i];
            var sz = nodeSizes[gn];
            var sat = satBounds.GetValueOrDefault(gn);
            var ln = new LayoutNode
            {
                Id = i,
                GraphNode = gn,
                Width = sz.Width,
                SatelliteWidth = sat.Width,
                Height = sz.Height,
                GapAfter = sat.Height > 0 ? RowGap + VariableVerticalGap + sat.Height : RowGap
            };
            lNodes.Add(ln);
            map[gn] = ln;
        }

        // Count incoming Variable links per target among primary nodes
        var varInDegree = new Dictionary<WwiseGraphNode, int>();
        foreach (var c in compConns)
        {
            if (c.Category == WwiseLinkCategory.Variable && map.ContainsKey(c.To.Owner))
                varInDegree[c.To.Owner] = varInDegree.GetValueOrDefault(c.To.Owner) + 1;
        }

        // Collapse parallel horizontal edges between primary nodes
        var edgeLookup = new Dictionary<(int, int), LayoutEdge>();
        var edges = new List<LayoutEdge>();
        foreach (var c in compConns)
        {
            if (!map.TryGetValue(c.From.Owner, out var u) || !map.TryGetValue(c.To.Owner, out var v))
                continue;
            int targetVarIn = varInDegree.GetValueOrDefault(c.To.Owner);
            double w = GetEdgeWeight(c, targetVarIn);
            double fromOff = EstimatePinOffsetY(c.From.Owner, c.From, u.Height);
            double toOff = EstimatePinOffsetY(c.To.Owner, c.To, v.Height);
            bool lowPrio = IsLowPriorityEdge(c, targetVarIn);

            var key = (u.Id, v.Id);
            if (edgeLookup.TryGetValue(key, out var existing))
            {
                double totalW = existing.Weight + w;
                existing.FromPinOffsetY = (existing.FromPinOffsetY * existing.Weight + fromOff * w) / totalW;
                existing.ToPinOffsetY = (existing.ToPinOffsetY * existing.Weight + toOff * w) / totalW;
                existing.Weight = totalW;
                existing.IsLowPriority = existing.IsLowPriority && lowPrio;
            }
            else
            {
                var le = new LayoutEdge
                {
                    From = u,
                    To = v,
                    Weight = w,
                    FromPinOffsetY = fromOff,
                    ToPinOffsetY = toOff,
                    IsLowPriority = lowPrio
                };
                edgeLookup[key] = le;
                edges.Add(le);
                u.OutEdges.Add(le);
                v.InEdges.Add(le);
            }
        }

        // Phase 1: Cycle breaking (reverse back-edges so graph is a strict DAG)
        BreakCycles(lNodes, edges);

        // Phase 2: Rank assignment (longest-path + tight-block & single-node edge-span tightening)
        int maxRank = AssignRanks(lNodes, edges);

        // Phase 3: Insert dummy nodes for edges spanning > 1 rank
        var allNodes = new List<LayoutNode>(lNodes);
        var layeredEdges = InsertDummyNodes(allNodes, edges);

        // Build layers
        var layers = new List<LayoutNode>[maxRank + 1];
        for (int r = 0; r <= maxRank; r++) layers[r] = [];

        // Phase 4: Crossing minimization (smart DFS initial ordering + barycenter + adjacent transpose)
        BuildInitialLayerOrder(allNodes, layers);
        MinimizeCrossings(layers);

        // Phase 5: Exact constrained quadratic vertical coordinate assignment via PAV
        AssignVerticalCoordinates(layers);

        // Phase 6: Horizontal column X placement (accounting for docked Variable shelf widths!)
        var colWidths = new double[maxRank + 1];
        for (int r = 0; r <= maxRank; r++)
        {
            double w = 0;
            foreach (var n in layers[r])
            {
                if (n.IsDummy) continue;
                double effW = Math.Max(n.Width, n.SatelliteWidth);
                if (effW > w) w = effW;
            }
            colWidths[r] = w > 0 ? w : 40;
        }

        var colX = new double[maxRank + 1];
        for (int r = 1; r <= maxRank; r++)
            colX[r] = colX[r - 1] + colWidths[r - 1] + ColumnGap;

        var rawPos = new Dictionary<WwiseGraphNode, Point>(compNodes.Count);
        foreach (var ln in lNodes)
            rawPos[ln.GraphNode] = new Point(colX[ln.Rank], ln.Y);

        // Phase 7: Place privately docked Variable pills directly underneath their owners
        void PlaceDockedSubtree(WwiseGraphNode parent)
        {
            if (!dockedChildren.TryGetValue(parent, out var kids) || kids.Count == 0) return;
            var pPos = rawPos[parent];
            var pSize = nodeSizes[parent];
            double curRowY = pPos.Y + pSize.Height + VariableVerticalGap;

            int rows = (int)Math.Ceiling(kids.Count / (double)MaxVarsPerRow);
            for (int r = 0; r < rows; r++)
            {
                int start = r * MaxVarsPerRow;
                int end = Math.Min(kids.Count, start + MaxVarsPerRow);
                double rowW = 0;
                double rowH = 0;
                for (int i = start; i < end; i++)
                {
                    var kid = kids[i];
                    var ksz = nodeSizes[kid];
                    var sub = satBounds.GetValueOrDefault(kid);
                    double effW = Math.Max(ksz.Width, sub.Width);
                    double effH = ksz.Height + (sub.Height > 0 ? VariableVerticalGap + sub.Height : 0);
                    if (i > start) rowW += VariableHorizontalGap;
                    rowW += effW;
                    if (effH > rowH) rowH = effH;
                }

                // Center under parent when shelf fits within parent card (or inside a pre-centered Variable subtree);
                // for wide primary shelves, left-align with the column so Col+1 stays completely clear.
                double curX = (rowW <= pSize.Width || parent.IsVariableNode)
                    ? pPos.X + (pSize.Width - rowW) * 0.5
                    : pPos.X;
                for (int i = start; i < end; i++)
                {
                    var kid = kids[i];
                    var ksz = nodeSizes[kid];
                    var sub = satBounds.GetValueOrDefault(kid);
                    double effW = Math.Max(ksz.Width, sub.Width);
                    double kidX = curX + (effW - ksz.Width) * 0.5;
                    rawPos[kid] = new Point(kidX, curRowY);
                    PlaceDockedSubtree(kid);
                    curX += effW + VariableHorizontalGap;
                }

                curRowY += rowH + VariableVerticalGap;
            }
        }

        foreach (var p in primaryNodes) PlaceDockedSubtree(p);

        // Phase 8: Place shared Variable nodes (referenced by 2+ owners) in tidy horizontal shelves below their owners.
        // Process in dependency waves so a State shared by two shared FX nodes lands cleanly below those FX nodes.
        if (sharedVars.Count > 0)
        {
            var remainingShared = new List<WwiseGraphNode>(sharedVars);
            while (remainingShared.Count > 0)
            {
                var wave = remainingShared
                    .Where(sv => varOwners[sv].All(c => rawPos.ContainsKey(c.From.Owner) || !remainingShared.Contains(c.From.Owner)))
                    .ToList();
                if (wave.Count == 0)
                    wave = [.. remainingShared];

                double currentBottomY = rawPos.Max(kv => kv.Value.Y + nodeSizes[kv.Key].Height);
                double shelfY = currentBottomY + VariableVerticalGap + 8;

                var orderedWave = wave
                    .Select(sv =>
                    {
                        var ownerPositions = varOwners[sv]
                            .Select(c => c.From.Owner)
                            .Where(rawPos.ContainsKey)
                            .Distinct()
                            .Select(o => rawPos[o].X + nodeSizes[o].Width * 0.5)
                            .ToList();
                        double avgX = ownerPositions.Count > 0 ? ownerPositions.Average() : 0;
                        return (Node: sv, AvgX: avgX);
                    })
                    .OrderBy(x => x.AvgX)
                    .ThenBy(x => x.Node.Title, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                double nextFreeX = double.NegativeInfinity;
                foreach (var (sv, avgX) in orderedWave)
                {
                    var ksz = nodeSizes[sv];
                    var sub = satBounds.GetValueOrDefault(sv);
                    double effW = Math.Max(ksz.Width, sub.Width);
                    double desiredLeft = Math.Max(0, avgX - effW * 0.5);
                    double placedLeft = double.IsNegativeInfinity(nextFreeX) ? desiredLeft : Math.Max(desiredLeft, nextFreeX);
                    rawPos[sv] = new Point(placedLeft + (effW - ksz.Width) * 0.5, shelfY);
                    PlaceDockedSubtree(sv);
                    nextFreeX = placedLeft + effW + VariableHorizontalGap;
                    remainingShared.Remove(sv);
                }
            }
        }

        // Normalize all real nodes (primary + docked + shared variables) to (0, 0) top-left origin
        double minX = double.PositiveInfinity;
        double minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity;
        double maxY = double.NegativeInfinity;
        foreach (var (gn, pt) in rawPos)
        {
            var sz = nodeSizes[gn];
            if (pt.X < minX) minX = pt.X;
            if (pt.Y < minY) minY = pt.Y;
            if (pt.X + sz.Width > maxX) maxX = pt.X + sz.Width;
            if (pt.Y + sz.Height > maxY) maxY = pt.Y + sz.Height;
        }
        if (!double.IsFinite(minX)) minX = 0;
        if (!double.IsFinite(minY)) minY = 0;

        var relPos = new Dictionary<WwiseGraphNode, Point>(rawPos.Count);
        foreach (var (gn, pt) in rawPos)
            relPos[gn] = new Point(Math.Round(pt.X - minX), Math.Round(pt.Y - minY));

        // Determine component category & sort key
        bool hasEventOrAudio = compNodes.Any(n => (n.ExportReference?.IsEvent == true)
            || n.HircType is HircType.Event or HircType.Sound or HircType.MusicTrack or HircType.MusicSegment
                or HircType.MusicRandomSequence or HircType.MusicSwitch or HircType.ActorMixer
                or HircType.RandomSequenceContainer or HircType.SwitchContainer or HircType.LayerContainer);
        bool isBusOnly = !hasEventOrAudio && primaryNodes.All(n => n.HircType is HircType.Bus or HircType.AuxiliaryBus);
        int catPrio = hasEventOrAudio ? 0 : isBusOnly ? 1 : 2;
        string sortKey = primaryNodes
            .OrderBy(GetNodeSemanticPriority)
            .ThenBy(n => n.Title, StringComparer.OrdinalIgnoreCase)
            .First().Title ?? "";

        return new ComponentLayout
        {
            Nodes = compNodes,
            RelativePositions = relPos,
            Width = Math.Max(MinVarNodeWidth, Math.Round(maxX - minX)),
            Height = Math.Max(80, Math.Round(maxY - minY)),
            CategoryPriority = catPrio,
            SortKey = sortKey
        };
    }

    private static ComponentLayout LayoutVerticalVariableOnlyComponent(
        List<WwiseGraphNode> compNodes,
        List<WwiseGraphConnection> compConns,
        Dictionary<WwiseGraphNode, Size> nodeSizes)
    {
        // Simple top-to-bottom layered layout for standalone Variable-only chains (e.g. Effect FX -> State)
        var inDeg = compNodes.ToDictionary(n => n, _ => 0);
        var outMap = compNodes.ToDictionary(n => n, _ => new List<WwiseGraphNode>());
        foreach (var c in compConns)
        {
            if (outMap.ContainsKey(c.From.Owner) && inDeg.ContainsKey(c.To.Owner))
            {
                outMap[c.From.Owner].Add(c.To.Owner);
                inDeg[c.To.Owner]++;
            }
        }

        // Longest-path topological layering (Kahn's algorithm with cycle-safe fallback) so diamond DAGs rank accurately
        var depth = compNodes.ToDictionary(n => n, _ => 0);
        var remInDeg = new Dictionary<WwiseGraphNode, int>(inDeg);
        var ready = new Queue<WwiseGraphNode>(compNodes.Where(n => remInDeg[n] == 0));
        var processed = new HashSet<WwiseGraphNode>();

        while (processed.Count < compNodes.Count)
        {
            if (ready.Count == 0)
            {
                // Cycle fallback: pick the lowest-remaining-in-degree unprocessed node
                var nextRoot = compNodes.Where(n => !processed.Contains(n)).OrderBy(n => remInDeg[n]).First();
                ready.Enqueue(nextRoot);
            }
            while (ready.Count > 0)
            {
                var cur = ready.Dequeue();
                if (!processed.Add(cur)) continue;
                foreach (var nxt in outMap[cur])
                {
                    if (processed.Contains(nxt)) continue;
                    if (depth[nxt] < depth[cur] + 1) depth[nxt] = depth[cur] + 1;
                    if (--remInDeg[nxt] <= 0) ready.Enqueue(nxt);
                }
            }
        }

        var rows = compNodes.GroupBy(n => depth[n]).OrderBy(g => g.Key).ToList();
        var relPos = new Dictionary<WwiseGraphNode, Point>(compNodes.Count);
        double curY = 0;
        double maxW = 0;
        foreach (var row in rows)
        {
            double curX = 0;
            double rowH = 0;
            foreach (var n in row)
            {
                var sz = nodeSizes[n];
                relPos[n] = new Point(Math.Round(curX), Math.Round(curY));
                curX += sz.Width + VariableHorizontalGap;
                if (sz.Height > rowH) rowH = sz.Height;
            }
            maxW = Math.Max(maxW, curX - VariableHorizontalGap);
            curY += rowH + VariableVerticalGap;
        }

        return new ComponentLayout
        {
            Nodes = compNodes,
            RelativePositions = relPos,
            Width = Math.Max(MinVarNodeWidth, Math.Round(maxW)),
            Height = Math.Max(80, Math.Round(curY - VariableVerticalGap)),
            CategoryPriority = 2,
            SortKey = compNodes.OrderBy(n => n.Title, StringComparer.OrdinalIgnoreCase).First().Title ?? ""
        };
    }

    #region Phase 1: Cycle Breaking

    private static void BreakCycles(List<LayoutNode> nodes, List<LayoutEdge> edges)
    {
        var state = new int[nodes.Count]; // 0 = unvisited, 1 = on stack, 2 = done
        var backEdges = new List<LayoutEdge>();

        // Prefer starting DFS from zero-in-degree & high-priority semantic roots
        var startOrder = nodes
            .OrderBy(n => n.InEdges.Count == 0 ? 0 : 1)
            .ThenBy(n => GetNodeSemanticPriority(n.GraphNode))
            .ThenBy(n => n.Id)
            .ToList();

        void Dfs(LayoutNode u)
        {
            state[u.Id] = 1;
            foreach (var e in u.OutEdges)
            {
                int vState = state[e.To.Id];
                if (vState == 1)
                    backEdges.Add(e);
                else if (vState == 0)
                    Dfs(e.To);
            }
            state[u.Id] = 2;
        }

        foreach (var n in startOrder)
        {
            if (state[n.Id] == 0)
                Dfs(n);
        }

        // Reverse back-edges (drop if reversed edge already exists)
        var existingPairs = new HashSet<(int, int)>(edges.Select(e => (e.From.Id, e.To.Id)));
        foreach (var e in backEdges)
        {
            e.From.OutEdges.Remove(e);
            e.To.InEdges.Remove(e);
            existingPairs.Remove((e.From.Id, e.To.Id));

            if (existingPairs.Contains((e.To.Id, e.From.Id)))
            {
                edges.Remove(e);
                continue;
            }

            (e.From, e.To) = (e.To, e.From);
            (e.FromPinOffsetY, e.ToPinOffsetY) = (e.ToPinOffsetY, e.FromPinOffsetY);
            e.Reversed = true;
            e.From.OutEdges.Add(e);
            e.To.InEdges.Add(e);
            existingPairs.Add((e.From.Id, e.To.Id));
        }
    }

    #endregion

    #region Phase 2: Minimum-Span Rank Assignment

    private static int AssignRanks(List<LayoutNode> nodes, List<LayoutEdge> edges)
    {
        int nCount = nodes.Count;
        var inDeg = new int[nCount];
        foreach (var n in nodes)
        {
            n.Rank = 0;
            inDeg[n.Id] = n.InEdges.Count;
        }

        // 1. Initial longest-path topological layering
        var topo = new List<LayoutNode>(nCount);
        var ready = new Queue<LayoutNode>();
        foreach (var n in nodes)
            if (inDeg[n.Id] == 0) ready.Enqueue(n);

        while (ready.Count > 0)
        {
            var u = ready.Dequeue();
            topo.Add(u);
            foreach (var e in u.OutEdges)
            {
                if (e.To.Rank < u.Rank + 1)
                    e.To.Rank = u.Rank + 1;
                if (--inDeg[e.To.Id] == 0)
                    ready.Enqueue(e.To);
            }
        }

        // 2. Iterative edge-span tightening:
        //    Alternate single-node greedy shifts and tight-block shifts so chains like
        //    (UE Event -> Event -> Action -> deep Sound) or (leaf Bus -> Master Bus)
        //    slide cleanly next to their targets/sources instead of stretching across columns.
        for (int iter = 0; iter < 16; iter++)
        {
            bool changed = false;

            // 2a. Single-node shifts (reverse topo pulls sources rightward; forward topo pulls sinks leftward)
            for (int i = topo.Count - 1; i >= 0; i--)
            {
                var u = topo[i];
                if (u.OutEdges.Count == 0) continue;
                double outW = SumWeight(u.OutEdges);
                double inW = SumWeight(u.InEdges);
                if (outW > inW + 1e-6)
                {
                    int maxR = u.OutEdges.Min(e => e.To.Rank - 1);
                    if (maxR > u.Rank)
                    {
                        u.Rank = maxR;
                        changed = true;
                    }
                }
            }

            for (int i = 0; i < topo.Count; i++)
            {
                var u = topo[i];
                if (u.InEdges.Count == 0) continue;
                double outW = SumWeight(u.OutEdges);
                double inW = SumWeight(u.InEdges);
                if (inW > outW + 1e-6)
                {
                    int minR = u.InEdges.Max(e => e.From.Rank + 1);
                    if (minR < u.Rank)
                    {
                        u.Rank = minR;
                        changed = true;
                    }
                }
            }

            // 2b. Connected tight-block shifts (moves entire rigid chains in one step)
            if (TryShiftTightBlocks(nodes))
                changed = true;

            if (!changed) break;
        }

        // Normalize ranks so minimum rank is 0
        int minRank = nodes.Min(n => n.Rank);
        int maxRank = 0;
        foreach (var n in nodes)
        {
            n.Rank -= minRank;
            if (n.Rank > maxRank) maxRank = n.Rank;
        }
        return maxRank;
    }

    private static bool TryShiftTightBlocks(List<LayoutNode> nodes)
    {
        // Build connected components of tight edges (rank[to] == rank[from] + 1)
        var blockId = new int[nodes.Count];
        Array.Fill(blockId, -1);
        var blocks = new List<List<LayoutNode>>();
        var q = new Queue<LayoutNode>();

        foreach (var start in nodes)
        {
            if (blockId[start.Id] >= 0) continue;
            int bid = blocks.Count;
            var block = new List<LayoutNode>();
            blockId[start.Id] = bid;
            q.Enqueue(start);
            while (q.Count > 0)
            {
                var cur = q.Dequeue();
                block.Add(cur);
                foreach (var e in cur.OutEdges)
                {
                    if (e.To.Rank == cur.Rank + 1 && blockId[e.To.Id] < 0)
                    {
                        blockId[e.To.Id] = bid;
                        q.Enqueue(e.To);
                    }
                }
                foreach (var e in cur.InEdges)
                {
                    if (cur.Rank == e.From.Rank + 1 && blockId[e.From.Id] < 0)
                    {
                        blockId[e.From.Id] = bid;
                        q.Enqueue(e.From);
                    }
                }
            }
            blocks.Add(block);
        }

        if (blocks.Count <= 1) return false;

        bool movedAny = false;
        for (int bid = 0; bid < blocks.Count; bid++)
        {
            var block = blocks[bid];
            double outW = 0, inW = 0;
            int maxRightShift = int.MaxValue;
            int maxLeftShift = int.MaxValue;

            foreach (var u in block)
            {
                foreach (var e in u.OutEdges)
                {
                    if (blockId[e.To.Id] == bid) continue;
                    outW += e.Weight;
                    int slack = e.To.Rank - u.Rank - 1;
                    if (slack < maxRightShift) maxRightShift = slack;
                }
                foreach (var e in u.InEdges)
                {
                    if (blockId[e.From.Id] == bid) continue;
                    inW += e.Weight;
                    int slack = u.Rank - e.From.Rank - 1;
                    if (slack < maxLeftShift) maxLeftShift = slack;
                }
            }

            if (outW > inW + 1e-6 && maxRightShift > 0 && maxRightShift < int.MaxValue)
            {
                foreach (var u in block) u.Rank += maxRightShift;
                movedAny = true;
            }
            else if (inW > outW + 1e-6 && maxLeftShift > 0 && maxLeftShift < int.MaxValue)
            {
                foreach (var u in block) u.Rank -= maxLeftShift;
                movedAny = true;
            }
        }
        return movedAny;
    }

    private static double SumWeight(List<LayoutEdge> edges)
    {
        double s = 0;
        foreach (var e in edges) s += e.Weight;
        return s;
    }

    #endregion

    #region Phase 3: Virtual (Dummy) Nodes for Long Edges

    private static List<LayoutEdge> InsertDummyNodes(List<LayoutNode> allNodes, List<LayoutEdge> edges)
    {
        var resultEdges = new List<LayoutEdge>(edges.Count);
        foreach (var e in edges)
        {
            int span = e.To.Rank - e.From.Rank;
            if (span <= 1)
            {
                resultEdges.Add(e);
                continue;
            }

            // Detach original long edge and replace with chain of span-1 edges through dummy nodes
            e.From.OutEdges.Remove(e);
            e.To.InEdges.Remove(e);

            double dummyH = e.IsLowPriority ? BusDummyNodeHeight : DummyNodeHeight;
            double dummyGap = e.IsLowPriority ? BusDummyRowGap : DummyRowGap;
            LayoutNode prev = e.From;
            double prevPinOff = e.FromPinOffsetY;

            for (int r = e.From.Rank + 1; r < e.To.Rank; r++)
            {
                var dummy = new LayoutNode
                {
                    Id = allNodes.Count,
                    GraphNode = null,
                    IsLowPriorityDummy = e.IsLowPriority,
                    Width = 0,
                    Height = dummyH,
                    GapAfter = dummyGap,
                    Rank = r
                };
                allNodes.Add(dummy);

                var seg = new LayoutEdge
                {
                    From = prev,
                    To = dummy,
                    Weight = e.Weight,
                    FromPinOffsetY = prevPinOff,
                    ToPinOffsetY = dummyH * 0.5,
                    IsLowPriority = e.IsLowPriority
                };
                prev.OutEdges.Add(seg);
                dummy.InEdges.Add(seg);
                resultEdges.Add(seg);

                prev = dummy;
                prevPinOff = dummyH * 0.5;
            }

            var lastSeg = new LayoutEdge
            {
                From = prev,
                To = e.To,
                Weight = e.Weight,
                FromPinOffsetY = prevPinOff,
                ToPinOffsetY = e.ToPinOffsetY,
                IsLowPriority = e.IsLowPriority
            };
            prev.OutEdges.Add(lastSeg);
            e.To.InEdges.Add(lastSeg);
            resultEdges.Add(lastSeg);
        }
        return resultEdges;
    }

    #endregion

    #region Phase 4: Crossing Minimization

    private static void BuildInitialLayerOrder(List<LayoutNode> allNodes, List<LayoutNode>[] layers)
    {
        // Try both forward DFS (great for Events -> Actions -> Sounds trees)
        // and backward DFS (great for ChildBus -> ParentBus -> MasterBus trees),
        // keeping whichever produces fewer initial crossings.
        var fwdLayers = BuildDfsLayers(allNodes, layers.Length, forward: true);
        var bwdLayers = BuildDfsLayers(allNodes, layers.Length, forward: false);

        AssignOrderIndices(fwdLayers);
        long fwdCross = CountTotalCrossings(fwdLayers);

        AssignOrderIndices(bwdLayers);
        long bwdCross = CountTotalCrossings(bwdLayers);

        var winner = bwdCross < fwdCross ? bwdLayers : fwdLayers;
        for (int r = 0; r < layers.Length; r++)
        {
            layers[r].Clear();
            layers[r].AddRange(winner[r]);
        }
        AssignOrderIndices(layers);
    }

    private static List<LayoutNode>[] BuildDfsLayers(List<LayoutNode> allNodes, int numLayers, bool forward)
    {
        var result = new List<LayoutNode>[numLayers];
        for (int r = 0; r < numLayers; r++) result[r] = [];

        var visited = new bool[allNodes.Count];

        // Start from sources (if forward) or sinks (if backward), preferring higher-degree structural roots first
        var starts = allNodes
            .Where(n => !n.IsDummy)
            .OrderBy(n => (forward ? n.InEdges.Count : n.OutEdges.Count) == 0 ? 0 : 1)
            .ThenBy(n => forward ? n.Rank : -n.Rank)
            .ThenByDescending(n => forward ? n.OutEdges.Count : n.InEdges.Count)
            .ThenBy(n => n.Id)
            .ToList();

        void Visit(LayoutNode u)
        {
            if (visited[u.Id]) return;
            visited[u.Id] = true;
            result[u.Rank].Add(u);

            var primary = forward
                ? u.OutEdges.OrderBy(e => e.IsLowPriority ? 1 : 0).Select(e => e.To)
                : u.InEdges.OrderBy(e => e.IsLowPriority ? 1 : 0).Select(e => e.From);
            foreach (var next in primary)
                Visit(next);

            var secondary = forward
                ? u.InEdges.OrderBy(e => e.IsLowPriority ? 1 : 0).Select(e => e.From)
                : u.OutEdges.OrderBy(e => e.IsLowPriority ? 1 : 0).Select(e => e.To);
            foreach (var next in secondary)
                Visit(next);
        }

        foreach (var s in starts)
            Visit(s);

        // Any remaining dummy/unvisited nodes
        foreach (var n in allNodes)
            if (!visited[n.Id])
                Visit(n);

        return result;
    }

    private static void MinimizeCrossings(List<LayoutNode>[] layers)
    {
        if (layers.Length <= 1) return;

        long bestCrossings = CountTotalCrossings(layers);
        var bestOrder = SnapshotLayers(layers);
        if (bestCrossings == 0) return;

        const int maxIterations = 24;
        int staleIterations = 0;

        for (int iter = 0; iter < maxIterations; iter++)
        {
            bool forward = (iter & 1) == 0;
            if (forward)
            {
                for (int r = 1; r < layers.Length; r++)
                    SortLayerByBarycenter(layers[r], useIncoming: true);
            }
            else
            {
                for (int r = layers.Length - 2; r >= 0; r--)
                    SortLayerByBarycenter(layers[r], useIncoming: false);
            }

            TransposeRefinement(layers);

            long curCrossings = CountTotalCrossings(layers);
            if (curCrossings < bestCrossings)
            {
                bestCrossings = curCrossings;
                bestOrder = SnapshotLayers(layers);
                staleIterations = 0;
                if (bestCrossings == 0) break;
            }
            else
            {
                staleIterations++;
                if (staleIterations >= 6) break;
            }
        }

        RestoreLayers(layers, bestOrder);
        AssignOrderIndices(layers);
    }

    private static void SortLayerByBarycenter(List<LayoutNode> layer, bool useIncoming)
    {
        if (layer.Count <= 1) return;

        var keys = new (LayoutNode Node, double Barycenter, int OriginalOrder)[layer.Count];
        for (int i = 0; i < layer.Count; i++)
        {
            var n = layer[i];
            var edges = useIncoming ? n.InEdges : n.OutEdges;
            double sum = 0, wSum = 0;
            foreach (var e in edges)
            {
                var nb = useIncoming ? e.From : e.To;
                // Add subtle fractional pin bias so edges from upper pins sort above lower pins
                double pinFrac = nb.Height > 1 ? ((useIncoming ? e.FromPinOffsetY : e.ToPinOffsetY) / nb.Height - 0.5) * 0.2 : 0;
                double w = e.Weight;
                sum += (nb.Order + pinFrac) * w;
                wSum += w;
            }
            double bc = wSum > 0 ? sum / wSum : n.Order;
            keys[i] = (n, bc, n.Order);
        }

        Array.Sort(keys, (a, b) =>
        {
            int cmp = a.Barycenter.CompareTo(b.Barycenter);
            return cmp != 0 ? cmp : a.OriginalOrder.CompareTo(b.OriginalOrder);
        });

        for (int i = 0; i < keys.Length; i++)
        {
            layer[i] = keys[i].Node;
            layer[i].Order = i;
        }
    }

    private static void TransposeRefinement(List<LayoutNode>[] layers)
    {
        for (int pass = 0; pass < 3; pass++)
        {
            bool improved = false;
            for (int r = 0; r < layers.Length; r++)
            {
                var layer = layers[r];
                for (int i = 0; i < layer.Count - 1; i++)
                {
                    var a = layer[i];
                    var b = layer[i + 1];
                    double cur = PairCrossings(a, b);
                    double swapped = PairCrossings(b, a);
                    if (swapped < cur - 1e-9)
                    {
                        layer[i] = b;
                        layer[i + 1] = a;
                        b.Order = i;
                        a.Order = i + 1;
                        improved = true;
                    }
                }
            }
            if (!improved) break;
        }
    }

    private static double PairCrossings(LayoutNode upper, LayoutNode lower)
    {
        double c = 0;
        // Incoming edges from layer r - 1
        foreach (var eu in upper.InEdges)
        {
            foreach (var el in lower.InEdges)
            {
                if (eu.From.Order > el.From.Order)
                    c += eu.Weight * el.Weight;
            }
        }
        // Outgoing edges to layer r + 1
        foreach (var eu in upper.OutEdges)
        {
            foreach (var el in lower.OutEdges)
            {
                if (eu.To.Order > el.To.Order)
                    c += eu.Weight * el.Weight;
            }
        }
        return c;
    }

    private static long CountTotalCrossings(List<LayoutNode>[] layers)
    {
        long total = 0;
        for (int r = 0; r < layers.Length - 1; r++)
            total += CountLayerPairCrossings(layers[r], layers[r + 1]);
        return total;
    }

    private static long CountLayerPairCrossings(List<LayoutNode> left, List<LayoutNode> right)
    {
        int rightCount = right.Count;
        if (left.Count <= 1 || rightCount <= 1) return 0;

        // Collect all edges sorted by (left.Order, right.Order) and count inversions in right.Order using a Fenwick tree
        var edgeTargets = new List<int>();
        foreach (var u in left)
        {
            if (u.OutEdges.Count == 0) continue;
            if (u.OutEdges.Count == 1)
            {
                edgeTargets.Add(u.OutEdges[0].To.Order);
            }
            else
            {
                var sorted = u.OutEdges.Select(e => e.To.Order).OrderBy(x => x);
                edgeTargets.AddRange(sorted);
            }
        }

        if (edgeTargets.Count <= 1) return 0;

        var bit = new int[rightCount + 2];
        long inversions = 0;
        int seen = 0;
        foreach (int target in edgeTargets)
        {
            int idx = target + 1; // 1-based for Fenwick tree
            int leq = 0;
            for (int i = idx; i > 0; i -= i & -i) leq += bit[i];
            inversions += seen - leq;

            for (int i = idx; i < bit.Length; i += i & -i) bit[i]++;
            seen++;
        }
        return inversions;
    }

    private static void AssignOrderIndices(List<LayoutNode>[] layers)
    {
        for (int r = 0; r < layers.Length; r++)
        {
            var layer = layers[r];
            for (int i = 0; i < layer.Count; i++)
                layer[i].Order = i;
        }
    }

    private static LayoutNode[][] SnapshotLayers(List<LayoutNode>[] layers)
    {
        var snap = new LayoutNode[layers.Length][];
        for (int r = 0; r < layers.Length; r++)
            snap[r] = layers[r].ToArray();
        return snap;
    }

    private static void RestoreLayers(List<LayoutNode>[] layers, LayoutNode[][] snap)
    {
        for (int r = 0; r < layers.Length; r++)
        {
            layers[r].Clear();
            layers[r].AddRange(snap[r]);
        }
    }

    #endregion

    #region Phase 5: Exact Constrained Quadratic Vertical Alignment (PAV)

    private static void AssignVerticalCoordinates(List<LayoutNode>[] layers)
    {
        int numLayers = layers.Length;
        if (numLayers == 0) return;

        // Pick the tallest layer as the initial anchor so branches align naturally to the densest column
        int anchor = 0;
        double maxLayerHeight = -1;
        for (int r = 0; r < numLayers; r++)
        {
            double h = 0;
            foreach (var n in layers[r]) h += n.Height + n.GapAfter;
            if (h > maxLayerHeight)
            {
                maxLayerHeight = h;
                anchor = r;
            }
        }

        // Initialize all layers with non-overlapping Y values before outward propagation
        for (int r = 0; r < numLayers; r++)
            StackLayerTightly(layers[r], 0);

        // Initial outward propagation from anchor layer (one-sided PAV)
        for (int r = anchor - 1; r >= 0; r--)
            RelaxLayerPav(layers[r], useIncoming: false, useOutgoing: true);
        for (int r = anchor + 1; r < numLayers; r++)
            RelaxLayerPav(layers[r], useIncoming: true, useOutgoing: false);

        // Full two-sided Gauss-Seidel PAV sweeps until convergence
        for (int iter = 0; iter < 60; iter++)
        {
            double maxDelta = 0;
            bool forward = (iter & 1) == 0;
            if (forward)
            {
                for (int r = 0; r < numLayers; r++)
                    maxDelta = Math.Max(maxDelta, RelaxLayerPav(layers[r], useIncoming: true, useOutgoing: true));
            }
            else
            {
                for (int r = numLayers - 1; r >= 0; r--)
                    maxDelta = Math.Max(maxDelta, RelaxLayerPav(layers[r], useIncoming: true, useOutgoing: true));
            }
            if (maxDelta < 0.25) break;
        }
    }

    private static void StackLayerTightly(List<LayoutNode> layer, double startY)
    {
        double y = startY;
        foreach (var n in layer)
        {
            n.Y = y;
            y += n.Height + n.GapAfter;
        }
    }

    /// <summary>
    /// Solves the exact 1D constrained quadratic optimization problem for a single layer:
    ///   min sum_i W_i * (y_i - t_i)^2
    ///   s.t. y_{i+1} - y_i >= Height_i + GapAfter_i
    /// in O(m) time via Pool-Adjacent-Violators (PAV) isotonic regression.
    /// </summary>
    private static double RelaxLayerPav(List<LayoutNode> layer, bool useIncoming, bool useOutgoing)
    {
        int m = layer.Count;
        if (m == 0) return 0;

        var targets = new double[m];
        var weights = new double[m];
        var cumMin = new double[m];

        for (int i = 0; i < m; i++)
        {
            var n = layer[i];
            if (i > 0)
                cumMin[i] = cumMin[i - 1] + layer[i - 1].Height + layer[i - 1].GapAfter;

            double weightedY = 0;
            double totalW = 0;

            if (useIncoming)
            {
                foreach (var e in n.InEdges)
                {
                    // Attenuate pull from high-fanout hubs (e.g. an Actor-Mixer with 30 children) so
                    // dedicated 1:1/2:1 edges (like Action -> Sound) keep each node aligned with its
                    // immediate partners rather than compressing everything toward the hub's center.
                    int hubFanout = Math.Max(1, e.From.OutEdges.Count);
                    double w = e.Weight * ((n.IsDummy || e.From.IsDummy) ? 2.0 : 1.0) / hubFanout;
                    double desiredTop = e.From.Y + e.FromPinOffsetY - e.ToPinOffsetY;
                    weightedY += desiredTop * w;
                    totalW += w;
                }
            }

            if (useOutgoing)
            {
                foreach (var e in n.OutEdges)
                {
                    int hubFanin = Math.Max(1, e.To.InEdges.Count);
                    double w = e.Weight * ((n.IsDummy || e.To.IsDummy) ? 2.0 : 1.0) / hubFanin;
                    double desiredTop = e.To.Y + e.ToPinOffsetY - e.FromPinOffsetY;
                    weightedY += desiredTop * w;
                    totalW += w;
                }
            }

            if (totalW > 0)
            {
                targets[i] = weightedY / totalW;
                weights[i] = totalW;
            }
            else
            {
                targets[i] = n.Y;
                weights[i] = 1e-4;
            }
        }

        // PAV isotonic regression on u[i] = targets[i] - cumMin[i]
        var blocks = new List<(int Start, int End, double SumWU, double SumW)>(m);
        for (int i = 0; i < m; i++)
        {
            double u = targets[i] - cumMin[i];
            double w = weights[i];
            blocks.Add((i, i, w * u, w));

            while (blocks.Count >= 2)
            {
                var prev = blocks[^2];
                var curr = blocks[^1];
                if (prev.SumWU / prev.SumW > curr.SumWU / curr.SumW)
                {
                    blocks[^2] = (prev.Start, curr.End, prev.SumWU + curr.SumWU, prev.SumW + curr.SumW);
                    blocks.RemoveAt(blocks.Count - 1);
                }
                else
                {
                    break;
                }
            }
        }

        double maxDelta = 0;
        foreach (var b in blocks)
        {
            double mean = b.SumWU / b.SumW;
            for (int i = b.Start; i <= b.End; i++)
            {
                double newY = mean + cumMin[i];
                double delta = Math.Abs(newY - layer[i].Y);
                if (delta > maxDelta) maxDelta = delta;
                layer[i].Y = newY;
            }
        }

        return maxDelta;
    }

    #endregion

    #region Phase 6: Component Packing & Loose Nodes

    private static double PackComponents(List<ComponentLayout> layouts)
    {
        if (layouts.Count == 0) return CanvasMargin;

        double totalStackedHeight = layouts.Sum(l => l.Height) + Math.Max(0, layouts.Count - 1) * ComponentRowGap;
        double maxWidth = layouts.Max(l => l.Width);

        // If the stacked layout already has a comfortable aspect ratio, stack vertically in one clean column.
        if (layouts.Count <= 10 || totalStackedHeight <= Math.Max(2600, maxWidth * 2.2))
        {
            double curY = CanvasMargin;
            foreach (var comp in layouts)
            {
                PlaceComponent(comp, CanvasMargin, curY);
                curY += comp.Height + ComponentRowGap;
            }
            return curY;
        }

        // For banks with many independent components (e.g. 30-100 SFX/VO Event chains),
        // place large/wide hero components full-width at the top, and pack compact components
        // into balanced masonry columns below so the whole bank stays readable at a glance.
        double curTopY = CanvasMargin;
        var heroComps = new List<ComponentLayout>();
        var compactComps = new List<ComponentLayout>();

        double medianWidth = layouts.Select(l => l.Width).OrderBy(w => w).ElementAt(layouts.Count / 2);
        foreach (var comp in layouts)
        {
            if (comp.Height > 520 || comp.Width > medianWidth * 1.45)
                heroComps.Add(comp);
            else
                compactComps.Add(comp);
        }

        foreach (var hero in heroComps)
        {
            PlaceComponent(hero, CanvasMargin, curTopY);
            curTopY += hero.Height + ComponentRowGap;
        }

        if (compactComps.Count == 0) return curTopY;

        double compactHeightSum = compactComps.Sum(c => c.Height + ComponentRowGap);
        double avgCompactWidth = compactComps.Average(c => c.Width);
        // Target a ~1.4:1 width:height aspect ratio for the compact grid, clamped to 2..4 columns
        int numCols = Math.Clamp((int)Math.Round(Math.Sqrt(compactHeightSum / Math.Max(300, avgCompactWidth * 0.75))), 2, 4);
        numCols = Math.Min(numCols, compactComps.Count);

        // Assign each compact component to the currently shortest column (masonry)
        var colItems = new List<ComponentLayout>[numCols];
        var colHeights = new double[numCols];
        var colWidths = new double[numCols];
        for (int c = 0; c < numCols; c++) colItems[c] = [];

        foreach (var comp in compactComps)
        {
            int bestCol = 0;
            for (int c = 1; c < numCols; c++)
                if (colHeights[c] < colHeights[bestCol]) bestCol = c;

            colItems[bestCol].Add(comp);
            colHeights[bestCol] += comp.Height + ComponentRowGap;
            if (comp.Width > colWidths[bestCol]) colWidths[bestCol] = comp.Width;
        }

        double colOriginX = CanvasMargin;
        double maxBottomY = curTopY;
        for (int c = 0; c < numCols; c++)
        {
            double y = curTopY;
            foreach (var comp in colItems[c])
            {
                PlaceComponent(comp, colOriginX, y);
                y += comp.Height + ComponentRowGap;
            }
            if (y > maxBottomY) maxBottomY = y;
            colOriginX += colWidths[c] + ComponentColGap;
        }

        return maxBottomY;
    }

    private static void PlaceComponent(ComponentLayout comp, double originX, double originY)
    {
        foreach (var (node, rel) in comp.RelativePositions)
        {
            node.Location = new Point(originX + rel.X, originY + rel.Y);
        }
    }

    private static void LayoutLooseNodes(List<WwiseGraphNode> looseNodes, Dictionary<WwiseGraphNode, Size> nodeSizes, double startY)
    {
        // Group loose nodes neatly by HIRC type then title
        var ordered = looseNodes
            .OrderBy(GetNodeSemanticPriority)
            .ThenBy(n => n.TypeLabel, StringComparer.OrdinalIgnoreCase)
            .ThenBy(n => n.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        int cols = Math.Clamp((int)Math.Ceiling(Math.Sqrt(ordered.Count * 1.4)), 3, 6);
        int rows = (int)Math.Ceiling(ordered.Count / (double)cols);

        var colWidths = new double[cols];
        var rowHeights = new double[rows];
        for (int i = 0; i < ordered.Count; i++)
        {
            int col = i % cols;
            int row = i / cols;
            var sz = nodeSizes[ordered[i]];
            if (sz.Width > colWidths[col]) colWidths[col] = sz.Width;
            if (sz.Height > rowHeights[row]) rowHeights[row] = sz.Height;
        }

        var colX = new double[cols];
        colX[0] = CanvasMargin;
        for (int c = 1; c < cols; c++)
            colX[c] = colX[c - 1] + colWidths[c - 1] + 45;

        var rowY = new double[rows];
        rowY[0] = startY + 20;
        for (int r = 1; r < rows; r++)
            rowY[r] = rowY[r - 1] + rowHeights[r - 1] + RowGap;

        for (int i = 0; i < ordered.Count; i++)
        {
            ordered[i].Location = new Point(Math.Round(colX[i % cols]), Math.Round(rowY[i / cols]));
        }
    }

    #endregion
}
