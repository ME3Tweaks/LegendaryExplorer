using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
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
    private const double MaxNodeWidth = 270;
    private const double ColumnGap = 110;
    private const double RowGap = 28;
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
        double titleWidth = 36 + titleLen * 7.0 + badgeLen * 6.2 + (node.CanPlayAudio ? 24 : 0);
        double subWidth = 20 + subtitleLen * 5.8;
        double width = Math.Clamp(Math.Max(titleWidth, subWidth), MinNodeWidth, MaxNodeWidth);

        int pinRows = Math.Max(1, Math.Max(node.Inputs.Count, node.Outputs.Count));
        double height = 58 + pinRows * 22;
        return new Size(width, height);
    }

    private static double EstimatePinOffsetY(WwiseGraphNode node, WwiseGraphPin pin, double nodeHeight)
    {
        if (node == null || pin == null) return nodeHeight * 0.5;
        var list = pin.IsInput ? node.Inputs : node.Outputs;
        int idx = list.IndexOf(pin);
        if (idx < 0) return nodeHeight * 0.5;
        // Header (~28px) + Subtitle (~22px) + Margin (~4px) + pin row center (22px per row)
        return Math.Min(nodeHeight - 10, 54 + idx * 22 + 11);
    }

    private static double GetEdgeWeight(WwiseGraphConnection c) => c.Kind switch
    {
        WwiseConnectionKind.ExportLink => 2.6,
        WwiseConnectionKind.EventToAction => 2.3,
        WwiseConnectionKind.ParentToChild => 2.1,
        WwiseConnectionKind.ActionToTarget => 1.9,
        WwiseConnectionKind.SourcePlugin => 2.2,
        WwiseConnectionKind.EffectFx => 1.8,
        WwiseConnectionKind.StateLink => 1.6,
        WwiseConnectionKind.BusRoute => c.From.Owner.HircType is HircType.Bus or HircType.AuxiliaryBus ? 2.1 : 0.45,
        _ => 1.0
    };

    private static bool IsLowPriorityEdge(WwiseGraphConnection c) =>
        c.Kind == WwiseConnectionKind.BusRoute && c.From.Owner.HircType is not (HircType.Bus or HircType.AuxiliaryBus);

    private static int GetNodeSemanticPriority(WwiseGraphNode n)
    {
        if (n.IsExportNode && n.Export?.ClassName == "WwiseEvent") return 0;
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
        // Build internal graph nodes (preserve deterministic bank order)
        var lNodes = new List<LayoutNode>(compNodes.Count);
        var map = new Dictionary<WwiseGraphNode, LayoutNode>(compNodes.Count);
        for (int i = 0; i < compNodes.Count; i++)
        {
            var gn = compNodes[i];
            var sz = nodeSizes[gn];
            var ln = new LayoutNode
            {
                Id = i,
                GraphNode = gn,
                Width = sz.Width,
                Height = sz.Height,
                GapAfter = RowGap
            };
            lNodes.Add(ln);
            map[gn] = ln;
        }

        // Collapse parallel edges between same ordered pair (u, v) while preserving pin offsets and summed weights
        var edgeLookup = new Dictionary<(int, int), LayoutEdge>();
        var edges = new List<LayoutEdge>();
        foreach (var c in compConns)
        {
            var u = map[c.From.Owner];
            var v = map[c.To.Owner];
            double w = GetEdgeWeight(c);
            double fromOff = EstimatePinOffsetY(c.From.Owner, c.From, u.Height);
            double toOff = EstimatePinOffsetY(c.To.Owner, c.To, v.Height);
            bool lowPrio = IsLowPriorityEdge(c);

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

        // Phase 6: Horizontal column X placement
        var colWidths = new double[maxRank + 1];
        for (int r = 0; r <= maxRank; r++)
        {
            double w = 0;
            foreach (var n in layers[r])
                if (!n.IsDummy && n.Width > w) w = n.Width;
            colWidths[r] = w > 0 ? w : 40;
        }

        var colX = new double[maxRank + 1];
        for (int r = 1; r <= maxRank; r++)
            colX[r] = colX[r - 1] + colWidths[r - 1] + ColumnGap;

        // Normalize real nodes to (0, 0) top-left origin
        double minY = double.PositiveInfinity;
        double maxY = double.NegativeInfinity;
        double maxX = 0;
        foreach (var ln in lNodes)
        {
            if (ln.Y < minY) minY = ln.Y;
            if (ln.Y + ln.Height > maxY) maxY = ln.Y + ln.Height;
            double right = colX[ln.Rank] + ln.Width;
            if (right > maxX) maxX = right;
        }
        if (!double.IsFinite(minY)) minY = 0;

        var relPos = new Dictionary<WwiseGraphNode, Point>(lNodes.Count);
        foreach (var ln in lNodes)
        {
            relPos[ln.GraphNode] = new Point(Math.Round(colX[ln.Rank]), Math.Round(ln.Y - minY));
        }

        // Determine component category & sort key
        bool hasEventOrAudio = compNodes.Any(n => (n.IsExportNode && n.Export?.ClassName == "WwiseEvent")
            || n.HircType is HircType.Event or HircType.Sound or HircType.MusicTrack or HircType.MusicSegment
                or HircType.MusicRandomSequence or HircType.MusicSwitch or HircType.ActorMixer
                or HircType.RandomSequenceContainer or HircType.SwitchContainer or HircType.LayerContainer);
        bool isBusOnly = !hasEventOrAudio && compNodes.All(n => n.HircType is HircType.Bus or HircType.AuxiliaryBus);
        int catPrio = hasEventOrAudio ? 0 : isBusOnly ? 1 : 2;
        string sortKey = compNodes
            .OrderBy(GetNodeSemanticPriority)
            .ThenBy(n => n.Title, StringComparer.OrdinalIgnoreCase)
            .First().Title ?? "";

        return new ComponentLayout
        {
            Nodes = compNodes,
            RelativePositions = relPos,
            Width = Math.Max(MinNodeWidth, Math.Round(maxX)),
            Height = Math.Max(80, Math.Round(maxY - minY)),
            CategoryPriority = catPrio,
            SortKey = sortKey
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
