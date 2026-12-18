using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using ME3Tweaks.Wwiser.Model.Hierarchy.Enums;

namespace LegendaryExplorer.Tools.WwiseEditor;

/// <summary>
/// Hierarchy-first auto-layout tailored for Wwise SoundBank graphs:
/// 1. Organizes audio graphs by Actor-Mixer hierarchies so each leaf Actor-Mixer
///    (e.g., a single dialogue speaker) groups all of its children together with
///    their upstream parent flow chains (UE Event -> Event -> Action -> Sound/Container).
/// 2. Within each grouping (and in standalone Event/Music flow graphs), keeps
///    unbranched Event -> Action -> Sound chains on a single pin-aligned horizontal line,
///    and cleanly centers branching containers/events over their children.
/// 3. Docks every Variable node (WwiseStream, Effect FX, Attenuation, State, Audio Device)
///    directly beneath its user; when a Variable node has multiple users, docks it beneath
///    its first user in visual layout order and clusters sibling rows sharing local media.
/// 4. Falls back cleanly to Sugiyama + PAV for cyclic or diamond-DAG flow units and lays out
///    Bus hierarchies, variable-only chains, and loose singletons without overlap.
/// </summary>
public static class WwiseGraphLayout
{
    private const double MinNodeWidth = 200;
    internal const double MaxNodeWidth = 270;
    private const double MinVarNodeWidth = 156;
    internal const double MaxVarNodeWidth = 220;
    private const double ColumnGap = 110;
    private const double RowGap = 28;
    private const double MixerGroupGap = 48;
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

    private sealed class FlowUnitSpec
    {
        public List<WwiseGraphNode> Nodes = [];
        public List<WwiseGraphNode> AnchorNodes = [];
        public string SortKey = "";
        public uint MinId;
    }

    private sealed class MixerTreeNode
    {
        public WwiseGraphNode Mixer;
        public MixerTreeNode Parent;
        public int Depth;
        public int Column;
        public List<MixerTreeNode> ChildMixers = [];
        public List<WwiseGraphNode> DirectItems = [];
        public List<FlowUnitSpec> FlowUnits = [];
        public List<FlowUnitSpec> TriggerUnits = [];
    }

    private enum ComponentKind
    {
        ActorMixerHierarchy,
        StandaloneFlow,
        BusHierarchy,
        VariableLinkedRow,
        VariableOnly
    }

    private sealed class PlannedComponent
    {
        public ComponentKind Kind;
        public int CategoryPriority;
        public string SortKey = "";
        public int PrimaryCount;
        public MixerTreeNode MixerRoot;
        public List<WwiseGraphNode> Nodes = [];
    }

    /// <summary>
    /// Computes clean, hierarchy-organized, horizontally aligned, zero-overlap positions
    /// for all nodes in the graph.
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

        var nodeSet = new HashSet<WwiseGraphNode>(nodes);
        var validConns = (connections ?? [])
            .Where(c => c?.From?.Owner != null && c.To?.Owner != null
                        && c.From.Owner != c.To.Owner
                        && nodeSet.Contains(c.From.Owner)
                        && nodeSet.Contains(c.To.Owner))
            .ToList();

        var varNodeSet = new HashSet<WwiseGraphNode>(nodes.Where(n => n.IsVariableNode));
        var primaryNodes = nodes.Where(n => !varNodeSet.Contains(n)).ToList();

        // Build adjacency tables separated by semantic role
        var hierarchyChildren = new Dictionary<WwiseGraphNode, List<WwiseGraphNode>>();
        var hierarchyParents = new Dictionary<WwiseGraphNode, List<WwiseGraphNode>>();
        var busParent = new Dictionary<WwiseGraphNode, List<WwiseGraphNode>>();
        var busChildren = new Dictionary<WwiseGraphNode, List<WwiseGraphNode>>();
        var flowOut = new Dictionary<WwiseGraphNode, List<WwiseGraphNode>>();
        var flowIn = new Dictionary<WwiseGraphNode, List<WwiseGraphNode>>();
        var busVarEdges = new List<WwiseGraphConnection>();
        var varIncoming = new Dictionary<WwiseGraphNode, List<WwiseGraphConnection>>();
        var primaryVarUsers = new Dictionary<WwiseGraphNode, HashSet<WwiseGraphNode>>();

        foreach (var p in primaryNodes)
        {
            hierarchyChildren[p] = [];
            hierarchyParents[p] = [];
            busParent[p] = [];
            busChildren[p] = [];
            flowOut[p] = [];
            flowIn[p] = [];
        }
        foreach (var v in varNodeSet)
        {
            varIncoming[v] = [];
            primaryVarUsers[v] = [];
        }

        var flowPairSeen = new HashSet<(WwiseGraphNode, WwiseGraphNode)>();
        var hierPairSeen = new HashSet<(WwiseGraphNode, WwiseGraphNode)>();
        var busPairSeen = new HashSet<(WwiseGraphNode, WwiseGraphNode)>();

        foreach (var c in validConns)
        {
            var u = c.From.Owner;
            var v = c.To.Owner;

            // Any connection targeting a dedicated Variable node (Media, FX, Atten, State, Device, or Action->State/FX)
            if (varNodeSet.Contains(v))
            {
                varIncoming[v].Add(c);
                if (!varNodeSet.Contains(u))
                    primaryVarUsers[v].Add(u);
                continue;
            }

            // Variable nodes do not drive primary Flow/Hierarchy structure
            if (varNodeSet.Contains(u))
                continue;

            if (c.Kind == WwiseConnectionKind.HierarchyParent && u.HircType == HircType.ActorMixer)
            {
                if (hierPairSeen.Add((u, v)))
                {
                    hierarchyChildren[u].Add(v);
                    hierarchyParents[v].Add(u);
                }
            }
            else if (c.Kind == WwiseConnectionKind.BusHierarchy)
            {
                if (busPairSeen.Add((u, v)))
                {
                    busParent[u].Add(v);
                    busChildren[v].Add(u);
                }
            }
            else if (c.Category == WwiseLinkCategory.Flow)
            {
                if (flowPairSeen.Add((u, v)))
                {
                    flowOut[u].Add(v);
                    flowIn[v].Add(u);
                }
            }
            else if (c.Category == WwiseLinkCategory.Variable)
            {
                // Primary-to-primary Variable links (AuxBusRoute / DuckTarget between Buses)
                busVarEdges.Add(c);
            }
        }

        // Map each primary node to the local/shared variable nodes it references (for sibling adjacency clustering)
        var primaryToLocalVars = new Dictionary<WwiseGraphNode, List<WwiseGraphNode>>();
        foreach (var (varNode, users) in primaryVarUsers)
        {
            if (users.Count >= 2 && users.Count <= 4)
            {
                foreach (var u in users)
                {
                    if (!primaryToLocalVars.TryGetValue(u, out var list))
                        primaryToLocalVars[u] = list = [];
                    list.Add(varNode);
                }
            }
        }

        // Phase 1: Build cycle-free Actor-Mixer hierarchy trees and group children + parent flow nodes
        var claimedPrimary = new HashSet<WwiseGraphNode>();
        var planned = new List<PlannedComponent>();
        var mixerRoots = BuildActorMixerForest(
            primaryNodes, hierarchyChildren, hierarchyParents, flowOut, flowIn,
            primaryToLocalVars, claimedPrimary);

        foreach (var root in mixerRoots)
        {
            var treeNodes = CollectMixerTreePrimaryNodes(root);
            planned.Add(new PlannedComponent
            {
                Kind = ComponentKind.ActorMixerHierarchy,
                CategoryPriority = 0,
                SortKey = root.Mixer.Title ?? "",
                PrimaryCount = treeNodes.Count,
                MixerRoot = root,
                Nodes = treeNodes
            });
        }

        // Phase 2: Partition remaining (non-Actor-Mixer) primary nodes into Bus, Flow, Variable-linked, or Loose
        var remainingPrimary = primaryNodes.Where(p => !claimedPrimary.Contains(p)).ToList();
        var looseNodes = new List<WwiseGraphNode>();

        if (remainingPrimary.Count > 0)
        {
            var remSet = new HashSet<WwiseGraphNode>(remainingPrimary);
            var remAdj = new Dictionary<WwiseGraphNode, List<WwiseGraphNode>>(remainingPrimary.Count);
            foreach (var p in remainingPrimary) remAdj[p] = [];

            foreach (var p in remainingPrimary)
            {
                foreach (var nxt in flowOut[p])
                {
                    if (remSet.Contains(nxt)) { remAdj[p].Add(nxt); remAdj[nxt].Add(p); }
                }
                foreach (var nxt in busParent[p])
                {
                    if (remSet.Contains(nxt)) { remAdj[p].Add(nxt); remAdj[nxt].Add(p); }
                }
            }
            foreach (var c in busVarEdges)
            {
                if (remSet.Contains(c.From.Owner) && remSet.Contains(c.To.Owner))
                {
                    remAdj[c.From.Owner].Add(c.To.Owner);
                    remAdj[c.To.Owner].Add(c.From.Owner);
                }
            }

            var visited = new HashSet<WwiseGraphNode>();
            var standaloneSingles = new List<WwiseGraphNode>();

            foreach (var p in remainingPrimary)
            {
                if (!visited.Add(p)) continue;
                var comp = new List<WwiseGraphNode>();
                var q = new Queue<WwiseGraphNode>();
                q.Enqueue(p);
                while (q.Count > 0)
                {
                    var cur = q.Dequeue();
                    comp.Add(cur);
                    foreach (var nb in remAdj[cur])
                    {
                        if (visited.Add(nb)) q.Enqueue(nb);
                    }
                }

                if (comp.Count == 1)
                {
                    standaloneSingles.Add(comp[0]);
                    continue;
                }

                bool hasBusHier = comp.Any(n => busParent[n].Any(remSet.Contains)) ||
                                  comp.All(n => n.HircType is HircType.Bus or HircType.AuxiliaryBus);
                bool hasEventOrAudio = comp.Any(IsAudioOrEventNode);
                bool isBusOnly = !hasEventOrAudio && comp.All(n => n.HircType is HircType.Bus or HircType.AuxiliaryBus);
                int catPrio = hasEventOrAudio ? 0 : isBusOnly ? 1 : 2;
                string sortKey = comp
                    .OrderBy(GetNodeSemanticPriority)
                    .ThenBy(n => n.Title, NaturalStringComparer.Instance)
                    .First().Title ?? "";

                planned.Add(new PlannedComponent
                {
                    Kind = hasBusHier ? ComponentKind.BusHierarchy : ComponentKind.StandaloneFlow,
                    CategoryPriority = catPrio,
                    SortKey = sortKey,
                    PrimaryCount = comp.Count,
                    Nodes = comp
                });
            }

            // Standalone single primary nodes:
            // - If completely unconnected (no variable edges either), send to looseNodes.
            // - If connected only via Variable edges (e.g. Sound & MusicTrack sharing a WwiseStream),
            //   group singles that share a Variable into one tidy horizontal row component.
            var singleSet = new HashSet<WwiseGraphNode>(standaloneSingles);
            var singleHasVar = new HashSet<WwiseGraphNode>();
            var singleVarAdj = new Dictionary<WwiseGraphNode, List<WwiseGraphNode>>();
            foreach (var s in standaloneSingles) singleVarAdj[s] = [];

            foreach (var (varNode, users) in primaryVarUsers)
            {
                var singleUsers = users.Where(singleSet.Contains).ToList();
                if (singleUsers.Count == 0) continue;
                foreach (var su in singleUsers) singleHasVar.Add(su);
                for (int i = 1; i < singleUsers.Count; i++)
                {
                    singleVarAdj[singleUsers[0]].Add(singleUsers[i]);
                    singleVarAdj[singleUsers[i]].Add(singleUsers[0]);
                }
            }

            var visitedSingle = new HashSet<WwiseGraphNode>();
            foreach (var s in standaloneSingles)
            {
                if (!singleHasVar.Contains(s))
                {
                    looseNodes.Add(s);
                    continue;
                }
                if (!visitedSingle.Add(s)) continue;
                var group = new List<WwiseGraphNode>();
                var q = new Queue<WwiseGraphNode>();
                q.Enqueue(s);
                while (q.Count > 0)
                {
                    var cur = q.Dequeue();
                    group.Add(cur);
                    foreach (var nb in singleVarAdj[cur])
                    {
                        if (visitedSingle.Add(nb)) q.Enqueue(nb);
                    }
                }
                group.Sort(CompareNodesByPriorityAndTitle);
                bool hasEventOrAudio = group.Any(IsAudioOrEventNode);
                bool isBusOnly = !hasEventOrAudio && group.All(n => n.HircType is HircType.Bus or HircType.AuxiliaryBus);
                planned.Add(new PlannedComponent
                {
                    Kind = ComponentKind.VariableLinkedRow,
                    CategoryPriority = hasEventOrAudio ? 0 : isBusOnly ? 1 : 2,
                    SortKey = group[0].Title ?? "",
                    PrimaryCount = group.Count,
                    Nodes = group
                });
            }
        }

