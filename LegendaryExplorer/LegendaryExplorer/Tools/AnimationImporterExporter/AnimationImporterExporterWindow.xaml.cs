using LegendaryExplorer.Dialogs;
using LegendaryExplorer.Misc;
using LegendaryExplorer.Misc.AppSettings;
using LegendaryExplorer.SharedUI;
using LegendaryExplorer.SharedUI.Bases;
using LegendaryExplorer.SharedUI.Interfaces;
using LegendaryExplorer.Tools.AssetDatabase;
using LegendaryExplorer.UserControls.SharedToolControls;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Misc;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Path = System.IO.Path;

namespace LegendaryExplorer.Tools.AnimationImporterExporter
{
    /// <summary>
    /// Interaction logic for AnimationImporterExporterWindow.xaml
    /// </summary>
    public partial class AnimationImporterExporterWindow : WPFBase, IRecents
    {
        public const string PSAFilter = "*.psa|*.psa";
        public const string BVHFilter = "*.bvh|*.bvh";

        public AnimationImporterExporterWindow() : base("Animation Importer/Exporter")
        {
            DataContext = this;
            LoadCommands();
            InitializeComponent();

            RecentsController.InitRecentControl(Toolname, Recents_MenuItem, fileName => LoadFile(fileName));
        }

        public AnimationImporterExporterWindow(ExportEntry exportToLoad) : this()
        {
            QueuePackageForLoad(exportToLoad.FileRef);
            ExportQueuedForFocusing = exportToLoad;
        }

        public AnimationImporterExporterWindow(string filePath, int uIndex = 0) : this()
        {
            FileQueuedForLoad = filePath;
            ExportQueuedForFocusing = null;
            UIndexQueuedForFocusing = uIndex;
        }

        #region Properties

        private ExportEntry _currentExport;
        public ExportEntry CurrentExport
        {
            get => _currentExport;
            set
            {
                SetProperty(ref _currentExport, value);
                if (value == null)
                {
                    BinaryInterpreterTab_BinaryInterpreter.UnloadExport();
                    InterpreterTab_Interpreter.UnloadExport();
                    AnimPreviewPane.Clear();
                }
                else
                {
                    BinaryInterpreterTab_BinaryInterpreter.LoadExport(CurrentExport);
                    InterpreterTab_Interpreter.LoadExport(CurrentExport);

                    // If it's an AnimSequence, load it into the preview
                    if (CurrentExport.ClassName == "AnimSequence")
                    {
                        AnimPreviewPane.LoadAnimation(CurrentExport);
                    }
                }
            }
        }

        private string FileQueuedForLoad;
        private ExportEntry ExportQueuedForFocusing;
        private readonly int UIndexQueuedForFocusing;

        public ObservableCollectionExtended<ExportEntry> AnimSequenceExports { get; } = new();

        private bool _showExperiments = App.IsDebug || Settings.PackageEditor_ShowExperiments;
        public bool ShowExperiments
        {
            get => _showExperiments;
            set
            {
                SetProperty(ref _showExperiments, value);
                Settings.PackageEditor_ShowExperiments = value;
            }
        }

        #endregion

        #region Commands

        public ICommand OpenFileCommand { get; set; }
        public ICommand SaveFileCommand { get; set; }
        public ICommand SaveAsCommand { get; set; }
        public ICommand ImportFromUDKCommand { get; set; }
        public ICommand ReplaceFromUDKCommand { get; set; }
        public ICommand ImportAnimationCommand { get; set; }
        public ICommand ReplaceAnimationCommand { get; set; }
        public ICommand ExportAnimSeqToBVHCommand { get; set; }
        public ICommand ImportFromBVHCommand { get; set; }
        public ICommand ReplaceFromBVHCommand { get; set; }
        public ICommand ExportAnimSeqCommand { get; set; }

