using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace LegendaryExplorer.Tools.MaterialEditor;

internal static class MaterialGraphLayout
{
    internal const double ColumnGap = 90;
    private const double RowGap = 30;

    internal readonly record struct Link(int Source, int Target, double SourcePinY, double TargetPinY);

    internal static Point[] Arrange(IReadOnlyList<Size> sizes, IReadOnlyList<Link> links)
    {
        var incoming = links.ToLookup(link => link.Target);
        var outgoing = links.ToLookup(link => link.Source);
        var connected = new HashSet<int>();
        var pending = new Stack<int>();
        pending.Push(0);
        while (pending.TryPop(out int node))
        {
            if (connected.Add(node))
                foreach (var link in incoming[node])
                    pending.Push(link.Source);
        }

        var positions = new Point[sizes.Count];
        var all = Enumerable.Range(0, sizes.Count).ToArray();
        double bottom = PlaceColumns(all.Where(connected.Contains).ToArray(), 0);
        var unused = all.Where(node => !connected.Contains(node)).ToArray();
        if (unused.Length == 0) return positions;

        // Keep unused chains together below the material, with loose expressions in a separate block.
        var chained = unused.Where(node => incoming.Contains(node) ||
            outgoing[node].Any(link => !connected.Contains(link.Target))).ToArray();
        double unusedTop = bottom + ColumnGap;
        if (chained.Length > 0)
            unusedTop = PlaceColumns(chained, unusedTop) + RowGap;
        var loose = unused.Except(chained).ToArray();
        int columnCount = (int)System.Math.Ceiling(System.Math.Sqrt(loose.Length));
        double looseX = 0;
        foreach (var column in loose.Chunk(System.Math.Max(1, columnCount)))
        {
            double width = column.Max(node => sizes[node].Width);
            double y = unusedTop;
            foreach (int node in column)
            {
                positions[node] = new(looseX - sizes[node].Width, y);
                y += sizes[node].Height + RowGap;
            }
            looseX -= width + ColumnGap;
        }
        return positions;

        double PlaceColumns(int[] group, double top)
        {
            var ranks = group.ToDictionary(node => node, _ => 0);
            var remaining = group.ToDictionary(node => node, node => outgoing[node].Count(link => ranks.ContainsKey(link.Target)));
            var ready = new Queue<int>(group.Where(node => remaining[node] == 0));
            while (ready.TryDequeue(out int target))
            {
                foreach (var link in incoming[target])
                {
                    if (!remaining.TryGetValue(link.Source, out int count)) continue;
                    ranks[link.Source] = System.Math.Max(ranks[link.Source], ranks[target] + 1);
                    if ((remaining[link.Source] = count - 1) == 0)
                        ready.Enqueue(link.Source);
                }
            }

            // Authored files can contain cycles. Lay out the acyclic section and give the rest a column.
            int lastRank = ranks.Values.Max();
            foreach (int node in group)
                if (remaining[node] > 0)
                    ranks[node] = lastRank + 1;

            double right = 0;
            foreach (var column in group.GroupBy(node => ranks[node]).OrderBy(column => column.Key))
            {
                var ordered = column.Select(node => (Node: node, Preferred: PreferredY(node)))
                    .OrderBy(item => item.Preferred).ThenBy(item => item.Node).ToArray();
                double y = ordered[0].Preferred;
                double displacement = 0;
                foreach (var (node, preferred) in ordered)
                {
                    y = System.Math.Max(y, preferred);
                    positions[node] = new(right - sizes[node].Width, y);
                    displacement += y - preferred;
                    y += sizes[node].Height + RowGap;
                }

                // Center a stack of competing branches on the pins they feed.
                double shift = displacement / ordered.Length;
                foreach (var (node, _) in ordered)
                    positions[node].Y -= shift;
                right -= column.Max(node => sizes[node].Width) + ColumnGap;
            }

            double offset = top - group.Min(node => positions[node].Y);
            foreach (int node in group)
                positions[node].Y += offset;
            return group.Max(node => positions[node].Y + sizes[node].Height);

            double PreferredY(int node) => outgoing[node]
                .Where(link => ranks.TryGetValue(link.Target, out int rank) && rank < ranks[node])
                .Select(link => positions[link.Target].Y + link.TargetPinY - link.SourcePinY)
                .DefaultIfEmpty(top).Average();
        }
    }
}