        // Sort planned primary components into final visual order BEFORE assigning variable owners,
        // so "first user" matches top-to-bottom visual placement.
        planned.Sort((a, b) =>
        {
            int cmp = a.CategoryPriority.CompareTo(b.CategoryPriority);
            if (cmp != 0) return cmp;
            int aHier = a.Kind == ComponentKind.ActorMixerHierarchy ? 0 : 1;
            int bHier = b.Kind == ComponentKind.ActorMixerHierarchy ? 0 : 1;
            cmp = aHier.CompareTo(bHier);
            if (cmp != 0) return cmp;
            cmp = b.PrimaryCount.CompareTo(a.PrimaryCount);
            if (cmp != 0) return cmp;
            return NaturalStringComparer.Instance.Compare(a.SortKey, b.SortKey);
        });

        // Phase 3: Compute deterministic visual visitOrder for every primary node,
        // then dock EVERY reachable Variable node directly under its FIRST user!
        var visitOrder = new Dictionary<WwiseGraphNode, int>(primaryNodes.Count);
        int nextVisit = 0;
        foreach (var comp in planned)
            AssignComponentVisitOrder(comp, flowOut, flowIn, busChildren, visitOrder, ref nextVisit);
        foreach (var p in looseNodes.Where(n => !varNodeSet.Contains(n)))
            visitOrder.TryAdd(p, nextVisit++);

        var dockedChildren = new Dictionary<WwiseGraphNode, List<WwiseGraphNode>>();
        var assignedVars = AssignVariablesToFirstUser(varNodeSet, varIncoming, visitOrder, dockedChildren);

        // Compute recursive satellite shelf bounds for every node that owns docked Variables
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
        foreach (var v in assignedVars) GetSatelliteBounds(v);

        // Orphan Variable nodes (not reachable from any primary node):
        // connected chains become VariableOnly components; isolated singletons go to looseNodes.
        var orphanVars = varNodeSet.Where(v => !assignedVars.Contains(v)).ToList();
        var orphanVarLayouts = new List<ComponentLayout>();
        if (orphanVars.Count > 0)
        {
            var orphanSet = new HashSet<WwiseGraphNode>(orphanVars);
            var orphanAdj = orphanVars.ToDictionary(v => v, _ => new List<WwiseGraphNode>());
            var orphanConns = new List<WwiseGraphConnection>();
            foreach (var c in validConns)
            {
                if (orphanSet.Contains(c.From.Owner) && orphanSet.Contains(c.To.Owner))
                {
                    orphanConns.Add(c);
                    orphanAdj[c.From.Owner].Add(c.To.Owner);
                    orphanAdj[c.To.Owner].Add(c.From.Owner);
                }
            }

            var seenOrphan = new HashSet<WwiseGraphNode>();
            foreach (var v in orphanVars)
            {
                if (!seenOrphan.Add(v)) continue;
                var comp = new List<WwiseGraphNode>();
                var q = new Queue<WwiseGraphNode>();
                q.Enqueue(v);
                while (q.Count > 0)
                {
                    var cur = q.Dequeue();
                    comp.Add(cur);
                    foreach (var nb in orphanAdj[cur])
                    {
                        if (seenOrphan.Add(nb)) q.Enqueue(nb);
                    }
                }
                if (comp.Count == 1)
                {
                    looseNodes.Add(comp[0]);
                }
                else
                {
                    var compSet = new HashSet<WwiseGraphNode>(comp);
                    var subConns = orphanConns.Where(c => compSet.Contains(c.From.Owner) && compSet.Contains(c.To.Owner)).ToList();
                    orphanVarLayouts.Add(LayoutVerticalVariableOnlyComponent(comp, subConns, nodeSizes));
                }
            }
        }

        // Phase 4: Compute exact relative coordinates for each planned component
        var connByFrom = validConns.ToLookup(c => c.From.Owner);
        var layouts = new List<ComponentLayout>(planned.Count + orphanVarLayouts.Count);
        foreach (var comp in planned)
        {
            ComponentLayout layout = comp.Kind switch
            {
                ComponentKind.ActorMixerHierarchy => LayoutActorMixerHierarchy(
                    comp, flowOut, flowIn, connByFrom, nodeSizes, satBounds, dockedChildren),
                ComponentKind.StandaloneFlow => LayoutStandaloneFlowComponent(
                    comp, flowOut, flowIn, connByFrom, nodeSizes, satBounds, dockedChildren),
                ComponentKind.BusHierarchy => LayoutBusHierarchyComponent(
                    comp, flowOut, flowIn, busParent, busChildren, busVarEdges, connByFrom, nodeSizes, satBounds, dockedChildren),
                ComponentKind.VariableLinkedRow => LayoutVariableLinkedRowComponent(
                    comp, nodeSizes, satBounds, dockedChildren),
                _ => null
            };
            if (layout != null)
                layouts.Add(layout);
        }

        orphanVarLayouts.Sort((a, b) =>
        {
            int cmp = b.Nodes.Count.CompareTo(a.Nodes.Count);
            return cmp != 0 ? cmp : NaturalStringComparer.Instance.Compare(a.SortKey, b.SortKey);
        });
        layouts.AddRange(orphanVarLayouts);

