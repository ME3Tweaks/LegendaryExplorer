using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LegendaryExplorer.SharedUI.Bases;
using LegendaryExplorer.Tools.AssetDatabase;
using LegendaryExplorer.Tools.MaterialEditor;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// Picks an asset of a kind for a file being edited, from the file's own entries and every asset of the kind in the game that the asset database lists,
/// marked with where each is, with search and a preview. The highlighted asset is opened and checked as its use asks. One in another file is chosen by
/// that file and its path (<see cref="AssetReference"/>), which the editor then keeps, as a copy in a package of its own unless the file can import it
/// (<see cref="AssetPackages.Keep"/>): choosing it adds nothing to the file, and a commit copies it in (<see cref="AssetPorting"/>)
/// </summary>
public partial class AssetPickerWindow : TrackingNotifyPropertyChangedWindowBase
{
    /// <summary>
    /// The asset chosen, an entry of <see cref="AssetPickRequest.Destination"/> or another file's export, as <paramref name="keep"/> keeps it, or null if none
    /// was. If the game's asset database is missing or out of date, it asks to rebuild it, unless its game is in <paramref name="declinedDatabasePrompts"/>;
    /// it adds the game when that's declined
    /// </summary>
    /// <param name="keep">What a choice is kept as, once Use is pressed. If it fails, its error is the choice's problem, and another can be chosen</param>
    public static AssetReference Pick(Window owner, ISet<MEGame> declinedDatabasePrompts, AssetPickRequest request, Func<AssetReference, AssetReference> keep)
    {
        var window = new AssetPickerWindow(request, declinedDatabasePrompts, keep) { Owner = owner };
        return window.ShowDialog() == true ? window.chosen : null;
    }

    private const int MaxCachedPackages = 12;

    private readonly AssetPickRequest request;
    private readonly ISet<MEGame> declinedDatabasePrompts;
    private readonly Func<AssetReference, AssetReference> keep;
    private readonly AssetPreviewScene preview = new();
    private readonly MaterialGraphTexturePreviews texturePreviews;
    private ImageSource textureImage;
    public ImageSource TextureImage { get => textureImage; private set => SetProperty(ref textureImage, value); }
    private readonly DispatcherTimer searchTimer;
    private List<AssetChoice> choices = [];
    //the export previewed, to show again on another shape
    private ExportEntry previewed;
    private CancellationTokenSource selectionCancellation;
    //what the highlighted choice refers to, once it's been opened and can be used, and what was chosen
    private AssetReference usable, chosen;
    private bool closed;