        private void LoadCommands()
        {
            OpenFileCommand = new GenericCommand(OpenFile);
            SaveFileCommand = new GenericCommand(SaveFile, IsPackageLoaded);
            SaveAsCommand = new GenericCommand(SaveFileAs, IsPackageLoaded);

            ImportFromUDKCommand = new GenericCommand(ImportFromUDK, IsPackageLoaded);
            ReplaceFromUDKCommand = new GenericCommand(ReplaceFromUDK, IsAnimSequenceSelected);
            // Unified pipeline: the helper routes PSA/glTF by file type, like the mesh import/export.
            ImportAnimationCommand = new GenericCommand(() => AnimationImportExportHelper.ImportAnimationFromFile(this, null, Pcc, null), IsPackageLoaded);
            ReplaceAnimationCommand = new GenericCommand(() => AnimationImportExportHelper.ReplaceAnimationFromFile(this, null, Pcc, CurrentExport), () => IsAnimSequenceSelected() && ShowExperiments);
            ExportAnimSeqToBVHCommand = new GenericCommand(ExportAnimSeqToBVH, IsAnimSequenceSelected);
            ImportFromBVHCommand = new GenericCommand(ImportFromBVH, IsPackageLoaded);
            ReplaceFromBVHCommand = new GenericCommand(ReplaceFromBVH, IsAnimSequenceSelected);
            ExportAnimSeqCommand = new GenericCommand(ExportAnimSeq, IsAnimSequenceSelected);
        }

        #endregion

        #region Import/Export functionality

        private void ImportFromBVH()
        {
            var dlg = new OpenFileDialog
            {
                Filter = BVHFilter,
                CheckFileExists = true,
                Title = "Select BVH file",
                Multiselect = false,
            };
            if (dlg.ShowDialog(this) != true) return;

            string chosenCoord = InputComboBoxDialog.GetValue(this,
                "Select the coordinate system the BVH was exported with.",
                "Coordinate System",
                CoordSystemOptions.Select(o => o.Label),
                CoordSystemOptions[0].Label);
            if (chosenCoord.IsEmpty()) return;

            BVHCoordinateSystem cs = CoordSystemOptions.First(o => o.Label == chosenCoord).Value;

            AnimationCompressionFormat rotationCompressionFormat = AnimationCompressionFormat.ACF_Float96NoW;
            if (!AnimationImportExportHelper.TryGetRotationCompressionFormat(this, ref rotationCompressionFormat)) return;

            AnimSequence animSeq = BVH.ImportFromBVH(dlg.FileName, cs);
            string defaultName = Path.GetFileNameWithoutExtension(dlg.FileName);
            animSeq.Name = NameReference.FromInstancedString(defaultName);

            var pkg = ExportCreator.CreatePackageExport(Pcc, NameReference.FromInstancedString(defaultName));
            var bioAnimSetData = ExportCreator.CreateExport(Pcc, "BioAnimSetData", "BioAnimSetData", pkg);
            bioAnimSetData.WriteProperty(new ArrayProperty<NameProperty>(
                animSeq.Bones.Select(b => new NameProperty(NameReference.FromInstancedString(b.Trim().Replace(' ', '-')))),
                "TrackBoneNames"));

            var seqExp = ExportCreator.CreateExport(Pcc, NameReference.FromInstancedString(defaultName), "AnimSequence", pkg);
            var props = seqExp.GetProperties();
            animSeq.UpdateProps(props, Pcc.Game, rotationCompressionFormat, forceUpdate: true);
            props.AddOrReplaceProp(new ObjectProperty(bioAnimSetData, "m_pBioAnimSetData"));
            seqExp.WriteProperties(props);
            seqExp.WriteBinary(animSeq);

            MessageBox.Show("Done!", "BVH Import", MessageBoxButton.OK);
        }