        // Phase 5: Pack components by semantic category onto canvas, then place loose singletons
        double bottomY = PackComponentsByCategory(layouts);
        if (looseNodes.Count > 0)
            LayoutLooseNodes(looseNodes, nodeSizes, bottomY);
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
        return Math.Min(nodeHeight - 10, topTrayH + 54 + idx * 22 + 11);
    }

    private static double EstimateFlowPinOffsetY(WwiseGraphNode node, double nodeHeight)
    {
        if (node == null) return nodeHeight * 0.5;
        if (node.DialogueLine != null && !node.IsVariableNode) return nodeHeight - 15;
        double topTrayH = node.HasTopInputs ? 42 : 0;
        return Math.Min(nodeHeight - 10, topTrayH + 65);
    }

    private static double EffectiveHeight(WwiseGraphNode node, Dictionary<WwiseGraphNode, Size> nodeSizes, Dictionary<WwiseGraphNode, Size> satBounds)
    {
        double h = nodeSizes[node].Height;
        if (satBounds.TryGetValue(node, out var sat) && sat.Height > 0)
            h += VariableVerticalGap + sat.Height;
        return h;
    }

    private static bool IsAudioOrEventNode(WwiseGraphNode n) =>
        (n.ExportReference?.IsEvent == true)
        || n.HircType is HircType.Event or HircType.Sound or HircType.MusicTrack or HircType.MusicSegment
            or HircType.MusicRandomSequence or HircType.MusicSwitch or HircType.ActorMixer
            or HircType.RandomSequenceContainer or HircType.SwitchContainer or HircType.LayerContainer;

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

    private static int CompareNodesByPriorityAndTitle(WwiseGraphNode a, WwiseGraphNode b)
    {
        int cmp = GetNodeSemanticPriority(a).CompareTo(GetNodeSemanticPriority(b));
        if (cmp != 0) return cmp;
        cmp = NaturalStringComparer.Instance.Compare(a.Title, b.Title);
        if (cmp != 0) return cmp;
        return a.Id.CompareTo(b.Id);
    }

    private static int CompareNodesByTitle(WwiseGraphNode a, WwiseGraphNode b)
    {
        int cmp = NaturalStringComparer.Instance.Compare(a.Title, b.Title);
        if (cmp != 0) return cmp;
        return a.Id.CompareTo(b.Id);
    }

    #region Phase 1: Actor-Mixer Hierarchy Forest & Flow Grouping

    private static List<MixerTreeNode> BuildActorMixerForest(
        List<WwiseGraphNode> primaryNodes,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> hierarchyChildren,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> hierarchyParents,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> flowOut,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> flowIn,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> primaryToLocalVars,
        HashSet<WwiseGraphNode> claimedPrimary)
    {
        // Actor-Mixers that participate in at least one HierarchyParent edge
        var hierarchyMixers = primaryNodes
            .Where(n => n.HircType == HircType.ActorMixer &&
                        (hierarchyChildren[n].Count > 0 || hierarchyParents[n].Count > 0))
            .OrderBy(n => n.Title, NaturalStringComparer.Instance)
            .ThenBy(n => n.Id)
            .ToList();

        if (hierarchyMixers.Count == 0)
            return [];

        var mixerSet = new HashSet<WwiseGraphNode>(hierarchyMixers);

        // Assign a single parent Actor-Mixer per child (cycle-safe spanning forest)
        var treeParent = new Dictionary<WwiseGraphNode, WwiseGraphNode>();
        foreach (var m in hierarchyMixers)
        {
            if (hierarchyParents[m].Count > 0)
                treeParent[m] = hierarchyParents[m][0];
        }

        // Build cycle-free roots & tree nodes
        var treeNodeMap = new Dictionary<WwiseGraphNode, MixerTreeNode>();
        var roots = new List<MixerTreeNode>();
        var visited = new HashSet<WwiseGraphNode>();

        // Natural roots: mixers with no parent mixer
        var rootCandidates = hierarchyMixers.Where(m => !treeParent.ContainsKey(m)).ToList();

        void BuildTree(WwiseGraphNode mixer, MixerTreeNode parentNode, int depth)
        {
            if (!visited.Add(mixer)) return;
            var tn = new MixerTreeNode
            {
                Mixer = mixer,
                Parent = parentNode,
                Depth = depth
            };
            treeNodeMap[mixer] = tn;
            if (parentNode == null)
                roots.Add(tn);
            else
                parentNode.ChildMixers.Add(tn);

            var childMixers = hierarchyChildren[mixer]
                .Where(c => mixerSet.Contains(c) && !visited.Contains(c) &&
                            treeParent.TryGetValue(c, out var p) && ReferenceEquals(p, mixer))
                .OrderBy(c => c.Title, NaturalStringComparer.Instance)
                .ThenBy(c => c.Id)
                .ToList();

            foreach (var cm in childMixers)
                BuildTree(cm, tn, depth + 1);
        }

        foreach (var r in rootCandidates)
            BuildTree(r, null, 0);

        // Handle any pure Actor-Mixer cycle (e.g. 10 <-> 11) by picking the first unvisited mixer as root
        foreach (var m in hierarchyMixers)
        {
            if (visited.Contains(m)) continue;
            treeParent.Remove(m);
            BuildTree(m, null, 0);
        }

        // Order trees cleanly: larger mixer subtrees first, then root title
        int CountMixers(MixerTreeNode tn) => 1 + tn.ChildMixers.Sum(CountMixers);
        roots.Sort((a, b) =>
        {
            int cmp = CountMixers(b).CompareTo(CountMixers(a));
            if (cmp != 0) return cmp;
            return CompareNodesByTitle(a.Mixer, b.Mixer);
        });

        // Deterministic pre-order list of all mixers across all trees
        var orderedMixers = new List<MixerTreeNode>();
        void CollectPreOrder(MixerTreeNode tn)
        {
            orderedMixers.Add(tn);
            foreach (var c in tn.ChildMixers)
                CollectPreOrder(c);
        }
        foreach (var r in roots) CollectPreOrder(r);

        // Claim all mixers and their direct non-Actor-Mixer children
        var directItemOwner = new Dictionary<WwiseGraphNode, MixerTreeNode>();
        foreach (var tn in orderedMixers)
        {
            claimedPrimary.Add(tn.Mixer);
            var directItems = hierarchyChildren[tn.Mixer]
                .Where(c => !mixerSet.Contains(c) && !directItemOwner.ContainsKey(c))
                .OrderBy(c => c.Title, NaturalStringComparer.Instance)
                .ThenBy(c => c.Id)
                .ToList();

            foreach (var d in directItems)
            {
                tn.DirectItems.Add(d);
                directItemOwner[d] = tn;
                claimedPrimary.Add(d);
            }
        }

        // Claim downstream Flow descendants of each direct item (e.g. RandSeq -> Sounds, Switch -> RandSeq -> Sounds)
        var childFlowNodesByMixer = orderedMixers.ToDictionary(tn => tn, tn => new HashSet<WwiseGraphNode>(tn.DirectItems));
        var nodeToOwnerMixer = new Dictionary<WwiseGraphNode, (MixerTreeNode Mixer, bool IsChildFlow)>();
        foreach (var tn in orderedMixers)
        {
            nodeToOwnerMixer[tn.Mixer] = (tn, false);
            foreach (var d in tn.DirectItems)
                nodeToOwnerMixer[d] = (tn, true);
        }

        foreach (var tn in orderedMixers)
        {
            var q = new Queue<WwiseGraphNode>(tn.DirectItems);
            while (q.Count > 0)
            {
                var cur = q.Dequeue();
                foreach (var nxt in flowOut[cur])
                {
                    if (claimedPrimary.Contains(nxt)) continue;
                    if (nxt.HircType is HircType.Bus or HircType.AuxiliaryBus) continue;
                    claimedPrimary.Add(nxt);
                    childFlowNodesByMixer[tn].Add(nxt);
                    nodeToOwnerMixer[nxt] = (tn, true);
                    q.Enqueue(nxt);
                }
            }
        }

        // Claim upstream ("parent") Flow nodes (UE Event -> Event -> Action -> ...) for every mixer's children (and mixers themselves).
        // Compute for every unclaimed upstream Flow node the earliest mixer in tree order that it can reach.
        // Prefer child-flow ownership over mixer-trigger ownership when an Event triggers both a child and a mixer.
        var mixerOrderIndex = new Dictionary<MixerTreeNode, int>(orderedMixers.Count);
        for (int i = 0; i < orderedMixers.Count; i++)
            mixerOrderIndex[orderedMixers[i]] = i;

        var bestReach = new Dictionary<WwiseGraphNode, (int MixerIdx, bool IsChildFlow)>();
        var revQueue = new Queue<WwiseGraphNode>();

        // Seed reverse BFS from all currently owned nodes (direct items, downstream flow, and mixers)
        foreach (var (node, (mixer, isChildFlow)) in nodeToOwnerMixer)
        {
            int idx = mixerOrderIndex[mixer];
            foreach (var prev in flowIn[node])
            {
                if (claimedPrimary.Contains(prev)) continue;
                if (prev.HircType is HircType.Bus or HircType.AuxiliaryBus) continue;
                var cand = (idx, isChildFlow);
                if (!bestReach.TryGetValue(prev, out var existing) || IsBetterReach(cand, existing))
                {
                    bestReach[prev] = cand;
                    revQueue.Enqueue(prev);
                }
            }
        }

        while (revQueue.Count > 0)
        {
            var cur = revQueue.Dequeue();
            var curReach = bestReach[cur];
            foreach (var prev in flowIn[cur])
            {
                if (claimedPrimary.Contains(prev)) continue;
                if (prev.HircType is HircType.Bus or HircType.AuxiliaryBus) continue;
                if (!bestReach.TryGetValue(prev, out var existing) || IsBetterReach(curReach, existing))
                {
                    bestReach[prev] = curReach;
                    revQueue.Enqueue(prev);
                }
            }
        }

        var triggerFlowNodesByMixer = orderedMixers.ToDictionary(tn => tn, _ => new HashSet<WwiseGraphNode>());
        foreach (var (node, (mIdx, isChildFlow)) in bestReach)
        {
            var owner = orderedMixers[mIdx];
            claimedPrimary.Add(node);
            if (isChildFlow)
                childFlowNodesByMixer[owner].Add(node);
            else
                triggerFlowNodesByMixer[owner].Add(node);
        }

        // If a claimed upstream Event also has a sibling branch to an unparented Sound/Action (not in any mixer),
        // pull that unclaimed forward branch into the same mixer so the Event doesn't split across components.
        foreach (var tn in orderedMixers)
        {
            PullUnclaimedForwardBranches(childFlowNodesByMixer[tn], flowOut, claimedPrimary);
            PullUnclaimedForwardBranches(triggerFlowNodesByMixer[tn], flowOut, claimedPrimary);
        }

        // Partition each mixer's child-flow nodes and trigger-flow nodes into connected Flow Units
        foreach (var tn in orderedMixers)
        {
            var directSet = new HashSet<WwiseGraphNode>(tn.DirectItems);
            tn.FlowUnits = BuildFlowUnits(childFlowNodesByMixer[tn], directSet, flowOut, flowIn, primaryToLocalVars);
            var triggerSinks = new HashSet<WwiseGraphNode>(
                triggerFlowNodesByMixer[tn].Where(n => flowOut[n].Contains(tn.Mixer)));
            tn.TriggerUnits = BuildFlowUnits(triggerFlowNodesByMixer[tn], triggerSinks, flowOut, flowIn, primaryToLocalVars);
        }

        return roots;
    }

    private static bool IsBetterReach((int MixerIdx, bool IsChildFlow) candidate, (int MixerIdx, bool IsChildFlow) existing)
    {
        // Prefer child-flow over mixer-trigger; among ties, prefer the earlier mixer in tree order.
        if (candidate.IsChildFlow != existing.IsChildFlow)
            return candidate.IsChildFlow;
        return candidate.MixerIdx < existing.MixerIdx;
    }

    private static void PullUnclaimedForwardBranches(
        HashSet<WwiseGraphNode> ownedSet,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> flowOut,
        HashSet<WwiseGraphNode> claimedPrimary)
    {
        if (ownedSet.Count == 0) return;
        var q = new Queue<WwiseGraphNode>(ownedSet);
        while (q.Count > 0)
        {
            var cur = q.Dequeue();
            foreach (var nxt in flowOut[cur])
            {
                if (claimedPrimary.Contains(nxt)) continue;
                if (nxt.HircType is HircType.Bus or HircType.AuxiliaryBus or HircType.ActorMixer) continue;
                claimedPrimary.Add(nxt);
                ownedSet.Add(nxt);
                q.Enqueue(nxt);
            }
        }
    }

    private static List<FlowUnitSpec> BuildFlowUnits(
        HashSet<WwiseGraphNode> groupNodes,
        HashSet<WwiseGraphNode> anchorSet,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> flowOut,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> flowIn,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> primaryToLocalVars)
    {
        if (groupNodes.Count == 0) return [];

        var visited = new HashSet<WwiseGraphNode>();
        var units = new List<FlowUnitSpec>();

        foreach (var seed in groupNodes.OrderBy(n => n.Title, NaturalStringComparer.Instance).ThenBy(n => n.Id))
        {
            if (!visited.Add(seed)) continue;
            var unitNodes = new List<WwiseGraphNode>();
            var q = new Queue<WwiseGraphNode>();
            q.Enqueue(seed);
            while (q.Count > 0)
            {
                var cur = q.Dequeue();
                unitNodes.Add(cur);
                foreach (var nb in flowOut[cur])
                {
                    if (groupNodes.Contains(nb) && visited.Add(nb)) q.Enqueue(nb);
                }
                foreach (var nb in flowIn[cur])
                {
                    if (groupNodes.Contains(nb) && visited.Add(nb)) q.Enqueue(nb);
                }
            }

            var anchors = unitNodes.Where(anchorSet.Contains).OrderBy(n => n.Title, NaturalStringComparer.Instance).ThenBy(n => n.Id).ToList();
            string headline = PickFlowUnitSortKey(unitNodes, anchors);
            units.Add(new FlowUnitSpec
            {
                Nodes = unitNodes,
                AnchorNodes = anchors,
                SortKey = headline,
                MinId = unitNodes.Min(n => n.Id)
            });
        }

        units.Sort((a, b) =>
        {
            int cmp = NaturalStringComparer.Instance.Compare(a.SortKey, b.SortKey);
            if (cmp != 0) return cmp;
            return a.MinId.CompareTo(b.MinId);
        });

        // Cluster Flow Units that share a local variable (e.g. NPC male/female lines sharing a WwiseStream)
        // so the shared variable sits right between its users instead of stretching across unrelated lines.
        if (units.Count > 2)
        {
            var varToUnits = new Dictionary<WwiseGraphNode, List<FlowUnitSpec>>();
            var unitVars = new Dictionary<FlowUnitSpec, List<WwiseGraphNode>>();
            foreach (var u in units)
            {
                var sharedVars = new HashSet<WwiseGraphNode>();
                foreach (var n in u.Nodes)
                {
                    if (primaryToLocalVars.TryGetValue(n, out var lv))
                        sharedVars.UnionWith(lv);
                }
                if (sharedVars.Count > 0)
                {
                    unitVars[u] = [.. sharedVars];
                    foreach (var v in sharedVars)
                    {
                        if (!varToUnits.TryGetValue(v, out var list))
                            varToUnits[v] = list = [];
                        list.Add(u);
                    }
                }
            }

            if (varToUnits.Count > 0)
            {
                var clustered = new List<FlowUnitSpec>(units.Count);
                var emitted = new HashSet<FlowUnitSpec>();
                foreach (var u in units)
                {
                    if (!emitted.Add(u)) continue;
                    clustered.Add(u);
                    if (unitVars.TryGetValue(u, out var svList))
                    {
                        foreach (var v in svList)
                        {
                            foreach (var peer in varToUnits[v])
                            {
                                if (emitted.Add(peer))
                                    clustered.Add(peer);
                            }
                        }
                    }
                }
                units = clustered;
            }
        }

        return units;
    }

    private static string PickFlowUnitSortKey(List<WwiseGraphNode> unitNodes, List<WwiseGraphNode> anchors)
    {
        var ueEvent = unitNodes
            .Where(n => n.ExportReference?.IsEvent == true)
            .OrderBy(n => n.Title, NaturalStringComparer.Instance)
            .FirstOrDefault();
        if (ueEvent != null) return ueEvent.Title ?? "";

        var hircEvent = unitNodes
            .Where(n => n.HircType == HircType.Event)
            .OrderBy(n => n.Title, NaturalStringComparer.Instance)
            .FirstOrDefault();
        if (hircEvent != null) return hircEvent.Title ?? "";

        if (anchors.Count > 0) return anchors[0].Title ?? "";

        return unitNodes.OrderBy(n => n.Title, NaturalStringComparer.Instance).First().Title ?? "";
    }

    private static List<WwiseGraphNode> CollectMixerTreePrimaryNodes(MixerTreeNode root)
    {
        var list = new List<WwiseGraphNode>();
        void Walk(MixerTreeNode tn)
        {
            list.Add(tn.Mixer);
            foreach (var tu in tn.TriggerUnits) list.AddRange(tu.Nodes);
            foreach (var fu in tn.FlowUnits) list.AddRange(fu.Nodes);
            foreach (var child in tn.ChildMixers) Walk(child);
        }
        Walk(root);
        return list;
    }

    #endregion

    #region Phase 3: Visual Visit Order & First-User Variable Docking

    private static void AssignComponentVisitOrder(
        PlannedComponent comp,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> flowOut,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> flowIn,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> busChildren,
        Dictionary<WwiseGraphNode, int> visitOrder,
        ref int nextVisit)
    {
        int next = nextVisit;
        void VisitNode(WwiseGraphNode n)
        {
            if (!visitOrder.ContainsKey(n))
                visitOrder[n] = next++;
        }

        void VisitFlowUnit(List<WwiseGraphNode> unitNodes)
        {
            var unitSet = new HashSet<WwiseGraphNode>(unitNodes);
            var localVisited = new HashSet<WwiseGraphNode>();

            // Start from sources (Events / UE Events) in natural order and DFS forward
            var starts = unitNodes
                .OrderBy(n => flowIn[n].Any(unitSet.Contains) ? 1 : 0)
                .ThenBy(GetNodeSemanticPriority)
                .ThenBy(n => n.Title, NaturalStringComparer.Instance)
                .ThenBy(n => n.Id)
                .ToList();

            void Dfs(WwiseGraphNode u)
            {
                if (!localVisited.Add(u)) return;
                VisitNode(u);
                foreach (var nxt in flowOut[u].Where(unitSet.Contains).OrderBy(n => n.Title, NaturalStringComparer.Instance).ThenBy(n => n.Id))
                    Dfs(nxt);
            }

            foreach (var s in starts) Dfs(s);
        }

        if (comp.Kind == ComponentKind.ActorMixerHierarchy && comp.MixerRoot != null)
        {
            void WalkMixer(MixerTreeNode tn)
            {
                VisitNode(tn.Mixer);
                foreach (var tu in tn.TriggerUnits) VisitFlowUnit(tu.Nodes);
                foreach (var fu in tn.FlowUnits) VisitFlowUnit(fu.Nodes);
                foreach (var c in tn.ChildMixers) WalkMixer(c);
            }
            WalkMixer(comp.MixerRoot);
        }
        else if (comp.Kind == ComponentKind.StandaloneFlow)
        {
            VisitFlowUnit(comp.Nodes);
        }
        else if (comp.Kind == ComponentKind.BusHierarchy)
        {
            var compSet = new HashSet<WwiseGraphNode>(comp.Nodes);
            var seen = new HashSet<WwiseGraphNode>();
            var roots = comp.Nodes
                .Where(n => n.HircType is HircType.Bus or HircType.AuxiliaryBus &&
                            !comp.Nodes.Any(other => busChildren[other].Contains(n)))
                .OrderBy(n => n.Title, NaturalStringComparer.Instance)
                .ThenBy(n => n.Id)
                .ToList();

            void WalkBus(WwiseGraphNode b)
            {
                if (!seen.Add(b)) return;
                foreach (var child in busChildren[b].Where(compSet.Contains).OrderBy(n => n.Title, NaturalStringComparer.Instance).ThenBy(n => n.Id))
                    WalkBus(child);
                foreach (var trig in flowIn[b].Where(compSet.Contains).OrderBy(n => n.Title, NaturalStringComparer.Instance).ThenBy(n => n.Id))
                    WalkBus(trig);
                VisitNode(b);
            }

            foreach (var r in roots) WalkBus(r);
            foreach (var n in comp.Nodes.OrderBy(GetNodeSemanticPriority).ThenBy(n => n.Title, NaturalStringComparer.Instance))
                VisitNode(n);
        }
        else
        {
            foreach (var n in comp.Nodes)
                VisitNode(n);
        }
        nextVisit = next;
    }

    private static HashSet<WwiseGraphNode> AssignVariablesToFirstUser(
        HashSet<WwiseGraphNode> varNodeSet,
        Dictionary<WwiseGraphNode, List<WwiseGraphConnection>> varIncoming,
        Dictionary<WwiseGraphNode, int> visitOrder,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> dockedChildren)
    {
        var assignedVars = new HashSet<WwiseGraphNode>();
        var dockParent = new Dictionary<WwiseGraphNode, WwiseGraphNode>();
        var dockPinOrder = new Dictionary<WwiseGraphNode, int>();
        var varOwnerOrder = new Dictionary<WwiseGraphNode, int>();
        var varDepth = new Dictionary<WwiseGraphNode, int>();

        // 1. Direct primary users: pick the primary user with the smallest visual visitOrder (the FIRST user!)
        foreach (var v in varNodeSet)
        {
            WwiseGraphNode bestOwner = null;
            int bestOrder = int.MaxValue;
            int bestPinIdx = int.MaxValue;

            foreach (var c in varIncoming[v])
            {
                var u = c.From.Owner;
                if (varNodeSet.Contains(u)) continue;
                if (!visitOrder.TryGetValue(u, out int ord)) continue;
                int pinIdx = u.BottomOutputs.IndexOf(c.From);
                if (pinIdx < 0) pinIdx = int.MaxValue;

                if (ord < bestOrder || (ord == bestOrder && pinIdx < bestPinIdx))
                {
                    bestOwner = u;
                    bestOrder = ord;
                    bestPinIdx = pinIdx;
                }
            }

            if (bestOwner != null)
            {
                dockParent[v] = bestOwner;
                dockPinOrder[v] = bestPinIdx;
                varOwnerOrder[v] = bestOrder;
                varDepth[v] = 1;
                assignedVars.Add(v);
            }
        }

        // 2. Multi-hop variable chains (e.g. Mixer -> SharedFX -> State):
        //    assign each remaining variable to its earliest already-assigned variable user (cycle-safe BFS waves).
        bool progress = true;
        while (progress)
        {
            progress = false;
            var wave = new List<(WwiseGraphNode Var, WwiseGraphNode Owner, int OwnerOrder, int Depth, int PinIdx)>();

            foreach (var v in varNodeSet)
            {
                if (assignedVars.Contains(v)) continue;
                WwiseGraphNode bestOwner = null;
                int bestOrder = int.MaxValue;
                int bestDepth = int.MaxValue;
                int bestPinIdx = int.MaxValue;

                foreach (var c in varIncoming[v])
                {
                    var u = c.From.Owner;
                    if (!assignedVars.Contains(u)) continue;
                    int ord = varOwnerOrder[u];
                    int dep = varDepth[u];
                    int pinIdx = u.BottomOutputs.IndexOf(c.From);
                    if (pinIdx < 0) pinIdx = int.MaxValue;

                    if (ord < bestOrder
                        || (ord == bestOrder && dep < bestDepth)
                        || (ord == bestOrder && dep == bestDepth && pinIdx < bestPinIdx)
                        || (ord == bestOrder && dep == bestDepth && pinIdx == bestPinIdx &&
                            bestOwner != null && CompareNodesByTitle(u, bestOwner) < 0))
                    {
                        bestOwner = u;
                        bestOrder = ord;
                        bestDepth = dep;
                        bestPinIdx = pinIdx;
                    }
                }

                if (bestOwner != null)
                    wave.Add((v, bestOwner, bestOrder, bestDepth + 1, bestPinIdx));
            }

            foreach (var item in wave)
            {
                dockParent[item.Var] = item.Owner;
                dockPinOrder[item.Var] = item.PinIdx;
                varOwnerOrder[item.Var] = item.OwnerOrder;
                varDepth[item.Var] = item.Depth;
                assignedVars.Add(item.Var);
                progress = true;
            }
        }

        // Populate dockedChildren lists sorted by parent's left-to-right bottom pin order
        foreach (var (v, owner) in dockParent)
        {
            if (!dockedChildren.TryGetValue(owner, out var list))
                dockedChildren[owner] = list = [];
            list.Add(v);
        }

        foreach (var list in dockedChildren.Values)
        {
            list.Sort((a, b) =>
            {
                int cmp = dockPinOrder.GetValueOrDefault(a, int.MaxValue).CompareTo(dockPinOrder.GetValueOrDefault(b, int.MaxValue));
                if (cmp != 0) return cmp;
                return CompareNodesByTitle(a, b);
            });
        }

        return assignedVars;
    }

    #endregion

    #region Phase 4A: Actor-Mixer Hierarchy Layout

    private static ComponentLayout LayoutActorMixerHierarchy(
        PlannedComponent comp,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> flowOut,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> flowIn,
        ILookup<WwiseGraphNode, WwiseGraphConnection> connByFrom,
        Dictionary<WwiseGraphNode, Size> nodeSizes,
        Dictionary<WwiseGraphNode, Size> satBounds,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> dockedChildren)
    {
        var root = comp.MixerRoot;

        // 1. Compute max mixer depth across the hierarchy
        int maxMixerDepth = 0;
        void MeasureDepth(MixerTreeNode tn)
        {
            if (tn.Depth > maxMixerDepth) maxMixerDepth = tn.Depth;
            foreach (var c in tn.ChildMixers) MeasureDepth(c);
        }
        MeasureDepth(root);

        // 2. Assign relative columns to Actor-Mixers.
        //    Tighten leaf Actor-Mixers that have direct children to maxMixerDepth so every speaker's
        //    children and Event->Action->Sound chains align in the exact same columns.
        void AssignMixerCols(MixerTreeNode tn)
        {
            bool isPopulatedLeaf = tn.ChildMixers.Count == 0 && tn.DirectItems.Count > 0;
            tn.Column = isPopulatedLeaf ? maxMixerDepth : tn.Depth;
            foreach (var c in tn.ChildMixers) AssignMixerCols(c);
        }
        AssignMixerCols(root);

        var colMap = new Dictionary<WwiseGraphNode, int>();
        var yMap = new Dictionary<WwiseGraphNode, double>();

        // 3. Recursively lay out each Actor-Mixer subtree top-to-bottom.
        //    Branch mixers sit on the same header row as their first child mixer
        //    (e.g. [Root] -> [Speaker A] -> [Leaf A]) so the hierarchy header forms a crisp
        //    horizontal band right above Speaker A's horizontal Event -> Action -> Sound rows.
        double PlaceMixerSubtree(MixerTreeNode tn, double startY, double inheritedHeaderBottom, bool isRootHeader)
        {
            colMap[tn.Mixer] = tn.Column;
            yMap[tn.Mixer] = startY;

            double mixerEffBottom = startY + EffectiveHeight(tn.Mixer, nodeSizes, satBounds);
            double headerBottom = Math.Max(inheritedHeaderBottom, mixerEffBottom);

            // Place any Flow triggers targeting this Actor-Mixer directly (e.g. Stop_Event -> Stop_Action -> Mixer)
            bool hasStackedTriggers = false;
            if (tn.TriggerUnits.Count > 0)
            {
                int firstUnplacedIdx = 0;
                // If this is the root mixer and its single trigger is a pure linear chain,
                // align it directly to the left of the root mixer on the same horizontal row!
                if (isRootHeader && tn.TriggerUnits.Count == 1 && IsLinearFlowChain(tn.TriggerUnits[0].Nodes, flowOut, flowIn))
                {
                    var tu = tn.TriggerUnits[0];
                    var layout = ComputeFlowUnitLayout(tu.Nodes, tu.AnchorNodes, tn.Column - 1, flowOut, flowIn, connByFrom, nodeSizes, satBounds);
                    double mixerPinY = startY + EstimateFlowPinOffsetY(tn.Mixer, nodeSizes[tn.Mixer].Height);
                    var sink = tu.AnchorNodes.FirstOrDefault() ?? tu.Nodes[^1];
                    double sinkPinY = layout.Y[sink] + EstimateFlowPinOffsetY(sink, nodeSizes[sink].Height);
                    double shiftY = mixerPinY - sinkPinY;
                    double minTop = layout.Y.Values.Min() + shiftY;
                    if (minTop >= startY - 0.5)
                    {
                        foreach (var n in tu.Nodes)
                        {
                            colMap[n] = layout.Cols[n];
                            yMap[n] = layout.Y[n] + shiftY;
                            headerBottom = Math.Max(headerBottom, yMap[n] + EffectiveHeight(n, nodeSizes, satBounds));
                        }
                        firstUnplacedIdx = 1;
                    }
                }

                for (int i = firstUnplacedIdx; i < tn.TriggerUnits.Count; i++)
                {
                    hasStackedTriggers = true;
                    var tu = tn.TriggerUnits[i];
                    var layout = ComputeFlowUnitLayout(tu.Nodes, tu.AnchorNodes, tn.Column - 1, flowOut, flowIn, connByFrom, nodeSizes, satBounds);
                    double unitTop = headerBottom + RowGap;
                    foreach (var n in tu.Nodes)
                    {
                        colMap[n] = layout.Cols[n];
                        yMap[n] = unitTop + layout.Y[n];
                    }
                    headerBottom = Math.Max(headerBottom, unitTop + layout.Height);
                }
            }

            // Place direct Flow Units of this Actor-Mixer (e.g. all dialogue lines for this speaker!)
            double curY = headerBottom;
            if (tn.FlowUnits.Count > 0)
            {
                int childAnchorCol = tn.Column + 1;
                foreach (var fu in tn.FlowUnits)
                {
                    var layout = ComputeFlowUnitLayout(fu.Nodes, fu.AnchorNodes, childAnchorCol, flowOut, flowIn, connByFrom, nodeSizes, satBounds);
                    double unitTop = curY + RowGap;
                    foreach (var n in fu.Nodes)
                    {
                        colMap[n] = layout.Cols[n];
                        yMap[n] = unitTop + layout.Y[n];
                    }
                    curY = unitTop + layout.Height;
                }
            }

            // Place child Actor-Mixers
            if (tn.ChildMixers.Count > 0)
            {
                bool firstSharesHeaderRow = tn.FlowUnits.Count == 0 && !hasStackedTriggers;
                for (int i = 0; i < tn.ChildMixers.Count; i++)
                {
                    var child = tn.ChildMixers[i];
                    if (i == 0 && firstSharesHeaderRow)
                    {
                        double childBottom = PlaceMixerSubtree(child, startY, headerBottom, isRootHeader: false);
                        curY = Math.Max(curY, childBottom);
                    }
                    else
                    {
                        double nextStartY = curY + MixerGroupGap;
                        double childBottom = PlaceMixerSubtree(child, nextStartY, nextStartY, isRootHeader: false);
                        curY = Math.Max(curY, childBottom);
                    }
                }
            }

            return curY;
        }

        PlaceMixerSubtree(root, startY: 0, inheritedHeaderBottom: 0, isRootHeader: true);

        return FinalizeColumnarComponent(
            comp.Nodes, colMap, yMap, nodeSizes, satBounds, dockedChildren,
            comp.CategoryPriority, comp.SortKey);
    }

    #endregion

    #region Phase 4B: Flow Unit Layout (Chains, Trees, Hourglasses, DAG Fallback)

    private sealed class FlowUnitLayoutResult
    {
        public Dictionary<WwiseGraphNode, int> Cols;
        public Dictionary<WwiseGraphNode, double> Y;
        public double Height;
    }

    private static bool IsLinearFlowChain(
        List<WwiseGraphNode> unitNodes,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> flowOut,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> flowIn)
    {
        if (unitNodes.Count == 0) return true;
        var set = new HashSet<WwiseGraphNode>(unitNodes);
        int roots = 0;
        foreach (var n in unitNodes)
        {
            int inCnt = flowIn[n].Count(set.Contains);
            int outCnt = flowOut[n].Count(set.Contains);
            if (inCnt > 1 || outCnt > 1) return false;
            if (inCnt == 0) roots++;
        }
        return roots == 1;
    }

    private static FlowUnitLayoutResult ComputeFlowUnitLayout(
        List<WwiseGraphNode> unitNodes,
        List<WwiseGraphNode> anchorNodes,
        int? anchorCol,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> flowOut,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> flowIn,
        ILookup<WwiseGraphNode, WwiseGraphConnection> connByFrom,
        Dictionary<WwiseGraphNode, Size> nodeSizes,
        Dictionary<WwiseGraphNode, Size> satBounds)
    {
        var unitSet = new HashSet<WwiseGraphNode>(unitNodes);
        var localOut = new Dictionary<WwiseGraphNode, List<WwiseGraphNode>>(unitNodes.Count);
        var localIn = new Dictionary<WwiseGraphNode, List<WwiseGraphNode>>(unitNodes.Count);
        foreach (var n in unitNodes)
        {
            localOut[n] = flowOut[n].Where(unitSet.Contains).OrderBy(x => x.Title, NaturalStringComparer.Instance).ThenBy(x => x.Id).ToList();
            localIn[n] = flowIn[n].Where(unitSet.Contains).OrderBy(x => x.Title, NaturalStringComparer.Instance).ThenBy(x => x.Id).ToList();
        }

        // Single-node unit
        if (unitNodes.Count == 1)
        {
            var only = unitNodes[0];
            return new FlowUnitLayoutResult
            {
                Cols = new Dictionary<WwiseGraphNode, int> { [only] = anchorCol ?? 0 },
                Y = new Dictionary<WwiseGraphNode, double> { [only] = 0 },
                Height = EffectiveHeight(only, nodeSizes, satBounds)
            };
        }

        // Check topological acyclicity
        bool isAcyclic = TryTopologicalSort(unitNodes, localOut, localIn, out var topo);
        if (!isAcyclic)
            return ComputeSugiyamaFlowUnitLayout(unitNodes, anchorNodes, anchorCol, connByFrom, nodeSizes, satBounds);

        // Assign columns
        var cols = AssignFlowUnitColumns(unitNodes, topo, localOut, localIn, anchorNodes, anchorCol);

        // Case F1: Pure linear chain -> guaranteed single horizontal pin-aligned line!
        if (unitNodes.All(n => localIn[n].Count <= 1 && localOut[n].Count <= 1))
        {
            var y = new Dictionary<WwiseGraphNode, double>(unitNodes.Count);
            double minTop = double.PositiveInfinity;
            foreach (var n in unitNodes)
            {
                double ny = -EstimateFlowPinOffsetY(n, nodeSizes[n].Height);
                y[n] = ny;
                if (ny < minTop) minTop = ny;
            }
            double maxBottom = 0;
            foreach (var n in unitNodes)
            {
                y[n] -= minTop;
                maxBottom = Math.Max(maxBottom, y[n] + EffectiveHeight(n, nodeSizes, satBounds));
            }
            return new FlowUnitLayoutResult { Cols = cols, Y = y, Height = maxBottom };
        }

        // Case F2: Forward tree (each node has at most 1 incoming flow edge, single root)
        // Handles Event -> Action -> RandSeq -> { S1..Sn }, Event -> { Act1 -> S1, Act2 -> S2 }, MusicSwitch trees, etc.
        var roots = unitNodes.Where(n => localIn[n].Count == 0).ToList();
        if (roots.Count == 1 && unitNodes.All(n => localIn[n].Count <= 1))
        {
            var y = new Dictionary<WwiseGraphNode, double>(unitNodes.Count);
            var (_, bottom) = PlaceTreeSubtree(roots[0], startY: 0, localOut, y, nodeSizes, satBounds);
            return new FlowUnitLayoutResult { Cols = cols, Y = y, Height = bottom };
        }

        // Case F3: Backward tree (each node has at most 1 outgoing flow edge, single sink)
        // Handles { PlayEvent -> PlayAction, StopEvent -> StopAction } -> Sound
        var sinks = unitNodes.Where(n => localOut[n].Count == 0).ToList();
        if (sinks.Count == 1 && unitNodes.All(n => localOut[n].Count <= 1))
        {
            var y = new Dictionary<WwiseGraphNode, double>(unitNodes.Count);
            var (_, bottom) = PlaceTreeSubtree(sinks[0], startY: 0, localIn, y, nodeSizes, satBounds);
            return new FlowUnitLayoutResult { Cols = cols, Y = y, Height = bottom };
        }

        // Case F3b: Hourglass (single hub H with a backward tree upstream AND a forward tree downstream!)
        // Handles { PlayEvent -> PlayAction, StopEvent -> StopAction } -> RandSeq -> { S1..Sn }
        if (TryFindHourglassHub(unitNodes, localOut, localIn, anchorNodes, out var hub, out var upNodes, out var downNodes))
        {
            var upSet = new HashSet<WwiseGraphNode>(upNodes) { hub };
            var downSet = new HashSet<WwiseGraphNode>(downNodes) { hub };
            var upAdj = upSet.ToDictionary(n => n, n => localIn[n].Where(upSet.Contains).ToList());
            var downAdj = downSet.ToDictionary(n => n, n => localOut[n].Where(downSet.Contains).ToList());

            var yUp = new Dictionary<WwiseGraphNode, double>(upSet.Count);
            var (upPinY, _) = PlaceTreeSubtree(hub, startY: 0, upAdj, yUp, nodeSizes, satBounds);

            var yDown = new Dictionary<WwiseGraphNode, double>(downSet.Count);
            var (downPinY, _) = PlaceTreeSubtree(hub, startY: 0, downAdj, yDown, nodeSizes, satBounds);

            double targetPinY = Math.Max(upPinY, downPinY);
            double upShift = targetPinY - upPinY;
            double downShift = targetPinY - downPinY;

            var y = new Dictionary<WwiseGraphNode, double>(unitNodes.Count);
            foreach (var n in upNodes) y[n] = yUp[n] + upShift;
            foreach (var n in downNodes) y[n] = yDown[n] + downShift;
            y[hub] = targetPinY - EstimateFlowPinOffsetY(hub, nodeSizes[hub].Height);

            double minTop = y.Values.Min();
            double maxBottom = 0;
            foreach (var n in unitNodes)
            {
                y[n] -= minTop;
                maxBottom = Math.Max(maxBottom, y[n] + EffectiveHeight(n, nodeSizes, satBounds));
            }
            return new FlowUnitLayoutResult { Cols = cols, Y = y, Height = maxBottom };
        }

        // Case F4: General DAG (diamonds, multi-event shared targets) -> Sugiyama + PAV on this flow unit
        return ComputeSugiyamaFlowUnitLayout(unitNodes, anchorNodes, anchorCol, connByFrom, nodeSizes, satBounds);
    }

    private static bool TryFindHourglassHub(
        List<WwiseGraphNode> unitNodes,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> localOut,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> localIn,
        List<WwiseGraphNode> anchorNodes,
        out WwiseGraphNode hub,
        out List<WwiseGraphNode> upNodes,
        out List<WwiseGraphNode> downNodes)
    {
        hub = null;
        upNodes = null;
        downNodes = null;

        // Candidate hub: a single anchor node, or a node with inDeg > 1 && outDeg > 0
        var candidates = anchorNodes != null && anchorNodes.Count == 1
            ? anchorNodes
            : unitNodes.Where(n => localIn[n].Count > 1 && localOut[n].Count >= 1).ToList();

        foreach (var cand in candidates)
        {
            var up = new HashSet<WwiseGraphNode>();
            var qUp = new Queue<WwiseGraphNode>(localIn[cand]);
            bool valid = true;
            while (qUp.Count > 0 && valid)
            {
                var cur = qUp.Dequeue();
                if (!up.Add(cur)) { valid = false; break; }
                if (localOut[cur].Count != 1) { valid = false; break; }
                foreach (var p in localIn[cur]) qUp.Enqueue(p);
            }
            if (!valid) continue;

            var down = new HashSet<WwiseGraphNode>();
            var qDown = new Queue<WwiseGraphNode>(localOut[cand]);
            while (qDown.Count > 0 && valid)
            {
                var cur = qDown.Dequeue();
                if (up.Contains(cur) || !down.Add(cur)) { valid = false; break; }
                if (localIn[cur].Count != 1) { valid = false; break; }
                foreach (var c in localOut[cur]) qDown.Enqueue(c);
            }
            if (!valid) continue;

            if (up.Count + down.Count + 1 == unitNodes.Count)
            {
                hub = cand;
                upNodes = [.. up];
                downNodes = [.. down];
                return true;
            }
        }
        return false;
    }

    private static (double PinY, double BottomY) PlaceTreeSubtree(
        WwiseGraphNode node,
        double startY,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> childrenMap,
        Dictionary<WwiseGraphNode, double> yMap,
        Dictionary<WwiseGraphNode, Size> nodeSizes,
        Dictionary<WwiseGraphNode, Size> satBounds)
    {
        double myPinOff = EstimateFlowPinOffsetY(node, nodeSizes[node].Height);
        double myEffH = EffectiveHeight(node, nodeSizes, satBounds);
        var kids = childrenMap[node];

        if (kids.Count == 0)
        {
            yMap[node] = startY;
            return (startY + myPinOff, startY + myEffH);
        }

        var placedDescendants = new List<WwiseGraphNode>();
        void CollectPlaced(WwiseGraphNode u)
        {
            placedDescendants.Add(u);
            foreach (var k in childrenMap[u]) CollectPlaced(k);
        }

        double curY = startY;
        double firstPinY = 0;
        double lastPinY = 0;
        double maxChildBottom = startY;

        for (int i = 0; i < kids.Count; i++)
        {
            if (i > 0) curY += RowGap;
            var (cPinY, cBottom) = PlaceTreeSubtree(kids[i], curY, childrenMap, yMap, nodeSizes, satBounds);
            CollectPlaced(kids[i]);
            if (i == 0) firstPinY = cPinY;
            lastPinY = cPinY;
            if (cBottom > maxChildBottom) maxChildBottom = cBottom;
            curY = cBottom;
        }

        double targetPinY = (firstPinY + lastPinY) * 0.5;
        double desiredY = targetPinY - myPinOff;

        if (desiredY < startY)
        {
            double delta = startY - desiredY;
            foreach (var d in placedDescendants)
                yMap[d] += delta;
            targetPinY += delta;
            maxChildBottom += delta;
            desiredY = startY;
        }

        yMap[node] = desiredY;
        double totalBottom = Math.Max(maxChildBottom, desiredY + myEffH);
        return (targetPinY, totalBottom);
    }

    private static Dictionary<WwiseGraphNode, int> AssignFlowUnitColumns(
        List<WwiseGraphNode> unitNodes,
        List<WwiseGraphNode> topo,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> localOut,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> localIn,
        List<WwiseGraphNode> anchorNodes,
        int? anchorCol)
    {
        var col = new Dictionary<WwiseGraphNode, int>(unitNodes.Count);

        if (anchorCol.HasValue && anchorNodes != null && anchorNodes.Count > 0)
        {
            var anchorSet = new HashSet<WwiseGraphNode>(anchorNodes);
            // 1. Seed anchors and propagate forward downstream
            foreach (var a in anchorNodes) col[a] = anchorCol.Value;

            foreach (var u in topo)
            {
                if (!col.TryGetValue(u, out int uc)) continue;
                foreach (var v in localOut[u])
                {
                    int nextC = uc + 1;
                    if (!col.TryGetValue(v, out int existing) || nextC > existing)
                        col[v] = nextC;
                }
            }

            // 2. Propagate backward upstream from anchors (e.g. Action = anchor-1, Event = anchor-2, UE Event = anchor-3)
            for (int i = topo.Count - 1; i >= 0; i--)
            {
                var u = topo[i];
                if (col.ContainsKey(u)) continue;
                int minTarget = int.MaxValue;
                foreach (var v in localOut[u])
                {
                    if (col.TryGetValue(v, out int vc) && vc - 1 < minTarget)
                        minTarget = vc - 1;
                }
                if (minTarget < int.MaxValue)
                    col[u] = minTarget;
            }

            // 3. Propagate forward again for any unparented sibling branches off a shared upstream Event
            foreach (var u in topo)
            {
                if (!col.TryGetValue(u, out int uc)) continue;
                foreach (var v in localOut[u])
                {
                    if (!col.TryGetValue(v, out int existing) || uc + 1 > existing)
                        col[v] = uc + 1;
                }
            }

            // Fallback for any disconnected node (shouldn't happen)
            foreach (var n in unitNodes)
                col.TryAdd(n, anchorCol.Value);

            return col;
        }

        // Unanchored standalone flow unit: longest-path + rightward source tightening
        foreach (var n in unitNodes) col[n] = 0;
        foreach (var u in topo)
        {
            int uc = col[u];
            foreach (var v in localOut[u])
            {
                if (col[v] < uc + 1)
                    col[v] = uc + 1;
            }
        }
        // Pull sources rightward next to their targets so short branches align tightly
        for (int i = topo.Count - 1; i >= 0; i--)
        {
            var u = topo[i];
            if (localOut[u].Count == 0 || localIn[u].Count > 0) continue;
            int maxC = localOut[u].Min(v => col[v] - 1);
            if (maxC > col[u]) col[u] = maxC;
        }
        return col;
    }

    private static bool TryTopologicalSort(
        List<WwiseGraphNode> unitNodes,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> localOut,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> localIn,
        out List<WwiseGraphNode> topo)
    {
        var inDeg = unitNodes.ToDictionary(n => n, n => localIn[n].Count);
        var ready = new Queue<WwiseGraphNode>(unitNodes.Where(n => inDeg[n] == 0));
        topo = new List<WwiseGraphNode>(unitNodes.Count);
        while (ready.Count > 0)
        {
            var u = ready.Dequeue();
            topo.Add(u);
            foreach (var v in localOut[u])
            {
                if (--inDeg[v] == 0)
                    ready.Enqueue(v);
            }
        }
        return topo.Count == unitNodes.Count;
    }

    private static FlowUnitLayoutResult ComputeSugiyamaFlowUnitLayout(
        List<WwiseGraphNode> unitNodes,
        List<WwiseGraphNode> anchorNodes,
        int? anchorCol,
        ILookup<WwiseGraphNode, WwiseGraphConnection> connByFrom,
        Dictionary<WwiseGraphNode, Size> nodeSizes,
        Dictionary<WwiseGraphNode, Size> satBounds)
    {
        var unitSet = new HashSet<WwiseGraphNode>(unitNodes);
        var subConns = unitNodes
            .SelectMany(n => connByFrom[n])
            .Where(c => unitSet.Contains(c.To.Owner) && c.Category == WwiseLinkCategory.Flow)
            .ToList();

        var (cols, yMap, height) = RunSugiyamaCore(unitNodes, subConns, nodeSizes, satBounds);

        if (anchorCol.HasValue && anchorNodes != null && anchorNodes.Count > 0)
        {
            int minAnchorRank = anchorNodes.Min(a => cols[a]);
            int shift = anchorCol.Value - minAnchorRank;
            foreach (var n in unitNodes)
                cols[n] += shift;
        }

        return new FlowUnitLayoutResult { Cols = cols, Y = yMap, Height = height };
    }

    #endregion

    #region Phase 4C: Standalone Flow, Bus Hierarchy, Variable-Linked Row & Variable-Only Components

    private static ComponentLayout LayoutStandaloneFlowComponent(
        PlannedComponent comp,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> flowOut,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> flowIn,
        ILookup<WwiseGraphNode, WwiseGraphConnection> connByFrom,
        Dictionary<WwiseGraphNode, Size> nodeSizes,
        Dictionary<WwiseGraphNode, Size> satBounds,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> dockedChildren)
    {
        var result = ComputeFlowUnitLayout(
            comp.Nodes, anchorNodes: null, anchorCol: null,
            flowOut, flowIn, connByFrom, nodeSizes, satBounds);

        return FinalizeColumnarComponent(
            comp.Nodes, result.Cols, result.Y, nodeSizes, satBounds, dockedChildren,
            comp.CategoryPriority, comp.SortKey);
    }

    private static ComponentLayout LayoutBusHierarchyComponent(
        PlannedComponent comp,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> flowOut,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> flowIn,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> busParent,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> busChildren,
        List<WwiseGraphConnection> busVarEdges,
        ILookup<WwiseGraphNode, WwiseGraphConnection> connByFrom,
        Dictionary<WwiseGraphNode, Size> nodeSizes,
        Dictionary<WwiseGraphNode, Size> satBounds,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> dockedChildren)
    {
        var compSet = new HashSet<WwiseGraphNode>(comp.Nodes);

        // Build incoming tree edges: BusHierarchy (child -> parent) + Flow (Action -> Bus, Event -> Action)
        var inTree = new Dictionary<WwiseGraphNode, List<WwiseGraphNode>>(comp.Nodes.Count);
        var outCount = new Dictionary<WwiseGraphNode, int>(comp.Nodes.Count);
        foreach (var n in comp.Nodes)
        {
            inTree[n] = [];
            outCount[n] = 0;
        }

        foreach (var n in comp.Nodes)
        {
            foreach (var p in busParent[n])
            {
                if (!compSet.Contains(p)) continue;
                inTree[p].Add(n);
                outCount[n]++;
            }
            foreach (var nxt in flowOut[n])
            {
                if (!compSet.Contains(nxt)) continue;
                inTree[nxt].Add(n);
                outCount[n]++;
            }
        }

        foreach (var list in inTree.Values)
            list.Sort(CompareNodesByTitle);

        // Check if this is a clean forest of inverted trees (e.g. ChildBus -> ParentBus -> MasterBus,
        // optionally with AuxBus/DuckTarget links to separate Bus trees stacked cleanly below!)
        var roots = comp.Nodes
            .Where(n => outCount[n] == 0)
            .OrderByDescending(n => CountIncomingReachable(n, inTree))
            .ThenBy(n => n.Title, NaturalStringComparer.Instance)
            .ThenBy(n => n.Id)
            .ToList();

        // Order AuxBus/Duck targets AFTER their sender roots so vertical Variable wires drop downward
        if (roots.Count > 1)
        {
            var rootOf = new Dictionary<WwiseGraphNode, WwiseGraphNode>();
            foreach (var r in roots)
            {
                var q = new Queue<WwiseGraphNode>();
                q.Enqueue(r);
                while (q.Count > 0)
                {
                    var cur = q.Dequeue();
                    if (!rootOf.TryAdd(cur, r)) continue;
                    foreach (var c in inTree[cur]) q.Enqueue(c);
                }
            }

            var rootOutAux = roots.ToDictionary(r => r, _ => new HashSet<WwiseGraphNode>());
            var rootInAux = roots.ToDictionary(r => r, _ => 0);
            foreach (var e in busVarEdges)
            {
                if (rootOf.TryGetValue(e.From.Owner, out var rf) &&
                    rootOf.TryGetValue(e.To.Owner, out var rt) &&
                    !ReferenceEquals(rf, rt) &&
                    rootOutAux[rf].Add(rt))
                {
                    rootInAux[rt]++;
                }
            }

            // Stable topological order of roots (senders before Aux/Duck targets)
            var orderedRoots = new List<WwiseGraphNode>(roots.Count);
            var added = new HashSet<WwiseGraphNode>();
            while (orderedRoots.Count < roots.Count)
            {
                var next = roots.FirstOrDefault(r => !added.Contains(r) && rootInAux[r] == 0)
                    ?? roots.First(r => !added.Contains(r));
                added.Add(next);
                orderedRoots.Add(next);
                foreach (var dst in rootOutAux[next])
                    rootInAux[dst]--;
            }
            roots = orderedRoots;
        }

        bool isCleanForest = outCount.Values.All(c => c <= 1) && roots.Count > 0;
        if (isCleanForest)
        {
            var visited = new HashSet<WwiseGraphNode>();
            foreach (var r in roots)
            {
                var q = new Queue<WwiseGraphNode>();
                q.Enqueue(r);
                while (q.Count > 0)
                {
                    var cur = q.Dequeue();
                    if (!visited.Add(cur)) { isCleanForest = false; break; }
                    foreach (var c in inTree[cur]) q.Enqueue(c);
                }
                if (!isCleanForest) break;
            }
            if (visited.Count != comp.Nodes.Count)
                isCleanForest = false;
        }

        if (isCleanForest)
        {
            var colMap = new Dictionary<WwiseGraphNode, int>(comp.Nodes.Count);
            var yMap = new Dictionary<WwiseGraphNode, double>(comp.Nodes.Count);

            // Right-align every Bus root at col = 0, children at col - 1, grandchildren at col - 2, etc.
            // (Normalization shifts minCol to 0, so shallow children like uiDirect tighten right next to MasterBus!)
            void AssignCols(WwiseGraphNode u, int c)
            {
                colMap[u] = c;
                foreach (var child in inTree[u])
                    AssignCols(child, c - 1);
            }

            double curY = 0;
            for (int i = 0; i < roots.Count; i++)
            {
                var r = roots[i];
                AssignCols(r, 0);
                if (i > 0) curY += MixerGroupGap;
                var (_, bottom) = PlaceTreeSubtree(r, curY, inTree, yMap, nodeSizes, satBounds);
                curY = bottom;
            }

            return FinalizeColumnarComponent(
                comp.Nodes, colMap, yMap, nodeSizes, satBounds, dockedChildren,
                comp.CategoryPriority, comp.SortKey);
        }

        // Cyclic or multi-parent Bus component fallback
        var subConns = comp.Nodes
            .SelectMany(n => connByFrom[n])
            .Where(c => compSet.Contains(c.To.Owner))
            .ToList();
        var (sCols, sY, _) = RunSugiyamaCore(comp.Nodes, subConns, nodeSizes, satBounds);
        return FinalizeColumnarComponent(
            comp.Nodes, sCols, sY, nodeSizes, satBounds, dockedChildren,
            comp.CategoryPriority, comp.SortKey);
    }

    private static int CountIncomingReachable(WwiseGraphNode root, Dictionary<WwiseGraphNode, List<WwiseGraphNode>> inTree)
    {
        var seen = new HashSet<WwiseGraphNode>();
        var q = new Queue<WwiseGraphNode>();
        q.Enqueue(root);
        while (q.Count > 0)
        {
            var cur = q.Dequeue();
            if (!seen.Add(cur)) continue;
            foreach (var c in inTree[cur]) q.Enqueue(c);
        }
        return seen.Count;
    }

    private static ComponentLayout LayoutVariableLinkedRowComponent(
        PlannedComponent comp,
        Dictionary<WwiseGraphNode, Size> nodeSizes,
        Dictionary<WwiseGraphNode, Size> satBounds,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> dockedChildren)
    {
        var colMap = new Dictionary<WwiseGraphNode, int>(comp.Nodes.Count);
        var yMap = new Dictionary<WwiseGraphNode, double>(comp.Nodes.Count);
        for (int i = 0; i < comp.Nodes.Count; i++)
        {
            colMap[comp.Nodes[i]] = i;
            yMap[comp.Nodes[i]] = 0;
        }
        return FinalizeColumnarComponent(
            comp.Nodes, colMap, yMap, nodeSizes, satBounds, dockedChildren,
            comp.CategoryPriority, comp.SortKey);
    }

    private static ComponentLayout LayoutVerticalVariableOnlyComponent(
        List<WwiseGraphNode> compNodes,
        List<WwiseGraphConnection> compConns,
        Dictionary<WwiseGraphNode, Size> nodeSizes)
    {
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

        var depth = compNodes.ToDictionary(n => n, _ => 0);
        var remInDeg = new Dictionary<WwiseGraphNode, int>(inDeg);
        var ready = new Queue<WwiseGraphNode>(compNodes.Where(n => remInDeg[n] == 0));
        var processed = new HashSet<WwiseGraphNode>();

        while (processed.Count < compNodes.Count)
        {
            if (ready.Count == 0)
            {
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
            foreach (var n in row.OrderBy(x => x.Title, NaturalStringComparer.Instance).ThenBy(x => x.Id))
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
            SortKey = compNodes.OrderBy(n => n.Title, NaturalStringComparer.Instance).First().Title ?? ""
        };
    }

    #endregion

    #region Phase 4D: Column Width Calculation, Variable Docking & Bounding Normalization

    private static ComponentLayout FinalizeColumnarComponent(
        List<WwiseGraphNode> primaryNodes,
        Dictionary<WwiseGraphNode, int> colMap,
        Dictionary<WwiseGraphNode, double> yMap,
        Dictionary<WwiseGraphNode, Size> nodeSizes,
        Dictionary<WwiseGraphNode, Size> satBounds,
        Dictionary<WwiseGraphNode, List<WwiseGraphNode>> dockedChildren,
        int categoryPriority,
        string sortKey)
    {
        // Normalize integer columns so minimum column is 0
        int minCol = primaryNodes.Min(n => colMap[n]);
        int maxCol = 0;
        foreach (var n in primaryNodes)
        {
            int c = colMap[n] - minCol;
            colMap[n] = c;
            if (c > maxCol) maxCol = c;
        }

        // Compute per-column widths.
        // Only widen column c for a wide docked variable shelf when another primary node
        // (or its own variable shelf) actually occupies a column > c in the same vertical band.
        // That keeps leaf Actor-Mixer multi-variable shelves and Sound media streams compact
        // without bloating Action -> Sound gaps!
        var colWidths = new double[maxCol + 1];
        foreach (var n in primaryNodes)
        {
            int c = colMap[n];
            double w = nodeSizes[n].Width;
            if (w > colWidths[c]) colWidths[c] = w;
        }

        foreach (var n in primaryNodes)
        {
            var sat = satBounds.GetValueOrDefault(n);
            int c = colMap[n];
            if (sat.Width <= colWidths[c]) continue;

            double shelfTop = yMap[n] + nodeSizes[n].Height;
            double shelfBottom = shelfTop + VariableVerticalGap + sat.Height;

            bool hasRightNeighborInBand = false;
            foreach (var other in primaryNodes)
            {
                if (colMap[other] <= c) continue;
                double otherTop = yMap[other];
                double otherBottom = otherTop + EffectiveHeight(other, nodeSizes, satBounds);
                if (otherBottom > shelfTop - 4 && otherTop < shelfBottom + 4)
                {
                    hasRightNeighborInBand = true;
                    break;
                }
            }

            if (hasRightNeighborInBand && sat.Width > colWidths[c])
                colWidths[c] = sat.Width;
        }

        for (int c = 0; c <= maxCol; c++)
            if (colWidths[c] <= 0) colWidths[c] = 40;

        var colX = new double[maxCol + 1];
        for (int c = 1; c <= maxCol; c++)
            colX[c] = colX[c - 1] + colWidths[c - 1] + ColumnGap;

        // Place primary nodes
        var rawPos = new Dictionary<WwiseGraphNode, Point>(primaryNodes.Count);
        foreach (var n in primaryNodes)
            rawPos[n] = new Point(colX[colMap[n]], yMap[n]);

        // Recursively place every docked Variable subtree directly beneath its owner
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
                // for wide primary shelves, left-align with the column so Col-1 stays completely clear.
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

        foreach (var p in primaryNodes)
            PlaceDockedSubtree(p);

        // Normalize all placed nodes (primary + docked variables) to (0, 0) top-left origin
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

        return new ComponentLayout
        {
            Nodes = [.. rawPos.Keys],
            RelativePositions = relPos,
            Width = Math.Max(MinVarNodeWidth, Math.Round(maxX - minX)),
            Height = Math.Max(80, Math.Round(maxY - minY)),
            CategoryPriority = categoryPriority,
            SortKey = sortKey
        };
    }

    #endregion

    #region Sugiyama + PAV Fallback for Cyclic / Diamond DAG Flow Units

    private static double GetEdgeWeight(WwiseGraphConnection c) => c.Kind switch
    {
        WwiseConnectionKind.ExportLink => 2.6,
        WwiseConnectionKind.EventToAction => 2.4,
        WwiseConnectionKind.PlaybackChild => 2.3,
        WwiseConnectionKind.ActionToTarget => 2.1,
        WwiseConnectionKind.BusHierarchy => 2.1,
        WwiseConnectionKind.HierarchyParent => 1.9,
        WwiseConnectionKind.AuxBusRoute or WwiseConnectionKind.DuckTarget => 0.50,
        _ => 1.0
    };

    private static bool IsLowPriorityEdge(WwiseGraphConnection c) =>
        c.Kind is WwiseConnectionKind.AuxBusRoute or WwiseConnectionKind.DuckTarget;

    private static (Dictionary<WwiseGraphNode, int> Cols, Dictionary<WwiseGraphNode, double> Y, double Height) RunSugiyamaCore(
        List<WwiseGraphNode> primaryNodes,
        List<WwiseGraphConnection> compConns,
        Dictionary<WwiseGraphNode, Size> nodeSizes,
        Dictionary<WwiseGraphNode, Size> satBounds)
    {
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

        var edgeLookup = new Dictionary<(int, int), LayoutEdge>();
        var edges = new List<LayoutEdge>();
        foreach (var c in compConns)
        {
            if (!map.TryGetValue(c.From.Owner, out var u) || !map.TryGetValue(c.To.Owner, out var v))
                continue;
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

        BreakCycles(lNodes, edges);
        int maxRank = AssignRanks(lNodes);

        var allNodes = new List<LayoutNode>(lNodes);
        InsertDummyNodes(allNodes, edges);

        var layers = new List<LayoutNode>[maxRank + 1];
        for (int r = 0; r <= maxRank; r++) layers[r] = [];

        BuildInitialLayerOrder(allNodes, layers);
        MinimizeCrossings(layers);
        AssignVerticalCoordinates(layers);

        double minY = lNodes.Min(ln => ln.Y);
        var cols = new Dictionary<WwiseGraphNode, int>(lNodes.Count);
        var yMap = new Dictionary<WwiseGraphNode, double>(lNodes.Count);
        double maxBottom = 0;
        foreach (var ln in lNodes)
        {
            cols[ln.GraphNode] = ln.Rank;
            double ny = ln.Y - minY;
            yMap[ln.GraphNode] = ny;
            maxBottom = Math.Max(maxBottom, ny + EffectiveHeight(ln.GraphNode, nodeSizes, satBounds));
        }
        return (cols, yMap, maxBottom);
    }

    private static void BreakCycles(List<LayoutNode> nodes, List<LayoutEdge> edges)
    {
        var state = new int[nodes.Count];
        var backEdges = new List<LayoutEdge>();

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
            if (state[n.Id] == 0)
                Dfs(n);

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

    private static int AssignRanks(List<LayoutNode> nodes)
    {
        int nCount = nodes.Count;
        var inDeg = new int[nCount];
        foreach (var n in nodes)
        {
            n.Rank = 0;
            inDeg[n.Id] = n.InEdges.Count;
        }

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

        for (int iter = 0; iter < 16; iter++)
        {
            bool changed = false;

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

            if (TryShiftTightBlocks(nodes))
                changed = true;

            if (!changed) break;
        }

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

    private static void InsertDummyNodes(List<LayoutNode> allNodes, List<LayoutEdge> edges)
    {
        foreach (var e in edges)
        {
            int span = e.To.Rank - e.From.Rank;
            if (span <= 1) continue;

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
        }
    }

    private static void BuildInitialLayerOrder(List<LayoutNode> allNodes, List<LayoutNode>[] layers)
    {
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
            foreach (var next in primary) Visit(next);

            var secondary = forward
                ? u.InEdges.OrderBy(e => e.IsLowPriority ? 1 : 0).Select(e => e.From)
                : u.OutEdges.OrderBy(e => e.IsLowPriority ? 1 : 0).Select(e => e.To);
            foreach (var next in secondary) Visit(next);
        }

        foreach (var s in starts) Visit(s);
        foreach (var n in allNodes)
            if (!visited[n.Id]) Visit(n);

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
            else if (++staleIterations >= 6)
            {
                break;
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
        foreach (var eu in upper.InEdges)
            foreach (var el in lower.InEdges)
                if (eu.From.Order > el.From.Order)
                    c += eu.Weight * el.Weight;
        foreach (var eu in upper.OutEdges)
            foreach (var el in lower.OutEdges)
                if (eu.To.Order > el.To.Order)
                    c += eu.Weight * el.Weight;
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

        var edgeTargets = new List<int>();
        foreach (var u in left)
        {
            if (u.OutEdges.Count == 0) continue;
            if (u.OutEdges.Count == 1)
                edgeTargets.Add(u.OutEdges[0].To.Order);
            else
                edgeTargets.AddRange(u.OutEdges.Select(e => e.To.Order).OrderBy(x => x));
        }

        if (edgeTargets.Count <= 1) return 0;

        var bit = new int[rightCount + 2];
        long inversions = 0;
        int seen = 0;
        foreach (int target in edgeTargets)
        {
            int idx = target + 1;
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
            for (int i = 0; i < layers[r].Count; i++)
                layers[r][i].Order = i;
    }

    private static LayoutNode[][] SnapshotLayers(List<LayoutNode>[] layers)
    {
        var snap = new LayoutNode[layers.Length][];
        for (int r = 0; r < layers.Length; r++) snap[r] = layers[r].ToArray();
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

    private static void AssignVerticalCoordinates(List<LayoutNode>[] layers)
    {
        int numLayers = layers.Length;
        if (numLayers == 0) return;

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

        for (int r = 0; r < numLayers; r++)
            StackLayerTightly(layers[r], 0);

        for (int r = anchor - 1; r >= 0; r--)
            RelaxLayerPav(layers[r], useIncoming: false, useOutgoing: true);
        for (int r = anchor + 1; r < numLayers; r++)
            RelaxLayerPav(layers[r], useIncoming: true, useOutgoing: false);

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

    #region Phase 5: Component Packing & Loose Nodes

    private static double PackComponentsByCategory(List<ComponentLayout> layouts)
    {
        if (layouts.Count == 0) return CanvasMargin;

        double curY = CanvasMargin;
        foreach (var group in layouts.GroupBy(l => l.CategoryPriority).OrderBy(g => g.Key))
        {
            curY = PackComponentSection(group.ToList(), curY);
        }
        return curY;
    }

    private static double PackComponentSection(List<ComponentLayout> layouts, double startY)
    {
        if (layouts.Count == 0) return startY;

        double totalStackedHeight = layouts.Sum(l => l.Height) + Math.Max(0, layouts.Count - 1) * ComponentRowGap;
        double maxWidth = layouts.Max(l => l.Width);

        if (layouts.Count <= 10 || totalStackedHeight <= Math.Max(2600, maxWidth * 2.2))
        {
            double curY = startY;
            foreach (var comp in layouts)
            {
                PlaceComponent(comp, CanvasMargin, curY);
                curY += comp.Height + ComponentRowGap;
            }
            return curY;
        }

        double curTopY = startY;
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
        int numCols = Math.Clamp((int)Math.Round(Math.Sqrt(compactHeightSum / Math.Max(300, avgCompactWidth * 0.75))), 2, 4);
        numCols = Math.Min(numCols, compactComps.Count);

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
            node.Location = new Point(originX + rel.X, originY + rel.Y);
    }

    private static void LayoutLooseNodes(List<WwiseGraphNode> looseNodes, Dictionary<WwiseGraphNode, Size> nodeSizes, double startY)
    {
        var ordered = looseNodes
            .OrderBy(GetNodeSemanticPriority)
            .ThenBy(n => n.TypeLabel, StringComparer.OrdinalIgnoreCase)
            .ThenBy(n => n.Title, NaturalStringComparer.Instance)
            .ThenBy(n => n.Id)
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
            ordered[i].Location = new Point(Math.Round(colX[i % cols]), Math.Round(rowY[i / cols]));
    }

    #endregion

    private sealed class NaturalStringComparer : IComparer<string>
    {
        public static readonly NaturalStringComparer Instance = new();

        public int Compare(string x, string y)
        {
            x ??= "";
            y ??= "";
            int ix = 0, iy = 0;
            while (ix < x.Length && iy < y.Length)
            {
                if (char.IsDigit(x[ix]) && char.IsDigit(y[iy]))
                {
                    int sx = ix, sy = iy;
                    while (ix < x.Length && char.IsDigit(x[ix])) ix++;
                    while (iy < y.Length && char.IsDigit(y[iy])) iy++;

                    int nzX = sx;
                    while (nzX < ix - 1 && x[nzX] == '0') nzX++;
                    int nzY = sy;
                    while (nzY < iy - 1 && y[nzY] == '0') nzY++;

                    int lenCmp = (ix - nzX).CompareTo(iy - nzY);
                    if (lenCmp != 0) return lenCmp;

                    int numCmp = string.CompareOrdinal(x, nzX, y, nzY, ix - nzX);
                    if (numCmp != 0) return numCmp;

                    int rawLenCmp = (ix - sx).CompareTo(iy - sy);
                    if (rawLenCmp != 0) return rawLenCmp;
                }
                else
                {
                    char cx = char.ToUpperInvariant(x[ix++]);
                    char cy = char.ToUpperInvariant(y[iy++]);
                    if (cx != cy) return cx.CompareTo(cy);
                }
            }
            return x.Length.CompareTo(y.Length);
        }
    }
}
