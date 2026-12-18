namespace LegendaryExplorer.Tools.AssetDatabase.Scanners
{
    internal class FaceFXAssetScanner : AssetScanner
    {
        public override void ScanExport(ExportScanInfo e, ConcurrentAssetDB db, AssetDBScanOptions options)
        {
            if (e.IsDefault || e.ClassName != "FaceFXAsset") return;
            var usage = new FaceFXAssetUsage(e.FileKey, e.Export.UIndex, e.IsMod);
            var record = db.GeneratedFaceFXAssets.GetOrAdd(e.AssetKey, static (_, export) => new FaceFXAssetRecord(export.InstancedFullPath), e.Export);
            lock (record)
            {
                record.Usages.Add(usage);
            }
        }
    }
}
