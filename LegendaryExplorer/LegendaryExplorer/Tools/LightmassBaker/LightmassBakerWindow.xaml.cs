using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using LegendaryExplorer.Lightmaps.Game;
using LegendaryExplorer.Lightmaps.Lightmass;
using LegendaryExplorer.Misc;
using LegendaryExplorer.SharedUI.Bases;
using LegendaryExplorerCore.Misc;
using LegendaryExplorerCore.Packages;
using Microsoft.Win32;
using Microsoft.WindowsAPICodePack.Dialogs;

namespace LegendaryExplorer.Tools.LightmassBaker;

public class BakeFileItem : NotifyPropertyChangedBase
{
    public string Path { get; }
    public string FileName => System.IO.Path.GetFileName(Path);
    public string Folder => System.IO.Path.GetDirectoryName(Path);

    private bool editable;
    /// <summary>Whether the file is baked. Unticking it keeps <see cref="SelectedActors"/> for when it's ticked again</summary>
    public bool Editable
    {
        get => editable;
        set
        {
            if (SetProperty(ref editable, value)) NotifyActorsChanged();
        }
    }

    private List<string> selectedActors;
    /// <summary>The actors to bake (<see cref="LightmassBakeJobFile.Actors"/>): null for every actor, empty for none</summary>
    public IReadOnlyList<string> SelectedActors => selectedActors;
    public bool HasActorFilter => selectedActors != null;
    public bool HasActiveActorFilter => Editable && HasActorFilter;

    public string ActorsSummary => !Editable ? "Context only"
        : !HasActorFilter ? "All"
        : $"{selectedActors.Count} {(selectedActors.Count == 1 ? "actor" : "actors")}";

    public string ActorsToolTip
    {
        get
        {
            if (!Editable)
                return HasActorFilter ? $"This file only casts shadows and bounces light. Its {selectedActors.Count} selected actors are kept for when it's baked again."
                    : "This file only casts shadows and bounces light.";
            if (!HasActorFilter) return "Every bakeable actor in this file will be baked.";
            const int maxListed = 15;
            var names = selectedActors.Take(maxListed).Select(p =>
            {
                int dot = p.LastIndexOf('.');
                return dot >= 0 && dot + 1 < p.Length ? p[(dot + 1)..] : p;
            });
            string summary = string.Join("\n", names);
            if (selectedActors.Count > maxListed) summary += $"\n... and {selectedActors.Count - maxListed} more";
            return $"Baking only {selectedActors.Count} selected {(selectedActors.Count == 1 ? "actor" : "actors")} (all others only shadow and bounce light):\n{summary}";
        }
    }

    /// <param name="actors">Null bakes every actor</param>
    public void SetSelectedActors(IEnumerable<string> actors)
    {
        selectedActors = LightmassBakeJob.NormalizeActorFilter(actors);
        OnPropertyChanged(nameof(SelectedActors));
        OnPropertyChanged(nameof(HasActorFilter));
        NotifyActorsChanged();
    }

    private void NotifyActorsChanged()
    {
        OnPropertyChanged(nameof(HasActiveActorFilter));
        OnPropertyChanged(nameof(ActorsSummary));
        OnPropertyChanged(nameof(ActorsToolTip));
    }

    /// <param name="actors">Null bakes every actor</param>
    public BakeFileItem(string path, bool editable, IEnumerable<string> actors = null)
    {
        Path = path;
        this.editable = editable;
        selectedActors = LightmassBakeJob.NormalizeActorFilter(actors);
    }
}

/// <summary>
/// Builds a level's static lighting with Lightmass (<see cref="LightmassBakeJob"/>), separately from the Level Editor so a bake
/// doesn't share the machine with a renderer. Baked packages are previewed before the user saves or discards them.
/// </summary>
public partial class LightmassBakerWindow : TrackingNotifyPropertyChangedWindowBase
{
    public ObservableCollectionExtended<BakeFileItem> Files { get; } = [];

    public IReadOnlyDictionary<LightAssignmentPolicy, string> AssignmentPolicies { get; } = Enum.GetValues<LightAssignmentPolicy>().ToDictionary(p => p, p => p.Describe());
    private LightAssignmentPolicy assignmentPolicy = LightAssignmentPolicy.RecomputeAssignments;
    public LightAssignmentPolicy AssignmentPolicy
    {
        get => assignmentPolicy;
        set { if (SetProperty(ref assignmentPolicy, value)) ScheduleValidation(); }
    }