        private void ReplaceFromBVH()
        {
            var dlg = new OpenFileDialog
            {
                Filter = BVHFilter,
                CheckFileExists = true,
                Title = "Select BVH file",
                Multiselect = false,
            };
            if (dlg.ShowDialog(this) != true) return;

            string chosenCoord = InputComboBoxDialog.GetValue(this,
                "Select the coordinate system the BVH was exported with.",
                "Coordinate System",
                CoordSystemOptions.Select(o => o.Label),
                CoordSystemOptions[0].Label);
            if (chosenCoord.IsEmpty()) return;

            BVHCoordinateSystem cs = CoordSystemOptions.First(o => o.Label == chosenCoord).Value;

            AnimSequence bvhSeq = BVH.ImportFromBVH(dlg.FileName, cs);

            var props = CurrentExport.GetProperties();

            if (props.GetProp<ObjectProperty>("m_pBioAnimSetData") is { Value: > 0 } bioAnimSetProp
                && Pcc.TryGetUExport(bioAnimSetProp.Value, out ExportEntry bioAnimSet)
                && bioAnimSet.GetProperty<ArrayProperty<NameProperty>>("TrackBoneNames") is { } trackNames)
            {
                List<string> existingBones = trackNames.Select(np => np.Value.Instanced).ToList();

                if (existingBones.Except(bvhSeq.Bones, StringComparer.OrdinalIgnoreCase).ToList() is { Count: > 0 } missingBones)
                {
                    MessageBox.Show($"This BVH is missing these bones:\n{string.Join(", ", missingBones)}",
                        "", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                var bvhNameToTrack = new Dictionary<string, AnimTrack>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < bvhSeq.Bones.Count; i++)
                    bvhNameToTrack[bvhSeq.Bones[i]] = bvhSeq.RawAnimationData[i];

                bvhSeq.RawAnimationData = existingBones.Select(b => bvhNameToTrack[b]).ToList();
                bvhSeq.Bones = existingBones.Clone();
            }

            if (props.GetProp<EnumProperty>("RotationCompressionFormat") is not { } compressionEnum
                || !Enum.TryParse(compressionEnum.Value, out AnimationCompressionFormat rotationCompressionFormat))
            {
                rotationCompressionFormat = AnimationCompressionFormat.ACF_Float96NoW;
            }

            if (!AnimationImportExportHelper.TryGetRotationCompressionFormat(this, ref rotationCompressionFormat)) return;

            var originalSeqName = props.GetProp<NameProperty>("SequenceName");
            bvhSeq.UpdateProps(props, CurrentExport.Game, rotationCompressionFormat, forceUpdate: true);
            if (originalSeqName != null)
                props.AddOrReplaceProp(originalSeqName);
            CurrentExport.WriteProperties(props);
            CurrentExport.WriteBinary(bvhSeq);
            MessageBox.Show("Done!", "Replace from BVH", MessageBoxButton.OK);
        }

        private static readonly (string Label, BVHCoordinateSystem Value)[] CoordSystemOptions =
        [
            ("Y-up, Right-handed (Blender default)", BVHCoordinateSystem.YUpRightHanded),
            ("Y-up, Left-handed",                    BVHCoordinateSystem.YUpLeftHanded),
            ("Z-up, Right-handed",                   BVHCoordinateSystem.ZUpRightHanded),
            ("Z-up, Left-handed (UE3 native)",        BVHCoordinateSystem.ZUpLeftHanded),
        ];

        private async void ExportAnimSeqToBVH()
        {
            if (ObjectBinary.From(CurrentExport) is not AnimSequence animSequence)
                return;

            MeshBone[] refSkeleton = await AnimationImportExportHelper.TryGetRefSkeletonFromDB(this, Pcc.Game);
            if (refSkeleton is null)
                return;

            string chosenCoord = InputComboBoxDialog.GetValue(this,
                "Select the coordinate system for the BVH export.",
                "Coordinate System",
                CoordSystemOptions.Select(o => o.Label),
                CoordSystemOptions[0].Label);
            if (chosenCoord.IsEmpty())
                return;

            BVHCoordinateSystem coordinateSystem = CoordSystemOptions.First(o => o.Label == chosenCoord).Value;

            string sequenceName = CurrentExport.GetProperty<NameProperty>("SequenceName")?.Value.Instanced ?? CurrentExport.ObjectName.Instanced;
            var dlg = new SaveFileDialog
            {
                Filter = BVHFilter,
                FileName = $"{sequenceName}.bvh",
                AddExtension = true,
            };
            if (dlg.ShowDialog(this) == true)
            {
                BVH.ExportToBVH(animSequence, dlg.FileName, refSkeleton, coordinateSystem);
                MessageBox.Show("Done!", "BVH Export", MessageBoxButton.OK);
            }
        }

        private void ExportAnimSeq()
        {
            AnimationImportExportHelper.ExportAnimationToFile(this, null, Pcc, CurrentExport);
        }
        private void ReplaceFromUDK()
        {
            if (CurrentExport.ClassName == "AnimSequence")
            {
                var dlg = new OpenFileDialog
                {
                    Filter = GameFileFilters.UDKFileFilter,
                    CheckFileExists = true,
                    Title = "Select UDK file",
                    Multiselect = false,
                    CustomPlaces = AppDirectories.GameCustomPlaces
                };
                if (dlg.ShowDialog(this) == true)
                {
                    using var upk = MEPackageHandler.OpenUDKPackage(dlg.FileName);
                    var animSets = upk.Exports.Where(exp => exp.ClassName == "AnimSet").ToList();
                    if (animSets.IsEmpty())
                    {
                        MessageBox.Show("This file contains no AnimSets!", "", MessageBoxButton.OK, MessageBoxImage.Error);
                        return;
                    }

                    var curSeq = CurrentExport.GetBinaryData<AnimSequence>();
                    animSets = animSets.Where(set => set.GetProperty<ArrayProperty<NameProperty>>("TrackBoneNames").Select(np => np.Value.Instanced).SequenceEqual(curSeq.Bones)).ToList();
                    if (animSets.IsEmpty())
                    {
                        MessageBox.Show("This file contains no compatible Animations! TrackBoneNames must be identical to replace this animation.",
                                        "", MessageBoxButton.OK, MessageBoxImage.Error);
                        return;
                    }

                    var selectedExport = EntrySelector.GetEntry<ExportEntry>(this, upk, "Select an AnimSequence", entry => entry.ClassName == "AnimSequence" && animSets.Contains(entry.Parent));
                    if (selectedExport is null)
                    {
                        return;
                    }
                    var props = CurrentExport.GetProperties();
                    if (props.GetProp<EnumProperty>("RotationCompressionFormat") is not EnumProperty compressionFormatEnum ||
                        !Enum.TryParse(compressionFormatEnum.Value, out AnimationCompressionFormat rotationCompressionFormat))
                    {
                        rotationCompressionFormat = AnimationCompressionFormat.ACF_Float96NoW;
                    }

                    if (!AnimationImportExportHelper.TryGetRotationCompressionFormat(this, ref rotationCompressionFormat))
                    {
                        return;
                    }

                    var selectedAnimSequence = selectedExport.GetBinaryData<AnimSequence>();

                    var originalSeqName = props.GetProp<NameProperty>("SequenceName");
                    selectedAnimSequence.UpdateProps(props, CurrentExport.Game, rotationCompressionFormat);
                    if (originalSeqName != null)
                    {
                        props.AddOrReplaceProp(originalSeqName);
                    }
                    CurrentExport.WriteProperties(props);
                    CurrentExport.WriteBinary(selectedAnimSequence);
                    MessageBox.Show("Done!", "Replace From UDK", MessageBoxButton.OK);
                }
            }
        }

        private void ImportFromUDK()
        {
            var dlg = new OpenFileDialog
            {
                Filter = GameFileFilters.UDKFileFilter,
                CheckFileExists = true,
                Title = "Select UDK file",
                Multiselect = false,
                CustomPlaces = AppDirectories.GameCustomPlaces
            };
            if (dlg.ShowDialog(this) == true)
            {
                using var upk = MEPackageHandler.OpenUDKPackage(dlg.FileName);
                var animSets = upk.Exports.Where(exp => exp.ClassName == "AnimSet").ToList();
                if (animSets.IsEmpty())
                {
                    MessageBox.Show("This file contains no AnimSets!", "", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                var selectedExport = EntrySelector.GetEntry<ExportEntry>(this, upk, "Select an AnimSequence, or an Animset",
                                                                                 entry => animSets.Contains(entry) || entry.ClassName == "AnimSequence" && animSets.Contains(entry.Parent));

                var selectedAnimSequences = new List<AnimSequence>();
                ExportEntry animSet;
                switch (selectedExport?.ClassName)
                {
                    case "AnimSequence":
                        selectedAnimSequences.Add(selectedExport.GetBinaryData<AnimSequence>());
                        animSet = (ExportEntry)selectedExport.Parent;
                        break;
                    case "AnimSet":
                    {
                        animSet = selectedExport;
                        var sequences = animSet.GetProperty<ArrayProperty<ObjectProperty>>("Sequences");
                        if (sequences is null || sequences.IsEmpty())
                        {
                            MessageBox.Show("This AnimSets has no AnimSeqeunces!", "", MessageBoxButton.OK, MessageBoxImage.Error);
                            return;
                        }
                        selectedAnimSequences.AddRange(sequences.Select(op => upk.GetUExport(op.Value).GetBinaryData<AnimSequence>()));
                        break;
                    }
                    default:
                        return;
                }

                var rotationCompressionFormat = AnimationCompressionFormat.ACF_Float96NoW;
                if (!AnimationImportExportHelper.TryGetRotationCompressionFormat(this, ref rotationCompressionFormat))
                {
                    return;
                }

                var pkg = ExportCreator.CreatePackageExport(Pcc, animSet.ObjectName);

                var bioAnimSetData = ExportCreator.CreateExport(Pcc, animSet.ObjectName, "BioAnimSetData", pkg);
                bioAnimSetData.WriteProperty(animSet.GetProperty<ArrayProperty<NameProperty>>("TrackBoneNames"));

                foreach (AnimSequence seq in selectedAnimSequences)
                {
                    var seqExp = ExportCreator.CreateExport(Pcc, NameReference.FromInstancedString(seq.Name), "AnimSequence", pkg);
                    var props = seqExp.GetProperties();
                    seq.UpdateProps(props, Pcc.Game, rotationCompressionFormat);
                    props.AddOrReplaceProp(new ObjectProperty(bioAnimSetData, "m_pBioAnimSetData"));
                    seqExp.WriteProperties(props);
                    seqExp.WriteBinary(seq);
                }
                MessageBox.Show("Done!", "Import From UDK", MessageBoxButton.OK);
            }
        }

        #endregion

        #region Helpers

        private bool IsAnimSequenceSelected() => CurrentExport?.ClassName == "AnimSequence";

        private bool IsPackageLoaded() => Pcc != null;

        #endregion

        #region File operations

        private async void SaveFile()
        {
            await Pcc.SaveAsync();
        }

        private async void SaveFileAs()
        {
            string fileFilter;
            switch (Pcc.Game)
            {
                case MEGame.ME1:
                    fileFilter = GameFileFilters.ME1SaveFileFilter;
                    break;
                case MEGame.ME2:
                case MEGame.ME3:
                    fileFilter = GameFileFilters.ME3ME2SaveFileFilter;
                    break;
                case MEGame.LE1:
                case MEGame.LE2:
                case MEGame.LE3:
                    fileFilter = GameFileFilters.LESaveFileFilter;
                    break;
                default:
                    string extension = Path.GetExtension(Pcc.FilePath);
                    fileFilter = $"*{extension}|*{extension}";
                    break;
            }
            var d = new SaveFileDialog { Filter = fileFilter };
            if (d.ShowDialog() == true)
            {
                await Pcc.SaveAsync(d.FileName);
                MessageBox.Show("Done");
            }
        }

        private void OpenFile()
        {
            var d = AppDirectories.GetOpenPackageDialog();
            if (d.ShowDialog() == true)
            {
#if !DEBUG
                try
                {
#endif
                LoadFile(d.FileName);
#if !DEBUG
                }
                catch (Exception ex)
                {
                    MessageBox.Show("Unable to open file:\n" + ex.Message);
                }
#endif
            }
        }

        public void LoadFile(string s, int goToIndex = 0) => Load(s, null, goToIndex);

        /// <summary>Opens <paramref name="package"/>, which another tool has open</summary>
        public void LoadPackage(IMEPackage package, int goToIndex = 0) => Load(package.FilePath, package, goToIndex);

        private void Load(string s, IMEPackage package, int goToIndex)
        {
            try
            {
                StatusBar_LeftMostText.Text = package is null ? $"Loading {Path.GetFileName(s)} ({FileSize.FormatSize(new FileInfo(s).Length)})" : $"Loading {Path.GetFileName(s)}";
                Dispatcher.Invoke(new Action(() => { }), DispatcherPriority.ContextIdle, null);
                LoadMEPackage(s, package);

                AnimSequenceExports.ReplaceAll(Pcc.Exports.Where(exp => exp.ClassName == "AnimSequence"));
                _ = LoadPreviewMeshChoicesAsync(Pcc);

                StatusBar_LeftMostText.Text = Path.GetFileName(s);
                Title = $"Animation Importer/Exporter - {s}";

                RecentsController.AddRecent(s, false, Pcc?.Game);
                RecentsController.SaveRecentList(true);
                if (goToIndex != 0)
                {
                    CurrentExport = AnimSequenceExports.FirstOrDefault(x => x.UIndex == goToIndex);
                    ExportQueuedForFocusing = CurrentExport;
                }
            }
            catch (Exception e)
            {
                StatusBar_LeftMostText.Text = "Failed to load " + Path.GetFileName(s);
                MessageBox.Show($"Error loading {Path.GetFileName(s)}:\n{e.Message}");
            }
        }

        /// <summary>Fills the preview pane's mesh picker: this package's skeletal meshes plus the game's
        /// asset database entries, deduplicated. The pane remembers the last-used mesh across packages.</summary>
        private async Task LoadPreviewMeshChoicesAsync(IMEPackage package)
        {
            try
            {
                AssetIndexLoad load = await AssetIndex.Load(package.Game);
                //a newer package may have been opened while the database was loading
                if (Pcc != package) return;

                var choices = new List<AnimationPreviewPane.PreviewMeshChoice>();
                AnimationPreviewPane.PreviewMeshChoice defaultChoice = null;
                //a mesh in this package also appears in the database's list; keep just the in-package entry
                var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (ExportEntry mesh in package.Exports.Where(x => x.ClassName == "SkeletalMesh"))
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
                    AnimPreviewPane.ShowStatus("No skeletal meshes are known to preview this package's animations with.");
                    return;
                }
                AnimPreviewPane.SetChoices(choices, defaultChoice);
                //the selection may have landed while the database was loading
                if (CurrentExport?.ClassName == "AnimSequence") AnimPreviewPane.LoadAnimation(CurrentExport);
            }
            catch (Exception e)
            {
                if (Pcc == package) AnimPreviewPane.ShowStatus($"Couldn't list preview meshes: {e.Message}");
            }
        }

        #endregion

        public override void HandleUpdate(List<PackageUpdate> updates)
        {
            if (CurrentExport != null && updates.Any(update => update.Change == PackageChange.ExportData && update.Index == CurrentExport.UIndex) && CurrentExport.ClassName == "AnimSequence")
            {
                CurrentExport = CurrentExport;//trigger propertyset stuff
            }

            List<PackageUpdate> exportUpdates = updates.Where(upd => upd.Change.HasFlag(PackageChange.Export)).ToList();
            bool shouldUpdateList = false;
            foreach (ExportEntry animSequenceExport in AnimSequenceExports)
            {
                if (exportUpdates.Any(upd => upd.Index == animSequenceExport.UIndex))
                {
                    shouldUpdateList = true;
                    break;
                }
            }

            if (!shouldUpdateList)
            {
                foreach (PackageUpdate update in exportUpdates)
                {
                    if (Pcc.GetEntry(update.Index) is IEntry {ClassName: "AnimSequence"})
                    {
                        shouldUpdateList = true;
                        break;
                    }
                }
            }

            if (shouldUpdateList)
            {
                AnimSequenceExports.ReplaceAll(Pcc.Exports.Where(exp => exp.ClassName == "AnimSequence"));
            }
        }

        private void AnimationImporter_OnLoaded(object sender, RoutedEventArgs e)
        {
            if (HasQueuedPackage || !string.IsNullOrEmpty(FileQueuedForLoad))
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    //Wait for all children to finish loading
                    if (HasQueuedPackage)
                    {
                        LoadQueuedPackage(package => LoadPackage(package));
                    }
                    else
                    {
                        LoadFile(FileQueuedForLoad);
                        FileQueuedForLoad = null;
                    }

                    if (ExportQueuedForFocusing is null && Pcc.IsUExport(UIndexQueuedForFocusing))
                    {
                        ExportQueuedForFocusing = Pcc.GetUExport(UIndexQueuedForFocusing);
                    }

                    if (AnimSequenceExports.Contains(ExportQueuedForFocusing))
                    {
                        CurrentExport = ExportQueuedForFocusing;
                    }
                    ExportQueuedForFocusing = null;

                    Activate();
                }));
            }
        }

        private void Window_DragOver(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                // Note that you can have more than one file.
                var files = (string[])e.Data.GetData(DataFormats.FileDrop);
                string ext = Path.GetExtension(files[0]).ToLower();
                if (ext != ".upk" && ext != ".pcc" && ext != ".sfm")
                {
                    e.Effects = DragDropEffects.None;
                    e.Handled = true;
                }
            }
            else
            {
                e.Effects = DragDropEffects.None;
                e.Handled = true;
            }
        }

        private void Window_Drop(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                // Note that you can have more than one file.
                var files = (string[])e.Data.GetData(DataFormats.FileDrop);
                string ext = Path.GetExtension(files[0]).ToLower();
                if (ext == ".upk" || ext == ".pcc" || ext == ".sfm")
                {
                    LoadFile(files[0]);
                }
            }
        }
        private void OpenInPackageEditor_Clicked(object sender, RoutedEventArgs e)
        {
            if (AnimExportsListBox.SelectedItem is ExportEntry export)
            {
                var p = new PackageEditor.PackageEditorWindow();
                p.Show();
                p.LoadFile(export.FileRef.FilePath, export.UIndex);
                p.Activate(); //bring to front
            }
        }

        public void PropogateRecentsChange(string propogationSource, IEnumerable<RecentsControl.RecentItem> newRecents)
        {
            RecentsController.PropogateRecentsChange(false, newRecents);
        }

        public string Toolname => "AnimationImporterExporter";

        private void AnimationImporter_OnClosing(object sender, CancelEventArgs e)
        {
            if (e.Cancel)
                return;

            AnimPreviewPane?.Dispose();
            InterpreterTab_Interpreter?.Dispose();
            BinaryInterpreterTab_BinaryInterpreter?.Dispose();
            RecentsController?.Dispose();
        }
    }
}
