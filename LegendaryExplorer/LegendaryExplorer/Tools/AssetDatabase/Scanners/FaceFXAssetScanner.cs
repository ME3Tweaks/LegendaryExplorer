using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal.BinaryConverters;

namespace LegendaryExplorer.Tools.AssetDatabase.Scanners
{
    internal class FaceFXAssetScanner : AssetScanner
    {
        public override void ScanExport(ExportScanInfo e, ConcurrentAssetDB db, AssetDBScanOptions options)
        {
            if (e.IsDefault || e.ClassName != "FaceFXAsset") return;
            var record = db.GeneratedFaceFXAssets.GetOrAdd(e.AssetKey, static (_, export) => new FaceFXAssetRecord(export.InstancedFullPath), e.Export);
            lock (record)
            {
                if (db.AddUsage(record.Usages, new FaceFXAssetUsage(e.FileKey, e.Export.UIndex, e.IsMod))
                    && e.Export.Game != MEGame.ME2)
                {
                    var asset = e.Export.GetBinaryData<FaceFXAsset>();
                    record.BoneCount = asset.RefBones?.Count ?? 0;
                    record.LineCount = asset.Lines?.Count ?? 0;
                }
            }
        }
    }
}
