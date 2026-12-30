using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Dataflow;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using LegendaryExplorer.Misc;
using LegendaryExplorer.Misc.AppSettings;
using LegendaryExplorer.SharedUI;
using LegendaryExplorer.SharedUI.Bases;
using LegendaryExplorerCore.GameFilesystem;
using LegendaryExplorerCore.Gammtek.Extensions.Collections.Generic;
using Microsoft.Win32;
using AnimSequence = LegendaryExplorerCore.Unreal.BinaryConverters.AnimSequence;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Misc;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.TLK;
using Microsoft.WindowsAPICodePack.Taskbar;
using BinaryPack;
using LegendaryExplorer.GameInterop;
using LegendaryExplorer.SharedUI.Controls;
using LegendaryExplorer.UserControls.SharedToolControls;
using LegendaryExplorer.Tools.AssetDatabase.Filters;
using LegendaryExplorer.Tools.AssetViewer;
using LegendaryExplorer.Tools.LiveLevelEditor;
using LegendaryExplorer.Tools.PlotDatabase;
using LegendaryExplorerCore.Memory;
using LegendaryExplorerCore.PlotDatabase;
using TerraFX.Interop.Windows;

namespace LegendaryExplorer.Tools.AssetDatabase
{
    /// <summary>
    /// Interaction logic for AssetDB
    /// </summary>
    public partial class AssetDatabaseWindow : TrackingNotifyPropertyChangedWindowBase
    {
        #region Declarations
        // v9: Textures now use .IsTexture() to get more texture class types. Add MaterialInstances to Materials.
        // v10: Meshes, materials and particle systems record their instanced full path, and materials their class and parent's path, for the Level Editor's asset pickers.
        // v11 Texture picks require full paths and class names.
        // v12: Materials record whether they're inside an RvrEffectsMaterialUser, which the asset pickers leave out.
        // v13: FaceFXAssets are recorded, for the FaceFX editor's animation preview picker.
        // v14: Conversation lines record every conversation export they're in. Add WwiseBanks, and FaceFXAssets' bone and line counts.
        public const string dbCurrentBuild = "14"; //If changes are made that invalidate old databases edit this.

        private int previousView { get; set; }
        private int _currentView;
        public int currentView
        {
            get => _currentView;
            set
            {
                previousView = _currentView;
                SetProperty(ref _currentView, value);
            }
        }

        private bool _isBusy;
        public bool IsBusy
        {
            get => _isBusy;
            set => SetProperty(ref _isBusy, value);
        }
        private string _busyText;
        public string BusyText
        {
            get => _busyText;
            set => SetProperty(ref _busyText, value);
        }
        private string _busyHeader;
        public string BusyHeader
        {
            get => _busyHeader;
            set => SetProperty(ref _busyHeader, value);
        }
        private bool _BusyBarInd;
        public bool BusyBarInd
        {
            get => _BusyBarInd;
            set => SetProperty(ref _BusyBarInd, value);
        }
        public MEGame currentGame;
        public MEGame CurrentGame
        {
            get => currentGame;
            set => SetProperty(ref currentGame, value);
        }

        private MELocalization _localization = MELocalization.INT;
        public MELocalization Localization
        {
            get => _localization;
            set => SetProperty(ref _localization, value);
        }

        public ObservableCollectionExtended<MELocalization> AvailableLocalizations { get; set; } = new()
        {
            MELocalization.INT,
            MELocalization.DEU,
            MELocalization.FRA,
            MELocalization.ITA,
            MELocalization.POL,
            MELocalization.RUS
        };

        private string CurrentDBPath { get; set; }
        public AssetDB CurrentDataBase { get; } = new();

        public FileListSpecification FileListFilter { get; } = new();
        public AssetFilters AssetFilters { get; private set; }

        public ObservableCollectionExtended<FileDirPair> FileListExtended { get; } = new();

        private ClassRecord _selectedClass;
        public ClassRecord SelectedClass
        {
            get => _selectedClass;
            set
            {
                if (SetProperty(ref _selectedClass, value))
                {
                    UpdateSelectedClassUsages();
                }
            }
        }

        private ICollection<ClassUsage> _selectedClassUsages;
        public ICollection<ClassUsage> SelectedClassUsages
        {
            get => _selectedClassUsages;
            set => SetProperty(ref _selectedClassUsages, value);
        }

        private bool _showAllClassUsages;
        public bool ShowAllClassUsages
        {
            get => _showAllClassUsages;
            set
            {
                if (SetProperty(ref _showAllClassUsages, value))
                {
                    UpdateSelectedClassUsages();
                }
            }
        }

        public ObservableCollectionExtended<PlotUsage> SelectedPlotUsages { get; set; } = new();

        public record FileDirPair(string FileName, string Directory, int Mount);

        private ConcurrentAssetDB GeneratedDB = new();

        /// <summary>
        /// All items in the queue
        /// </summary>
        private List<SingleFileScanner> AllDumpingItems;

        private static BackgroundWorker dbworker = new();

        private ActionBlock<SingleFileScanner> ProcessingQueue;
        /// <summary>
        /// Cancelation of dumping
        /// </summary>
        private bool DumpCanceled;

        /// <summary>
        /// used to switch queue countdown on
        /// </summary>
        public bool isProcessing;
        private CancellationTokenSource cancelloading;
        private string _currentOverallOperationText;
        public string CurrentOverallOperationText
        {
            get => _currentOverallOperationText;
            set => SetProperty(ref _currentOverallOperationText, value);
        }
        private int _overallProgressValue;
        public int OverallProgressValue
        {
            get => _overallProgressValue;
            set
            {
                if (SetProperty(ref _overallProgressValue, value) && OverallProgressMaximum > 0)
                {
                    TaskbarHelper.SetProgressState(TaskbarProgressBarState.NoProgress);
                    TaskbarHelper.SetProgress(value, OverallProgressMaximum);
                }
            }
        }

        private int _overallProgressMaximum;
        public int OverallProgressMaximum
        {
            get => _overallProgressMaximum;
            set => SetProperty(ref _overallProgressMaximum, value);
        }
        private IMEPackage meshPcc;
        private IMEPackage textPcc;
        private IMEPackage audioPcc;
        private int audioFileKey;
        private IMEPackage animPcc;
        private GridViewColumnHeader _lastHeaderClicked = null;
        private ListSortDirection _lastDirection = ListSortDirection.Ascending;

        private BlockingCollection<ConvoLine> _linequeue = [];
        private Conversation _selectedLineConversation;
        public Conversation SelectedLineConversation
        {
            get => _selectedLineConversation;
            set => SetProperty(ref _selectedLineConversation, value);
        }
        private List<ConvoLineUsage> _selectedLineUsages;
        public List<ConvoLineUsage> SelectedLineUsages
        {
            get => _selectedLineUsages;
            set => SetProperty(ref _selectedLineUsages, value);
        }
        public ObservableCollectionExtended<string> SpeakerList { get; } = new();
        private bool _isGettingTLKs;
        public bool IsGettingTLKs
        {
            get => _isGettingTLKs;
            set => SetProperty(ref _isGettingTLKs, value);
        }
        public const string CustomListDesc = "Custom File Lists allow the database to be filtered so only assets that are in certain files or groups of files are shown. Lists can be saved/reloaded.";
        public ICommand GenerateDBCommand { get; set; }
        public ICommand SaveDBCommand { get; set; }
        public ICommand SwitchMECommand { get; set; }
        public ICommand CancelDumpCommand { get; set; }
        public ICommand OpenSourcePkgCommand { get; set; }
        public ICommand GoToSuperclassCommand { get; set; }
        public ICommand OpenUsagePkgCommand { get; set; }
        public ICommand OpenInAnimViewerCommand { get; set; }
        public ICommand ExportToPSACommand { get; set; }
        public ICommand OpenInAnimationImporterCommand { get; set; }
        public ICommand OpenInLevelEditorCommand { get; set; }
        public ICommand SetFilterCommand { get; set; }
        public ICommand SetCRCCommand { get; set; }
        public ICommand FilterFilesCommand { get; set; }
        public ICommand LoadFileListCommand { get; set; }
        public ICommand SaveFileListCommand { get; set; }
        public ICommand EditFileListCommand { get; set; }
        public ICommand CopyToClipboardCommand { get; set; }
        public ICommand OpenInWindowsExplorerCommand { get; set; }
        public ICommand OpenInPlotDBCommand { get; set; }
        public ICommand OpenPEDefinitionCommand { get; set; }
        public ICommand ChangeLocalizationCommand { get; set; }

        private bool CanCancelDump(object obj)
        {
            return ProcessingQueue != null && ProcessingQueue.Completion.Status == TaskStatus.WaitingForActivation && !DumpCanceled;
        }

        private bool IsClassSelected(object obj)
        {
            return lstbx_Classes.SelectedIndex >= 0 && currentView == 1;
        }

        private bool IsUsageSelected(object obj)
        {
            return (lstbx_Usages.SelectedIndex >= 0 && currentView == 1)
                || (materialsUsagesPanel.SelectedIndex >= 0 && currentView == 2)
                || (meshesUsagesPanel.SelectedIndex >= 0 && currentView == 3)
                || (texturesUsagesPanel.SelectedIndex >= 0 && currentView == 4)
                || (animationsUsagesPanel.SelectedIndex >= 0 && currentView == 5)
                || (vfxUsagesPanel.SelectedIndex >= 0 && currentView == 6)
                || (guiUsagesPanel.SelectedIndex >= 0 && currentView == 7)
                || (currentView == 8 && linesUsagesPanel.SelectedIndex >= 0)
                || (currentView == 9 && lstbx_PlotUsages.SelectedIndex >= 0)
                || (currentView == 10 && faceFXUsagesPanel.SelectedIndex >= 0)
                || (currentView == 11 && wwiseBanksUsagesPanel.SelectedIndex >= 0)
                || (currentView == 0 && lstbx_Files.SelectedItems.OfType<FileDirPair>().Any(IsNotCND));
        }

        private bool CanOpenInLevelEditor() =>
            CurrentGame.IsLEGame() && currentView == 0 && lstbx_Files.SelectedItems.OfType<FileDirPair>().Any(IsNotCND);

        private bool IsNotCND(object obj)
        {
            if (obj != null && obj is FileDirPair fdp)
            {
                return !fdp.FileName.EndsWith(".cnd", StringComparison.OrdinalIgnoreCase);
            }
            return true;
        }

        private bool CanSetFilter(object obj)
        {
            if (obj is "") // This makes the LODGroups submenu work.
            {
                return true;
            }
            // If we did a better job of MVVM we wouldn't need to do this much reflection, but I just want it to work
            // IE we could put the command on the AssetFilter or on the AssetSpecification
            var tabIndex = obj switch
            {
                IAssetSpecification<ClassRecord> => 1,
                IAssetSpecification<MaterialRecord> => 2,
                IAssetSpecification<MeshRecord> => 3,
                IAssetSpecification<TextureRecord> => 4,
                IAssetSpecification<AnimationRecord> => 5,
                IAssetSpecification<ParticleSysRecord> => 6,
                _ => -1
            };
            return currentView == tabIndex;
        }

        private bool CanUseAnimViewer(object obj)
        {
            return currentView == 5 && CurrentGame == MEGame.ME3 && lstbx_Anims.SelectedIndex >= 0 && !((lstbx_Anims.SelectedItem as AnimationRecord)?.IsAmbPerf ?? true);
        }

        private bool IsAnimSequenceSelected() => currentView == 5 && lstbx_Anims.SelectedIndex >= 0 && !((lstbx_Anims.SelectedItem as AnimationRecord)?.IsAmbPerf ?? true);

        private bool IsPlotElementSelected() => GetSelectedPlotRecord() != null;

        #endregion

        #region Startup/Exit

        public AssetDatabaseWindow() : base("Asset Database", true)
        {
            LoadCommands();
            AssetFilters = new AssetFilters(FileListFilter);

            //Get default db / game
            CurrentDBPath = Settings.AssetDBPath;
            Enum.TryParse(Settings.AssetDBGame, out MEGame game);
            CurrentGame = game;

            InitializeComponent();
        }

        //the game to open on, in place of the last one used
        private readonly MEGame? openOnGame;

        /// <summary>Opens on <paramref name="game"/>'s database, or on its lack of one</summary>
        public AssetDatabaseWindow(MEGame game) : this()
        {
            openOnGame = game;
        }