    private AssetPickerWindow(AssetPickRequest request, ISet<MEGame> declinedDatabasePrompts, Func<AssetReference, AssetReference> keep) : base("Asset Picker", false, followAppTheme: false)
    {
        this.request = request;
        texturePreviews = new(request.Destination, 256);
        this.declinedDatabasePrompts = declinedDatabasePrompts;
        this.keep = keep;
        PickTitle = request.Title;
        IsMaterialPick = request.Kind is AssetKind.Material or AssetKind.DecalMaterial;
        IsMeshPick = request.Kind is AssetKind.Mesh;
        //a decal is projected onto surfaces, so its material is seen flat
        shape = request.Kind is AssetKind.DecalMaterial ? PreviewShape.Plane : PreviewShape.Sphere;
        searchTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(150), DispatcherPriority.Normal, (_, _) => ApplySearch(), Dispatcher);
        searchTimer.Stop();
        Status = $"Listing this file's {Noun(2)}…";
        DataContext = this;
        InitializeComponent();
        EditorTitleBar.Apply(this);
        PreviewViewer.Context = preview.Context;
        Loaded += (_, _) =>
        {
            //the control starts with rendering off
            PreviewViewer.SetShouldRender(true);
            SearchBox.Focus();
            //once shown, since it may ask to rebuild the database
            LoadCatalog();
        };
    }

    public string PickTitle { get; }

    private string query = "";
    public string Query
    {
        get => query;
        set
        {
            if (!SetProperty(ref query, value ?? "")) return;
            searchTimer.Stop();
            searchTimer.Start();
        }
    }

    private IReadOnlyList<AssetChoice> visibleChoices = [];
    public IReadOnlyList<AssetChoice> VisibleChoices { get => visibleChoices; private set => SetProperty(ref visibleChoices, value); }

    private IReadOnlyList<object> folderRoots = [];
    /// <summary>The visible choices as a tree of folders by path, built while <see cref="ShowFolders"/></summary>
    public IReadOnlyList<object> FolderRoots { get => folderRoots; private set => SetProperty(ref folderRoots, value); }

    private bool showFolders;
    public bool ShowFolders
    {
        get => showFolders;
        set
        {
            if (!SetProperty(ref showFolders, value)) return;
            OnPropertyChanged(nameof(ShowList));
            ApplySearch();
        }
    }
    public bool ShowList { get => !showFolders; set => ShowFolders = !value; }

    public bool IsMaterialPick { get; }

    /// <summary>Whether it lists both static and skeletal meshes, which can be narrowed to either</summary>
    public bool IsMeshPick { get; }

    //for a mesh pick: whether only skeletal meshes are listed, or only static ones; null for both
    private bool? skeletalOnly;
    private void SetSkeletalOnly(bool? value, bool on)
    {
        if (!on || skeletalOnly == value) return;
        skeletalOnly = value;
        OnPropertyChanged(nameof(ShowAllMeshes));
        OnPropertyChanged(nameof(ShowStaticMeshes));
        OnPropertyChanged(nameof(ShowSkeletalMeshes));
        ApplySearch();
    }
    public bool ShowAllMeshes { get => skeletalOnly is null; set => SetSkeletalOnly(null, value); }
    public bool ShowStaticMeshes { get => skeletalOnly is false; set => SetSkeletalOnly(false, value); }
    public bool ShowSkeletalMeshes { get => skeletalOnly is true; set => SetSkeletalOnly(true, value); }

    private PreviewShape shape;
    private void SetShape(PreviewShape value, bool on)
    {
        if (!on || shape == value) return;
        shape = value;
        OnPropertyChanged(nameof(ShowOnSphere));
        OnPropertyChanged(nameof(ShowOnCube));
        OnPropertyChanged(nameof(ShowOnPlane));
        if (previewed is not null && IsMaterialPick) preview.ShowMaterial(previewed, shape);
    }
    public bool ShowOnSphere { get => shape is PreviewShape.Sphere; set => SetShape(PreviewShape.Sphere, value); }
    public bool ShowOnCube { get => shape is PreviewShape.Cube; set => SetShape(PreviewShape.Cube, value); }
    public bool ShowOnPlane { get => shape is PreviewShape.Plane; set => SetShape(PreviewShape.Plane, value); }

    private AssetChoice selected;
    public AssetChoice Selected
    {
        get => selected;
        set
        {
            if (SetProperty(ref selected, value)) ShowSelected(value);
        }
    }

    private string status;
    public string Status { get => status; private set => SetProperty(ref status, value); }

    private bool canOpenDatabase;
    public bool CanOpenDatabase { get => canOpenDatabase; private set => SetProperty(ref canOpenDatabase, value); }

    private bool canUse;
    public bool CanUse { get => canUse; private set => SetProperty(ref canUse, value); }

    private string selectedName;
    public string SelectedName { get => selectedName; private set => SetProperty(ref selectedName, value); }

    private string selectedPath;
    public string SelectedPath { get => selectedPath; private set => SetProperty(ref selectedPath, value); }

    private string selectedDetails;
    public string SelectedDetails { get => selectedDetails; private set => SetProperty(ref selectedDetails, value); }

    private string selectedProblem;
    public string SelectedProblem
    {
        get => selectedProblem;
        private set
        {
            if (SetProperty(ref selectedProblem, value)) OnPropertyChanged(nameof(HasSelectedProblem));
        }
    }
    public bool HasSelectedProblem => selectedProblem is not null;

    //the usage flag that's all the highlighted choice lacks, which choosing it has the requester add (AssetPickRequest.MissingUsage); null if none
    private string missingUsage;
    /// <summary>What choosing the highlighted choice anyway does about the usage flag it lacks, or null</summary>
    public string SelectedUsageFix => missingUsage is null ? null
        : $"Choosing it anyway adds {missingUsage} to it. If it's a stock material or one from another file a copy of it with that flag is made.";

    private void SetMissingUsage(string value)
    {
        missingUsage = value;
        OnPropertyChanged(nameof(SelectedUsageFix));
    }

    private bool hasPreview;
    public bool HasPreview { get => hasPreview; private set => SetProperty(ref hasPreview, value); }

    private string previewNote = "Select an asset to preview it.";
    public string PreviewNote { get => previewNote; private set => SetProperty(ref previewNote, value); }

    private string Count(int count) => $"{count:N0} {Noun(count)}";

    private string Noun(int count) => AssetPicking.NameOf(request.Kind, count);

    private async void LoadCatalog()
    {
        MEGame game = request.Destination.Game;
        var loading = AssetIndex.Load(game);
        List<AssetChoice> listed;
        //what's in this file (and the related file), for the status line: the rest of the game's are listed even if those couldn't be
        string inThisFile;
        try
        {
            //listing a file's decal materials checks each one, which can open the packages its imports are in
            listed = await preview.ReadPackages(cache => AssetPicking.InFile(request.Destination, request.Kind, cache));
            inThisFile = $"{Count(listed.Count)} in this file.";
        }
        catch (Exception e)
        {
            listed = [];
            inThisFile = $"This file's own {Noun(2)} couldn't be listed: {e.Message}";
        }
        if (closed) return;
        //then the related file's, listed after this file's whether or not the database loads
        if (request.RelatedFile is { } relatedFile)
        {
            string relatedName = System.IO.Path.GetFileName(relatedFile);
            try
            {
                var related = await preview.ReadPackages(cache => AssetPicking.InRelatedFile(request.Destination, relatedFile, request.Kind, cache));
                listed = [.. listed, .. related];
                inThisFile += $" {Count(related.Count)} in {relatedName}.";
            }
            catch (Exception e)
            {
                inThisFile += $" {relatedName}'s {Noun(2)} couldn't be listed: {e.Message}";
            }
            if (closed) return;
        }
        choices = listed;
        ApplySearch();
        Status = $"{inThisFile} Loading the {game} asset database to list the rest of the game's…";
        AssetIndexLoad load;
        try
        {
            load = await loading;
        }
        catch (Exception e)
        {
            load = new(null, $"The {game} asset database couldn't be loaded: {e.Message}");
        }
        if (closed) return;
        if (load.Catalog is { } catalog)
        {
            try
            {
                choices = await Task.Run(() => AssetPicking.WithCatalog(request.Destination, listed, request.Kind, catalog));
            }
            catch (Exception e)
            {
                Status = $"{inThisFile} The rest of {game}'s couldn't be listed from its asset database: {e.Message}";
                return;
            }
            if (closed) return;
            Status = $"{inThisFile} {Count(choices.Count - listed.Count)} elsewhere in {game}, from its asset database of {catalog.GenerationDate}.";
            ApplySearch();
        }
        else
        {
            Status = $"{inThisFile} {load.Problem} Build it in the Asset Database window to pick from the whole game.";
            CanOpenDatabase = true;
            if (!declinedDatabasePrompts.Contains(game))
            {
                var answer = MessageBox.Show(this, $"{load.Problem}\n\n" +
                    $"Until it's rebuilt, asset pickers list only the file's own assets. OK opens the Asset Database so you can rebuild the DB. Cancel prevents asking again about {game}'s database in this session.", "Asset database", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
                if (answer == MessageBoxResult.OK) OpenAssetDatabase();
                else declinedDatabasePrompts.Add(game);
            }
        }
    }

    private void ApplySearch()
    {
        searchTimer.Stop();
        var current = selected;
        VisibleChoices = AssetPicking.Search(choices, query).Where(choice => request.Filter?.Invoke(choice) ?? true)
            .Where(choice => skeletalOnly is not { } skeletal || choice.IsSkeletalMesh == skeletal).ToList();
        //a search narrowed to a few is shown with its folders open
        FolderRoots = showFolders ? AssetFolder.Build(VisibleChoices, expanded: query.Trim().Length > 0 && VisibleChoices.Count <= 200) : [];
        //a choice remade when the catalog loaded is the same asset
        if (current is not null && !VisibleChoices.Contains(current))
            Selected = VisibleChoices.FirstOrDefault(c => c.Origin == current.Origin && string.Equals(c.InstancedFullPath, current.InstancedFullPath, StringComparison.OrdinalIgnoreCase));
    }

    private async void ShowSelected(AssetChoice choice)
    {
        selectionCancellation?.Cancel();
        var cancellation = selectionCancellation = new CancellationTokenSource();
        CanUse = false;
        usable = null;
        HasPreview = false;
        TextureImage = null;
        previewed = null;
        preview.Clear(MaxCachedPackages);
        SelectedName = choice?.Name;
        SelectedPath = choice?.InstancedFullPath;
        SelectedDetails = choice is null ? null : Details(choice, null);
        SelectedProblem = null;
        SetMissingUsage(null);
        if (choice is null)
        {
            PreviewNote = "Select an asset to preview it.";
            return;
        }
        PreviewNote = "Opening…";
        ResolvedAssetChoice resolved;
        try
        {
            //moving through the list with the arrow keys opens only where it stops
            await Task.Delay(100, cancellation.Token);
            resolved = await preview.ReadPackages(cache => AssetPicking.Resolve(choice, request, cache));
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception e)
        {
            resolved = new(null, null, $"It couldn't be opened: {e.FlattenException()}");
        }
        if (cancellation.IsCancellationRequested || closed) return;
        SelectedDetails = Details(choice, resolved.Export);
        SelectedProblem = resolved.Problem;
        SetMissingUsage(resolved.MissingUsage);
        CanUse = resolved.Problem is null || resolved.MissingUsage is not null;
        if (CanUse) usable = resolved.Reference;
        if (resolved.Export is not { } export)
        {
            PreviewNote = "It can't be previewed: it couldn't be found.";
            return;
        }
        switch (request.Kind)
        {
            case AssetKind.Texture:
                var loading = texturePreviews.GetAsync(export);
                // Keep the source package alive until the queued thumbnail read finishes.
                var bitmap = await preview.ReadPackages(_ => loading.GetAwaiter().GetResult());
                if (cancellation.IsCancellationRequested || closed) return;
                TextureImage = bitmap;
                HasPreview = bitmap != null;
                if (bitmap == null) PreviewNote = "No texture preview is available.";
                break;
            case AssetKind.StaticMesh or AssetKind.SkeletalMesh or AssetKind.Mesh:
                preview.ShowMesh(export);
                HasPreview = true;
                break;
            case AssetKind.Material or AssetKind.DecalMaterial:
                previewed = export;
                preview.ShowMaterial(export, shape);
                HasPreview = true;
                break;
            case AssetKind.ParticleSystem:
                PreviewNote = "The Level Editor doesn't draw particle systems, so there's no preview.";
                break;
            default:
                PreviewNote = $"There's no preview of {Noun(2)}.";
                break;
        }
    }

    //its class, what the database records about it, and where else it is
    private string Details(AssetChoice choice, ExportEntry export)
    {
        var lines = new List<string>();
        string className = export?.ClassName ?? choice.Entry?.ClassName ?? choice.Indexed?.ClassName;
        string line = string.Join(", ", new[] { className, choice.Indexed?.Details }.Where(s => s is not null));
        if (line.Length > 0) lines.Add(line);
        string fileName = System.IO.Path.GetFileName(request.Destination.FilePath);
        lines.Add(choice.Entry switch
        {
            ImportEntry => $"Imported by {fileName}",
            not null => $"In {fileName}",
            _ when choice.Origin is AssetOrigin.RelatedFile => $"From {choice.Copy.File.FileName}",
            _ => $"From {choice.Copy.File.FileName} ({choice.SourceLabel})"
        });
        if (choice.Entry is null && !request.OnlyRead)
        {
            lines.Add(AssetPackage.IsNeeded(AssetReference.InFile(choice.Copy.File.FilePath, choice.InstancedFullPath), request.Destination)
                ? $"Copied into {fileName} on commit."
                : $"Added as an import to {fileName} on commit.");
        }
        if (choice.Indexed is { } indexed)
        {
            //the file being edited, or the one it's picked from, may be a game file the database lists
            var others = indexed.Copies.Where(c => !string.Equals(c.File.FilePath, request.Destination.FilePath, StringComparison.OrdinalIgnoreCase)
                && (choice.Entry is not null || !string.Equals(c.File.FilePath, choice.Copy.File.FilePath, StringComparison.OrdinalIgnoreCase))).ToList();
            var elsewhere = others.Select(c => c.File.Label).Distinct().ToList();
            int files = others.Count;
            if (files > 0)
            {
                string where = elsewhere.Count is > 0 and <= 4 ? $" ({string.Join(", ", elsewhere)})" : "";
                lines.Add($"Also in {files:N0} other file{(files == 1 ? "" : "s")}{where}");
            }
        }
        return string.Join("\n", lines);
    }

    //the Use button (or Enter) is the only way to choose: double-clicking the list doesn't
    private void Use_Click(object sender, RoutedEventArgs e)
    {
        if (!CanUse || usable is null) return;
        try
        {
            // (another file's asset is copied, from its file read again from disk, which takes a while for a large level)
            Mouse.OverrideCursor = Cursors.Wait;
            //(one lacking a usage flag is given it in a copy of its own, or in place, by the requester, which copies it from where it is)
            chosen = missingUsage is null ? keep(usable) : usable;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            SelectedProblem = $"It couldn't be used: {error.Message}";
            SetMissingUsage(null);
            CanUse = false;
            usable = null;
            return;
        }
        finally { Mouse.OverrideCursor = null; }
        DialogResult = true;
    }

    //a folder's selection leaves the asset shown
    private void FolderTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is AssetChoice choice) Selected = choice;
    }

    //from the search box, down goes into the list, or the tree, with the search typed so far applied
    private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Down) return;
        if (searchTimer.IsEnabled) ApplySearch();
        if (VisibleChoices.Count == 0) return;
        if (showFolders)
        {
            FolderTree.Focus();
            e.Handled = true;
            return;
        }
        Selected ??= VisibleChoices[0];
        ChoiceList.UpdateLayout();
        (ChoiceList.ItemContainerGenerator.ContainerFromItem(Selected) as System.Windows.UIElement ?? ChoiceList).Focus();
        e.Handled = true;
    }

    private void OpenAssetDatabase_Click(object sender, RoutedEventArgs e) => OpenAssetDatabase();

    private void OpenAssetDatabase() => new AssetDatabaseWindow(request.Destination.Game).Show();

    protected override void OnClosing(CancelEventArgs e)
    {
        closed = true;
        searchTimer.Stop();
        selectionCancellation?.Cancel();
        //before the viewport disposes itself and its device, which it does as the window closes
        texturePreviews.Dispose();
        preview.Dispose();
        base.OnClosing(e);
    }
}