    public IReadOnlyList<LightmassQuality> Qualities { get; } = Enum.GetValues<LightmassQuality>();

    private LightmassQuality quality = LightmassQuality.Preview;
    public LightmassQuality Quality { get => quality; set => SetProperty(ref quality, value); }

    /// <summary>In the enum's order (a dictionary's enumeration order isn't defined).</summary>
    public IReadOnlyList<KeyValuePair<LightmapTextureFormat, string>> TextureFormats { get; } =
        Enum.GetValues<LightmapTextureFormat>().Select(f => KeyValuePair.Create(f, f.Describe())).ToList();

    private LightmapTextureFormat textureFormat = LightmapTextureFormats.Default;
    public LightmapTextureFormat TextureFormat { get => textureFormat; set => SetProperty(ref textureFormat, value); }

    private string tfcName = "Textures_DLC_MOD_LEXLightmaps";
    public string TfcName { get => tfcName; set { if (SetProperty(ref tfcName, value)) ScheduleValidation(); } }

    private bool saveInPlace = true;
    public bool SaveInPlace
    {
        get => saveInPlace;
        set
        {
            if (SetProperty(ref saveInPlace, value))
            {
                OnPropertyChanged(nameof(SaveToFolder));
                ScheduleValidation();
            }
        }
    }
    public bool SaveToFolder => !SaveInPlace;

    private string outputDirectory;
    public string OutputDirectory { get => outputDirectory; set { if (SetProperty(ref outputDirectory, value)) ScheduleValidation(); } }

    private string udkBinaries = LightmassBakeJob.DefaultUdkBinaries;
    public string UdkBinaries { get => udkBinaries; set { if (SetProperty(ref udkBinaries, value)) ScheduleValidation(); } }

    private string problems = "";
    public string Problems { get => problems; private set => SetProperty(ref problems, value); }

    private string warnings = "";
    public string Warnings { get => warnings; private set => SetProperty(ref warnings, value); }

    private string status = "";
    public string Status { get => status; private set => SetProperty(ref status, value); }

    private string bakeState = "Ready";
    public string BakeState { get => bakeState; private set => SetProperty(ref bakeState, value); }

    private double bakeProgress;
    public double BakeProgress { get => bakeProgress; private set => SetProperty(ref bakeProgress, value); }

    private bool isBaking;
    public bool IsBaking
    {
        get => isBaking;
        private set
        {
            if (SetProperty(ref isBaking, value))
            {
                OnPropertyChanged(nameof(IsIdle));
                OnPropertyChanged(nameof(CanBake));
                OnPropertyChanged(nameof(CanReview));
                OnPropertyChanged(nameof(CanCancel));
            }
        }
    }
    public bool IsIdle => !IsBaking && pendingPreview == null;
    public bool CanReview => !IsBaking && pendingPreview != null && previewWindow == null;
    public bool CanCancel => IsBaking && cancellation != null;

    private LightmassBakePreview pendingPreview;
    private LevelEditor.LevelEditor previewWindow;

    private void UpdatePreviewState()
    {
        OnPropertyChanged(nameof(IsIdle));
        OnPropertyChanged(nameof(CanBake));
        OnPropertyChanged(nameof(CanReview));
    }

    private bool hasProblems = true;
    public bool CanBake => IsIdle && !hasProblems;

    private CancellationTokenSource cancellation;

    /// <summary>The files whose Bake checkbox is watched. Kept apart from <see cref="Files"/>, whose Reset events don't say what was removed.</summary>
    private readonly HashSet<BakeFileItem> watchedFiles = [];

    /// <summary>Validation reads the disk (the files, SwarmAgent.exe's version), so typing and adding files only schedule it.</summary>
    private readonly DispatcherTimer validationTimer;

