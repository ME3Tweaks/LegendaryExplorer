using System.Collections.Generic;
using LegendaryExplorerCore.Sound.Wwise;
using ME3Tweaks.Wwiser;
using ME3Tweaks.Wwiser.Model;
using ME3Tweaks.Wwiser.Model.Hierarchy;

namespace LegendaryExplorer.Tools.WwiseEditor
{
    /// <summary>
    /// Resolves, for each hierarchy HIRC object (ActorMixer, Sound, RandSeqContainer, SwitchContainer,
    /// LayerContainer, MusicTrack, MusicSegment, MusicRandomSequence, MusicSwitch, Bus, AuxiliaryBus),
    /// which bus ultimately plays it — either its own override, or one inherited from the nearest ancestor.
    /// </summary>
    public sealed class WwiseBusRouting
    {
        public sealed class NodeInfo
        {
            public uint ID;
            public uint OverrideBusId;
            public uint DirectParentId;
            public List<uint> Children = new();
        }

        public static readonly WwiseBusRouting Empty = new(new Dictionary<WwiseHircKey, NodeInfo>());

        public IReadOnlyDictionary<WwiseHircKey, NodeInfo> Nodes { get; }

        private WwiseBusRouting(Dictionary<WwiseHircKey, NodeInfo> nodes) => Nodes = nodes;

        public static WwiseBusRouting FromBank(WwiseBank bank)
        {
            if (bank?.HIRC == null) return Empty;

            var nodes = new Dictionary<WwiseHircKey, NodeInfo>();
            foreach (HircItemContainer item in bank.HIRC.Items)
            {
                // Only AudioNodes (IHasNode) and Buses participate in bus routing; key by WwiseHircKey
                // so a Bus and an AudioNode (or FxShareSet) sharing an ID never overwrite each other.
                if (item.Item is not (IHasNode or Bus))
                    continue;

                var key = WwiseBankOperations.GetHircKey(item);
                var info = new NodeInfo { ID = item.Item.Id };

                if (item.Item is IHasNode hasNode)
                {
                    info.OverrideBusId = hasNode.NodeBaseParameters.OverrideBusId;
                    info.DirectParentId = hasNode.NodeBaseParameters.DirectParentId;
                }
                else if (item.Item is Bus bus)
                {
                    info.OverrideBusId = bus.OverrideBusId;
                }

                var children = WwiseBankOperations.GetChildrenList(item.Item);
                if (children != null)
                    info.Children.AddRange(children);

                nodes[key] = info;
            }

            return new WwiseBusRouting(nodes);
        }

        public (uint busId, bool isOwnOverride) ResolveBus(uint nodeId, WwiseHircNamespace ns = WwiseHircNamespace.AudioNode) =>
            ResolveBus(new WwiseHircKey(nodeId, ns));

        public (uint busId, bool isOwnOverride) ResolveBus(WwiseHircKey key)
        {
            var visited = new HashSet<WwiseHircKey>();
            var currentKey = key;
            bool isOwn = true;
            while (Nodes.TryGetValue(currentKey, out NodeInfo node) && visited.Add(currentKey))
            {
                if (node.OverrideBusId != 0)
                    return (node.OverrideBusId, isOwn);

                isOwn = false;
                if (currentKey.Namespace == WwiseHircNamespace.Bus || node.DirectParentId == 0)
                    break;
                currentKey = new WwiseHircKey(node.DirectParentId, WwiseHircNamespace.AudioNode);
            }

            return (0, false);
        }
    }
}
