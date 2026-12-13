using System.Buffers.Binary;
using LegendaryExplorerCore.Misc;
using ME3Tweaks.Wwiser.Model.Hierarchy;
using ME3Tweaks.Wwiser.Model.Hierarchy.Enums;

namespace LegendaryExplorer.Tools.WwiseEditor
{
    /// <summary>
    /// Node in the bus parent/child hierarchy tree shown alongside the graph.
    /// Wwise bus names are not stored in cooked banks (only their FNV-1 ID is), so buses are labelled by ID.
    /// </summary>
    public sealed class WwiseBusTreeEntry
    {
        public uint ID { get; }
        public uint ParentID { get; }
        public HircType Type { get; }
        public string DisplayName { get; }
        public ObservableCollectionExtended<WwiseBusTreeEntry> Children { get; } = new();

        public WwiseBusTreeEntry(HircItemContainer bus, string resolvedName)
        {
            ID = bus.Item.Id;
            Type = bus.Type.Value;
            // Wwiser stores the bus payload after the object ID. Its first field is the parent bus ID.
            if (bus.Item is EmptyHircItem { Data.Length: >= 4 } payload)
                ParentID = BinaryPrimitives.ReadUInt32LittleEndian(payload.Data);
            string typeStr = Type switch
            {
                HircType.Bus => "Audio Bus",
                HircType.FeedbackBus => "Motion Bus",
                _ => "Auxiliary Bus"
            };
            DisplayName = resolvedName != null
                ? $"{resolvedName} [{typeStr}] ({WwiseHircObjNode.GetIDString(ID)})"
                : $"{typeStr} ({WwiseHircObjNode.GetIDString(ID)})";
        }
    }
}