        private void LoadCommands()
        {
            GenerateDBCommand = new GenericCommand(GenerateDatabase);
            SaveDBCommand = new GenericCommand(SaveDatabase);
            SetFilterCommand = new RelayCommand(SetFilters, CanSetFilter);
            SwitchMECommand = new RelayCommand(SwitchGame);
            CancelDumpCommand = new RelayCommand(CancelDump, CanCancelDump);
            OpenSourcePkgCommand = new RelayCommand(OpenSourcePkg, IsClassSelected);
            GoToSuperclassCommand = new RelayCommand(GoToSuperClass, IsClassSelected);
            OpenUsagePkgCommand = new RelayCommand(OpenUsagePkg, IsUsageSelected);
            SetCRCCommand = new RelayCommand(SetCRCScan);
            OpenInAnimViewerCommand = new RelayCommand(OpenInAnimViewer, CanUseAnimViewer);
            ExportToPSACommand = new GenericCommand(ExportToPSA, IsAnimSequenceSelected);
            OpenInAnimationImporterCommand = new GenericCommand(OpenInAnimationImporter, IsAnimSequenceSelected);
            OpenInLevelEditorCommand = new GenericCommand(OpenInLevelEditor, CanOpenInLevelEditor);
            FilterFilesCommand = new RelayCommand(SetFilters);
            LoadFileListCommand = new GenericCommand(LoadCustomFileList);
            SaveFileListCommand = new GenericCommand(SaveCustomFileList);
            EditFileListCommand = new RelayCommand(EditCustomFileList);
            CopyToClipboardCommand = new RelayCommand(CopyStringToClipboard);
            OpenInWindowsExplorerCommand = new RelayCommand(OpenFileInWindowsExplorer, IsUsageSelected);
            OpenInPlotDBCommand = new GenericCommand(OpenInPlotDB, IsPlotElementSelected);
            OpenPEDefinitionCommand = new GenericCommand(OpenPEDefinitionInToolset, IsPlotElementSelected);
            ChangeLocalizationCommand = new RelayCommand((e) => { Localization = (MELocalization)e; });
        }

        private void AssetDB_Loaded(object sender, RoutedEventArgs e)
        {
            CurrentOverallOperationText = "Starting Up";
            BusyHeader = "Loading database";
            BusyText = "Please wait...";
            IsBusy = true;
            BusyBarInd = true;

            if (openOnGame is { } requestedGame)
            {
                SwitchGame(requestedGame.ToString());
            }
            else if (CurrentDBPath != null && CurrentDBPath.EndsWith("zip") && File.Exists(CurrentDBPath) && CurrentGame != MEGame.Unknown && CurrentGame != MEGame.UDK)
            {
                SwitchGame(CurrentGame.ToString());
            }
            else
            {
                CurrentDBPath = null;
                var gameDbToLoad = "ME3";
                if (Enum.TryParse<MEGame>(Settings.AssetDB_DefaultGame, out var game))
                {
                    gameDbToLoad = game.ToString();
                }
                SwitchGame(gameDbToLoad);
            }
            Activate();
        }

        private void AssetDB_Closing(object sender, CancelEventArgs e)
        {
            if (e.Cancel)
                return;

            Settings.AssetDBPath = CurrentDBPath;
            Settings.AssetDBGame = CurrentGame.ToString();

            MeshRendererTab_MeshRenderer?.Dispose();
            SoundpanelWPF_ADB?.Dispose();
            BIKExternalExportLoaderTab_BIKExternalExportLoader?.Dispose();
            EmbeddedTextureViewerTab_EmbeddedTextureViewer?.Dispose();
            MaterialEditorExportLoader_Control?.Dispose();
            AnimPreviewPane?.Dispose();

            audioPcc?.Dispose();
            meshPcc?.Dispose();
            textPcc?.Dispose();
            animPcc?.Dispose();

            audioPcc = null;
            meshPcc = null;
            textPcc = null;
            animPcc = null;

            dbworker.DoWork -= GetLineStrings;
            dbworker.RunWorkerCompleted -= dbworker_LineWorkCompleted;

            ClearDataBase();
        }

        #endregion

        #region Database I/O

        /// <summary>
        /// Load the database or a particular database table.
        /// </summary>
        /// <param name="currentDbPath"></param>
        /// <param name="game"></param>
        /// <param name="database"></param>
        /// <param name="cancelloadingToken"></param>
        /// <param name="dbTable">Table parameter returns a database with only that table in it. Master = all.</param>
        /// <returns></returns>
        public static async Task LoadDatabase(string currentDbPath, MEGame game, AssetDB database, CancellationToken cancelloadingToken)
        {
            var build = dbCurrentBuild.Trim(' ', '*', '.');
            //Async load
            AssetDB pdb = await ParseDBAsync(game, currentDbPath, build, cancelloadingToken);
            if (pdb is null)
            {
                return;
            }
            database.Game = pdb.Game;
            database.GenerationDate = pdb.GenerationDate;
            database.DatabaseVersion = pdb.DatabaseVersion;
            database.Localization = pdb.Localization;
            database.FileList.AddRange(pdb.FileList);
            database.ContentDir.AddRange(pdb.ContentDir);
            database.AddRecords(pdb);
            database.PlotUsages.LoadPlotPaths(game);
        }

        private static async Task<AssetDB> ParseDBAsync(MEGame dbgame, string dbpath, string build, CancellationToken cancel)
        {
            try
            {
                return await Task.Run(() =>
                {
                    using ZipArchive archive = new(new FileStream(dbpath, FileMode.Open));
                    if (archive.Entries.FirstOrDefault(e => e.Name == $"MasterDB.{dbgame}_{build}.bin") is ZipArchiveEntry entry)
                    {
                        var ms = new MemoryStream((int)entry.Length);
                        using (Stream estream = entry.Open())
                        {
                            estream.CopyTo(ms);
                        }
                        ms.Position = 0;
                        return DeserializeDB(ms, cancel);
                    }
                    //Wrong build - send dummy pdb back and ask user to refresh
                    AssetDB pdb = new();
                    var oldEntry = archive.Entries.FirstOrDefault(z => z.Name.StartsWith("Master"));
                    pdb.DatabaseVersion = "pre 2.0";
                    if (oldEntry != null)
                    {
                        var split = Path.GetFileNameWithoutExtension(oldEntry.Name).Split('_');
                        if (split.Length == 2)
                        {
                            pdb.DatabaseVersion = split[1];
                        }
                    }
                    return pdb;
                });
            }
            catch (Exception e)
            {
                Console.WriteLine($"Error parsing DB: {e.Message}");
            }
            return null;
        }

        private static AssetDB DeserializeDB(MemoryStream ms, CancellationToken ct)
        {
            try
            {
                var readData = BinaryConverter.Deserialize<AssetDB>(ms.GetBuffer().AsSpan(0, (int)ms.Length));
                if (ct.IsCancellationRequested)
                {
                    Console.WriteLine("Cancelled ParseDB");
                    return null;
                }
                return readData;
            }
            catch
            {
                MessageBox.Show($"Failure deserializing database");
                return null;
            }
        }

        private async void SaveDatabase()
        {
            BusyHeader = "Saving database";
            BusyText = "Please wait...";
            BusyBarInd = true;
            IsBusy = true;
            CurrentOverallOperationText = "Database saving...";

            await using (var fileStream = new FileStream(CurrentDBPath, FileMode.Create))
            {
                using (var archive = new ZipArchive(fileStream, ZipArchiveMode.Create, true))
                {
                    string build = dbCurrentBuild.Trim(' ', '*', '.');
                    ZipArchiveEntry archiveEntry = archive.CreateEntry($"MasterDB.{CurrentGame}_{build}.bin");
                    await using Stream entryStream = archiveEntry.Open();
                    await Task.Run(() => BinaryConverter.Serialize(CurrentDataBase, entryStream));
                }
            }
            menu_SaveXEmptyLines.IsEnabled = false;
            CurrentOverallOperationText = $"Database saved.";
            IsBusy = false;
            await Task.Delay(3000);
            CurrentOverallOperationText = $"Database generated {CurrentDataBase.GenerationDate} Classes: {CurrentDataBase.ClassRecords.Count} Animations: {CurrentDataBase.Animations.Count} Materials: {CurrentDataBase.Materials.Count} Meshes: {CurrentDataBase.Meshes.Count} Particles: {CurrentDataBase.Particles.Count} Textures: {CurrentDataBase.Textures.Count} Elements: {CurrentDataBase.GUIElements.Count}";
        }

        public void ClearDataBase()
        {
            CurrentDataBase.Clear();
            CurrentDataBase.Game = CurrentGame;
            CurrentDataBase.Localization = Localization;

            FileListExtended.ClearEx();
            FileListFilter.CustomFileList.Clear();
            FileListFilter.IsSelected = false;
            expander_CustomFiles.IsExpanded = false;
            SpeakerList.ClearEx();
            FilterBox.Clear();
            Filter();
        }

        private void GetConvoLinesBackground()
        {
            if (CurrentGame.IsGame1())
            {
                var spkrs = new List<string>();
                foreach (var line in CurrentDataBase.Lines)
                {
                    if (spkrs.All(s => s != line.Speaker))
                        spkrs.Add(line.Speaker);
                }
                spkrs.Sort();
                SpeakerList.AddRange(spkrs);
                return;
            }
#if DEBUG
            System.Diagnostics.Debug.WriteLine("Line worker getting Strings from TLK");
#endif
            IsGettingTLKs = true;
            GeneratedDB.GeneratedLines.Clear();
            _linequeue = new BlockingCollection<ConvoLine>();
            dbworker = new BackgroundWorker();
            dbworker.WorkerSupportsCancellation = true;
            dbworker.DoWork += GetLineStrings;
            dbworker.RunWorkerCompleted += dbworker_LineWorkCompleted;
            dbworker.RunWorkerAsync();

            foreach (var line in CurrentDataBase.Lines)
            {
                _linequeue.Add(line);
            }
            _linequeue.CompleteAdding();
        }

        private void dbworker_LineWorkCompleted(object sender, RunWorkerCompletedEventArgs e)
        {
            dbworker.CancelAsync();
            CommandManager.InvalidateRequerySuggested();
            var spkrs = new List<string>();
            foreach (var line in CurrentDataBase.Lines)
            {
                if (GeneratedDB.GeneratedLines.ContainsKey(line.StrRef.ToString()))
                {
                    line.Line = GeneratedDB.GeneratedLines[line.StrRef.ToString()].Line;
                }
                if (spkrs.All(s => s != line.Speaker))
                    spkrs.Add(line.Speaker);
            }

            int lineCountWithEmptyLines = CurrentDataBase.Lines.Count;
            CurrentDataBase.Lines.RemoveAll(l => l.Line == "No Data");
            int numEmptyLines = lineCountWithEmptyLines - CurrentDataBase.Lines.Count;

            GeneratedDB.GeneratedLines.Clear();
            spkrs.Sort();
            SpeakerList.AddRange(spkrs);
            if (numEmptyLines > 0)
            {
                menu_SaveXEmptyLines.IsEnabled = true;
            }
            IsGettingTLKs = false;
            if (CurrentDataBase.Lines.Count == 0)
            {
                MessageBox.Show("Line list is empty! Make sure you have TLKs loaded in TLK Manager.");
            }
#if DEBUG
            System.Diagnostics.Debug.WriteLine($"ADB: {numEmptyLines} empty lines");
            System.Diagnostics.Debug.WriteLine("Line worker done");
#endif
        }

        private void GetLineStrings(object sender, DoWorkEventArgs e)
        {
            foreach (var ol in _linequeue.GetConsumingEnumerable(CancellationToken.None))
            {
                switch (CurrentGame)
                {
                    case MEGame.ME1:
                    case MEGame.LE1:
                        //Shouldn't be called in ME1/LE1
                        break;
                    case MEGame.ME2:
                        ol.Line = ME2TalkFiles.FindDataById(ol.StrRef);
                        break;
                    case MEGame.ME3:
                        ol.Line = ME3TalkFiles.FindDataById(ol.StrRef);
                        break;
                    case MEGame.LE2:
                        ol.Line = LE2TalkFiles.FindDataById(ol.StrRef);
                        break;
                    case MEGame.LE3:
                        ol.Line = LE3TalkFiles.FindDataById(ol.StrRef);
                        break;
                    case MEGame.LMP:
                        ol.Line = LMPTalkFiles.FindDataById(ol.StrRef);
                        break;
                }
                GeneratedDB.GeneratedLines.TryAdd(ol.StrRef.ToString(), ol);
            }
        }