    public LightmassBakerWindow() : base("Lightmass Baker", true)
    {
        DataContext = this;
        validationTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(300) };
        validationTimer.Tick += (_, _) => Validate();
        Files.CollectionChanged += (_, _) =>
        {
            foreach (var item in watchedFiles.Except(Files).ToList())
            {
                item.PropertyChanged -= File_PropertyChanged;
                watchedFiles.Remove(item);
            }
            foreach (var item in Files.Where(watchedFiles.Add)) item.PropertyChanged += File_PropertyChanged;
            ScheduleValidation();
        };
        InitializeComponent();
        Validate();
    }

    /// <summary>A window with these files in the list, e.g. the Level Editor's (whose read-only files only shadow).</summary>
    public LightmassBakerWindow(IEnumerable<(string Path, bool Editable)> files) : this()
    {
        AddFiles(files);
    }

    /// <summary>A window with these files and optional per-file actor subsets (InstancedFullPaths) pre-populated.</summary>
    public LightmassBakerWindow(IEnumerable<(string Path, bool Editable, IReadOnlyList<string> Actors)> files) : this()
    {
        AddFiles(files);
    }

    private void File_PropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        ScheduleValidation();
        if (e.PropertyName is nameof(BakeFileItem.Editable) or nameof(BakeFileItem.SelectedActors))
            UpdateFileSelectionCommands();
    }

    private void ScheduleValidation()
    {
        validationTimer.Stop();
        validationTimer.Start();
    }

    public void AddFiles(IEnumerable<(string Path, bool Editable)> files) =>
        AddFiles(files.Select(f => (f.Path, f.Editable, (IReadOnlyList<string>)null)));

    public void AddFiles(IEnumerable<(string Path, bool Editable, IReadOnlyList<string> Actors)> files) =>
        AddFilesCore(files, showRejectedMessage: false);

    /// <summary>
    /// Adds the files that aren't in the list yet, apart from packages of other games than the Legendary Edition's. One that isn't a path, doesn't
    /// exist or can't be read is added for the bake to report (<see cref="LightmassBakeJob.Problems"/>).
    /// </summary>
    /// <returns>The packages of other games left out, each with its game</returns>
    internal List<string> AddFilesCore(IEnumerable<(string Path, bool Editable, IReadOnlyList<string> Actors)> files, bool showRejectedMessage)
    {
        var known = Files.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = new List<BakeFileItem>();
        var rejected = new List<string>();
        foreach (var (path, editable, actors) in files)
        {
            // GetFullPath only refuses an empty path or one with a null character
            string full = string.IsNullOrWhiteSpace(path) || path.Contains('\0') ? path ?? "" : Path.GetFullPath(path);
            if (!known.Add(full)) continue;
            if (File.Exists(full) && LightmassBakeJob.TryReadPackageGame(full) is { } game && !game.IsLEGame())
            {
                rejected.Add($"{Path.GetFileName(full)} ({game})");
                continue;
            }
            added.Add(new BakeFileItem(full, editable, actors));
        }
        if (added.Count > 0) Files.AddRange(added);
        if (rejected.Count > 0 && showRejectedMessage)
            MessageBox.Show(this, $"Only Legendary Edition (LE1, LE2, LE3) levels can be baked.\n\nLeft out:\n{string.Join("\n", rejected)}",
                "Lightmass Baker", MessageBoxButton.OK, MessageBoxImage.Warning);
        return rejected;
    }

    /// <summary>Not shown in the window: kept from the opened job.</summary>
    private bool bioWareLightmassSettings = true;

    private LightmassBakeJob ToJob() => new()
    {
        Files = Files.Select(f => new LightmassBakeJobFile
        {
            Path = f.Path,
            Editable = f.Editable,
            Actors = f.SelectedActors?.ToList(),
        }).ToList(),
        Quality = Quality,
        TextureFormat = TextureFormat,
        AssignmentPolicy = AssignmentPolicy,
        BioWareLightmassSettings = bioWareLightmassSettings,
        TfcName = TfcName,
        UdkBinaries = UdkBinaries,
        OutputDirectory = SaveInPlace || string.IsNullOrWhiteSpace(OutputDirectory) ? null : OutputDirectory,
    };

    private void LoadJob(LightmassBakeJob job)
    {
        Files.ClearEx();
        var rejected = AddFilesCore(job.Files.Select(f => (f.Path, f.Editable, (IReadOnlyList<string>)f.Actors)), showRejectedMessage: IsLoaded);
        Quality = job.Quality;
        TextureFormat = job.TextureFormat;
        AssignmentPolicy = job.AssignmentPolicy;
        bioWareLightmassSettings = job.BioWareLightmassSettings;
        TfcName = job.TfcName;
        UdkBinaries = job.ResolvedUdkBinaries;
        OutputDirectory = job.OutputDirectory;
        SaveInPlace = string.IsNullOrWhiteSpace(job.OutputDirectory);
        BakeState = "Ready";
        BakeProgress = 0;
        Status = rejected.Count > 0
            ? $"Left out {rejected.Count} {(rejected.Count == 1 ? "file" : "files")} of another game than the Legendary Edition's: saving the job drops them."
            : "";
    }

    private void Validate()
    {
        validationTimer.Stop();
        var job = ToJob();
        var found = job.Problems();
        if (string.IsNullOrWhiteSpace(UdkBinaries)) found.Add("Choose UDK's Binaries folder.");
        if (SaveToFolder && string.IsNullOrWhiteSpace(OutputDirectory)) found.Add("Choose the folder to save the baked files to.");
        hasProblems = found.Count > 0;
        Problems = string.Join("\n", found);
        Warnings = string.Join("\n", job.Warnings());
        OnPropertyChanged(nameof(CanBake));
    }

    #region File list

    private void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dialog = AppDirectories.GetOpenPackageDialog("Add level files");
        dialog.Multiselect = true;
        if (dialog.ShowDialog(this) == true)
            AddFilesCore(dialog.FileNames.Select(f => (f, true, (IReadOnlyList<string>)null)), showRejectedMessage: true);
    }

    private void AddStreamingLevels_Click(object sender, RoutedEventArgs e)
    {
        var persistent = Files.ToList();
        if (persistent.Count == 0)
        {
            MessageBox.Show(this, "Add a persistent level first: its streaming levels are the ones added.", "Lightmass Baker");
            return;
        }
        int before = Files.Count;
        var discovered = new List<string>();
        try
        {
            foreach (var p in persistent)
                discovered.AddRange(LightmassBakeJob.StreamingLevels(p.Path));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Couldn't read the streaming levels:\n{ex.Message}", "Lightmass Baker", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        var rejected = discovered.Count > 0
            ? AddFilesCore(discovered.Select(path => (path, true, (IReadOnlyList<string>)null)), showRejectedMessage: true)
            : [];
        int added = Files.Count - before;
        Status = rejected.Count > 0
            ? $"Added {added} streaming {(added == 1 ? "level" : "levels")}; left out {rejected.Count} of another game."
            : $"Added {added} streaming {(added == 1 ? "level" : "levels")}.";
    }

    public bool CanSelectActors => FilesGrid?.SelectedItems.Count == 1
        && FilesGrid.SelectedItems[0] is BakeFileItem;

    public bool CanClearActorFilter => FilesGrid?.SelectedItems.OfType<BakeFileItem>().Any(f => f.HasActiveActorFilter) == true;

    private void UpdateFileSelectionCommands()
    {
        OnPropertyChanged(nameof(CanSelectActors));
        OnPropertyChanged(nameof(CanClearActorFilter));
    }

    private void FilesGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateFileSelectionCommands();

    private void FilesGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!IsIdle || e.ChangedButton != MouseButton.Left) return;
        // Ignore double-clicks on checkboxes or column headers.
        for (var dep = e.OriginalSource as DependencyObject; dep != null;
             dep = dep is Visual or Visual3D ? VisualTreeHelper.GetParent(dep) : LogicalTreeHelper.GetParent(dep))
        {
            if (dep is CheckBox) return;
            if (dep is DataGridRow row && row.Item is BakeFileItem item)
            {
                OpenActorSelector(item);
                e.Handled = true;
                return;
            }
        }
    }

    private void SelectActors_Click(object sender, RoutedEventArgs e)
    {
        if (FilesGrid.SelectedItems.Count == 1 && FilesGrid.SelectedItems[0] is BakeFileItem item)
            OpenActorSelector(item);
    }

    private void OpenActorSelector(BakeFileItem item)
    {
        if (!File.Exists(item.Path))
        {
            MessageBox.Show(this, $"{item.Path} doesn't exist.", "Lightmass Baker", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var dialog = new BakeActorSelectorDialog(item.Path, item.SelectedActors) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        item.SetSelectedActors(dialog.SelectedActors);
        item.Editable = true;
    }

    private void ClearActorFilter_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in FilesGrid.SelectedItems.OfType<BakeFileItem>().ToList())
            item.SetSelectedActors(null);
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in FilesGrid.SelectedItems.OfType<BakeFileItem>().ToList()) Files.Remove(item);
    }

    private void Clear_Click(object sender, RoutedEventArgs e) => Files.ClearEx();

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        bool ok = IsIdle && e.Data.GetDataPresent(DataFormats.FileDrop)
                  && ((string[])e.Data.GetData(DataFormats.FileDrop)).Any(f => Path.GetExtension(f).Equals(".pcc", StringComparison.OrdinalIgnoreCase));
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (!IsIdle || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        var files = (string[])e.Data.GetData(DataFormats.FileDrop);
        AddFilesCore(files.Where(f => Path.GetExtension(f).Equals(".pcc", StringComparison.OrdinalIgnoreCase))
            .Select(f => (f, true, (IReadOnlyList<string>)null)), showRejectedMessage: true);
    }

    #endregion

    #region Settings and jobs

    private string PickFolder(string title, string initial)
    {
        var dialog = new CommonOpenFileDialog(title) { IsFolderPicker = true, InitialDirectory = initial };
        return dialog.ShowDialog(this) == CommonFileDialogResult.Ok ? dialog.FileName : null;
    }

    private void BrowseOutput_Click(object sender, RoutedEventArgs e)
    {
        if (PickFolder("Select the folder to save the baked files to", OutputDirectory) is { } folder) OutputDirectory = folder;
    }

    private void BrowseUdk_Click(object sender, RoutedEventArgs e)
    {
        if (PickFolder("Select UDK's Binaries folder (February 2015 UDK)", UdkBinaries) is { } folder) UdkBinaries = folder;
    }

    private const string JobFilter = "Lightmass bake job (*.json)|*.json";

    private void NewJob_Click(object sender, RoutedEventArgs e) => LoadJob(new LightmassBakeJob());

    private void OpenJob_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = JobFilter, Title = "Open bake job" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            LoadJob(LightmassBakeJob.Load(dialog.FileName));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Couldn't open the job:\n{ex.Message}", "Lightmass Baker", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SaveJob_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = JobFilter, Title = "Save bake job", FileName = Files.FirstOrDefault()?.FileName is { } first ? Path.ChangeExtension(first, ".json") : "" };
        if (dialog.ShowDialog(this) == true) ToJob().Save(dialog.FileName);
    }

    #endregion

    #region Bake

    private async void Bake_Click(object sender, RoutedEventArgs e)
    {
        Validate();
        if (!CanBake) return;
        var job = ToJob();
        LogBox.Clear();
        BakeProgress = 0;
        BakeState = "Bake in progress...";
        Status = "Starting...";
        IsBaking = true;
        cancellation = new CancellationTokenSource();
        OnPropertyChanged(nameof(CanCancel));
        var start = DateTime.Now;
        void AppendLog(string message)
        {
            LogBox.AppendText($"[{DateTime.Now - start:hh\\:mm\\:ss}] {message}\n");
            LogBox.ScrollToEnd();
            if (IsBaking && cancellation?.IsCancellationRequested != true) Status = message;
        }
        void Log(string message)
        {
            if (Dispatcher.CheckAccess()) AppendLog(message);
            else Dispatcher.InvokeAsync(() => AppendLog(message));
        }
        foreach (string warning in job.Warnings()) Log($"Warning: {warning}");
        try
        {
            var token = cancellation.Token;
            pendingPreview = await Task.Run(() => job.Prepare(Log, token));
            var result = pendingPreview.Result;
            foreach (string line in LightmassBakeReport.Summary(result, preview: true).Split('\n')) Log(line);
            if (!pendingPreview.HasChanges)
            {
                pendingPreview.Dispose();
                pendingPreview = null;
                Status = "Done: no lighting changes to preview.";
            }
            else if (result.Rewrites.Count == 0)
            {
                Status = "No lighting changed, but the levels' marks of what's changed since their last bake were cleared. Save to keep that.";
                LogBox.AppendText("The levels have not been saved to their destination.\n");
            }
            else
            {
                Status = result.Complete ? "Ready to preview. Save or discard after inspecting the lighting."
                    : $"Ready to preview; {result.FailedTasks + result.MissingMappings} lightmaps weren't baked and keep their original lighting.";
                LogBox.AppendText("The baked files and texture cache have not been saved to their destination.\n");
            }
            UpdatePreviewState();
            BakeState = Status;
            BakeProgress = 100;
        }
        catch (OperationCanceledException)
        {
            Log("Cancelled. Nothing was saved.");
            Status = BakeState = "Cancelled";
        }
        catch (Exception ex)
        {
            Log($"Failed: {ex}");
            Status = $"Failed: {ex.Message}";
            BakeState = "Bake failed. See the log for details.";
        }
        finally
        {
            cancellation.Dispose();
            cancellation = null;
            IsBaking = false;
            Validate();
        }
        // Nothing to look at when only marks of what's changed since the last bake were cleared
        if (pendingPreview is { Result.Rewrites.Count: > 0 }) await ShowPreviewAsync();
    }

    private async void Preview_Click(object sender, RoutedEventArgs e) => await ShowPreviewAsync();

    private async Task ShowPreviewAsync()
    {
        if (!CanReview) return;
        try
        {
            previewWindow = new LevelEditor.LevelEditor(readOnlyPreview: true) { Owner = this };
            previewWindow.Closed += (_, _) =>
            {
                previewWindow = null;
                UpdatePreviewState();
            };
            UpdatePreviewState();
            previewWindow.Show();
            await previewWindow.LoadBakePreviewAsync(pendingPreview.Levels, pendingPreview.ReadPreviewTexture);
        }
        catch (Exception ex)
        {
            previewWindow?.Close();
            Status = $"Preview couldn't be opened: {ex.Message}";
            LogBox.AppendText(Status + "\n");
            UpdatePreviewState();
        }
    }

    private async void SaveBake_Click(object sender, RoutedEventArgs e)
    {
        if (!CanReview) return;
        if (SaveInPlace && MessageBox.Show(this, "Save the previewed lighting over the original files?", "Lightmass Baker",
                MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        IsBaking = true;
        BakeState = "Saving lighting...";
        try
        {
            await Task.Run(() => pendingPreview.Save(message => Dispatcher.InvokeAsync(() =>
            {
                Status = message;
                LogBox.AppendText(message + "\n");
                LogBox.ScrollToEnd();
            })));
            var result = pendingPreview.Result;
            Status = BakeState = result.Complete ? $"Saved {result.SavedFiles.Count} files."
                : $"Saved {result.SavedFiles.Count} files; {result.FailedTasks + result.MissingMappings} lightmaps keep their original lighting.";
            LogBox.AppendText(Status + "\n");
            pendingPreview.Dispose();
            pendingPreview = null;
        }
        catch (Exception ex)
        {
            Status = BakeState = $"Save failed: {ex.Message}";
            LogBox.AppendText($"{Status}\n{pendingPreview.Result.SavedFiles.Count} files have been saved. The prepared bake is retained for retry.\n");
        }
        finally
        {
            IsBaking = false;
            UpdatePreviewState();
            Validate();
        }
    }

    private void Discard_Click(object sender, RoutedEventArgs e)
    {
        if (!CanReview) return;
        bool partiallySaved = pendingPreview.Result.SavedFiles.Count > 0;
        pendingPreview.Dispose();
        pendingPreview = null;
        Status = BakeState = partiallySaved ? "Preview discarded. Files already saved were kept." : "Preview discarded. No level files were saved.";
        LogBox.AppendText(Status + "\n");
        BakeProgress = 0;
        UpdatePreviewState();
        Validate();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (cancellation is { IsCancellationRequested: false })
        {
            cancellation.Cancel();
            BakeState = "Cancelling...";
            Status = "Cancelling...";
        }
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        if (IsBaking)
        {
            MessageBox.Show(this, "A bake is running. Cancel it, or wait for it to finish, before closing.", "Lightmass Baker");
            e.Cancel = true;
            return;
        }
        if (pendingPreview != null)
        {
            if (MessageBox.Show(this, "Discard the pending lighting preview and close? Any files already saved will be kept.",
                    "Lightmass Baker", MessageBoxButton.OKCancel) != MessageBoxResult.OK)
            {
                e.Cancel = true;
                return;
            }
            previewWindow?.Close();
            if (previewWindow != null) { e.Cancel = true; return; }
            pendingPreview.Dispose();
            pendingPreview = null;
        }
        validationTimer.Stop();
    }

    #endregion
}
