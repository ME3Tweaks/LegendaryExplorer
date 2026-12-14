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

        public static readonly WwiseBusRouting Empty = new(new Dictionary<uint, NodeInfo>());

        public IReadOnlyDictionary<uint, NodeInfo> Nodes { get; }

        private WwiseBusRouting(Dictionary<uint, NodeInfo> nodes) => Nodes = nodes;

        public static WwiseBusRouting FromBank(WwiseBank bank)
        {
            if (bank?.HIRC == null) return Empty;

            var nodes = new Dictionary<uint, NodeInfo>();
            foreach (HircItemContainer item in bank.HIRC.Items)
            {
                if (item.Item is not IAkIdentifiable identifiable)
                    continue;

                var info = new NodeInfo { ID = identifiable.Id };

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

                nodes[info.ID] = info;
            }

            return new WwiseBusRouting(nodes);
        }

        public (uint busId, bool isOwnOverride) ResolveBus(uint nodeId)
        {
            var visited = new HashSet<uint>();
            uint currentId = nodeId;
            bool isOwn = true;
            while (Nodes.TryGetValue(currentId, out NodeInfo node) && visited.Add(currentId))
            {
                if (node.OverrideBusId != 0)
                    return (node.OverrideBusId, isOwn);

                isOwn = false;
                currentId = node.DirectParentId;
            }

            return (0, false);
        }
    }
}
