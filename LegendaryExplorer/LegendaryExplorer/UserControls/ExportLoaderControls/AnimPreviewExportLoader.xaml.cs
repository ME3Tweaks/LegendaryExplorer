using LegendaryExplorer.Tools.AssetDatabase;
using LegendaryExplorer.UserControls.SharedToolControls;
using LegendaryExplorerCore.Packages;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace LegendaryExplorer.UserControls.ExportLoaderControls
{
    /// <summary>
    /// Previews an AnimSequence export in 3D through the shared <see cref="AnimationPreviewPane"/>.
    /// The mesh choices are the SkeletalMeshes in the animation's own package plus the game's asset
    /// database's skeletal meshes, deduplicated; the pane's default picks the last used mesh, else an
    /// in-file mesh, else the game's default preview mesh.
    /// </summary>
    public sealed partial class AnimPreviewExportLoader : ExportLoaderControl
    {
        public AnimPreviewExportLoader() : base("Anim Preview")
        {
            DataContext = this;
            InitializeComponent();
        }

        #region Status overlay

        private Visibility _statusVisibility = Visibility.Collapsed;
        public Visibility StatusVisibility
        {
            get => _statusVisibility;
            set => SetProperty(ref _statusVisibility, value);
        }

        private string _statusText;
        public string StatusText
        {
            get => _statusText;
            set => SetProperty(ref _statusText, value);
        }

        private void ShowStatus(string text)
        {
            StatusText = text;
            StatusVisibility = Visibility.Visible;
        }

        #endregion

        public override bool CanParse(ExportEntry exportEntry) => exportEntry.ClassName == "AnimSequence";

        public override void LoadExport(ExportEntry exportEntry)
        {
            CurrentLoadedExport = exportEntry;
            StatusVisibility = Visibility.Collapsed;
            //stop previewing the previous animation while the new one's choices load
            Pane.Clear();
            _ = LoadPaneAsync(exportEntry);
        }

        private async Task LoadPaneAsync(ExportEntry anim)
        {
            try
            {
                AssetIndexLoad load = await AssetIndex.Load(anim.FileRef.Game);
                //the selection may have moved on while the database was loading
                if (CurrentLoadedExport != anim) return;

                var choices = new List<AnimationPreviewPane.PreviewMeshChoice>();
                AnimationPreviewPane.PreviewMeshChoice defaultChoice = null;
                //a mesh in this file also appears in the database's list; keep just the in-file entry
                var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (ExportEntry mesh in anim.FileRef.Exports.Where(x => x.ClassName == "SkeletalMesh"))
                {
                    var choice = new AnimationPreviewPane.PreviewMeshChoice
                    {
                        Label = mesh.ObjectName,
                        Details = "in this file",
                        Key = $"pkg:{mesh.InstancedFullPath}",
                        Resolve = () => mesh
                    };
                    choices.Add(choice);
                    defaultChoice ??= choice;
                    if (!string.IsNullOrEmpty(mesh.InstancedFullPath)) seenPaths.Add(mesh.InstancedFullPath);
                }
                if (load.Catalog is { } catalog)
                {
                    foreach (IndexedAsset asset in catalog.Assets(AssetKind.SkeletalMesh))
                    {
                        if (asset.InstancedFullPath is not null && !seenPaths.Add(asset.InstancedFullPath)) continue;
                        choices.Add(AnimationPreviewPane.ForDatabaseAsset(asset));
                    }
                }

                if (choices.Count == 0)
                {
                    ShowStatus($"No skeletal meshes are known to preview {anim.InstancedFullPath} with.");
                    return;
                }

                //the game's default preview mesh, when none from this file was available
                defaultChoice ??= choices.FirstOrDefault(c => string.Equals(c.Label, AnimationPreviewPane.DefaultMeshName(anim.FileRef.Game), StringComparison.OrdinalIgnoreCase));
                Pane.SetChoices(choices, defaultChoice);
                Pane.LoadAnimation(anim);
            }
            catch (Exception e)
            {
                if (CurrentLoadedExport == anim)
                {
                    ShowStatus($"Couldn't list preview meshes for {anim.InstancedFullPath}: {e.Message}");
                }
            }
        }

        public override void UnloadExport()
        {
            Pane.Clear();
            StatusVisibility = Visibility.Collapsed;
            CurrentLoadedExport = null;
        }

        public override void PopOut() =>
            new ExportLoaderHostedWindow(new AnimPreviewExportLoader(), CurrentLoadedExport).Show();

        public override void Dispose()
        {
            UnloadExport();
            Pane.Dispose();
        }
    }
}