        #endregion

        #region UserCommands

        public void GenerateDatabase()
        {
            var shouldGenerate = MessageBox.Show($"Generate a new database for {CurrentGame}?", "Generating new DB", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
            if (shouldGenerate)
            {
                ScanGame();
            }
        }

        public void SwitchGame(object param)
        {
            var p = param as string;
            switchME1_menu.IsChecked = false;
            switchME2_menu.IsChecked = false;
            switchME3_menu.IsChecked = false;
            switchLE1_menu.IsChecked = false;
            switchLE2_menu.IsChecked = false;
            switchLE3_menu.IsChecked = false;
            switchLMP_menu.IsChecked = false;
            ClearDataBase();
            currentView = 0;
            MeshRendererTab_MeshRenderer.UnloadExport();
            meshPcc?.Dispose();
            btn_MeshRenderToggle.IsChecked = false;
            btn_MeshRenderToggle.Content = "Toggle Mesh Rendering";
            EmbeddedTextureViewerTab_EmbeddedTextureViewer.UnloadExport();
            textPcc?.Dispose();
            btn_TextRenderToggle.IsChecked = false;
            btn_TextRenderToggle.Content = "Toggle Texture Rendering";
            AnimPreviewPane?.Clear();
            animPcc?.Dispose();
            animPcc = null;
            btn_AnimPreviewToggle.IsChecked = false;
            btn_AnimPreviewToggle.Content = "Toggle Animation Preview";
            MaterialEditorExportLoader_Control?.UnloadExport();
            SoundpanelWPF_ADB.UnloadExport();
            audioPcc?.Dispose();
            audioPcc = null;
            SoundpanelWPF_ADB.FreeAudioResources();
            btn_LinePlaybackToggle.IsChecked = false;
            btn_LinePlaybackToggle.Content = "Toggle Line Playback";
            btn_LinePlaybackToggle.IsEnabled = true;
            tabCtrl_plotUsage.SelectedIndex = 0;
            SelectedPlotUsages.ClearEx();
            lstbx_PlotBool.SelectedIndex = -1;
            lstbx_PlotInt.SelectedIndex = -1;
            lstbx_PlotFloat.SelectedIndex = -1;
            lstbx_PlotTrans.SelectedIndex = -1;
            lstbx_PlotCond.SelectedIndex = -1;
            bool updateDefaultDB = CurrentGame != MEGame.Unknown;
            switch (p)
            {
                case "ME1":
                    CurrentGame = MEGame.ME1;
                    switchME1_menu.IsChecked = true;
                    break;
                case "ME2":
                    CurrentGame = MEGame.ME2;
                    switchME2_menu.IsChecked = true;
                    break;
                case "ME3":
                    CurrentGame = MEGame.ME3;
                    switchME3_menu.IsChecked = true;
                    break;
                case "LE1":
                    CurrentGame = MEGame.LE1;
                    switchLE1_menu.IsChecked = true;
                    break;
                case "LE2":
                    CurrentGame = MEGame.LE2;
                    switchLE2_menu.IsChecked = true;
                    break;
                case "LE3":
                    CurrentGame = MEGame.LE3;
                    switchLE3_menu.IsChecked = true;
                    break;
                case "LMP":
                    CurrentGame = MEGame.LMP;
                    switchLMP_menu.IsChecked = true;
                    break;
            }

            if (updateDefaultDB)
            {
                Settings.AssetDB_DefaultGame = CurrentGame.ToString();
            }
            CurrentDBPath = GetDBPath(CurrentGame);

            if (CurrentDBPath != null && File.Exists(CurrentDBPath))
            {
                Settings.AssetDBGame = CurrentGame.ToString();
                CurrentOverallOperationText = "Loading database";
                BusyHeader = $"Loading database for {CurrentGame}";
                BusyText = "Please wait...";
                BusyBarInd = true;
                IsBusy = true;
                cancelloading?.Cancel();
                cancelloading = new CancellationTokenSource();
                var start = DateTime.UtcNow;
                LoadDatabase(CurrentDBPath, CurrentGame, CurrentDataBase, cancelloading.Token).ContinueWithOnUIThread(prevTask =>
                {
                    if (CurrentDataBase.DatabaseVersion == null || CurrentDataBase.DatabaseVersion != dbCurrentBuild)
                    {
                        var warn = MessageBox.Show($"This database is out of date (v {CurrentDataBase.DatabaseVersion} versus v {dbCurrentBuild})\nA new version is required. Do you wish to rebuild?", "Warning", MessageBoxButton.OKCancel);
                        if (warn == MessageBoxResult.Cancel)
                        {
                            ClearDataBase();
                            IsBusy = false;
                        }
                        else
                        {
                            ScanGame();
                        }
                    }
                    else
                    {
                        FileListExtended.AddRange(GetFilesWithMounts());

                        Localization = CurrentDataBase.Localization;
                        AssetFilters.MaterialFilter.LoadFromDatabase(CurrentDataBase);
                        IsBusy = false;
                        CurrentOverallOperationText = $"Database generated {CurrentDataBase.GenerationDate} Classes: {CurrentDataBase.ClassRecords.Count} " +
                                                      $"Animations: {CurrentDataBase.Animations.Count} Materials: {CurrentDataBase.Materials.Count} Meshes: {CurrentDataBase.Meshes.Count} " +
                                                      $"Particles: {CurrentDataBase.Particles.Count} Textures: {CurrentDataBase.Textures.Count} Elements: {CurrentDataBase.GUIElements.Count} " +
                                                      $"Lines: {CurrentDataBase.Lines.Count} FaceFX Assets: {CurrentDataBase.FaceFXAssets.Count} Wwise Banks: {CurrentDataBase.WwiseBanks.Count}";
#if DEBUG
                        var end = DateTime.UtcNow;
                        double length = (end - start).TotalMilliseconds;
                        CurrentOverallOperationText = $"{CurrentOverallOperationText} LoadTime: {length}ms";
#endif

                        GetConvoLinesBackground();
                    }
                }).ContinueWith(x =>
                {
                    // RESEARCH
                    //var shaderCacheF = @"S:\SteamLibrary\steamapps\common\Mass Effect Legendary Edition\Game\ME3\BioGame\CookedPCConsole\RefShaderCache-PC-D3D-SM5.upk";
                    //var shaderCacheP = MEPackageHandler.OpenMEPackage(shaderCacheF);
                    //var shaderCache = ObjectBinary.From<ShaderCache>(shaderCacheP.Exports.FirstOrDefault());
                    //Dictionary<Guid, string> refGuidMap = new();
                    //foreach (var sm in shaderCache.MaterialShaderMaps)
                    //{
                    //    refGuidMap[sm.Value.ID] = sm.Value.FriendlyName;
                    //}

                    //Dictionary<Guid, string> materialGuidMap = new();
                    //int testIdx = 0;
                    //foreach (var mat in CurrentDataBase.Materials)
                    //{
                    //    testIdx++;
                    //    if (testIdx % 40 == 0)
                    //    {
                    //        Debug.WriteLine($"Reading materials... {testIdx}/{CurrentDataBase.Materials.Count}");
                    //    }
                    //    var usage = mat.AssetUsages.First();
                    //    var path = GetFilePath(usage.FileKey);
                    //    using var package = MEPackageHandler.UnsafePartialLoad(path, x => x.UIndex == usage.UIndex);
                    //    var uMat = package.GetUExport(usage.UIndex);
                    //    var guid = ObjectBinary.From<Material>(uMat).SM3MaterialResource.ID;
                    //    materialGuidMap[guid] = uMat.ObjectName.Instanced;
                    //}

                    //foreach (var mgm in materialGuidMap)
                    //{
                    //    if (refGuidMap.Remove(mgm.Key))
                    //    {
                    //        Debug.WriteLine($"Removed {mgm.Key} from ref map");
                    //    }
                    //}

                    //Debug.WriteLine($"Unreferenced shaders");
                    //foreach (var extraRef in refGuidMap.OrderBy(x=>x.Value))
                    //{
                    //    Debug.WriteLine($"{extraRef.Value} ({extraRef.Key})");
                    //}
                });
            }
            else
            {
                IsBusy = false;
                CurrentOverallOperationText = "No database found.";
            }
        }

        /// <summary>
        /// Maps each database file to its content directory and mount priority (0 for base game, -1 if missing).
        /// </summary>
        private List<FileDirPair> GetFilesWithMounts()
        {
            var mounts = MELoadedDLC.GetDLCNamesWithMounts(CurrentGame);
            if (CurrentGame == MEGame.ME3 && MEDirectories.GetDLCPath(MEGame.ME3) is string dlcPath)
            {
                // ME3 official DLC stores Mount.dlc inside Default.sfar.
                foreach (string contentDir in CurrentDataBase.ContentDir)
                {
                    string sfar = Path.Combine(dlcPath, contentDir, "CookedPCConsole", "Default.sfar");
                    if (mounts.ContainsKey(contentDir) || !File.Exists(sfar)) continue;
                    var dlc = new DLCPackage(sfar);
                    int mountIndex = dlc.FindFileEntry("Mount.dlc");
                    if (mountIndex < 0) continue;
                    var mount = new MountFile(MEGame.ME3);
                    mount.LoadMountFileME3(dlc.DecompressEntry(mountIndex));
                    mounts.Add(contentDir, mount.MountPriority);
                }
            }
            return CurrentDataBase.FileList.Select(file =>
            {
                string contentDir = CurrentDataBase.ContentDir[file.DirectoryKey];
                if (contentDir.Equals("BioGame", StringComparison.OrdinalIgnoreCase))
                    return new FileDirPair(file.FileName, contentDir, 0);
                return new FileDirPair(file.FileName, contentDir, mounts.TryGetValue(contentDir, out int mount) ? mount : -1);
            }).ToList();
        }

        public static string GetDBPath(MEGame game)
        {
            return Path.Combine(AppDirectories.AppDataFolder, $"AssetDB{game}.zip");
        }

        private ListBoxScroll GetSelectedPlotListBox()
        {
            if (currentView == 9)
            {
                return tabCtrl_plotUsage.SelectedIndex switch
                {
                    0 => lstbx_PlotBool,
                    1 => lstbx_PlotInt,
                    2 => lstbx_PlotFloat,
                    3 => lstbx_PlotTrans,
                    4 => lstbx_PlotCond,
                    _ => null
                };
            }

            return null;
        }

        private PlotRecord GetSelectedPlotRecord()
        {
            var lstbx = GetSelectedPlotListBox();
            if (lstbx is { SelectedIndex: > -1 })
            {
                return (PlotRecord)lstbx.SelectedItem;
            }
            return null;
        }

        private List<PlotRecord> GetSelectedPlotSource()
        {
            if (currentView == 9 && CurrentDataBase.PlotUsages != null)
            {
                return tabCtrl_plotUsage.SelectedIndex switch
                {
                    0 => CurrentDataBase.PlotUsages.Bools,
                    1 => CurrentDataBase.PlotUsages.Ints,
                    2 => CurrentDataBase.PlotUsages.Floats,
                    3 => CurrentDataBase.PlotUsages.Transitions,
                    4 => CurrentDataBase.PlotUsages.Conditionals,
                    _ => null
                };
            }

            return null;
        }

        private void GoToSuperClass(object obj)
        {
            var cr = (ClassRecord)lstbx_Classes.SelectedItem;
            var sClass = cr.SuperClass;
            if (sClass == null)
            {
                MessageBox.Show("SuperClass unknown.");
                return;
            }
            if (FilterBox.Text != null)
            {
                FilterBox.Clear();
                Filter();
            }
            var scidx = CurrentDataBase.ClassRecords.IndexOf(CurrentDataBase.ClassRecords.FirstOrDefault(r => r.Class == sClass));
            if (scidx >= 0)
            {
                lstbx_Classes.SelectedIndex = scidx;
            }
            else
            {
                MessageBox.Show("SuperClass not found.");
            }
        }

        private (string, string, int, int) GetSelectedUsageInfo()
        {
            string usagepkg = null;
            string contentdir = null;
            int usagemount = 0;
            int usageUID = 0;
            if (lstbx_Usages.SelectedIndex >= 0 && currentView == 1)
            {
                var c = (ClassUsage)lstbx_Usages.SelectedItem;
                (usagepkg, contentdir, usagemount) = FileListExtended[c.FileKey];
                usageUID = c.UIndex;
            }
            else if (GetSelectedPanelUsage(currentView) is IAssetUsage usage)
            {
                (usagepkg, contentdir, usagemount) = FileListExtended[usage.FileKey];
                usageUID = usage.UIndex;
            }
            else if (lstbx_PlotUsages.SelectedIndex >= 0 && currentView == 9)
            {
                var pu = (PlotUsage)lstbx_PlotUsages.SelectedItem;
                (usagepkg, contentdir, usagemount) = FileListExtended[pu.FileKey];
                usageUID = pu.UIndex;
            }
            else if (lstbx_Files.SelectedIndex >= 0 && currentView == 0)
            {
                (usagepkg, contentdir, usagemount) = (FileDirPair)lstbx_Files.SelectedItem;
            }

            return (usagepkg, contentdir, usagemount, usageUID);
        }

        private static string GetToolDisplayName(string tool) => tool switch
        {
            "Meshplorer" => "Meshplorer",
            "PathEd" => "Pathfinding Editor",
            "DlgEd" => "Dialogue Editor",
            "SeqEd" => "Sequence Editor",
            "MatEd" => "Material Editor",
            "SoundExplorer" => "Sound Explorer",
            "CndEd" => "Conditionals Editor",
            "FaceFXEd" => "FaceFX Editor",
            "WwiseEd" => "Wwise Editor",
            _ => "Package Editor"
        };

        private void OpenUsagePkg(object obj)
        {
            var tool = obj as string;
            if (currentView == 0)
            {
                var selectedFiles = lstbx_Files.SelectedItems.OfType<FileDirPair>().Where(IsNotCND).ToList();
                if (selectedFiles.Count > 5 && MessageBox.Show(this,
                        $"Are you sure you want to open {selectedFiles.Count} {GetToolDisplayName(tool)} windows?",
                        "Open multiple files", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                {
                    return;
                }
                foreach (var file in selectedFiles)
                {
                    OpenInToolkit(tool, GetFilePath(file.FileName, file.Directory), realFileName: file.FileName);
                }
                return;
            }
            string usagepkg = null;
            int usagemount = 0;
            int usageUID = 0;
            int strRef = 0;
            string contentdir = null;

            (usagepkg, contentdir, usagemount, usageUID) = GetSelectedUsageInfo();

            if (lstbx_Lines.SelectedIndex >= 0 && currentView == 8)
            {
                var lu = (ConvoLine)lstbx_Lines.SelectedItem;
                strRef = lu.StrRef;
            }
            else if (lstbx_PlotUsages.SelectedIndex >= 0 && currentView == 9)
            {
                var pu = (PlotUsage)lstbx_PlotUsages.SelectedItem;
                tool = pu.Context.ToTool();
                if (tool == "PlotEd")
                {
                    OpenInPlotEditor(GetFilePath(usagepkg, contentdir), pu);
                    return;
                }
                if (tool == "DlgEd" && pu.ContainerID.HasValue)
                {
                    strRef = pu.ContainerID.Value;
                }
            }

            if (usagepkg == null)
            {
                MessageBox.Show("File not found.");
                return;
            }

            OpenInToolkit(tool, GetFilePath(usagepkg, contentdir), usageUID, strRef, realFileName: usagepkg);
        }

        private void OpenInLevelEditor()
        {
            var selectedFiles = lstbx_Files.SelectedItems.OfType<FileDirPair>().Where(IsNotCND).ToList();
            if (selectedFiles.Count > 15 && MessageBox.Show(this,
                    $"Are you sure you want to open {selectedFiles.Count} files in Level Editor at once? This may use a large amount of memory and be non-performant.",
                    "Open multiple files", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                return;
            }
            var files = selectedFiles.Select(file => GetFilePath(file.FileName, file.Directory)).Where(path => path != null).ToList();
            if (files.Count > 0)
            {
                new LevelEditor.LevelEditor(files).Show();
            }
        }

        private void OpenSourcePkg(object obj)
        {
            var cr = (ClassRecord)lstbx_Classes.SelectedItem;
            var sourcepkg = cr.DefinitionFile;
            var sourceexp = cr.DefinitionUIndex;

            if (sourcepkg < 0)
            {
                MessageBox.Show("Definition file unknown.");
                return;
            }
            (string filename, string dir, _) = FileListExtended[sourcepkg];

            OpenInToolkit("PackageEditor", GetFilePath(filename, dir), sourceexp);
        }

        private string GetFilePath(string filename, string contentdir)
        {
            string filePath = null;
            string rootPath = MEDirectories.GetDefaultGamePath(CurrentGame);

            if (rootPath == null || !Directory.Exists(rootPath))
            {
                MessageBox.Show($"{CurrentGame} has not been found. Please check your Legendary Explorer settings");
                return null;
            }

            filePath = Directory.EnumerateFiles(rootPath, filename, SearchOption.AllDirectories).FirstOrDefault(f => f.Contains($@"\{contentdir}\"));

            if (filePath == null)
            {
                if (CurrentGame == MEGame.ME3)
                {
                    // This is very inefficient...
                    var testFile = Directory.EnumerateFiles(rootPath, "Default.sfar", SearchOption.AllDirectories).FirstOrDefault(f => f.Contains($@"\{contentdir}\"));
                    if (testFile != null)
                    {
                        DLCPackage dlp = new DLCPackage(testFile);
                        var dlpFile = dlp.FindFileEntry(filename);
                        if (dlpFile != -1)
                        {
                            return testFile; // It's in the SFAR
                        }
                    }
                }
                MessageBox.Show($"File {filename} not found in content directory {contentdir}.");
                return null;
            }

            return filePath;
        }

        /// <summary>
        /// Fetches a package from disk or SFAR. When done from disk, a reference is created, so you must dispose of it when done to decrement the reference.
        /// </summary>
        /// <param name="filePath"></param>
        /// <param name="fileIndex"></param>
        /// <returns></returns>
        private IMEPackage fetchPackage(string filePath, int? fileIndex, string realFilename)
        {
            if (Path.GetFileName(filePath) == "Default.sfar" && (fileIndex != null || realFilename != null))
            {
                // Must open sfar
                if (fileIndex != null)
                {
                    // Get name of package in SFAR.
                    (string filename, string contentdir, int mount) = FileListExtended[fileIndex.Value];
                    realFilename = filename;
                }

                DLCPackage dlp = new DLCPackage(filePath);
                var dlpFile = dlp.FindFileEntry(realFilename);
                if (dlpFile != -1)
                {
                    return MEPackageHandler.OpenMEPackageFromStream(dlp.DecompressEntry(dlpFile), realFilename);
                }

                return null; // File not found.
            }
            else
            {
                return MEPackageHandler.OpenMEPackage(filePath);
            }
        }

        private void OpenInToolkit(string tool, string filePath, int uindex = 0, int strRef = 0, int? fileIndex = null, string realFileName = null)
        {
            if (filePath == null)
                return; // Do nothing.


            IMEPackage package = null;
            ExportEntry exportEntry = null;
            if (tool != "CndEd") // don't try to OpenMEPackage on a .cnd file
            {
                package = fetchPackage(filePath, fileIndex, realFileName);

                if (package == null)
                {
                    if (fileIndex != null)
                    {
                        var (name, dir, mount) = FileListExtended[fileIndex.Value];
                        filePath = name;
                    }
                    MessageBox.Show($"Could not locate file: {filePath}");
                    return;
                }

                if (package.TryGetUExport(uindex, out var goodExport)) exportEntry = goodExport;
            }

            // The tool gets the package, not filePath, as one from an SFAR has no file of its own.
            // Windows that defer registration until Loaded retain their own queued reference in their constructor.
            try
            {
                switch (tool)
                {
                    case "Meshplorer":
                        var meshPlorer = new Meshplorer.MeshplorerWindow();
                        meshPlorer.Show();
                        meshPlorer.LoadPackage(package, uindex);
                        break;
                    case "PathEd":
                        new PathfindingEditor.PathfindingEditorWindow(package).Show();
                        break;
                    case "DlgEd":
                        var diagEd = new DialogueEditor.DialogueEditorWindow();
                        diagEd.Show();
                        diagEd.LoadPackage(package, uindex);
                        if (uindex != 0 && strRef != 0) diagEd.TrySelectStrRef(strRef);
                        break;
                    case "SeqEd":
                        var seqEd = exportEntry is not null ? new Sequence_Editor.SequenceEditorWPF(exportEntry) : new Sequence_Editor.SequenceEditorWPF(package);
                        seqEd.Show();
                        break;
                    case "MatEd":
                        if (exportEntry is not null && MaterialEditor.MaterialGraphDocument.Supports(exportEntry))
                            MaterialEditor.MaterialEditorWindow.Open(exportEntry);
                        else
                            MaterialEditor.MaterialEditorWindow.Open(package);
                        break;
                    case "SoundExplorer":
                        var soundplorer = new Soundplorer.SoundplorerWPF();
                        soundplorer.Show();
                        soundplorer.LoadPackage(package);
                        break;
                    case "FaceFXEd" when exportEntry is not null && package.Game != MEGame.ME2:
                        new FaceFXEditor.FaceFXEditorWindow(exportEntry).Show();
                        break;
                    case "WwiseEd" when exportEntry is not null:
                        new WwiseEditor.WwiseEditorWindow(exportEntry).Show();
                        break;
                    case "CndEd":
                        var cndEd = new ConditionalsEditor.ConditionalsEditorWindow();
                        cndEd.Show();
                        if (uindex != 0)
                        {
                            cndEd.LoadFile(filePath, uindex);
                        }
                        else
                        {
                            cndEd.LoadFile(filePath);
                        }

                        break;
                    default:
                        var packEditor = new PackageEditor.PackageEditorWindow();
                        packEditor.Show();
                        packEditor.LoadPackage(package, uindex);
                        break;
                }
            }
            finally
            {
                package?.Dispose();
            }
        }

        /// <summary>
        /// Open in Toolkit with some extra logic to go directly to a transition/quest/codex
        /// </summary>
        /// <param name="filePath"></param>
        /// <param name="usage"></param>
        private void OpenInPlotEditor(string filePath, PlotUsage usage)
        {
            if (filePath == null)
                return;
            var plotEditor = new PlotEditor.PlotEditorWindow();
            plotEditor.Show();
            plotEditor.LoadFile(filePath);
            if (usage.ContainerID.HasValue)
            {
                switch (usage.Context)
                {
                    case PlotUsageContext.Transition:
                        plotEditor.GoToStateEvent(usage.ContainerID.Value);
                        break;
                    case PlotUsageContext.Codex:
                        plotEditor.GoToCodex(usage.ContainerID.Value);
                        break;
                    case PlotUsageContext.Quest:
                        plotEditor.GoToQuest(usage.ContainerID.Value);
                        break;
                    case PlotUsageContext.BoolTaskEval:
                    case PlotUsageContext.IntTaskEval:
                    case PlotUsageContext.FloatTaskEval:
                    default:
                        break;
                }
            }
        }

        private void OpenFileInWindowsExplorer(object obj)
        {
            var (filename, contentDir, _, _) = GetSelectedUsageInfo();
            if (filename is null || contentDir is null) return;

            string filePath = GetFilePath(filename, contentDir);

            if (File.Exists(filePath))
            {
                string cmd = "explorer.exe";
                string arg = "/select, " + filePath;
                System.Diagnostics.Process.Start(cmd, arg);
            }
        }

        private void OpenInPlotDB()
        {
            var record = GetSelectedPlotRecord();
            var plotElement = PlotDatabases.FindPlotElementFromID(record.ElementID, record.ElementType.ToPlotElementType(), CurrentGame);
            var plotDB = new PlotManagerWindow(CurrentGame.ToLEVersion(), plotElement);
            plotDB.Show();
            plotDB.SelectPlotElement(plotElement, CurrentGame.ToLEVersion());
            //plotDB.NoAutoSelection = false;
        }

        private void OpenPEDefinitionInToolset()
        {
            var record = GetSelectedPlotRecord();

            if (record.ElementType is PlotRecordType.Conditional or PlotRecordType.Transition && record.BaseUsage != null)
            {
                (string usagepkg, string contentdir, int usagemount) = FileListExtended[record.BaseUsage.FileKey];
                int usageUID = record.BaseUsage.UIndex;
                if (record.BaseUsage.Context is PlotUsageContext.Conditional)
                {
                    OpenInToolkit("", GetFilePath(usagepkg, contentdir), usageUID);
                }
                else if (record.BaseUsage.Context is PlotUsageContext.Transition)
                {
                    OpenInPlotEditor(GetFilePath(usagepkg, contentdir), record.BaseUsage);
                }
                else if (record.BaseUsage.Context is PlotUsageContext.CndFile)
                {
                    OpenInToolkit("CndEd", GetFilePath(usagepkg, contentdir), usageUID);
                }
            }
        }

        private void TabControl_SelectionChanged(object sender, SelectionChangedEventArgs e) //Fires if Tab moves away
        {
            e.Handled = true;
            //SelectionChanged bubbles up from nested selectors (the preview pane's mesh combo, listboxes,
            //inner tabs), and their events can arrive while this handler is mid-run — only act on this
            //TabControl's own selection change, or re-entering Filter() recurses until the stack overflow
            if (e.OriginalSource is System.Windows.Controls.Primitives.Selector nested && !ReferenceEquals(nested, sender)) return;

            if (currentView != previousView)
            {
                FilterBox.Clear();
                Filter();
                switch (currentView)
                {
                    case 2:
                        FilterBox.Watermark = "Search (by material name or parent package)";
                        break;
                    case 4:
                        FilterBox.Watermark = "Search (by texture name or CRC if compiled)";
                        break;
                    case 0:
                        FilterBox.Watermark = "Search (by filename or source directory)";
                        break;
                    case 11:
                        FilterBox.Watermark = "Search (by bank name, ID, or event name/ID)";
                        break;
                    default:
                        FilterBox.Watermark = "Search";
                        break;
                }

                if (previousView == 3)
                {
                    ToggleRenderMesh();
                    btn_MeshRenderToggle.IsChecked = false;
                    btn_MeshRenderToggle.Content = "Toggle Mesh Rendering";
                }

                if (previousView == 4)
                {
                    ToggleRenderTexture();
                    btn_TextRenderToggle.IsChecked = false;
                    btn_TextRenderToggle.Content = "Toggle Texture Rendering";
                }

                if (previousView == 5)
                {
                    AnimPreviewPane.Clear();
                    animPcc?.Dispose();
                    animPcc = null;
                    btn_AnimPreviewToggle.IsChecked = false;
                    btn_AnimPreviewToggle.Content = "Toggle Animation Preview";
                }

                if (previousView == 8)
                {
                    ToggleLinePlayback();
                    btn_LinePlaybackToggle.IsChecked = false;
                    btn_LinePlaybackToggle.Content = "Toggle Line Playback";
                }

                if (currentView == 0)
                {
                    menu_OpenUsage.Header = "Open File";
                }

                if (previousView == 0)
                {
                    menu_OpenUsage.Header = "Open Usage";
                }
                previousView = currentView;
            }
        }

        private void lstbx_Meshes_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            e.Handled = true;
            if (currentView == 3 && lstbx_Meshes.SelectedIndex >= 0)
            {
                ToggleRenderMesh();
            }
        }

        private void lstbx_Textures_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            e.Handled = true;
            if (currentView == 4)
            {
                ToggleRenderTexture();
            }
        }

        private void lstbx_Anims_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            e.Handled = true;
            if (currentView == 5 && lstbx_Anims.SelectedIndex >= 0)
            {
                ToggleRenderAnimation();
            }
        }

        private void lstbx_Lines_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            e.Handled = true;
            if (lstbx_Lines.SelectedItem is ConvoLine line)
            {
                SelectedLineConversation = CurrentDataBase.Conversations.FirstOrDefault(x => x.ConvName == line.Convo);
                SelectedLineUsages = ConcurrentAssetDB.OrderByMount(line.Usages, fileKey => FileListExtended[fileKey].Mount).ToList();
                linesUsagesPanel.SelectedIndex = 0;
            }
            else
            {
                SelectedLineConversation = null;
                SelectedLineUsages = null;
                ToggleLinePlayback();
            }
        }

        private void linesUsagesPanel_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            e.Handled = true;
            if (linesUsagesPanel.SelectedItem is ConvoLineUsage)
            {
                ToggleLinePlayback();
            }
        }

        private void PETabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            e.Handled = true;
            if (currentView == 9)
            {
                FilterBox.Clear();
                Filter();
            }
        }

        private void lstbx_PlotElement_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            e.Handled = true;
            if (currentView == 9)
            {
                PlotRecord selectedRecord = GetSelectedPlotRecord();
                if (selectedRecord != null)
                {
                    SelectedPlotUsages.Clear();
                    SelectedPlotUsages.AddRange(selectedRecord.Usages);
                }
            }
        }

        private void btn_TextRenderToggle_Click(object sender, RoutedEventArgs e)
        {
            ToggleRenderTexture();
            if (btn_TextRenderToggle.IsChecked == true)
            {
                btn_TextRenderToggle.Content = "Untoggle Texture Rendering";
            }
            else
            {
                btn_TextRenderToggle.Content = "Toggle Texture Rendering";
            }
        }

        private void btn_MeshRenderToggle_Click(object sender, RoutedEventArgs e)
        {
            ToggleRenderMesh();
            if (btn_MeshRenderToggle.IsChecked == true)
            {
                btn_MeshRenderToggle.Content = "Untoggle Mesh Rendering";
            }
            else
            {
                btn_MeshRenderToggle.Content = "Toggle Mesh Rendering";
            }
        }

        private void btn_AnimPreviewToggle_Click(object sender, RoutedEventArgs e)
        {
            ToggleRenderAnimation();
            if (btn_AnimPreviewToggle.IsChecked == true)
            {
                btn_AnimPreviewToggle.Content = "Untoggle Animation Preview";
            }
            else
            {
                btn_AnimPreviewToggle.Content = "Toggle Animation Preview";
            }
        }

        private void btn_LinePlaybackToggle_Click(object sender, RoutedEventArgs e)
        {
            ToggleLinePlayback();
            if (btn_LinePlaybackToggle.IsChecked == true)
            {
                btn_LinePlaybackToggle.Content = "Untoggle Line Playback";
            }
            else
            {
                btn_LinePlaybackToggle.Content = "Toggle Line Playback";
            }
        }

        private void ToggleRenderMesh()
        {
            bool showmesh = btn_MeshRenderToggle.IsChecked == true && lstbx_Meshes.SelectedIndex >= 0 && CurrentDataBase.Meshes[lstbx_Meshes.SelectedIndex].Usages.Count > 0 && currentView == 3;

            if (!showmesh)
            {
                MeshRendererTab_MeshRenderer.UnloadExport();
                meshPcc?.Dispose();
                return;
            }
            string rootPath = MEDirectories.GetDefaultGamePath(CurrentGame);
            var selecteditem = (MeshRecord)lstbx_Meshes.SelectedItem;
            var filekey = selecteditem.Usages[0].FileKey;
            var (filename, dirKey) = CurrentDataBase.FileList[filekey];
            var cdir = CurrentDataBase.ContentDir[dirKey];

            if (rootPath == null)
            {
                MessageBox.Show($"{CurrentGame} has not been found. Please check your Legendary Explorer settings");
                return;
            }
            filename = $"{filename}.*";

            var files = Directory.GetFiles(rootPath, filename, SearchOption.AllDirectories);
            if (files.IsEmpty())
            {
                MessageBox.Show($"File {filename} not found.");
                return;
            }

            if (meshPcc != null) //unload existing file
            {
                MeshRendererTab_MeshRenderer.UnloadExport();
                meshPcc.Dispose();
            }

            foreach (var filePath in files) //handle cases of mods/dlc having same file.
            {
                bool isBaseFile = cdir.ToLower() == "biogame";
                bool isDLCFile = filePath.ToLower().Contains("dlc");
                if (isBaseFile == isDLCFile)
                {
                    continue;
                }
                meshPcc = MEPackageHandler.OpenMEPackage(filePath);
                var uexpIdx = selecteditem.Usages[0].UIndex;
                if (uexpIdx <= meshPcc.ExportCount)
                {
                    var meshExp = meshPcc.GetUExport(uexpIdx);
                    if (meshExp.ObjectName == selecteditem.MeshName)
                    {
                        MeshRendererTab_MeshRenderer.LoadExport(meshExp);
                        break;
                    }
                }
                meshPcc.Dispose();
            }
        }

        private void ToggleRenderAnimation()
        {
            bool showAnim = btn_AnimPreviewToggle.IsChecked == true
                && lstbx_Anims.SelectedIndex >= 0
                && !((lstbx_Anims.SelectedItem as AnimationRecord)?.IsAmbPerf ?? true)
                && currentView == 5;

            if (!showAnim)
            {
                AnimPreviewPane.Clear();
                animPcc?.Dispose();
                animPcc = null;
                return;
            }

            var anim = (AnimationRecord)lstbx_Anims.SelectedItem;
            if (!anim.Usages.Any()) return;

            int animUIndex = 0;
            string filePath = null;

            // find the first usage that we can actually resolve to a file; this will skip over mods that were uninstalled since the database was generated
            foreach (var usage in anim.Usages)
            {
                int fileListIndex;
                (fileListIndex, animUIndex, _) = usage;
                filePath = GetFilePath(fileListIndex);
                if (filePath != null)
                {
                    break;
                }
            }

            if (filePath == null)
            {
                AnimPreviewPane.Clear();
                return;
            }

            animPcc?.Dispose();
            animPcc = MEPackageHandler.OpenMEPackage(filePath);

            if (animPcc.IsUExport(animUIndex))
            {
                AnimPreviewPane.LoadAnimation(animPcc.GetUExport(animUIndex));
            }
        }

        /// <summary>A database mesh record as a preview pane choice: its package is opened when the
        /// choice is resolved and held until the preview has taken the export.</summary>
        private AnimationPreviewPane.PreviewMeshChoice MakePreviewMeshChoice(MeshRecord meshRecord)
        {
            IMEPackage held = null;
            return new AnimationPreviewPane.PreviewMeshChoice
            {
                Label = meshRecord.MeshName,
                Details = $"{meshRecord.BoneCount} bones",
                Key = meshRecord.MeshName,
                Resolve = () =>
                {
                    held?.Dispose();
                    held = null;
                    string filePath = null;
                    int uIndex = 0;
                    // find the first usage that we can actually resolve. This will skip over mods that have been removed since the database was generated
                    foreach (var (fileKey, tempUIndex, _) in meshRecord.Usages)
                    {
                        filePath = GetFilePath(fileKey);
                        if (filePath != null)
                        {
                            uIndex = tempUIndex;
                            break;
                        }
                    }
                    if (filePath == null) return null;
                    held = MEPackageHandler.OpenMEPackage(filePath);
                    return held.IsUExport(uIndex) ? held.GetUExport(uIndex) : null;
                },
                Release = () =>
                {
                    held?.Dispose();
                    held = null;
                }
            };
        }

        //Tali
        private string DefaultPreviewMeshName => AnimationPreviewPane.DefaultMeshName(CurrentGame);

        private void ToggleRenderTexture()
        {
            EmbeddedTextureViewerTab_EmbeddedTextureViewer.UnloadExport();
            BIKExternalExportLoaderTab_BIKExternalExportLoader.UnloadExport();
            EmbeddedTextureViewerTab_EmbeddedTextureViewer.Visibility = Visibility.Visible;
            BIKExternalExportLoaderTab_BIKExternalExportLoader.Visibility = Visibility.Collapsed;
            textPcc?.Dispose();
            textPcc = null;

            if (btn_TextRenderToggle.IsChecked != true || currentView != 4 ||
                lstbx_Textures.SelectedItem is not TextureRecord { Usages.Count: > 0 } selecteditem)
                return;

            var (filekey, uIndex, _, _) = selecteditem.Usages[0];
            bool isCube = selecteditem.CFormat == "TextureCube";
            var (filename, dirKey) = CurrentDataBase.FileList[filekey];
            string rootPath = MEDirectories.GetDefaultGamePath(CurrentGame);
            var cdir = CurrentDataBase.ContentDir[dirKey];
            if (rootPath == null)
            {
                MessageBox.Show($"{CurrentGame} has not been found. Please check your Legendary Explorer settings");
                return;
            }

            filename = $"{filename}.*";
            var files = Directory.GetFiles(rootPath, filename, SearchOption.AllDirectories).ToList();
            if (files.IsEmpty())
            {
                MessageBox.Show($"File {filename} not found.");
                return;
            }

            foreach (var filePath in files) //handle cases of mods/dlc having same file.
            {
                bool isBaseFile = cdir.ToLower() == "biogame";
                bool isDLCFile = filePath.ToLower().Contains("dlc");
                if (isBaseFile == isDLCFile)
                {
                    continue;
                }
                // Keep the stream open while the viewer loads the cube and its referenced face exports.
                using var stream = isCube ? File.OpenRead(filePath) : null;
                IMEPackage package = isCube
                    ? MEPackageHandler.UnsafeLazyLoadFromStream(stream, filePath)
                    : MEPackageHandler.UnsafePartialLoad(filePath, export => export.UIndex == uIndex);
                try
                {
                    if (!package.TryGetUExport(uIndex, out var export) || !MatchesTextureRecord(selecteditem, export))
                        continue;

                    if (export.ClassName == "TextureMovie")
                    {
                        BIKExternalExportLoaderTab_BIKExternalExportLoader.LoadExport(export);
                        BIKExternalExportLoaderTab_BIKExternalExportLoader.Visibility = Visibility.Visible;
                        EmbeddedTextureViewerTab_EmbeddedTextureViewer.Visibility = Visibility.Collapsed;
                    }
                    else
                    {
                        EmbeddedTextureViewerTab_EmbeddedTextureViewer.LoadExport(export);
                    }

                    textPcc = package;
                    return;
                }
                finally
                {
                    if (textPcc != package)
                        package.Dispose();
                }
            }
        }

        private static bool MatchesTextureRecord(TextureRecord record, ExportEntry export)
        {
            if (record.CFormat == "TextureCube")
            {
                if (export.ClassName != "TextureCube") return false;
            }
            else if (record.CFormat == "TextureMovie")
            {
                if (export.ClassName != "TextureMovie") return false;
            }
            else if (!export.IsTexture())
            {
                return false;
            }

            if (!string.IsNullOrEmpty(record.InstancedFullPath))
                return string.Equals(record.InstancedFullPath, export.InstancedFullPath, StringComparison.OrdinalIgnoreCase);

            // Older databases may have only the display name, which the scanner prefixes for cube faces.
            string name = export.ObjectName.Instanced;
            return record.TextureName == name || record.TextureName == export.ObjectNameString ||
                (export.Parent is { ClassName: "TextureCube" } cube && record.TextureName == $"{cube.ObjectName}_{name}");
        }

        private void ToggleLinePlayback()
        {
            if (btn_LinePlaybackToggle.IsChecked != true || currentView != 8 || lstbx_Lines.SelectedItem is not ConvoLine line ||
                linesUsagesPanel.SelectedItem is not ConvoLineUsage usage)
            {
                SoundpanelWPF_ADB.UnloadExport();
                audioPcc?.Dispose();
                audioPcc = null;
                return;
            }

            if (audioPcc is null || audioFileKey != usage.FileKey)
            {
                SoundpanelWPF_ADB.UnloadExport();
                audioPcc?.Dispose();
                audioPcc = null;
                var (filename, contentDir, _) = FileListExtended[usage.FileKey];
                string filePath = GetFilePath(filename, contentDir);
                if (filePath == null)
                    return;
                audioPcc = fetchPackage(filePath, usage.FileKey, null);
                if (audioPcc == null)
                    return;
                audioFileKey = usage.FileKey;
            }

            string searchWav = genderTabs.SelectedIndex == 1 ? $"{line.StrRef}_f" : $"{line.StrRef}_m";
            ExportEntry stream = CurrentGame.IsGame1()
                ? audioPcc.Exports.FirstOrDefault(x => x.ClassName == "SoundNodeWave" && x.InstancedFullPath.EndsWith(searchWav, StringComparison.OrdinalIgnoreCase))
                : audioPcc.Exports.FirstOrDefault(x => x.ClassName == "WwiseStream" && x.ObjectNameString.Contains(searchWav, StringComparison.OrdinalIgnoreCase));
            if (stream != null)
            {
                SoundpanelWPF_ADB.LoadExport(stream);
            }
            else
            {
                SoundpanelWPF_ADB.UnloadExport();
            }
        }

        private void SetCRCScan(object obj)
        {
            if (menu_checkCRC.IsChecked)
            {
                menu_checkCRC.IsChecked = false;
            }
            else
            {
                var crcdlg = MessageBox.Show("Do you want to turn on CRC checking? This will significantly increase scan times.", "Asset Database", MessageBoxButton.YesNo);
                if (crcdlg == MessageBoxResult.Yes)
                {
                    menu_checkCRC.IsChecked = true;
                }
            }
        }

        private void OpenInAnimViewer(object obj)
        {
            if (lstbx_Anims.SelectedItem is AnimationRecord anim)
            {
                if (!Application.Current.Windows.OfType<AnimationViewer.AnimationViewerWindow>().Any())
                {
                    var av = new AnimationViewer.AnimationViewerWindow(CurrentDataBase, anim);
                    av.Show();
                }
                else
                {
                    var aexp = Application.Current.Windows.OfType<AnimationViewer.AnimationViewerWindow>().First();
                    if (aexp.ReadyToView)
                    {
                        aexp.LoadAnimation(anim);
                    }
                    else
                    {
                        aexp.AnimQueuedForFocus = anim;
                    }
                    aexp.Focus();
                }
            }
        }

        private void ExportToPSA()
        {
            if (lstbx_Anims.SelectedItem is AnimationRecord anim && anim.Usages.Any())
            {
                var (fileListIndex, animUIndex, _) = anim.Usages[0];
                string filePath = GetFilePath(fileListIndex);
                using IMEPackage pcc = MEPackageHandler.OpenMEPackage(filePath);
                if (pcc.IsUExport(animUIndex) && pcc.GetUExport(animUIndex) is ExportEntry animSeqExp && ObjectBinary.From(animSeqExp) is AnimSequence animSequence)
                {
                    var dlg = new SaveFileDialog
                    {
                        Filter = AnimationImporterExporter.AnimationImporterExporterWindow.PSAFilter,
                        FileName = $"{anim.SeqName}.psa",
                        AddExtension = true
                    };
                    if (dlg.ShowDialog() == true)
                    {
                        PSA.CreateFrom(animSequence).ToFile(dlg.FileName);
                        MessageBox.Show("Done!", "PSA Export", MessageBoxButton.OK);
                    }
                }
            }
        }

        private void OpenInAnimationImporter()
        {
            if (lstbx_Anims.SelectedItem is AnimationRecord anim && anim.Usages.Any())
            {
                (int fileListIndex, int animUIndex, bool _) = anim.Usages[0];
                string filePath = GetFilePath(fileListIndex);
                var animImporter = new AnimationImporterExporter.AnimationImporterExporterWindow(filePath, animUIndex);
                animImporter.Show();
                animImporter.Activate();
            }
        }

        private string GetFilePath(int fileListIndex)
        {
            (string filename, string contentdir, int mount) = FileListExtended[fileListIndex];
            var retFile = Directory.GetFiles(MEDirectories.GetDefaultGamePath(CurrentGame), $"{filename}.*", SearchOption.AllDirectories).FirstOrDefault(f => f.Contains($@"\{contentdir}\"));
            if (retFile != null)
                return retFile;
            if (CurrentGame == MEGame.ME3)
            {
                var sfar = Path.Combine(MEDirectories.GetDLCPath(MEGame.ME3), contentdir, "CookedPCConsole", "Default.sfar");
                if (File.Exists(sfar))
                {
                    DLCPackage dlp = new DLCPackage(sfar);
                    var dlpFile = dlp.FindFileEntry(filename);
                    if (dlpFile != -1)
                    {
                        // Technically we should check this is not an override by checking the uindex, but I don't care.
                        return sfar; // It's in the SFAR
                    }
                }
            }

            return null;
        }

        private void genderTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (currentView == 8 && (btn_LinePlaybackToggle.IsChecked ?? false))
            {
                ToggleLinePlayback();
                ;
            }
        }

        private void CopyStringToClipboard(object obj)
        {
            if (!(obj is string cmd))
                return;
            Clipboard.Clear();
            string copytext = null;
            switch (cmd)
            {
                case "Line":
                    var line = (ConvoLine)lstbx_Lines.SelectedItem;
                    copytext = line.Line;
                    break;
                case "StrRef":
                    var lineref = (ConvoLine)lstbx_Lines.SelectedItem;
                    copytext = lineref.StrRef.ToString();
                    break;
                default:
                    break;
            }

            if (copytext == null)
                return;

            Clipboard.SetText(copytext);
        }

        #endregion

        #region Filters

        bool LineFilter(object d)
        {
            if (d is not ConvoLine line)
                return false;
            if (cmbbx_filterSpkrs.SelectedIndex >= 0 && !string.Equals(line.Speaker, cmbbx_filterSpkrs.SelectedItem.ToString(), StringComparison.CurrentCultureIgnoreCase))
                return false;
            return AssetFilters.LineFilter.Filter(line);
        }

        private bool FileFilter(object d)
        {
            bool showthis = true;
            var f = (FileDirPair)d;
            var t = FilterBox.Text;
            if (!string.IsNullOrEmpty(t))
            {
                showthis = f.FileName.Contains(t, StringComparison.CurrentCultureIgnoreCase);
                if (!showthis)
                {
                    showthis = f.Directory.Contains(t, StringComparison.CurrentCultureIgnoreCase);
                }
            }
            return showthis;
        }

        private void Filter()
        {
            AssetFilters.SetSearch(FilterBox.Text);
            switch (currentView)
            {
                case 1: //Classes
                    ICollectionView viewC = CollectionViewSource.GetDefaultView(CurrentDataBase.ClassRecords);
                    viewC.Filter = AssetFilters.ClassFilter.Filter;
                    lstbx_Classes.ItemsSource = viewC;
                    break;
                case 2: //Materials
                    ICollectionView viewM = CollectionViewSource.GetDefaultView(CurrentDataBase.Materials);
                    viewM.Filter = AssetFilters.MaterialFilter.Filter;
                    lstbx_Materials.ItemsSource = viewM;
                    break;
                case 3: //Meshes
                    ICollectionView viewS = CollectionViewSource.GetDefaultView(CurrentDataBase.Meshes);
                    viewS.Filter = AssetFilters.MeshFilter.Filter;
                    lstbx_Meshes.ItemsSource = viewS;
                    break;
                case 4: //Textures
                    ICollectionView viewT = CollectionViewSource.GetDefaultView(CurrentDataBase.Textures);
                    viewT.Filter = AssetFilters.TextureFilter.Filter;
                    lstbx_Textures.ItemsSource = viewT;
                    break;
                case 5: //Animations
                    ICollectionView viewA = CollectionViewSource.GetDefaultView(CurrentDataBase.Animations);
                    viewA.Filter = AssetFilters.AnimationFilter.Filter;
                    lstbx_Anims.ItemsSource = viewA;
                    List<AnimationPreviewPane.PreviewMeshChoice> meshChoices = CurrentDataBase.Meshes.Where(m => m.IsSkeleton)
                        .DistinctBy(mr => mr.MeshName, StringComparer.OrdinalIgnoreCase)
                        .Select(MakePreviewMeshChoice).ToList();
                    AnimPreviewPane.SetChoices(meshChoices,
                        meshChoices.FirstOrDefault(c => string.Equals(c.Label, DefaultPreviewMeshName, StringComparison.Ordinal)));
                    break;
                case 6: //Particles
                    ICollectionView viewP = CollectionViewSource.GetDefaultView(CurrentDataBase.Particles);
                    viewP.Filter = AssetFilters.ParticleFilter.Filter;
                    lstbx_Particles.ItemsSource = viewP;
                    break;
                case 7: //Scaleform
                    ICollectionView viewG = CollectionViewSource.GetDefaultView(CurrentDataBase.GUIElements);
                    viewG.Filter = AssetFilters.GUIFilter.Filter;
                    lstbx_Scaleform.ItemsSource = viewG;
                    break;
                case 8: //Lines
                    ICollectionView viewL = CollectionViewSource.GetDefaultView(CurrentDataBase.Lines);
                    viewL.Filter = LineFilter;
                    lstbx_Lines.ItemsSource = viewL;
                    break;
                case 9: // PlotElements
                    var lstbx = GetSelectedPlotListBox();
                    var plotSource = GetSelectedPlotSource();
                    if (plotSource is null || lstbx is null) break;
                    ICollectionView viewPE = CollectionViewSource.GetDefaultView(plotSource);
                    viewPE.Filter = AssetFilters.PlotElementFilter.Filter;
                    lstbx.ItemsSource = viewPE;
                    break;
                case 10: //FaceFXAssets
                    ICollectionView viewF = CollectionViewSource.GetDefaultView(CurrentDataBase.FaceFXAssets);
                    viewF.Filter = AssetFilters.FaceFXAssetFilter.Filter;
                    lstbx_FaceFX.ItemsSource = viewF;
                    break;
                case 11: //WwiseBanks
                    ICollectionView viewW = CollectionViewSource.GetDefaultView(CurrentDataBase.WwiseBanks);
                    viewW.Filter = AssetFilters.WwiseBankFilter.Filter;
                    lstbx_WwiseBanks.ItemsSource = viewW;
                    break;
                default: //Files
                    lstbx_Files.Items.Filter = FileFilter;
                    break;
            }
        }

        private void SetFilters(object obj)
        {
            if (!AssetFilters.ToggleFilter(obj))
            {
                var param = obj as string;
                switch (param)
                {
                    case "CustFiles":
                        if (FileListFilter.IsSelected)
                        {
                            btn_custFilter.Content = "Filtered";
                            expander_CustomFiles.IsExpanded = true;
                        }
                        else
                        {
                            btn_custFilter.Content = "Filter";
                            if (FileListFilter.CustomFileList.IsEmpty())
                                expander_CustomFiles.IsExpanded = false;
                        }
                        break;
                    default:
                        break;
                }
            }
            Filter();
        }

        private void FilterBox_KeyUp(object sender, KeyEventArgs e)
        {
            if (IsGettingTLKs && currentView == 8)
            {
                MessageBox.Show("Currently parsing TLK line data. Please wait.", "Asset Database", MessageBoxButton.OK);
                return;
            }
            Filter();
        }

        private void views_ColumnHeader_Click(object sender, RoutedEventArgs e)
        {
            if (e.OriginalSource is GridViewColumnHeader headerClicked)
            {
                if (headerClicked.Role != GridViewColumnHeaderRole.Padding)
                {
                    ListSortDirection direction;
                    if (headerClicked != _lastHeaderClicked)
                    {
                        direction = ListSortDirection.Ascending;
                    }
                    else
                    {
                        if (_lastDirection == ListSortDirection.Ascending)
                        {
                            direction = ListSortDirection.Descending;
                        }
                        else
                        {
                            direction = ListSortDirection.Ascending;
                        }
                    }

                    string primarySort;
                    string secondarySort;
                    switch (currentView)
                    {
                        case 0:
                            ICollectionView dataView = CollectionViewSource.GetDefaultView(lstbx_Files.ItemsSource);
                            primarySort = "Directory";
                            secondarySort = "FileName";
                            var header = headerClicked.Column.Header.ToString();
                            switch (header)
                            {
                                case "FileName":
                                    primarySort = "FileName";
                                    secondarySort = "Directory";
                                    break;
                                case "Mount":
                                    primarySort = "Mount";
                                    secondarySort = "FileName";
                                    break;
                            }

                            dataView.SortDescriptions.Clear();
                            dataView.SortDescriptions.Add(new SortDescription(primarySort, direction));
                            dataView.SortDescriptions.Add(new SortDescription(secondarySort, direction));
                            dataView.Refresh();
                            lstbx_Files.ItemsSource = dataView;
                            break;
                        case 8:
                            ICollectionView linedataView = CollectionViewSource.GetDefaultView(lstbx_Lines.ItemsSource);
                            primarySort = headerClicked.Column.Header.ToString();
                            linedataView.SortDescriptions.Clear();
                            linedataView.SortDescriptions.Add(new SortDescription(primarySort, direction));
                            linedataView.Refresh();
                            lstbx_Lines.ItemsSource = linedataView;
                            break;
                        default:
                            return;
                    }

                    if (direction == ListSortDirection.Ascending)
                    {
                        headerClicked.Column.HeaderTemplate = Resources["HeaderTemplateArrowUp"] as DataTemplate;
                    }
                    else
                    {
                        headerClicked.Column.HeaderTemplate = Resources["HeaderTemplateArrowDown"] as DataTemplate;
                    }

                    // Remove arrow from previously sorted header
                    if (_lastHeaderClicked != null && _lastHeaderClicked != headerClicked)
                    {
                        _lastHeaderClicked.Column.HeaderTemplate = null;
                    }

                    _lastHeaderClicked = headerClicked;
                    _lastDirection = direction;
                }
            }
        }

        private void cmbbx_filterSpkrs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            e.Handled = true;
            Filter();
        }

        private void SaveCustomFileList()
        {
            if (FileListFilter.CustomFileList.IsEmpty())
            {
                MessageBox.Show("You cannot save an empty file list.", "Save File List", MessageBoxButton.OK);
                return;
            }

            string directory = Path.GetDirectoryName(CurrentDBPath);

            SaveFileDialog d = new()
            {
                Filter = $"*.txt|*.txt",
                InitialDirectory = directory,
                FileName = $"ADB_{CurrentGame}_*.txt",
                AddExtension = true
            };
            if (d.ShowDialog() == true)
            {
                TextWriter tw = new StreamWriter(d.FileName);
                foreach (KeyValuePair<int, string> file in FileListFilter.CustomFileList)
                {
                    tw.WriteLine($"{file.Value} {file.Key}");
                }
                tw.Close();
                MessageBox.Show("Done.");
            }
        }

        private void LoadCustomFileList()
        {
            string directory = Path.GetDirectoryName(CurrentDBPath);
            OpenFileDialog d = new()
            {
                Filter = $"*.txt|*.txt",
                InitialDirectory = directory,
                FileName = $"ADB_{CurrentGame}_*.txt",
                AddExtension = true
            };
            if (d.ShowDialog() == true)
            {
                TextReader tr = new StreamReader(d.FileName);
                string name = "";
                var nameslist = new List<string>();
                while ((name = tr.ReadLine()) != null)
                {
                    nameslist.Add(name);
                }

                var cdlg = MessageBox.Show($"Replace current list with these names:\n{string.Join("\n", nameslist)}", "Asset Database", MessageBoxButton.YesNo);
                if (cdlg == MessageBoxResult.No)
                    return;
                FileListFilter.CustomFileList.Clear();
                var errorlist = new List<string>();
                foreach (var n in nameslist)
                {
                    string[] parts = n.Split(' ');
                    if (parts.Length >= 2)
                    {
                        FileDirPair fdp = null;
                        int key = -1;
                        var (fileName, fileDir) = (parts[0], parts[1]);
                        if (parts.Length > 2 && int.TryParse(parts[2], out key) && key < FileListExtended.Count)
                        {
                            fdp = FileListExtended[key];
                            if (fdp.FileName != fileName || fdp.Directory != fileDir) fdp = null;
                        }

                        if (fdp is null)
                        {
                            fdp = FileListExtended.FirstOrDefault(t => t.FileName == fileName && t.Directory == fileDir);
                            key = FileListExtended.IndexOf(fdp);
                        }

                        if (fdp is not null)
                        {
                            FileListFilter.CustomFileList.Add(key, $"{fdp.FileName} {fdp.Directory}");
                            continue;
                        }
                    }
                    errorlist.Add(n);
                }

                if (!errorlist.IsEmpty())
                {
                    MessageBox.Show($"The following files are not in the {CurrentGame} database:\n{string.Join(", ", errorlist)}");
                }
            }
        }

        private void EditCustomFileList(object obj)
        {
            var action = obj as string;
            int FileKey = -1;
            switch (action)
            {
                case "Add":
                    if (lstbx_Usages.SelectedIndex >= 0 && currentView == 1)
                    {
                        var c = (ClassUsage)lstbx_Usages.SelectedItem;
                        FileKey = c.FileKey;
                    }
                    else if (GetSelectedPanelUsage(currentView) is IAssetUsage panelUsage)
                    {
                        FileKey = panelUsage.FileKey;
                    }
                    else if (currentView == 9 && lstbx_PlotUsages.SelectedIndex >= 0)
                    {
                        var pu = (PlotUsage)lstbx_PlotUsages.SelectedItem;
                        FileKey = pu.FileKey;
                    }
                    else if (lstbx_Files.SelectedIndex >= 0 && currentView == 0)
                    {
                        foreach (var fr in lstbx_Files.SelectedItems)
                        {
                            var fileref = (FileDirPair)fr;
                            FileKey = FileListExtended.IndexOf(fileref);
                            if (!FileListFilter.CustomFileList.ContainsKey(FileKey))
                            {
                                var file = FileListExtended[FileKey];
                                FileListFilter.CustomFileList.Add(FileKey, $"{file.FileName} {file.Directory}");
                            }
                        }
                        FileKey = -1;
                    }
                    if (!expander_CustomFiles.IsExpanded)
                        expander_CustomFiles.IsExpanded = true;
                    if (FileKey >= 0 && !FileListFilter.CustomFileList.ContainsKey(FileKey))
                    {
                        var file = FileListExtended[FileKey];
                        FileListFilter.CustomFileList.Add(FileKey, $"{file.FileName} {file.Directory}");
                    }
                    SortedDictionary<int, string> orderlist = new SortedDictionary<int, string>();
                    foreach (KeyValuePair<int, string> file in FileListFilter.CustomFileList)
                    {
                        orderlist.Add(file.Key, file.Value);
                    }
                    FileListFilter.CustomFileList.Clear();
                    FileListFilter.CustomFileList.AddRange(orderlist);
                    break;
                case "Remove":
                    if (lstbx_CustomFiles.SelectedIndex >= 0 && currentView == 0)
                    {
                        var cf = (KeyValuePair<int, string>)lstbx_CustomFiles.SelectedItem;
                        FileKey = cf.Key;
                    }
                    if (FileKey >= 0 && FileListFilter.CustomFileList.ContainsKey(FileKey))
                        FileListFilter.CustomFileList.Remove(FileKey);
                    break;
                case "Clear":
                    FileListFilter.CustomFileList.Clear();
                    break;
                default:
                    break;
            }
            Filter();
        }

        public void UpdateSelectedClassUsages()
        {
            if (ShowAllClassUsages)
            {
                SelectedClassUsages = SelectedClass?.Usages.OrderBy(u => u.FileKey).ToList();
            }
            else
            {
                SelectedClassUsages = SelectedClass?.Usages.OrderBy(u => u.FileKey).Aggregate(new List<ClassUsage>(), (list, usage) =>
                {
                    if (list.Count == 0 || usage.IsDefault || list[list.Count - 1].FileKey != usage.FileKey)
                    {
                        list.Add(usage);
                    }

                    return list;
                });
            }
        }

        #endregion

        #region Scan

        // 05/02/2025 - Add .sfar
        private static List<string> SupportedFileExtensions = new List<string> { ".u", ".upk", ".sfm", ".pcc", ".cnd", ".sfar" };

        private async void ScanGame()
        {
            string rootPath = MEDirectories.GetDefaultGamePath(CurrentGame);

            if (rootPath == null || !Directory.Exists(rootPath))
            {
                MessageBox.Show($"{CurrentGame} has not been found. Please check your Legendary Explorer settings");
                return;
            }

            rootPath = Path.GetFullPath(rootPath);

            string ShaderCacheName = CurrentGame.IsLEGame() ? "RefShaderCache-PC-D3D-SM5.upk" : "RefShaderCache-PC-D3D-SM3.upk";
            List<string> files = Directory.GetFiles(rootPath, "*.*", SearchOption.AllDirectories).Where(s => SupportedFileExtensions.Contains(Path.GetExtension(s.ToLower())) && !s.EndsWith(ShaderCacheName)).ToList();

            await dumpPackages(files, CurrentGame);
        }

        private async Task dumpPackages(List<string> files, MEGame game)
        {
            var beginTime = DateTime.Now;
            TopDock.IsEnabled = false;
            MidDock.IsEnabled = false;
            OverallProgressMaximum = files.Count;
            OverallProgressValue = 0;
            BusyBarInd = false;
            CurrentOverallOperationText = $"Generating Database...";
            bool scanCRC = menu_checkCRC.IsChecked;

            //Clear database
            ClearDataBase();
            CurrentDataBase.GenerationDate = beginTime.ToString();
            CurrentDataBase.DatabaseVersion = dbCurrentBuild;

            GeneratedDB.Clear();

            //Build filelists
            CurrentDataBase.ContentDir.Add("Unknown");
            var fileKeys = new List<(int, string)>();
            files = files.OrderBy(Path.GetFileName, StringComparer.InvariantCultureIgnoreCase).ToList();
            foreach (var f in files)
            {
                var ext = Path.GetExtension(f);
                if (ext != ".sfar")
                {
                    // File on disk.
                    var contdir = GetContentPath(new DirectoryInfo(f));
                    if (contdir == null)
                    {
                        continue;
                    }
                    var dirkey = CurrentDataBase.ContentDir.IndexOf(contdir.Name);
                    if (dirkey < 0)
                    {
                        dirkey = CurrentDataBase.ContentDir.Count;
                        CurrentDataBase.ContentDir.Add(contdir.Name);
                    }
                    var filekey = CurrentDataBase.FileList.Count;
                    CurrentDataBase.FileList.Add(new(Path.GetFileName(f), dirkey));
                    fileKeys.Add((filekey, f));
                }
                else
                {
                    // ME3 DLC package.
                    var contdir = GetContentPath(new DirectoryInfo(f));
                    if (contdir == null)
                    {
                        continue;
                    }
                    var dirkey = CurrentDataBase.ContentDir.IndexOf(contdir.Name);
                    if (dirkey < 0)
                    {
                        dirkey = CurrentDataBase.ContentDir.Count;
                        CurrentDataBase.ContentDir.Add(contdir.Name);
                    }

                    DLCPackage dlc = new DLCPackage(f);
                    foreach (var entry in dlc.Files.Where(s => SupportedFileExtensions.Contains(Path.GetExtension(s.FileName.ToLower()))))
                    {
                        var filekey = CurrentDataBase.FileList.Count;
                        CurrentDataBase.FileList.Add(new(Path.GetFileName(entry.FileName), dirkey));
                        fileKeys.Add((filekey, entry.FileName));
                        OverallProgressMaximum++;
                    }
                }
            }

            //Shuffle filekeys randomly to avoid localizations concurrently accessing
            //int n = fileKeys.Count;
            //var rng = new Random();
            //while (n > 1)
            //{
            //    n--;
            //    int k = rng.Next(n + 1);
            //    var value = fileKeys[k];
            //    fileKeys[k] = fileKeys[n];
            //    fileKeys[n] = value;
            //}

            List<FileDirPair> filesWithMounts = GetFilesWithMounts();
            GeneratedDB.FileMounts = filesWithMounts.Select(file => file.Mount).ToList();

            IsBusy = true;
            BusyHeader = $"Generating database for {CurrentGame}";
            ProcessingQueue = new ActionBlock<SingleFileScanner>(x =>
            {
                if (x.DumpCanceled)
                {
                    return;
                }
                x.DumpPackageFile(game, GeneratedDB);
                Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    BusyText = $"Scanned {OverallProgressValue}/{OverallProgressMaximum} files\n\n{GeneratedDB.GetProgressString()}";
                    OverallProgressValue++; //Concurrency 
                });
            }, new ExecutionDataflowBlockOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 4) });

            AllDumpingItems = new List<SingleFileScanner>();
            var scanOptions = new AssetDBScanOptions(scanCRC, CurrentDataBase.Localization);
            foreach (var fkey in fileKeys)
            {
                var threadtask = new SingleFileScanner(fkey.Item2, fkey.Item1, scanOptions);
                AllDumpingItems.Add(threadtask); //For setting cancelation value
                ProcessingQueue.Post(threadtask); // Post all items to the block
            }

            Exception caughtException = null;
            try
            {
                ProcessingQueue.Complete(); // Signal completion
                CommandManager.InvalidateRequerySuggested();
                await ProcessingQueue.Completion;
                isProcessing = true;
            }
            catch (Exception e)
            {
                caughtException = e;
            }
            finally
            {
                if (DumpCanceled)
                {
                    DumpCanceled = false;
                    BusyHeader = "Dump canceled. ";
                }
                else
                {
                    OverallProgressValue = 100;
                    OverallProgressMaximum = 100;
                    BusyHeader = "Dump completed. ";
                }

                TaskbarHelper.SetProgressState(TaskbarProgressBarState.NoProgress);
            }

            if (caughtException != null)
            {
                GeneratedDB.Clear();
                CurrentOverallOperationText = "Database generation failed";
                IsBusy = false;
                isProcessing = false;
                TopDock.IsEnabled = true;
                MidDock.IsEnabled = true;
                throw caughtException;
            }

            BusyHeader += "Collating and sorting the database";
            BusyText = "Please wait...";
            BusyBarInd = true;
            CommandManager.InvalidateRequerySuggested();

            AssetDB pdb = await Task.Run(GeneratedDB.CollateDataBase);
            GeneratedDB.Clear();
            //Add and sort Classes
            CurrentDataBase.AddRecords(pdb);

            FileListExtended.AddRange(filesWithMounts);

            AssetFilters.MaterialFilter.LoadFromDatabase(CurrentDataBase);
            Settings.AssetDBGame = CurrentDataBase.Game.ToString();
            isProcessing = false;
            SaveDatabase();
            TopDock.IsEnabled = true;
            MidDock.IsEnabled = true;
            IsBusy = false;
            var elapsed = DateTime.Now - beginTime;
            MessageBox.Show(this, $"{CurrentGame} Database generated in {elapsed:mm\\:ss}");
            MemoryAnalyzer.ForceFullGC(true);
            // 08/27/2023 - Removed !IsGame1() check on GetConvoLinesBackground()
            GetConvoLinesBackground();
            CurrentDataBase.PlotUsages.LoadPlotPaths(game);
        }

        private void CancelDump(object obj)
        {
            DumpCanceled = true;
            AllDumpingItems?.ForEach(x => x.DumpCanceled = true);
            CommandManager.InvalidateRequerySuggested(); //Refresh commands
        }

        public void CopyUsagesFromPanel(AssetUsagesPanel panel)
        {
            if (FileListExtended == null || !FileListExtended.Any())
                return;

            if (panel.UsagesSource is not IEnumerable<IAssetUsage> usages)
                return;

            var text = string.Join("\n", usages.Select(x => FileListExtended[x.FileKey]?.FileName).Distinct());
            if (text != null)
            {
                try
                {
                    Clipboard.SetText(text);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(ex.Message, "Error copying to clipboard", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }

        private IAssetUsage GetSelectedPanelUsage(int view)
        {
            return view switch
            {
                2 => materialsUsagesPanel.SelectedItem as IAssetUsage,
                3 => meshesUsagesPanel.SelectedItem as IAssetUsage,
                4 => texturesUsagesPanel.SelectedItem as IAssetUsage,
                5 => animationsUsagesPanel.SelectedItem as IAssetUsage,
                6 => vfxUsagesPanel.SelectedItem as IAssetUsage,
                7 => guiUsagesPanel.SelectedItem as IAssetUsage,
                8 => linesUsagesPanel.SelectedItem as IAssetUsage,
                10 => faceFXUsagesPanel.SelectedItem as IAssetUsage,
                11 => wwiseBanksUsagesPanel.SelectedItem as IAssetUsage,
                _ => null
            };
        }


        private void Animation_PlayInAssetViewer(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement elem && elem.DataContext is AnimationRecord ar)
            {
                var usage = ar.AssetUsages.First();
                var fpath = GetFilePath(usage.FileKey);
                if (GameController.IsGameOpen(CurrentGame) && File.Exists(fpath))
                {
                    Debug.WriteLine($"File exists: {fpath}");
                    using var package = MEPackageHandler.OpenMEPackage(fpath);
                    if (package.TryGetUExport(usage.UIndex, out var export) && AssetViewerWindow.SupportsAsset(export))
                    {
                        AssetViewerWindow.PreviewAsset(export);
                    }
                }
                else
                {
                    Debug.WriteLine($"File doesn't exist: {fpath}");
                }
            }
        }

        private void VFX_PlayInAssetViewer(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement elem && elem.DataContext is ParticleSysRecord psr)
            {
                var usage = psr.AssetUsages.First();
                var fpath = GetFilePath(usage.FileKey);
                if (GameController.IsGameOpen(CurrentGame) && File.Exists(fpath))
                {
                    Debug.WriteLine($"File exists: {fpath}");
                    using var package = MEPackageHandler.OpenMEPackage(fpath);
                    if (package.TryGetUExport(usage.UIndex, out var export) && AssetViewerWindow.SupportsAsset(export))
                    {
                        AssetViewerWindow.PreviewAsset(export);
                    }
                }
                else
                {
                    Debug.WriteLine($"File doesn't exist: {fpath}");
                }
            }
        }

        private void Mesh_PlayInAssetViewer(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement elem && elem.DataContext is MeshRecord psr)
            {
                var usage = psr.AssetUsages.First();
                var fpath = GetFilePath(usage.FileKey);
                if (GameController.IsGameOpen(CurrentGame) && File.Exists(fpath))
                {
                    Debug.WriteLine($"File exists: {fpath}");
                    using var package = MEPackageHandler.OpenMEPackage(fpath);
                    if (package.TryGetUExport(usage.UIndex, out var export) && AssetViewerWindow.SupportsAsset(export))
                    {
                        AssetViewerWindow.PreviewAsset(export);
                    }
                }
                else
                {
                    Debug.WriteLine($"File doesn't exist: {fpath}");
                }
            }
        }

        private void SelectedMaterial_Changed(object sender, SelectionChangedEventArgs e)
        {
            MaterialEditorExportLoader_Control?.UnloadExport();
            if (sender is ListBoxScroll lbs && lbs.SelectedItem is MaterialRecord mr)
            {
                var usage = mr.Usages.FirstOrDefault();
                if (usage != null)
                {
                    var (fileListIndex, expUIndex, _) = usage;
                    string filePath = GetFilePath(fileListIndex);
                    using var pcc = fetchPackage(filePath, fileListIndex, null);
                    if (pcc != null)
                    {
                        if (pcc.IsUExport(expUIndex) && pcc.GetUExport(expUIndex) is ExportEntry exp && MaterialEditorExportLoader_Control.CanParse(exp))
                        {
                            MaterialEditorExportLoader_Control.LoadExport(exp);
                        }

                    }
                    else
                    {
                        MessageBox.Show($"File not found: {filePath}");
                    }
                }
            }
        }

        private void Material_LoadInLiveMaterialEditor(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement elem && elem.DataContext is MaterialRecord mr && LELiveLevelEditorWindow.Instance(CurrentGame) != null)
            {
                var usage = mr.AssetUsages.First();
                var fpath = GetFilePath(usage.FileKey);
                if (GameController.IsGameOpen(CurrentGame) && File.Exists(fpath))
                {
                    using var package = MEPackageHandler.OpenMEPackage(fpath);
                    if (package.TryGetUExport(usage.UIndex, out var export))
                    {
                        LELiveLevelEditorWindow.Instance(CurrentGame).SetCustomMaterial(export);
                    }
                }
                else
                {
                    Debug.WriteLine($"File doesn't exist: {fpath}");
                }
            }
        }

        private DirectoryInfo GetContentPath(DirectoryInfo directory)
        {
            if (directory == null)
            {
                return null;
            }
            var parent = directory.Parent;
            if (!directory.Name.StartsWith("Cooked"))
            {
                return GetContentPath(parent);
            }
            else
            {
                return parent;
            }
        }

        #endregion
    }

    public class FileIndexToNameConverter : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            int fileindex = (int)values[0];
            var listofFiles = values[1] as ObservableCollectionExtended<AssetDatabaseWindow.FileDirPair>;
            if (listofFiles == null || fileindex < 0 || fileindex >= listofFiles.Count || listofFiles.Count == 0)
            {
                return "Error: file name not found";
            }
            var export = (int)values[2];
            (string fileName, string directory, int mount) = listofFiles[fileindex];
            return $"{fileName}  # {export}   {directory} ";
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        {
            return null; //not needed
        }
    }
}
