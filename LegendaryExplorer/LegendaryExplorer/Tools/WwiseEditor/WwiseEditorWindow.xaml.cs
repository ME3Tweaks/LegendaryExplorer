using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FontAwesome5;
using LegendaryExplorer.Dialogs;
using LegendaryExplorer.Misc;
using LegendaryExplorer.SharedUI;
using LegendaryExplorer.SharedUI.Bases;
using LegendaryExplorer.SharedUI.Interfaces;
using LegendaryExplorer.Tools.PackageEditor;
using LegendaryExplorer.Tools.Soundplorer;
using LegendaryExplorer.UnrealExtensions;
using LegendaryExplorer.UserControls.ExportLoaderControls.Soundpanel;
using LegendaryExplorer.UserControls.SharedToolControls;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Misc;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Sound.Wwise;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using ME3Tweaks.Wwiser.Model.Action;
using ME3Tweaks.Wwiser.Model.Hierarchy;
using ME3Tweaks.Wwiser.Model.Hierarchy.Enums;
using ME3Tweaks.Wwiser.Model.ParameterNode;
using ME3Tweaks.Wwiser.Model.Plugins;
using ME3Tweaks.Wwiser.Model.State;
using Microsoft.Win32;
using NAudio.Wave;
using Nodify;
using Nodify.Interactivity;
using Action = ME3Tweaks.Wwiser.Model.Hierarchy.Action;
using Sound = ME3Tweaks.Wwiser.Model.Hierarchy.Sound;
using WwiserBank = ME3Tweaks.Wwiser.WwiseBank;

namespace LegendaryExplorer.Tools.WwiseEditor;

public partial class WwiseEditorWindow : WPFBase, IRecents, IWwiseContentsHost
{
    private static readonly Brush ValidStatusBrush = FreezeBrush(Color.FromRgb(0x7B, 0xC4, 0x7F));
    private static readonly Brush WarnStatusBrush = FreezeBrush(Color.FromRgb(0xE7, 0xB6, 0x5B));
    private static readonly Brush ErrorStatusBrush = FreezeBrush(Color.FromRgb(0xE0, 0x70, 0x5F));

    private static SolidColorBrush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private sealed class PackageWwiseIndex
    {
        public static readonly PackageWwiseIndex Empty = new();
        public IMEPackage Package { get; init; }
        public WwiseExportIndex Exports { get; init; } = WwiseExportIndex.Empty;
        public WwisePackageCrossBankIndex CrossBankIndex { get; init; } = WwisePackageCrossBankIndex.Empty;
    }

    private sealed class BankViewSnapshot
    {
        public WwiseExportIndex Exports { get; init; }
        public WwiseBusRouting Routing { get; init; }
        public WwiseBankGraphIndex GraphIndex { get; init; }
        public WwiseScopedGraphSelection ScopeSelection { get; init; }
        public List<WwiseValidationIssue> Issues { get; init; }
        public List<WwiseTreeItem> Tree { get; init; }
        public List<WwiseHircListRow> FlatHirc { get; init; }
        public List<WwiseMediaEntry> EmbeddedMedia { get; init; }
        public List<WwiseStreamListEntry> PackageStreams { get; init; }
        public List<WwiseGraphNode> GraphNodes { get; init; }
        public List<WwiseGraphConnection> GraphConnections { get; init; }
    }

    private sealed record CachedMediaInfo(string FormatSummary, bool IsPrefetch);
    private static readonly ConditionalWeakTable<byte[], CachedMediaInfo> MediaInfoCache = new();

    private static (string FormatSummary, bool IsPrefetch) GetCachedMediaInfo(byte[] data, bool paired)
    {
        if (data == null || data.Length == 0) return ("Raw WEM", false);
        var entry = MediaInfoCache.GetValue(data, static bytes =>
        {
            var info = WwiseMedia.GetAudioInfo(bytes);
            bool prefetch = WwiseMedia.IsPreload(bytes);
            string fmt = info != null
                ? $"{info.CodecName} {info.SampleRate}Hz {info.Channels}ch{(prefetch ? " (Prefetch)" : "")}"
                : "Raw WEM";
            return new CachedMediaInfo(fmt, prefetch);
        });
        return paired && !entry.IsPrefetch ? ($"{entry.FormatSummary} (Prefetch)", true) : (entry.FormatSummary, entry.IsPrefetch);
    }

    private readonly WwiseBankEditorState editorState;
    private readonly Func<MessageBoxResult> promptForBankChanges;
    internal Func<IMEPackage, MessageBoxResult> PromptForPackageSave { get; init; }
    private WwiseNameResolver nameResolver = new();
    private PackageWwiseIndex packageIndex = PackageWwiseIndex.Empty;
    private readonly Dictionary<string, Point> savedNodePositions = new();
    private WwiseBusRouting busRouting = WwiseBusRouting.Empty;
    private WwiseBankGraphIndex graphIndex = WwiseBankGraphIndex.Empty;
    private WwiseGraphScopeMode graphScopeMode = WwiseGraphScopeMode.SelectedFlow;
    private WwiseHircKey? graphScopeFocusKey;
    private WwiseExportReference graphScopeFocusExport;
    // Store identities only. Pending stream references can hold the entire audio file.
    private readonly Stack<(WwiseHircKey Anchor, uint? StreamId, string EventKey)> scopeBackStack = new();
    private List<WwiseBankListItem> allBanks = [];
    private int loadGeneration;

    private string fileQueuedForLoad;
    private ExportEntry exportQueuedForFocusing;
    private readonly int uIndexQueuedForFocusing;

    private bool suppressingSelectionSync;
    private bool suppressingBankSwitch;
    private bool suppressingStateRefresh;
    private WwiseHircKey? selectedHircKey;
    private WwiseExportReference selectedExportNode;
    private WwiseExportIndex draftExports = WwiseExportIndex.Empty;
    private string DraftBankName => draftExports.BankName ?? editorState.BankExport?.ObjectName.Instanced;

    // Inline Audio Player state
    private readonly DispatcherTimer audioTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private SoundpanelAudioPlayer audioPlayer;
    internal Func<IWavePlayer> CreateAudioOutput { get; init; } = () => new WaveOutEvent();
    private readonly SemaphoreSlim audioDecodeLock = new(1);
    private int audioGeneration;
    private bool isPaused;
    private uint? currentAudioSourceId;
    private IReadOnlyList<IPluginParams> currentAudioEffect;

    public WwiseEditorWindow() : this(new WwiseBankEditorState()) { }

    internal WwiseEditorWindow(WwiseBankEditorState state, Func<MessageBoxResult> promptForBankChanges = null) : base("Wwise Bank Editor")
    {
        editorState = state;
        this.promptForBankChanges = promptForBankChanges ?? PromptForBankChanges;
        PromptForPackageSave = package => MessageBox.Show(this,
            $"Save changes to {Path.GetFileName(package.FilePath)} before opening another package?\n\n" +
            "Choose No to discard unsaved package changes, or Cancel to keep editing.",
            "Unsaved Package Changes", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
        WwisePalette.PrewarmIconCache();
        DataContext = this;
        StatusText = "Open an LE2/LE3 package file to edit WwiseBanks.";
        LoadCommands();
        InitializeComponent();

        ConfigureGraphGestures();
        RecentsController.InitRecentControl(Toolname, Recents_MenuItem, fileName => LoadFile(fileName));

        editorState.StateChanged += EditorState_StateChanged;
        GraphNodes.CollectionChanged += (_, _) => HasGraphNodes = GraphNodes.Count > 0;
        SelectedGraphNodes.CollectionChanged += SelectedGraphNodes_CollectionChanged;
        audioTimer.Tick += AudioTimer_Tick;
    }

    public WwiseEditorWindow(ExportEntry exportToLoad) : this()
    {
        QueuePackageForLoad(exportToLoad.FileRef);
        exportQueuedForFocusing = exportToLoad;
    }

    public WwiseEditorWindow(string filePath, int uIndex = 0) : this()
    {
        fileQueuedForLoad = filePath;
        uIndexQueuedForFocusing = uIndex;
    }

    #region Collections & Bindable Properties

    public ObservableCollectionExtended<WwiseBankListItem> FilteredBanks { get; } = [];
    public ObservableCollectionExtended<WwiseTreeItem> HierarchyTree { get; } = [];
    public ObservableCollectionExtended<WwiseHircListRow> FlatHircItems { get; } = [];
    public ObservableCollectionExtended<WwiseMediaEntry> EmbeddedMedia { get; } = [];
    public ObservableCollectionExtended<WwiseStreamListEntry> PackageStreams { get; } = [];
    public ObservableCollectionExtended<WwiseValidationIssue> ValidationIssues { get; } = [];

    public ObservableCollectionExtended<WwiseGraphNode> GraphNodes { get; } = [];
    public ObservableCollection<WwiseGraphNode> SelectedGraphNodes { get; } = [];
    public ObservableCollectionExtended<WwiseGraphConnection> GraphConnections { get; } = [];

    private WwiseBankListItem _selectedBankItem;
    public WwiseBankListItem SelectedBankItem
    {
        get => _selectedBankItem;
        set
        {
            if (ReferenceEquals(_selectedBankItem, value)) return;
            if (!suppressingBankSwitch && !ConfirmDiscardOrApplyDirtyBank())
            {
                OnPropertyChanged();
                return;
            }
            if (SetProperty(ref _selectedBankItem, value))
            {
                if (!suppressingBankSwitch)
                    _ = LoadSelectedBankAsync(value?.Export);
            }
        }
    }

    private string _statusText;
    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    public bool IsBankLoaded => editorState.IsLoaded;
    public bool CanEditCurrentBank => editorState.IsLoaded && !editorState.IsReadOnly;
    public bool CanCreateBank => Pcc != null && WwisePackageSync.IsSupportedGame(Pcc.Game);
    private bool _hasGraphNodes;
    public bool HasGraphNodes
    {
        get => _hasGraphNodes;
        private set => SetProperty(ref _hasGraphNodes, value);
    }
    public bool IsEnglishDialogueBank => editorState.Draft?.BKHD?.LanguageIdStringHash == WwiseDialogueRoute.English;
    public bool IsBankDirty => editorState.IsDirty;
    public bool ShowReadOnlyBanner => editorState.BankExport != null && editorState.IsReadOnly;
    public string ReadOnlyBannerText => editorState.ReadOnlyReason ?? "Read-only bank.";

    public IEnumerable<string> UndoDescriptions => editorState.UndoDescriptions;
    public IEnumerable<string> RedoDescriptions => editorState.RedoDescriptions;

    private string _validationSummary = "Valid";
    public string ValidationSummary
    {
        get => _validationSummary;
        set => SetProperty(ref _validationSummary, value);
    }

    private Brush _validationBrush = ValidStatusBrush;
    public Brush ValidationBrush
    {
        get => _validationBrush;
        set => SetProperty(ref _validationBrush, value);
    }

    // Scoped Flow Graph properties
    public bool IsScopedGraphMode => graphScopeMode == WwiseGraphScopeMode.SelectedFlow;
    public bool CanScopeBack => scopeBackStack.Count > 0;
    public bool CanScopeParent => graphScopeMode == WwiseGraphScopeMode.SelectedFlow &&
                                  graphScopeFocusKey.HasValue &&
                                  graphIndex.ParentByChildKey.ContainsKey(graphScopeFocusKey.Value);

    private string _graphScopeSummary = "No SoundBank loaded";
    public string GraphScopeSummary
    {
        get => _graphScopeSummary;
        set => SetProperty(ref _graphScopeSummary, value);
    }

    // Audio preview properties
    private string _nowPlayingText = "No audio loaded";
    public string NowPlayingText
    {
        get => _nowPlayingText;
        set => SetProperty(ref _nowPlayingText, value);
    }

    private double _audioDuration;
    public double AudioDuration
    {
        get => _audioDuration;
        set => SetProperty(ref _audioDuration, value);
    }

    private double _audioPosition;
    public double AudioPosition
    {
        get => _audioPosition;
        set => SetProperty(ref _audioPosition, value);
    }

    private float _audioVolume = 0.7f;
    public float AudioVolume
    {
        get => _audioVolume;
        set => SetProperty(ref _audioVolume, value);
    }

    private bool _loopAudio;
    public bool LoopAudio
    {
        get => _loopAudio;
        set => SetProperty(ref _loopAudio, value);
    }

    private EFontAwesomeIcon _playPauseIcon = EFontAwesomeIcon.Solid_Play;
    public EFontAwesomeIcon PlayPauseIcon
    {
        get => _playPauseIcon;
        set => SetProperty(ref _playPauseIcon, value);
    }

    #endregion

    #region Commands

    public ICommand OpenCommand { get; private set; }
    public ICommand SaveCommand { get; private set; }
    public ICommand SaveAsCommand { get; private set; }
    public ICommand UndoCommand { get; private set; }
    public ICommand RedoCommand { get; private set; }
    public ICommand GraphConnectCommand { get; private set; }
    public ICommand GraphDisconnectConnectorCommand { get; private set; }
    public ICommand GraphRemoveConnectionCommand { get; private set; }
    public ICommand GraphCuttingStartedCommand { get; private set; }
    public ICommand GraphCuttingCompletedCommand { get; private set; }
    public ICommand PlayNodeCommand { get; private set; }
    public ICommand FocusScopeNodeCommand { get; private set; }
    public ICommand CopyNodesCommand { get; private set; }
    public ICommand PasteNodesCommand { get; private set; }

    private void LoadCommands()
    {
        OpenCommand = new GenericCommand(OpenFile);
        SaveCommand = new GenericCommand(SavePackage, () => Pcc != null);
        SaveAsCommand = new GenericCommand(SavePackageAs, () => Pcc != null);
        UndoCommand = new RelayCommand(p => PerformUndo(p as int? ?? 1), _ => editorState.CanUndo);
        RedoCommand = new RelayCommand(p => PerformRedo(p as int? ?? 1), _ => editorState.CanRedo);
        GraphConnectCommand = new RelayCommand(HandleGraphConnect);
        GraphDisconnectConnectorCommand = new RelayCommand(HandleGraphDisconnectConnector);
        GraphRemoveConnectionCommand = new RelayCommand(HandleGraphRemoveConnection);
        GraphCuttingStartedCommand = new GenericCommand(() => cuttingBatch = []);
        GraphCuttingCompletedCommand = new GenericCommand(CompleteGraphCutting);
        PlayNodeCommand = new RelayCommand(p =>
        {
            if (p is WwiseGraphNode n && n.CanPlayAudio)
                this.PlayNode(!n.IsExportNode && n.HircNamespace == WwiseHircNamespace.AudioNode ? n.Id : 0, n.PlayableSourceId, n.Title);
        });
        FocusScopeNodeCommand = new RelayCommand(p =>
        {
            if (p is WwiseGraphNode n)
            {
                if (n.IsExportNode) SetGraphScopeFocusExport(n.ExportReference, frameAfter: true);
                else SetGraphScopeFocus(n.HircKey, pushHistory: true, frameAfter: true);
            }
        });
        CopyNodesCommand = new RelayCommand(p => CopyNodes(p as WwiseGraphNode),
            p => CanEditCurrentBank && CopyKeys(p as WwiseGraphNode).Any());
        PasteNodesCommand = new RelayCommand(p => PasteNodes(p as Point?), _ => CanEditCurrentBank && clipboard != null);
    }

    private void ConfigureGraphGestures()
    {
        NodifyEditor.EnableCuttingLinePreview = true;
        NodifyEditor.EnableDraggingContainersOptimizations = true;
        NodifyEditor.EnableRenderingContainersOptimizations = true;
        NodifyEditor.OptimizeRenderingMinimumContainers = 40;
        NodifyEditor.OptimizeRenderingZoomOutPercent = 0.55;
        Connector.EnableOptimizations = true;
        var gestures = new EditorGestures();
        gestures.Editor.Selection.Remove.Unbind();
        gestures.Editor.Cutting.Value = new AnyGesture(
            new Nodify.Interactivity.MouseGesture(MouseAction.LeftClick, ModifierKeys.Alt, ignoreModifierKeysOnRelease: true),
            new Nodify.Interactivity.MouseGesture(MouseAction.LeftClick, ModifierKeys.Alt | ModifierKeys.Shift, ignoreModifierKeysOnRelease: true));
        GraphCanvas.InputGestures = gestures;
    }

    #endregion

    #region IWwiseInspectorHost Implementation

    WwiserBank IWwiseInspectorHost.DraftBank => editorState.Draft;
    IMEPackage IWwiseInspectorHost.Package => editorState.BankExport?.FileRef ?? Pcc;
    ExportEntry IWwiseInspectorHost.BankExport => editorState.BankExport;
    WwiseNameResolver IWwiseInspectorHost.NameResolver => nameResolver;
    WwiseBusRouting IWwiseInspectorHost.BusRouting => busRouting;
    WwisePackageCrossBankIndex IWwiseInspectorHost.CrossBankIndex => packageIndex.CrossBankIndex;
    bool IWwiseInspectorHost.IsReadOnly => editorState.IsReadOnly;
    WwiseBankGraphIndex IWwiseContentsHost.GraphIndex => graphIndex;
    WwiseExportIndex IWwiseInspectorHost.Exports => draftExports;

    public void OpenExternalHirc(ExportEntry bankExport, uint hircId)
    {
        if (bankExport == null) return;
        if (bankExport == editorState.BankExport)
        {
            SelectHircById(hircId);
            return;
        }
        if (!ConfirmDiscardOrApplyDirtyBank()) return;

        var bankItem = allBanks.FirstOrDefault(b => b.Export == bankExport);
        if (bankItem != null)
        {
            if (!FilteredBanks.Contains(bankItem) && BankSearchBox != null && !string.IsNullOrEmpty(BankSearchBox.Text))
                BankSearchBox.Text = "";
            suppressingBankSwitch = true;
            SelectedBankItem = bankItem;
            suppressingBankSwitch = false;
        }

        _ = LoadSelectedBankAsync(bankExport, initialSelectHircId: hircId);
    }

    public void FocusInFlowGraph(uint hircId)
    {
        var key = graphIndex.ResolveKey(hircId);
        if (key.HasValue) FocusInFlowGraph(key.Value);
    }

    public void FocusInFlowGraph(WwiseHircKey key)
    {
        if (CenterWorkspaceTabs != null && FlowGraphTabItem != null)
            CenterWorkspaceTabs.SelectedItem = FlowGraphTabItem;
        SetGraphScopeFocus(key, pushHistory: true, frameAfter: true);
    }

    public void AddChildHirc(uint parentId, HircType childType)
    {
        if (!CanEditCurrentBank) return;
        uint newId = WwiseBankFactory.GenerateUniqueId(editorState.Draft);
        bool committed = CommitEdit($"Add {childType} under {parentId}", b =>
        {
            b.HIRC ??= new ME3Tweaks.Wwiser.Model.HierarchyChunk { Items = [] };
            var item = WwiseBankFactory.CreateItem(childType, newId, parentId);
            b.HIRC.Items.Add(item);
            WwiseBankOperations.AddChildToContainer(WwiseBankOperations.FindItem(b, parentId, WwiseHircNamespace.AudioNode)?.Item, newId);
        });
        if (committed)
            SelectHirc(new WwiseHircKey(newId, WwiseBankOperations.GetHircNamespace(childType)));
    }

    public bool CommitEdit(string description, Action<WwiserBank> edit) => CommitEdit(description, edit, null);

    /// <summary>
    /// Records an undoable edit. Returns false when it failed or changed nothing, in which case no step was recorded.
    /// </summary>
    public bool CommitEdit(string description, Action<WwiserBank> edit, PendingPackageChange packageChange)
    {
        if (!CanEditCurrentBank) return false;
        CaptureCurrentGraphPositions();
        try
        {
            if (packageChange != null)
                foreach (var ev in packageChange.Events)
                    WwisePackageSync.ResolveEventExport(editorState.BankExport.FileRef, editorState.BankExport, ev.Name, ev.Id);
            if (!editorState.PerformEdit(description, edit, packageChange)) return false;
            StatusText = description;
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Edit failed:\n{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    public void SelectHircById(uint id)
    {
        var key = graphIndex.ResolveKey(id);
        if (key.HasValue)
            SelectHirc(key.Value, syncTree: true);
        else
        {
            selectedHircKey = null;
            selectedExportNode = null;
            RefreshInspector();
            RefreshContentsView();
        }
    }

    public void SelectHirc(WwiseHircKey key) => SelectHirc(key, syncTree: true);

    private void SelectHirc(WwiseHircKey key, bool syncTree, bool rescope = true)
    {
        selectedHircKey = key;
        selectedExportNode = null;
        if (rescope) MaybeRescopeForNavigation(key, syncTree);
        SyncSelectionAcrossViews(syncTree);
        RefreshInspector();
        RefreshContentsView();
    }

    /// <summary>
    /// In Selected Flow mode, re-scopes the Flow Graph when navigating to an Event, an out-of-scope node,
    /// or a container whose children are not all shown in the current canvas; leaves leaf clicks steady.
    /// </summary>
    private void MaybeRescopeForNavigation(WwiseHircKey targetKey, bool syncTree)
    {
        if (graphScopeMode != WwiseGraphScopeMode.SelectedFlow || !editorState.IsLoaded) return;

        bool alreadyShown = GraphNodes.Any(n => !n.IsExportNode && n.HircKey == targetKey);
        bool isEvent = targetKey.Namespace == WwiseHircNamespace.Event;
        bool hasHiddenChildren = graphIndex.ChildrenByParentKey.TryGetValue(targetKey, out var kids) &&
                                 kids.Any(kid => !GraphNodes.Any(n => !n.IsExportNode && n.HircKey == kid));

        if (!alreadyShown || isEvent || hasHiddenChildren)
        {
            SetGraphScopeFocus(targetKey, pushHistory: true, frameAfter: true, syncTree: syncTree);
        }
    }

    public void SetUserLabel(WwiseHircKey key, string label, bool hashName = false)
    {
        if (!CanEditCurrentBank || WwiseBankOperations.FindItem(editorState.Draft, key) == null) return;
        label = label?.Trim();
        if (hashName && string.IsNullOrEmpty(label)) return;
        var target = hashName ? key with { Id = WwiseHelper.GetId(label) } : key;
        if (target == key && (editorState.Labels.GetValueOrDefault(key) ?? "") == (label ?? "")) return;
        string description = target != key ? $"Hash '{label}' → ID {target.Id}"
            : string.IsNullOrEmpty(label) ? $"Clear label for {key.Id}" : $"Label {key.Id} as '{label}'";
        var change = new PendingPackageChange(description) { LabelsOnly = target == key };
        change.NewNodeLabels[target] = label;
        if (CommitEdit(description, bank =>
        {
            if (target == key) return;
            if (WwiseBankOperations.FindItem(bank, target) != null)
                throw new InvalidOperationException($"ID {target.Id} is already in use.");
            WwiseBankOperations.FindItem(bank, key).Item.Id = target.Id;
        }, change) && target != key)
            SelectHirc(target);
    }

    public void SelectExport(WwiseExportReference export)
    {
        selectedHircKey = null;
        selectedExportNode = export;
        SyncSelectionAcrossViews();
        RefreshInspector();
        RefreshContentsView();
    }

    public void OpenExportInPackageEditor(ExportEntry export)
    {
        if (export == null) return;
        var pe = new PackageEditorWindow();
        pe.Show();
        pe.LoadPackage(export.FileRef, export.UIndex);
        pe.Activate();
    }

    public void CreateActionForEvent(uint eventId)
    {
        if (!CanEditCurrentBank) return;
        uint newActId = 0;
        bool added = CommitEdit($"Add Play Action to Event {eventId}", b =>
        {
            newActId = WwiseBankFactory.GenerateUniqueId(b);
            var act = WwiseBankFactory.CreateAction(newActId, ActionTypeValue.Play, 0,
                WwiseActionScope.GameObject, b.BKHD.SoundBankId);
            b.HIRC ??= new ME3Tweaks.Wwiser.Model.HierarchyChunk { Items = [] };
            b.HIRC.Items.Add(act);
            WwiseBankOperations.LinkEventToAction(b, eventId, newActId);
        });
        if (added) SelectHircById(newActId);
    }

    public void CreateEventForNode(uint targetId, ActionTypeValue actionType)
    {
        if (!CanEditCurrentBank) return;
        string prefix = actionType == ActionTypeValue.Stop ? "Stop" : "Play";
        string baseLabel = nameResolver.TryResolve(targetId, out string resolved)
            ? resolved.Replace(' ', '_')
            : $"Sound_{targetId}";
        if (baseLabel.StartsWith("Play_", StringComparison.OrdinalIgnoreCase))
            baseLabel = baseLabel[5..];
        else if (baseLabel.StartsWith("Stop_", StringComparison.OrdinalIgnoreCase))
            baseLabel = baseLabel[5..];

        var dlg = new PromptDialog($"Enter a name for the new {prefix} Event (hashed with FNV-1; paired UE WwiseEvent will be created on Apply):",
            $"Create {prefix} Event", $"{prefix}_{baseLabel}")
        { Owner = this };
        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.ResponseText)) return;

        string eventName = dlg.ResponseText.Trim();
        uint eventId = WwiseHelper.GetId(eventName);

        var packageChange = new PendingPackageChange($"Create UE WwiseEvent '{eventName}'")
        {
            Events = [new PendingWwiseEvent(eventId, eventName, EstimateDuration: actionType == ActionTypeValue.Play)]
        };

        nameResolver.SetUserLabel(eventId, eventName);
        bool committed = CommitEdit($"Create {prefix} Event '{eventName}'", b =>
        {
            var (ev, _) = WwiseBankOperations.CreateEventForTarget(b, targetId, actionType, eventName);
            eventId = ev.Item.Id;
        }, packageChange);
        if (!committed) return;

        SelectHircById(eventId);
        FocusNodeInGraph(eventId);
        StatusText = $"Created {prefix} Event '{eventName}' (0x{eventId:X8}). Paired UE WwiseEvent will be written when you apply the bank.";
    }

    // Shared for the app session. The snapshot holds no editor, graph node or package references.
    private sealed record NodeClipboard(WwiseHircSelection Selection, Dictionary<WwiseHircKey, Vector> Offsets);
    private static NodeClipboard clipboard;
    private readonly HashSet<WwiseHircKey> addedInScope = [];
    private readonly List<WwiseExportReference> exportsInScope = [];

    private void KeepExportInScope(WwiseExportReference export)
    {
        if (!exportsInScope.Contains(export)) exportsInScope.Add(export);
    }

    private void ClearScopeAdditions()
    {
        addedInScope.Clear();
        exportsInScope.Clear();
    }
    private Point? lastPastePosition;
    private int pasteRepeatCount;

    private IEnumerable<WwiseHircKey> CopyKeys(WwiseGraphNode clicked)
    {
        if (clicked != null && !SelectedGraphNodes.Contains(clicked))
            return clicked.IsExportNode ? [] : [clicked.HircKey];
        if (SelectedGraphNodes.Count > 0)
            return SelectedGraphNodes.Where(n => !n.IsExportNode).Select(n => n.HircKey);
        // The tree and All HIRC list can select an object that's outside the current graph.
        return selectedHircKey is { } key && graphIndex.ItemsByKey.ContainsKey(key) &&
               !GraphNodes.Any(n => !n.IsExportNode && n.HircKey == key) ? [key] : [];
    }

    private void CopyNodes(WwiseGraphNode clicked) => CopyHircKeys(CopyKeys(clicked).ToHashSet());

    private void CopyHircKeys(HashSet<WwiseHircKey> keys)
    {
        if (!CanEditCurrentBank || keys.Count == 0) return;
        try
        {
            var selection = new WwiseHircSelection(editorState.Draft, keys);
            var nodes = GraphNodes.Where(n => !n.IsExportNode && keys.Contains(n.HircKey)).ToList();
            var origin = nodes.Count == 0 ? new Point() : new Point(nodes.Min(n => n.Location.X), nodes.Min(n => n.Location.Y));
            clipboard = new NodeClipboard(selection, nodes.ToDictionary(n => n.HircKey, n => n.Location - origin));
            StatusText = selection.Count == 1 ? "Copied 1 node" : $"Copied {selection.Count} nodes";
            CommandManager.InvalidateRequerySuggested();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Copy failed:\n{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void PasteNodes(Point? position)
    {
        if (!CanEditCurrentBank || clipboard is not { } copy) return;
        var at = position ?? (GraphCanvas.IsMouseOver ? GraphCanvas.MouseLocation
            : GraphCanvas.ViewportLocation + new Vector(65, 55) / GraphCanvas.ViewportZoom);
        int repeat = lastPastePosition == at ? pasteRepeatCount + 1 : 0;
        var origin = at + new Vector(30, 30) * repeat;
        string description = copy.Selection.Count == 1 ? "Paste 1 node" : $"Paste {copy.Selection.Count} nodes";
        IReadOnlyDictionary<WwiseHircKey, WwiseHircKey> pasted = null;
        // Reconcile once, after the new nodes have positions and are part of the visible scope.
        suppressingStateRefresh = true;
        try
        {
            var reserved = packageIndex.CrossBankIndex.AllHircIds.Concat(draftExports.StreamIds)
                .Concat(packageIndex.Exports.EventIds).Concat(draftExports.EventIds);
            if (!CommitEdit(description, bank => pasted = copy.Selection.Paste(bank, reserved))) return;
        }
        finally
        {
            suppressingStateRefresh = false;
        }

        lastPastePosition = at;
        pasteRepeatCount = repeat;
        selectedExportNode = null;
        selectedHircKey = pasted.Values.First();
        var keys = pasted.Values.ToHashSet();
        // Disconnected nodes would otherwise disappear from Selected Flow before they can be wired up.
        if (IsScopedGraphMode) addedInScope.UnionWith(keys);
        foreach (var (original, key) in pasted)
            savedNodePositions[WwiseGraphNode.KeyFor(key)] = origin + copy.Offsets.GetValueOrDefault(original);
        RefreshAllViews(preserveGraphPositions: true, additionalSelection: keys);
    }

    public void CloneHirc(uint hircId, bool deepSubtree)
    {
        var key = graphIndex.ResolveKey(hircId);
        if (key.HasValue) CloneHirc(key.Value, deepSubtree);
    }

    public void CloneHirc(WwiseHircKey key, bool deepSubtree)
    {
        if (!CanEditCurrentBank) return;
        WwiseHircKey? focusKey = null;
        bool cloned = CommitEdit(deepSubtree ? $"Clone Subtree ({key.Id})" : $"Clone HIRC {key.Id}", b =>
        {
            var clones = WwiseBankOperations.CloneItems(b, key, deepSubtree);
            if (clones.Count > 0) focusKey = WwiseBankOperations.GetHircKey(clones[0]);
        });
        if (cloned && focusKey.HasValue) SelectHirc(focusKey.Value);
    }

    public void DeleteHirc(uint hircId)
    {
        var key = graphIndex.ResolveKey(hircId);
        if (key.HasValue) DeleteHirc(key.Value);
    }

    public void DeleteHirc(WwiseHircKey key)
    {
        if (!CanEditCurrentBank) return;
        CommitEdit($"Delete HIRC {key.Id}", b => WwiseBankOperations.DeleteItems(b, [key], cleanReferences: true));
        if (selectedHircKey == key)
        {
            selectedHircKey = null;
            RefreshInspector();
            RefreshContentsView();
        }
    }

    public void CreateOrSyncUeEvent(uint eventId, string suggestedName)
    {
        var package = editorState.BankExport?.FileRef;
        if (package == null || !WwisePackageSync.IsSupportedGame(package.Game)) return;
        if (draftExports.Events.TryGetValue(eventId, out var paired) && paired.Any(e => e.IsPending)) return;

        string name = suggestedName;
        if (string.IsNullOrWhiteSpace(name))
        {
            var dlg = new PromptDialog("Enter the Unreal Engine WwiseEvent export name (matching the FNV-1 hash name):",
                "Create UE WwiseEvent", $"Play_Custom_{eventId}");
            dlg.Owner = this;
            if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.ResponseText)) return;
            name = dlg.ResponseText.Trim();
        }

        try
        {
            var change = new PendingPackageChange($"Sync UE WwiseEvent '{name}'")
            {
                Events = [new(eventId, name)]
            };
            nameResolver.SetUserLabel(eventId, name);
            if (CommitEdit(change.Description, _ => { }, change))
                StatusText = $"Apply to sync UE WwiseEvent '{name}'.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to sync UE WwiseEvent:\n{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    public async void ImportWavForHirc(uint hircId, int musicTrackSourceIndex = -1)
    {
        if (!CanEditCurrentBank) return;
        var dlg = new WwiseQuickImportDialog(DraftBankName, GetBusOptions(),
            createEventMode: false, initialStorage: WwiseImportStorageMode.Embedded,
            dialogTitle: "Import Audio & Assign to Source")
        { Owner = this };

        if (dlg.ShowDialog() != true) return;
        await ExecuteAudioImportAsync(dlg, assignToHircId: hircId, musicTrackSourceIndex: musicTrackSourceIndex);
    }

    #endregion

    #region Package & Bank Lifecycle

    private void WwiseEditorWPF_OnLoaded(object sender, RoutedEventArgs e)
    {
        if (HasQueuedPackage || !string.IsNullOrEmpty(fileQueuedForLoad))
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new System.Action(() =>
            {
                int targetIdx = exportQueuedForFocusing?.UIndex ?? uIndexQueuedForFocusing;
                if (HasQueuedPackage)
                    LoadQueuedBankPackage(targetIdx);
                else if (!string.IsNullOrEmpty(fileQueuedForLoad))
                    LoadFile(fileQueuedForLoad, targetIdx);
                fileQueuedForLoad = null;
                exportQueuedForFocusing = null;
            }));
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // WPFBase checks for unsaved package changes and clears bindings in its Closing handler.
        if (!ConfirmDiscardOrApplyDirtyBank())
        {
            MainWindow.LEXMainWindow.IsAllowedToClose = false;
            e.Cancel = true;
            return;
        }

        base.OnClosing(e);
        if (e.Cancel) return;

        ++loadGeneration;
        StopAudioPlayback();
        UnLoadMEPackage();
    }

    private MessageBoxResult PromptForBankChanges() =>
        MessageBox.Show(this,
            $"Discard unapplied changes to '{editorState.BankExport?.ObjectName.Instanced}' and continue?\n\n" +
            "Choose No to apply the changes to the package before continuing, or Cancel to keep editing.",
            "Uncommitted Bank Changes", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);

    private bool ConfirmDiscardOrApplyDirtyBank()
    {
        if (!editorState.IsDirty) return true;
        return promptForBankChanges() switch
        {
            MessageBoxResult.Yes => true,
            MessageBoxResult.No => TryApplyBank(),
            _ => false
        };
    }

    private void OpenFile()
    {
        var d = new OpenFileDialog
        {
            Filter = GameFileFilters.ME3ME2SaveFileFilter,
            CustomPlaces = AppDirectories.GameCustomPlaces
        };
        if (d.ShowDialog(this) == true)
            LoadFile(d.FileName);
    }

    public void LoadFile(string path, int goToIndex = 0) => _ = LoadFileAsync(path, goToIndex);

    public void LoadPackage(IMEPackage package, int goToIndex = 0)
    {
        QueuePackageForLoad(package);
        LoadQueuedBankPackage(goToIndex);
    }

    private void LoadQueuedBankPackage(int goToIndex) =>
        _ = LoadQueuedPackageAsync(package => LoadFileAsync(package.FilePath, goToIndex, package));

    internal async Task<bool> ConfirmPackageSwitchAsync(IMEPackage package)
    {
        if (!ConfirmDiscardOrApplyDirtyBank()) return false;
        // Applying a draft can make a previously clean package dirty. The last tool owns the save decision.
        if (package == null || !package.IsModified || package.Users.Count > 1) return true;
        return PromptForPackageSave(package) switch
        {
            MessageBoxResult.Yes => await SaveAppliedPackageAsync(package),
            MessageBoxResult.No => true,
            _ => false
        };
    }

    private async Task LoadFileAsync(string path, int goToIndex, IMEPackage package = null)
    {
        if (IsBusy) return;
        int gen = ++loadGeneration;
        if (!await ConfirmPackageSwitchAsync(Pcc) || gen != loadGeneration) return;
        string fileName = Path.GetFileName(path);
        IMEPackage openedPkg = null;

        try
        {
            StopAudioPlayback();
            SetBusy($"Opening {fileName}…");
            StatusText = $"Loading {fileName}…";

            string search = HircSearchBox?.Text;
            string cat = (HircTypeFilterBox?.SelectedItem as ComboBoxItem)?.Content as string;

            var result = await Task.Run(async () =>
            {
                // LoadQueuedPackageAsync holds the reference for packages opened in another tool.
                var pkg = package ?? (openedPkg = MEPackageHandler.OpenMEPackage(path));

                var resolver = new WwiseNameResolver();
                resolver.SetBusNames(WwiseBusNames.ForGame(pkg.Game));
                resolver.SetPackageNames(GetPackageNames(pkg));

                var banks = pkg.Exports
                    .Where(e => e.ClassName == "WwiseBank" && !e.IsDefaultObject)
                    .Select(e => new WwiseBankListItem(e))
                    .ToList();

                var index = BuildPackageWwiseIndex(pkg);

                WwiseBankListItem toSelect = null;
                if (goToIndex != 0)
                    toSelect = banks.FirstOrDefault(b => b.UIndex == goToIndex);
                toSelect ??= banks.FirstOrDefault();

                WwiseBankEditorState.PreparedBankLoad prepared = null;
                BankViewSnapshot snapshot = null;
                if (toSelect != null)
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (loadGeneration == gen)
                            BusyText = $"Loading {toSelect.Name}…";
                    });
                    prepared = WwiseBankEditorState.PrepareBank(toSelect.Export);
                    if (prepared.Draft != null)
                    {
                        resolver.BankLabels = prepared.Labels;
                        if (prepared.Draft.STID?.BankIdToFilename != null)
                            resolver.AddSupplementalNames(prepared.Draft.STID.BankIdToFilename.Select(x => x.FileName));

                        snapshot = BuildBankViewSnapshot(prepared.Draft, toSelect.Export, pkg, resolver, index, search, cat);
                    }
                }

                return (pkg, resolver, banks, index, toSelect, prepared, snapshot);
            });

            if (gen != loadGeneration) return;

            // Keep the old document and its undo history available if opening the new one fails.
            editorState.Unload();
            savedNodePositions.Clear();
            selectedHircKey = null;
            selectedExportNode = null;
            RegisterPackage(result.pkg);
            OnPropertyChanged(nameof(CanCreateBank));

            nameResolver = result.resolver;
            packageIndex = result.index;
            allBanks = result.banks;

            Title = $"Wwise Bank Editor - {path}";
            RecentsController.AddRecent(path, false, Pcc?.Game);
            RecentsController.SaveRecentList(true);

            suppressingBankSwitch = true;
            try
            {
                if (BankSearchBox != null && !string.IsNullOrEmpty(BankSearchBox.Text))
                    BankSearchBox.Text = "";
                ApplyBankFilter();
                SelectedBankItem = result.toSelect;
            }
            finally
            {
                suppressingBankSwitch = false;
            }

            if (result.prepared != null)
            {
                editorState.ApplyPrepared(result.prepared, raiseStateChanged: false);
                NotifyEditorStateProperties();
                if (result.snapshot != null)
                {
                    ApplyBankViewSnapshot(result.prepared.Draft, result.snapshot);
                    Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new System.Action(FrameGraph));
                }
                else
                {
                    ClearLoadedBankViews();
                }
            }
            else
            {
                ClearLoadedBankViews();
            }

            if (allBanks.Count == 0)
                StatusText = $"Loaded {fileName} (no WwiseBanks yet — choose New to create a sound/music or dialogue bank).";
            else
                StatusText = $"Loaded {fileName} ({allBanks.Count} WwiseBank{(allBanks.Count == 1 ? "" : "s")}).";
        }
        catch (Exception ex)
        {
            if (gen == loadGeneration)
            {
                MessageBox.Show(this, $"Error loading {fileName}:\n{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
                StatusText = "Failed to load package.";
            }
        }
        finally
        {
            openedPkg?.Dispose();
            if (gen == loadGeneration)
                EndBusy();
        }
    }

    private void RebuildBankList()
    {
        allBanks = Pcc?.Exports
            .Where(e => e.ClassName == "WwiseBank" && !e.IsDefaultObject)
            .Select(e => new WwiseBankListItem(e))
            .ToList() ?? [];
        ApplyBankFilter();
    }

    private void ApplyBankFilter()
    {
        string q = BankSearchBox?.Text?.Trim();
        var filtered = string.IsNullOrEmpty(q)
            ? allBanks
            : allBanks.Where(b => b.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                               || b.UIndex.ToString().Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

        // Replacing FilteredBanks causes WPF's ListBox to temporarily clear SelectedItem when the active
        // bank is filtered out or replaced during a file switch; suppress bank-switch side effects so
        // filtering/reloading never bumps loadGeneration or unloads the active bank.
        bool prevSuppress = suppressingBankSwitch;
        suppressingBankSwitch = true;
        try
        {
            FilteredBanks.ReplaceAll(filtered);
        }
        finally
        {
            suppressingBankSwitch = prevSuppress;
        }
    }

    private void BankSearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyBankFilter();

    internal async Task LoadSelectedBankAsync(ExportEntry export, uint? initialSelectHircId = null,
        WwiseGraphScopeMode initialScope = WwiseGraphScopeMode.SelectedFlow)
    {
        int gen = ++loadGeneration;
        StopAudioPlayback();
        savedNodePositions.Clear();
        selectedHircKey = null;
        selectedExportNode = null;

        if (export == null)
        {
            editorState.Unload();
            EndBusy();
            return;
        }

        SetBusy($"Loading {export.ObjectName.Instanced}…");
        try
        {
            var pkg = Pcc;
            // The background build adds the bank's STID names, so it works on a copy the UI isn't reading.
            var resolver = nameResolver.Clone();
            var index = packageIndex;
            string search = HircSearchBox?.Text;
            string cat = (HircTypeFilterBox?.SelectedItem as ComboBoxItem)?.Content as string;

            var (prepared, snapshot) = await Task.Run(() =>
            {
                var prep = WwiseBankEditorState.PrepareBank(export);
                BankViewSnapshot snap = null;
                if (prep.Draft != null)
                {
                    resolver.BankLabels = prep.Labels;
                    if (prep.Draft.STID?.BankIdToFilename != null)
                        resolver.AddSupplementalNames(prep.Draft.STID.BankIdToFilename.Select(x => x.FileName));

                    snap = BuildBankViewSnapshot(prep.Draft, export, pkg, resolver, index, search, cat, initialSelectHircId, initialScope);
                }
                return (prep, snap);
            });

            if (gen != loadGeneration) return;

            nameResolver = resolver;
            editorState.ApplyPrepared(prepared, raiseStateChanged: false);
            NotifyEditorStateProperties();

            if (snapshot != null)
            {
                ApplyBankViewSnapshot(prepared.Draft, snapshot);
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new System.Action(FrameGraph));
            }
            else
            {
                ClearLoadedBankViews();
            }
        }
        catch (Exception ex)
        {
            if (gen == loadGeneration)
            {
                MessageBox.Show(this, $"Failed to load {export.ObjectName.Instanced}:\n{ex.Message}",
                    Title, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        finally
        {
            if (gen == loadGeneration)
                EndBusy();
        }
    }

    private void NotifyEditorStateProperties()
    {
        nameResolver.BankLabels = editorState.Labels;
        OnPropertyChanged(nameof(IsBankLoaded));
        OnPropertyChanged(nameof(CanEditCurrentBank));
        OnPropertyChanged(nameof(IsEnglishDialogueBank));
        OnPropertyChanged(nameof(IsBankDirty));
        OnPropertyChanged(nameof(ShowReadOnlyBanner));
        OnPropertyChanged(nameof(ReadOnlyBannerText));
        OnPropertyChanged(nameof(UndoDescriptions));
        OnPropertyChanged(nameof(RedoDescriptions));
        CommandManager.InvalidateRequerySuggested();
    }

    private void ClearLoadedBankViews()
    {
        SetDraftExports(WwiseExportIndex.Empty);
        graphIndex = WwiseBankGraphIndex.Empty;
        graphScopeFocusKey = null;
        graphScopeFocusExport = null;
        scopeBackStack.Clear();
        ClearScopeAdditions();
        HierarchyTree.Clear();
        FlatHircItems.Clear();
        EmbeddedMedia.Clear();
        PackageStreams.Clear();
        ValidationIssues.Clear();
        GraphNodes.Clear();
        GraphConnections.Clear();
        InspectorHost.Content = null;
        if (ContentsHost != null) ContentsHost.Content = null;
        GraphScopeSummary = "No SoundBank loaded";
        NotifyScopeProperties();
    }

    private void EditorState_StateChanged(object sender, WwiseBankStateChangedEventArgs e)
    {
        if (e.Kind == WwiseBankStateChangeKind.Loaded && editorState.BankExport != null)
            nameResolver.SetDialogueFxNames(WwiseDialogueEffect.ShareSetNames(editorState.BankExport.Game));
        NotifyEditorStateProperties();
        if (suppressingStateRefresh) return;
        if (!editorState.IsLoaded)
        {
            ClearLoadedBankViews();
            return;
        }
        // Reverting reloads the bank from the package that's already indexed.
        if (e.Kind == WwiseBankStateChangeKind.Loaded && packageIndex.Package != editorState.BankExport.FileRef)
            RefreshPackageIndex();
        // ApplyToPackage doesn't change the Draft; callers refresh package exports if any were created.
        if (e.Kind == WwiseBankStateChangeKind.Applied)
            return;
        RefreshAllViews(preserveGraphPositions: true);
    }

    private async void SavePackage()
    {
        if (Pcc == null || IsBusy) return;
        if (editorState.IsDirty && !TryApplyBank()) return;
        await SaveAppliedPackageAsync(Pcc);
    }

    private async Task<bool> SaveAppliedPackageAsync(IMEPackage package)
    {
        try
        {
            await package.SaveAsync();
            // Release builds can report an I/O error via PackageSaveFailedCallback and return normally.
            if (package.IsModified)
            {
                StatusText = "The package still has unsaved changes.";
                return false;
            }
            StatusText = $"Saved package {Path.GetFileName(package.FilePath)}.";
            foreach (var b in allBanks) b.RefreshModified();
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to save {package.FilePath}:\n{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private async void SavePackageAs()
    {
        if (Pcc == null) return;
        if (editorState.IsDirty && !TryApplyBank()) return;
        string ext = Path.GetExtension(Pcc.FilePath);
        var dlg = new SaveFileDialog { Filter = $"*{ext}|*{ext}" };
        if (dlg.ShowDialog(this) == true)
        {
            await Pcc.SaveAsync(dlg.FileName);
            StatusText = $"Saved package as {Path.GetFileName(dlg.FileName)}.";
            foreach (var b in allBanks) b.RefreshModified();
        }
    }

    private bool handlingExternalBankChange;

    public override void HandleUpdate(List<PackageUpdate> updates)
    {
        // Keep bank dirty highlights fresh when package changes externally
        foreach (var b in allBanks) b.RefreshModified();
        RefreshExportsChangedElsewhere(updates);

        var bankExport = editorState.BankExport;
        if (bankExport == null || handlingExternalBankChange ||
            !updates.Any(u => u.Index == bankExport.UIndex || u.Change == PackageChange.ExportRemove))
            return;

        handlingExternalBankChange = true;
        try
        {
            if (bankExport.IsTrash() || bankExport.ClassName != "WwiseBank" || !Pcc.Exports.Contains(bankExport))
            {
                editorState.Unload();
                RebuildBankList();
                StatusText = $"{bankExport.ObjectName.Instanced} was removed from the package, so the editor closed it.";
                return;
            }
            if (!editorState.ExportChangedOutsideEditor) return;

            if (editorState.IsDirty && MessageBox.Show(this,
                    $"'{bankExport.ObjectName.Instanced}' was changed outside the Wwise Bank Editor.\n\n" +
                    "Reload it and discard your uncommitted edits? Choose No to keep your edits; applying them will overwrite the other change.",
                    "Bank Changed Elsewhere", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.No)
            {
                editorState.AcceptExternalChange();
                return;
            }
            _ = LoadSelectedBankAsync(bankExport);
            StatusText = $"Reloaded {bankExport.ObjectName.Instanced}: it was changed outside the editor.";
        }
        finally
        {
            handlingExternalBankChange = false;
        }
    }

    /// <summary>
    /// Picks up WwiseStream and WwiseEvent exports that another tool added, removed or edited. This editor's own
    /// changes are reported here too, but the index already has them by then.
    /// </summary>
    private void RefreshExportsChangedElsewhere(List<PackageUpdate> updates)
    {
        var package = packageIndex.Package;
        if (package == null || !updates.Any(u => u.Change.HasFlag(PackageChange.Export))) return;

        var exports = WwiseExportIndex.Build(package);
        if (exports.HasSameExports(packageIndex.Exports)) return;

        nameResolver.SetPackageNames(GetPackageNames(package));
        packageIndex = new PackageWwiseIndex { Package = package, Exports = exports, CrossBankIndex = packageIndex.CrossBankIndex };
        RefreshAllViews(preserveGraphPositions: true);
    }

    #endregion

    #region Refresh & Synchronization

    private static PackageWwiseIndex BuildPackageWwiseIndex(IMEPackage package)
    {
        if (package == null) return PackageWwiseIndex.Empty;

        return new PackageWwiseIndex
        {
            Package = package,
            Exports = WwiseExportIndex.Build(package),
            CrossBankIndex = WwisePackageCrossBankIndex.Build(package)
        };
    }

    private static BankViewSnapshot BuildBankViewSnapshot(
        WwiserBank bank,
        ExportEntry bankExport,
        IMEPackage package,
        WwiseNameResolver resolver,
        PackageWwiseIndex pkgIndex,
        string treeSearch,
        string treeCategory,
        uint? focusHircId = null,
        WwiseGraphScopeMode initialScope = WwiseGraphScopeMode.SelectedFlow)
    {
        resolver.SetDialogueFxNames(WwiseDialogueEffect.ShareSetNames(bankExport.Game));
        var routing = WwiseBusRouting.FromBank(bank);
        var gIndex = WwiseBankGraphIndex.Build(bank);
        var exports = pkgIndex.Exports.WithChanges(bankExport, []);

        // Live validation skips full binary serialization dry-run (ApplyToPackage runs the full check)
        var issues = WwiseBankOperations.Validate(bank, exports.StreamIds, exports.EventIds,
            runSerializationCheck: false, checkPrefetchStream: exports.CheckPrefetch,
            resolveExternalHirc: id => pkgIndex.CrossBankIndex.FormatExternalSummary(id, bankExport, resolver));

        var tree = WwiseGraphAndTreeBuilder.BuildHierarchyTree(bank, resolver, treeSearch, treeCategory,
            gIndex, pkgIndex.CrossBankIndex, bankExport);

        var items = bank.HIRC?.Items ?? [];
        var flat = new List<WwiseHircListRow>(items.Count);

        for (int i = 0; i < items.Count; i++)
        {
            var c = items[i];
            var (label, brush, icon) = WwiseGraphNode.GetPresentation(c.Type.Value);
            flat.Add(new WwiseHircListRow
            {
                Index = i,
                Id = c.Item.Id,
                Type = c.Type.Value,
                DisplayName = resolver.TryResolve(WwiseBankOperations.GetHircKey(c), out string n) ? n : $"{label} {c.Item.Id}",
                Summary = $"{label} · ID {c.Item.Id}",
                AccentBrush = brush,
                Icon = icon,
                Container = c
            });
        }

        var mediaRows = new List<WwiseMediaEntry>(bank.EmbeddedFiles.Count);
        var prefetchIds = WwiseBankOperations.PrefetchIds(bank);
        foreach (var file in bank.EmbeddedFiles)
        {
            var (fmt, prefetch) = GetCachedMediaInfo(file.Data, prefetchIds.Contains(file.Id));
            mediaRows.Add(new WwiseMediaEntry
            {
                Id = file.Id,
                SizeBytes = file.Data.Length,
                FormatSummary = fmt,
                ReferenceCount = gIndex.MediaReferenceCounts.GetValueOrDefault(file.Id),
                IsPrefetch = prefetch,
                Data = file.Data
            });
        }

        var scopeSelection = initialScope == WwiseGraphScopeMode.FullBank
            ? null
            : WwiseGraphAndTreeBuilder.CollectScopedHircIds(gIndex, resolver, focusHircId, null);
        var (graphNodes, graphConns) = WwiseGraphAndTreeBuilder.BuildGraph(
            bank, package, resolver, routing, showPackageExports: true,
            savedLocations: null, issues, exports,
            allowedHircIds: null, pkgIndex.CrossBankIndex, bankExport,
            allowedHircKeys: scopeSelection?.HircKeys);

        return new BankViewSnapshot
        {
            Exports = exports,
            Routing = routing,
            GraphIndex = gIndex,
            ScopeSelection = scopeSelection,
            Issues = issues,
            Tree = tree,
            FlatHirc = flat,
            EmbeddedMedia = mediaRows,
            PackageStreams = ReferencedStreams(exports, gIndex),
            GraphNodes = graphNodes,
            GraphConnections = graphConns
        };
    }

    private static List<WwiseStreamListEntry> ReferencedStreams(WwiseExportIndex exports, WwiseBankGraphIndex index) =>
        exports.StreamRows
            .Where(stream => index.StreamReferenceCounts.ContainsKey(stream.Id))
            .Select(stream => new WwiseStreamListEntry(stream, index.StreamReferenceCounts[stream.Id]))
            .ToList();

    private void UpdateValidationDisplay(List<WwiseValidationIssue> issues)
    {
        if (!ValidationIssuesEqual(ValidationIssues, issues))
            ValidationIssues.ReplaceAll(issues);

        int errs = issues.Count(i => i.Severity == WwiseValidationSeverity.Error);
        int warns = issues.Count(i => i.Severity == WwiseValidationSeverity.Warning);
        if (errs > 0)
        {
            ValidationSummary = $"{errs} Error{(errs == 1 ? "" : "s")}, {warns} Warn";
            ValidationBrush = ErrorStatusBrush;
        }
        else if (warns > 0)
        {
            ValidationSummary = $"{warns} Warning{(warns == 1 ? "" : "s")}";
            ValidationBrush = WarnStatusBrush;
        }
        else
        {
            ValidationSummary = "Valid";
            ValidationBrush = ValidStatusBrush;
        }
    }

    private void UpdateBkhdFields(WwiserBank bank)
    {
        string idText = bank.BKHD.SoundBankId.ToString(CultureInfo.InvariantCulture);
        string verText = bank.BKHD.BankGeneratorVersion.ToString(CultureInfo.InvariantCulture);
        string langText = bank.BKHD.LanguageIdStringHash.ToString(CultureInfo.InvariantCulture);
        string projText = bank.BKHD.ProjectId.ToString(CultureInfo.InvariantCulture);
        if (BkhdIdBox.Text != idText) BkhdIdBox.Text = idText;
        if (BkhdVersionBox.Text != verText) BkhdVersionBox.Text = verText;
        if (BkhdLangBox.Text != langText) BkhdLangBox.Text = langText;
        if (BkhdProjectIdBox.Text != projText) BkhdProjectIdBox.Text = projText;
    }

    private void ApplyBankViewSnapshot(WwiserBank bank, BankViewSnapshot snap)
    {
        SetDraftExports(snap.Exports);
        busRouting = snap.Routing;
        graphIndex = snap.GraphIndex ?? WwiseBankGraphIndex.Build(bank);
        graphScopeMode = snap.ScopeSelection == null ? WwiseGraphScopeMode.FullBank : WwiseGraphScopeMode.SelectedFlow;
        (IsScopedGraphMode ? ScopeSelectedBtn : ScopeFullBankBtn).IsChecked = true;
        scopeBackStack.Clear();
        ClearScopeAdditions();
        lastPastePosition = null;
        graphScopeFocusKey = snap.ScopeSelection?.FocusHircKey;
        graphScopeFocusExport = null;
        selectedHircKey = graphScopeFocusKey;
        selectedExportNode = null;

        UpdateValidationDisplay(snap.Issues);
        UpdateBkhdFields(bank);
        UpdateScopeBanner(snap.ScopeSelection, snap.GraphNodes.Count);

        HierarchyTree.ReplaceAll(snap.Tree);
        FlatHircItems.ReplaceAll(snap.FlatHirc);
        EmbeddedMedia.ReplaceAll(snap.EmbeddedMedia);
        PackageStreams.ReplaceAll(snap.PackageStreams);

        suppressingSelectionSync = true;
        GraphNodes.ReplaceAll(snap.GraphNodes);
        GraphConnections.ReplaceAll(snap.GraphConnections);
        suppressingSelectionSync = false;

        SyncSelectionAcrossViews();
        RefreshInspector();
        RefreshContentsView();
    }

    private HashSet<WwiseHircKey> ComputeCurrentScopeFilter(out WwiseScopedGraphSelection scopeSelection)
    {
        if (graphScopeMode != WwiseGraphScopeMode.SelectedFlow)
        {
            scopeSelection = null;
            return null;
        }
        // Resolve all users of a focused export, but keep its primary owner for Parent and Back.
        scopeSelection = WwiseGraphAndTreeBuilder.CollectScopedHircKeys(
            graphIndex, nameResolver, graphScopeFocusExport == null ? graphScopeFocusKey ?? selectedHircKey : null,
            graphScopeFocusExport ?? selectedExportNode, addedInScope);
        graphScopeFocusKey = scopeSelection.FocusHircKey;
        return scopeSelection.HircKeys;
    }

    private void UpdateScopeBanner(WwiseScopedGraphSelection scopeSelection, int shownNodeCount)
    {
        int totalHirc = graphIndex.TotalHircCount;
        if (graphScopeMode == WwiseGraphScopeMode.FullBank)
        {
            GraphScopeSummary = $"Full Bank · {shownNodeCount:N0} node{(shownNodeCount == 1 ? "" : "s")} ({totalHirc:N0} HIRC)";
        }
        else if (scopeSelection != null)
        {
            GraphScopeSummary = $"Scope: {scopeSelection.ScopeTitle} · {scopeSelection.HircKeys.Count:N0} of {totalHirc:N0} HIRC objects";
        }
        else
        {
            GraphScopeSummary = $"{totalHirc:N0} HIRC objects";
        }
        NotifyScopeProperties();
    }

    private void NotifyScopeProperties()
    {
        OnPropertyChanged(nameof(IsScopedGraphMode));
        OnPropertyChanged(nameof(CanScopeBack));
        OnPropertyChanged(nameof(CanScopeParent));
    }

    private void RememberGraphScope()
    {
        if (graphScopeFocusKey is not { } anchor) return;
        scopeBackStack.Push((anchor,
            graphScopeFocusExport is { IsEvent: false } stream ? stream.Id : null,
            graphScopeFocusExport is { IsEvent: true } ev ? ev.NodeKey : null));
    }

    private void SetGraphScopeFocus(WwiseHircKey hircKey, bool pushHistory, bool frameAfter, bool syncTree = true)
    {
        if (!editorState.IsLoaded || !graphIndex.ItemsByKey.ContainsKey(hircKey)) return;

        if (pushHistory && (graphScopeFocusExport != null || graphScopeFocusKey != hircKey))
            RememberGraphScope();

        graphScopeMode = WwiseGraphScopeMode.SelectedFlow;
        if (ScopeSelectedBtn != null) ScopeSelectedBtn.IsChecked = true;
        ClearScopeAdditions();
        graphScopeFocusKey = hircKey;
        graphScopeFocusExport = null;
        selectedHircKey = hircKey;
        selectedExportNode = null;

        savedNodePositions.Clear();
        RebuildGraph(preservePositions: false, syncTree: syncTree);
        RefreshInspector();
        RefreshContentsView();
        if (frameAfter)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new System.Action(FrameGraph));
    }

    private void SetGraphScopeFocusExport(WwiseExportReference export, bool frameAfter, bool pushHistory = true)
    {
        if (!editorState.IsLoaded || export == null) return;
        if (pushHistory && graphScopeFocusExport?.NodeKey != export.NodeKey)
            RememberGraphScope();

        graphScopeMode = WwiseGraphScopeMode.SelectedFlow;
        if (ScopeSelectedBtn != null) ScopeSelectedBtn.IsChecked = true;
        graphScopeFocusKey = null;
        ClearScopeAdditions();
        graphScopeFocusExport = export;
        selectedHircKey = null;
        selectedExportNode = export;

        savedNodePositions.Clear();
        RebuildGraph(preservePositions: false);
        RefreshInspector();
        RefreshContentsView();
        if (frameAfter)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new System.Action(FrameGraph));
    }

    private void GraphScopeMode_Click(object sender, RoutedEventArgs e)
    {
        if (!editorState.IsLoaded) return;
        string mode = (sender as FrameworkElement)?.Tag as string;
        var targetMode = mode == "FullBank" ? WwiseGraphScopeMode.FullBank : WwiseGraphScopeMode.SelectedFlow;
        if (targetMode == graphScopeMode) return;

        if (targetMode == WwiseGraphScopeMode.FullBank && graphIndex.TotalHircCount > 200)
        {
            var res = MessageBox.Show(this,
                $"This SoundBank contains {graphIndex.TotalHircCount:N0} HIRC objects.\n\n" +
                "Rendering the entire bank in a single graph may take several seconds and be difficult to navigate.\n" +
                "Switch to Full Bank view anyway?",
                "Large SoundBank Graph", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (res != MessageBoxResult.Yes)
            {
                if (ScopeSelectedBtn != null) ScopeSelectedBtn.IsChecked = true;
                return;
            }
        }

        ClearScopeAdditions();
        graphScopeMode = targetMode;
        savedNodePositions.Clear();
        RebuildGraph(preservePositions: false);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new System.Action(FrameGraph));
    }

    private void ScopeBack_Click(object sender, RoutedEventArgs e)
    {
        while (scopeBackStack.TryPop(out var prev))
        {
            WwiseExportReference export = null;
            if (prev.StreamId is uint id && graphIndex.ItemsBySourceKey.ContainsKey(id))
                export = draftExports.Streams.GetValueOrDefault(id);
            else if (prev.EventKey != null && graphIndex.ItemsByKey.ContainsKey(prev.Anchor))
                export = draftExports.Events.GetValueOrDefault(prev.Anchor.Id)?.FirstOrDefault(e => e.NodeKey == prev.EventKey);

            if (export != null)
            {
                SetGraphScopeFocusExport(export, frameAfter: true, pushHistory: false);
                return;
            }
            if (graphIndex.ItemsByKey.ContainsKey(prev.Anchor))
            {
                SetGraphScopeFocus(prev.Anchor, pushHistory: false, frameAfter: true);
                return;
            }
        }
        NotifyScopeProperties();
    }

    private void ScopeParent_Click(object sender, RoutedEventArgs e)
    {
        if (graphScopeFocusKey.HasValue && graphIndex.ParentByChildKey.TryGetValue(graphScopeFocusKey.Value, out var parentKey))
            SetGraphScopeFocus(parentKey, pushHistory: true, frameAfter: true);
    }

    private void GraphCanvas_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!editorState.IsLoaded) return;
        var container = FindVisualAncestor<ItemContainer>(e.OriginalSource as DependencyObject);
        if (container?.DataContext is not WwiseGraphNode node) return;

        if (node.IsExportNode)
            SetGraphScopeFocusExport(node.ExportReference, frameAfter: true);
        else
            SetGraphScopeFocus(node.HircKey, pushHistory: true, frameAfter: true);
        e.Handled = true;
    }

    private void SetDraftExports(WwiseExportIndex exports)
    {
        if (draftExports.BankName != null || exports.BankName != null)
        {
            foreach (var bank in allBanks)
                bank.SetDraftName(bank.Export == editorState.BankExport ? exports.BankName : null);
        }
        draftExports = exports;
        for (int i = exportsInScope.Count - 1; i >= 0; i--)
        {
            if (exports.Resolve(exportsInScope[i]) is { } current) exportsInScope[i] = current;
            else exportsInScope.RemoveAt(i);
        }
        selectedExportNode = exports.Resolve(selectedExportNode);
        graphScopeFocusExport = exports.Resolve(graphScopeFocusExport);
        // Keep the owner in focus when its stream is reassigned and the previous stream has no users left.
        if (graphScopeFocusExport is { IsEvent: false } stream && !graphIndex.ItemsBySourceKey.ContainsKey(stream.Id))
        {
            graphScopeFocusExport = null;
            if (selectedExportNode == stream)
            {
                selectedExportNode = null;
                selectedHircKey = graphScopeFocusKey;
            }
        }
    }

    /// <summary>
    /// Incrementally reconciles all views against the current draft so routine edits never tear down
    /// Nodify graph containers, reset pan/zoom, collapse the hierarchy tree, or re-parse unchanged media.
    /// </summary>
    private void RefreshAllViews(bool preserveGraphPositions, HashSet<WwiseHircKey> additionalSelection = null)
    {
        if (!editorState.IsLoaded) return;
        var bank = editorState.Draft;
        if (preserveGraphPositions) CaptureCurrentGraphPositions();

        busRouting = WwiseBusRouting.FromBank(bank);
        graphIndex = WwiseBankGraphIndex.Build(bank);
        SetDraftExports(packageIndex.Exports.WithChanges(editorState.BankExport, editorState.PendingChanges, draftExports));
        var issues = WwiseBankOperations.Validate(bank, draftExports.StreamIds, draftExports.EventIds,
            runSerializationCheck: false, checkPrefetchStream: draftExports.CheckPrefetch,
            resolveExternalHirc: id => packageIndex.CrossBankIndex.FormatExternalSummary(id, editorState.BankExport, nameResolver));
        UpdateValidationDisplay(issues);
        UpdateBkhdFields(bank);

        // If our focused node was deleted or re-ID'd, fall back gracefully to the current selection or default focus
        if (graphScopeFocusKey.HasValue && !graphIndex.ItemsByKey.ContainsKey(graphScopeFocusKey.Value))
            graphScopeFocusKey = selectedHircKey.HasValue && graphIndex.ItemsByKey.ContainsKey(selectedHircKey.Value)
                ? selectedHircKey
                : graphIndex.PickDefaultFocusKey();

        // 1. Reconcile graph in-place (preserving existing Nodify containers, wires, and layout)
        var allowedKeys = ComputeCurrentScopeFilter(out var scopeSelection);
        suppressingSelectionSync = true;
        if (!preserveGraphPositions)
        {
            GraphConnections.Clear();
            GraphNodes.Clear();
        }
        var pinsChangedNodes = new List<WwiseGraphNode>();
        bool graphTopologyChanged = WwiseGraphAndTreeBuilder.ReconcileGraph(
            GraphNodes, GraphConnections, bank, Pcc, nameResolver, busRouting,
            showPackageExports: true,
            preserveGraphPositions ? savedNodePositions : null,
            issues, draftExports,
            allowedHircIds: null, packageIndex.CrossBankIndex, editorState.BankExport,
            allowedHircKeys: allowedKeys,
            nodesWithChangedPins: pinsChangedNodes, additionalExports: exportsInScope);
        suppressingSelectionSync = false;
        if (pinsChangedNodes.Count > 0)
            ScheduleConnectorAnchorRefresh(pinsChangedNodes);
        UpdateScopeBanner(scopeSelection, GraphNodes.Count);

        // 2. Rebuild Hierarchy Tree only when structure or labels actually changed (preserving expansion state)
        string search = HircSearchBox?.Text;
        string cat = (HircTypeFilterBox?.SelectedItem as ComboBoxItem)?.Content as string;
        var newTree = WwiseGraphAndTreeBuilder.BuildHierarchyTree(bank, nameResolver, search, cat,
            graphIndex, packageIndex.CrossBankIndex, editorState.BankExport);
        if (!TreesStructurallyEqual(HierarchyTree, newTree))
        {
            var expandedState = CaptureTreeExpansionState(HierarchyTree);
            ApplyTreeExpansionState(newTree, expandedState);
            HierarchyTree.ReplaceAll(newTree);
        }

        // 3. Rebuild Flat HIRC & Media/Stream lists only when their visible rows actually changed
        var items = bank.HIRC?.Items ?? [];
        var newFlat = new List<WwiseHircListRow>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            var c = items[i];
            var (label, brush, icon) = WwiseGraphNode.GetPresentation(c.Type.Value);
            newFlat.Add(new WwiseHircListRow
            {
                Index = i,
                Id = c.Item.Id,
                Type = c.Type.Value,
                DisplayName = nameResolver.TryResolve(WwiseBankOperations.GetHircKey(c), out string n) ? n : $"{label} {c.Item.Id}",
                Summary = $"{label} · ID {c.Item.Id}",
                AccentBrush = brush,
                Icon = icon,
                Container = c
            });
        }
        if (!FlatRowsEqual(FlatHircItems, newFlat))
            FlatHircItems.ReplaceAll(newFlat);

        var newMedia = new List<WwiseMediaEntry>(bank.EmbeddedFiles.Count);
        var prefetchIds = WwiseBankOperations.PrefetchIds(bank);
        foreach (var file in bank.EmbeddedFiles)
        {
            var (fmt, prefetch) = GetCachedMediaInfo(file.Data, prefetchIds.Contains(file.Id));
            newMedia.Add(new WwiseMediaEntry
            {
                Id = file.Id,
                SizeBytes = file.Data.Length,
                FormatSummary = fmt,
                ReferenceCount = graphIndex.MediaReferenceCounts.GetValueOrDefault(file.Id),
                IsPrefetch = prefetch,
                Data = file.Data
            });
        }
        if (!MediaRowsEqual(EmbeddedMedia, newMedia))
            EmbeddedMedia.ReplaceAll(newMedia);

        var newStreams = ReferencedStreams(draftExports, graphIndex);
        if (!StreamRowsEqual(PackageStreams, newStreams))
            PackageStreams.ReplaceAll(newStreams);

        if (additionalSelection != null || graphTopologyChanged || !IsSelectionInSync())
            SyncSelectionAcrossViews(additionalSelection: additionalSelection);
        else
            UpdateConnectionHighlights();

        RefreshInspector();
        RefreshContentsView();
    }

    private static bool ValidationIssuesEqual(IReadOnlyList<WwiseValidationIssue> a, IReadOnlyList<WwiseValidationIssue> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].Severity != b[i].Severity || a[i].ObjectId != b[i].ObjectId || a[i].Message != b[i].Message)
                return false;
        }
        return true;
    }

    private static bool TreesStructurallyEqual(IReadOnlyList<WwiseTreeItem> a, IReadOnlyList<WwiseTreeItem> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].HircId != b[i].HircId || a[i].Header != b[i].Header || a[i].Detail != b[i].Detail)
                return false;
            if (!TreesStructurallyEqual(a[i].Children, b[i].Children))
                return false;
        }
        return true;
    }

    private static Dictionary<string, bool> CaptureTreeExpansionState(IEnumerable<WwiseTreeItem> items)
    {
        var map = new Dictionary<string, bool>();
        void Walk(IEnumerable<WwiseTreeItem> list)
        {
            foreach (var item in list)
            {
                string key = item.IsCategory
                    ? "CAT:" + (item.Header?.Split(" (")[0] ?? "")
                    : item.HircKey.HasValue
                        ? $"KEY:{(int)item.HircKey.Value.Namespace}:{item.HircKey.Value.Id}"
                        : item.HircId.HasValue ? $"ID:{item.HircId.Value}" : null;
                if (key != null) map[key] = item.IsExpanded;
                if (item.Children.Count > 0) Walk(item.Children);
            }
        }
        Walk(items);
        return map;
    }

    private static void ApplyTreeExpansionState(IEnumerable<WwiseTreeItem> items, Dictionary<string, bool> map)
    {
        foreach (var item in items)
        {
            string key = item.IsCategory
                ? "CAT:" + (item.Header?.Split(" (")[0] ?? "")
                : item.HircKey.HasValue
                    ? $"KEY:{(int)item.HircKey.Value.Namespace}:{item.HircKey.Value.Id}"
                    : item.HircId.HasValue ? $"ID:{item.HircId.Value}" : null;
            if (key != null && map.TryGetValue(key, out bool expanded))
                item.IsExpanded = expanded;
            if (item.Children.Count > 0) ApplyTreeExpansionState(item.Children, map);
        }
    }

    private static bool FlatRowsEqual(IReadOnlyList<WwiseHircListRow> a, IReadOnlyList<WwiseHircListRow> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].Id != b[i].Id || a[i].Type != b[i].Type || a[i].DisplayName != b[i].DisplayName || a[i].Summary != b[i].Summary)
                return false;
        }
        return true;
    }

    private static bool MediaRowsEqual(IReadOnlyList<WwiseMediaEntry> a, IReadOnlyList<WwiseMediaEntry> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].Id != b[i].Id || a[i].SizeBytes != b[i].SizeBytes || a[i].ReferenceCount != b[i].ReferenceCount
                || a[i].IsPrefetch != b[i].IsPrefetch || !ReferenceEquals(a[i].Data, b[i].Data))
                return false;
        }
        return true;
    }

    private static bool StreamRowsEqual(IReadOnlyList<WwiseStreamListEntry> a, IReadOnlyList<WwiseStreamListEntry> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].Export != b[i].Export || a[i].Id != b[i].Id || a[i].Storage != b[i].Storage
                || a[i].ReferenceCount != b[i].ReferenceCount || a[i].Name != b[i].Name)
                return false;
        }
        return true;
    }

    private bool IsSelectionInSync()
    {
        if (selectedHircKey.HasValue)
            return SelectedGraphNodes.Count == 1 && !SelectedGraphNodes[0].IsExportNode && SelectedGraphNodes[0].HircKey == selectedHircKey.Value;
        if (selectedExportNode != null)
            return SelectedGraphNodes.Count == 1 && SelectedGraphNodes[0].IsExportNode && SelectedGraphNodes[0].ExportReference == selectedExportNode;
        return SelectedGraphNodes.Count == 0;
    }

    private void RebuildHierarchyTree()
    {
        if (!editorState.IsLoaded) return;
        string search = HircSearchBox?.Text;
        string cat = (HircTypeFilterBox?.SelectedItem as ComboBoxItem)?.Content as string;
        var expandedState = CaptureTreeExpansionState(HierarchyTree);
        var tree = WwiseGraphAndTreeBuilder.BuildHierarchyTree(editorState.Draft, nameResolver, search, cat,
            graphIndex, packageIndex.CrossBankIndex, editorState.BankExport);
        if (string.IsNullOrWhiteSpace(search))
            ApplyTreeExpansionState(tree, expandedState);
        HierarchyTree.ReplaceAll(tree);
    }

    private void RebuildGraph(bool preservePositions = true, IReadOnlyList<WwiseValidationIssue> issues = null, bool syncTree = true)
    {
        if (!editorState.IsLoaded) return;
        if (preservePositions) CaptureCurrentGraphPositions();

        var allowedKeys = ComputeCurrentScopeFilter(out var scopeSelection);
        suppressingSelectionSync = true;
        if (!preservePositions)
        {
            GraphConnections.Clear();
            GraphNodes.Clear();
        }
        var pinsChangedNodes = new List<WwiseGraphNode>();
        WwiseGraphAndTreeBuilder.ReconcileGraph(
            GraphNodes, GraphConnections, editorState.Draft, Pcc, nameResolver, busRouting,
            showPackageExports: true,
            preservePositions ? savedNodePositions : null,
            issues ?? ValidationIssues.ToList(),
            draftExports,
            allowedHircIds: null, packageIndex.CrossBankIndex, editorState.BankExport,
            allowedHircKeys: allowedKeys,
            nodesWithChangedPins: pinsChangedNodes, additionalExports: exportsInScope);
        suppressingSelectionSync = false;
        if (pinsChangedNodes.Count > 0)
            ScheduleConnectorAnchorRefresh(pinsChangedNodes);

        UpdateScopeBanner(scopeSelection, GraphNodes.Count);
        SyncSelectionAcrossViews(syncTree);
    }

    /// <summary>
    /// Forces Nodify Connectors inside affected node containers to re-measure their anchor coordinates
    /// after dynamic pins shift inside a centered tray (which does not change ItemContainer.RenderSize).
    /// </summary>
    private void ScheduleConnectorAnchorRefresh(IReadOnlyList<WwiseGraphNode> affectedNodes)
    {
        if (affectedNodes == null || affectedNodes.Count == 0 || GraphCanvas == null) return;
        var targets = affectedNodes.ToList();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new System.Action(() =>
        {
            foreach (var node in targets)
            {
                if (GraphCanvas.ItemContainerGenerator.ContainerFromItem(node) is DependencyObject container)
                    RefreshConnectorAnchors(container);
            }
        }));
    }

    private static void RefreshConnectorAnchors(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Connector connector)
                connector.UpdateAnchor();
            RefreshConnectorAnchors(child);
        }
    }

    private void CaptureCurrentGraphPositions()
    {
        foreach (var n in GraphNodes)
            savedNodePositions[n.NodeKey] = n.Location;
    }

    private void SyncSelectionAcrossViews(bool syncTree = true, HashSet<WwiseHircKey> additionalSelection = null)
    {
        if (suppressingSelectionSync) return;
        suppressingSelectionSync = true;
        try
        {
            // Sync graph selection
            SelectedGraphNodes.Clear();
            if (selectedHircKey.HasValue)
            {
                var targetKey = selectedHircKey.Value;
                var gNode = GraphNodes.FirstOrDefault(n => !n.IsExportNode && n.HircKey == targetKey);
                if (gNode != null) SelectedGraphNodes.Add(gNode);
                if (additionalSelection != null)
                    foreach (var node in GraphNodes)
                        if (!node.IsExportNode && node != gNode && additionalSelection.Contains(node.HircKey))
                            SelectedGraphNodes.Add(node);

                var flatRow = FlatHircItems.FirstOrDefault(r => r.HircKey == targetKey)
                              ?? FlatHircItems.FirstOrDefault(r => r.Id == targetKey.Id);
                if (flatRow != null) FlatHircListBox.SelectedItem = flatRow;

                if (syncTree)
                {
                    // Avoid fighting WPF's TreeView when the target node is already selected, and clear any
                    // stale IsSelected flag on other nodes first so two TreeViewItems can never compete for focus.
                    if (HierarchyTreeView?.SelectedItem is not WwiseTreeItem cur || cur.HircKey != targetKey)
                    {
                        ClearTreeSelection(HierarchyTree, targetKey);
                        SelectTreeNodeByKey(HierarchyTree, targetKey);
                    }
                }
            }
            else if (selectedExportNode != null)
            {
                var gNode = GraphNodes.FirstOrDefault(n => n.IsExportNode && n.ExportReference == selectedExportNode);
                if (gNode != null) SelectedGraphNodes.Add(gNode);
            }
        }
        finally
        {
            suppressingSelectionSync = false;
        }
        UpdateConnectionHighlights();
    }

    private static void ClearTreeSelection(IEnumerable<WwiseTreeItem> items, WwiseHircKey keepKey)
    {
        foreach (var item in items)
        {
            if (item.IsSelected && item.HircKey != keepKey)
                item.IsSelected = false;
            if (item.Children.Count > 0)
                ClearTreeSelection(item.Children, keepKey);
        }
    }

    private static bool SelectTreeNodeByKey(IEnumerable<WwiseTreeItem> items, WwiseHircKey targetKey)
    {
        bool found = false;
        foreach (var item in items)
        {
            bool childFound = SelectTreeNodeByKey(item.Children, targetKey);
            if (!found && item.HircKey == targetKey)
            {
                if (!item.IsSelected) item.IsSelected = true;
                found = true;
            }
            else if (childFound)
            {
                if (!item.IsExpanded) item.IsExpanded = true;
                found = true;
            }
        }
        return found;
    }

    private void RefreshInspector()
    {
        if (!editorState.IsLoaded)
        {
            InspectorHost.Content = null;
            return;
        }

        double prevScroll = InspectorScrollViewer?.VerticalOffset ?? 0;

        if (selectedExportNode != null)
        {
            InspectorHost.Content = WwiseInspectorBuilder.BuildExportInspector(this, selectedExportNode);
        }
        else
        {
            var container = selectedHircKey.HasValue
                ? WwiseBankOperations.FindItem(editorState.Draft, selectedHircKey.Value)
                : null;
            InspectorHost.Content = WwiseInspectorBuilder.BuildInspector(this, container);
        }

        if (prevScroll > 0 && InspectorScrollViewer != null)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new System.Action(() =>
            {
                InspectorScrollViewer?.ScrollToVerticalOffset(prevScroll);
            }));
        }
    }

    private void RefreshContentsView()
    {
        if (ContentsHost == null) return;
        if (!editorState.IsLoaded)
        {
            ContentsHost.Content = null;
            return;
        }
        ContentsHost.Content = WwiseContentsViewBuilder.Build(this, selectedHircKey, selectedExportNode);
    }

    #endregion

    #region Graph Interactions (Connect, Disconnect, Quick-Add, Frame, Layout)

    private void SelectedGraphNodes_CollectionChanged(object sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (suppressingSelectionSync) return;
        UpdateConnectionHighlights();

        var first = SelectedGraphNodes.FirstOrDefault();
        if (first == null) return;

        if (first.IsExportNode)
        {
            selectedExportNode = first.ExportReference;
            selectedHircKey = null;
        }
        else
        {
            selectedExportNode = null;
            selectedHircKey = first.HircKey;
        }
        RefreshInspector();
        RefreshContentsView();
    }

    /// <summary>
    /// Highlights all connections along the upstream &amp; downstream flow of the selected node(s)
    /// and softly dims unrelated wires so dense bank graphs are immediately readable.
    /// </summary>
    private void UpdateConnectionHighlights()
    {
        if (GraphConnections.Count == 0) return;
        if (SelectedGraphNodes.Count == 0)
        {
            foreach (var c in GraphConnections)
            {
                c.IsHighlighted = false;
                c.Opacity = 1.0;
            }
            return;
        }

        var highlightedConns = new HashSet<WwiseGraphConnection>();
        var outByNode = GraphConnections.ToLookup(c => c.From.Owner);
        var inByNode = GraphConnections.ToLookup(c => c.To.Owner);

        // Walk downstream (outputs -> targets) and upstream (inputs -> triggers/parents) from selected nodes
        var fwdVisited = new HashSet<WwiseGraphNode>(SelectedGraphNodes);
        var fwdQueue = new Queue<WwiseGraphNode>(SelectedGraphNodes);
        while (fwdQueue.Count > 0)
        {
            var cur = fwdQueue.Dequeue();
            foreach (var c in outByNode[cur])
            {
                highlightedConns.Add(c);
                if (fwdVisited.Add(c.To.Owner))
                    fwdQueue.Enqueue(c.To.Owner);
            }
        }

        var bwdVisited = new HashSet<WwiseGraphNode>(SelectedGraphNodes);
        var bwdQueue = new Queue<WwiseGraphNode>(SelectedGraphNodes);
        while (bwdQueue.Count > 0)
        {
            var cur = bwdQueue.Dequeue();
            foreach (var c in inByNode[cur])
            {
                highlightedConns.Add(c);
                if (bwdVisited.Add(c.From.Owner))
                    bwdQueue.Enqueue(c.From.Owner);
            }
        }

        foreach (var c in GraphConnections)
        {
            bool hi = highlightedConns.Contains(c);
            c.IsHighlighted = hi;
            c.Opacity = hi ? 1.0 : 0.55;
        }
    }

    internal static bool WouldCreateBusCycle(WwiserBank bank, uint childBusId, uint candidateParentBusId)
    {
        if (childBusId == 0 || candidateParentBusId == 0) return false;
        if (childBusId == candidateParentBusId) return true;
        var visited = new HashSet<uint> { childBusId };
        uint cur = candidateParentBusId;
        while (cur != 0 && visited.Add(cur))
        {
            if (WwiseBankOperations.FindItem(bank, cur, WwiseHircNamespace.Bus)?.Item is not Bus b)
                break;
            cur = b.OverrideBusId;
        }
        return cur == childBusId;
    }

    private void HandleGraphConnect(object param)
    {
        if (!CanEditCurrentBank) return;
        if (param is not ITuple { Length: 2 } pair || pair[0] is not WwiseGraphPin a || pair[1] is not WwiseGraphPin b)
            return;
        if (a.Owner == b.Owner || a.IsInput == b.IsInput) return;

        var outPin = a.IsInput ? b : a;
        var inPin = a.IsInput ? a : b;
        uint srcId = outPin.Owner.Id;
        uint dstId = inPin.Owner.Id;
        if (outPin.Kind == WwisePinKind.EventExportOut && inPin.Kind == WwisePinKind.EventIn)
        {
            var ev = outPin.Owner.ExportReference;
            if (ev == null || dstId == 0 || srcId == dstId || !CanEditEventLink(ev)) return;
            string description = $"Pair {ev.Name} with Event {dstId}";
            CommitEdit(description, _ => { }, new PendingPackageChange(description)
            {
                EventLinks = [new(ev, dstId)]
            });
            return;
        }
        if (outPin.Kind == WwisePinKind.MediaOut && inPin.Kind == WwisePinKind.MediaIn)
        {
            ConnectMedia(outPin.Owner, inPin.Owner);
            return;
        }
        if (outPin.Owner.IsExportNode || inPin.Owner.IsExportNode) return;

        var srcKey = outPin.Owner.HircKey;
        var dstKey = inPin.Owner.HircKey;
        // 1. Flow connections
        if (outPin.Kind == WwisePinKind.EventActionsOut && inPin.Kind == WwisePinKind.ActionIn)
        {
            CommitEdit($"Link Event {srcId} → Action {dstId}", bank => WwiseBankOperations.LinkEventToAction(bank, srcId, dstId));
        }
        else if (outPin.Kind == WwisePinKind.ActionTargetOut && inPin.Kind == WwisePinKind.FlowIn)
        {
            CommitEdit($"Set Action {srcId} Target → {dstId}", bank =>
            {
                if (WwiseBankOperations.FindItem(bank, srcId, WwiseHircNamespace.Action)?.Item is Action act)
                {
                    act.TargetId = dstId;
                    act.IsBus = dstKey.Namespace == WwiseHircNamespace.Bus;
                }
            });
        }
        else if (outPin.Kind == WwisePinKind.FlowChildrenOut && inPin.Kind == WwisePinKind.FlowIn)
        {
            var draft = editorState.Draft;
            var parent = WwiseBankOperations.FindItem(draft, srcKey);
            var child = WwiseBankOperations.FindItem(draft, dstKey);
            if (parent != null && child != null && !WwiseBankOperations.CanParent(parent.Item, child.Item))
                StatusText = $"Cannot attach: a {child.Type.Value} can't be a child of {parent.Type.Value}.";
            else if (WwiseBankOperations.WouldCreateCycle(draft, dstId, srcId))
                StatusText = "Cannot attach: would create a hierarchy cycle.";
            else
                CommitEdit($"Attach {dstId} under {srcId}", bank => WwiseBankOperations.SetDirectParent(bank, dstId, srcId));
        }
        // 2. Hierarchy connections
        else if (outPin.Kind == WwisePinKind.HierarchyChildrenOut && inPin.Kind == WwisePinKind.HierarchyIn &&
                 dstKey.Namespace == WwiseHircNamespace.AudioNode)
        {
            var draft = editorState.Draft;
            var parent = WwiseBankOperations.FindItem(draft, srcKey);
            var child = WwiseBankOperations.FindItem(draft, dstKey);
            if (parent != null && child != null && !WwiseBankOperations.CanParent(parent.Item, child.Item))
                StatusText = $"Cannot attach: a {child.Type.Value} can't go under {parent.Type.Value}.";
            else if (WwiseBankOperations.WouldCreateCycle(draft, dstId, srcId))
                StatusText = "Cannot attach: would create a hierarchy cycle.";
            else
                CommitEdit($"Attach {dstId} under Actor-Mixer {srcId}", bank => WwiseBankOperations.SetDirectParent(bank, dstId, srcId));
        }
        else if (outPin.Kind == WwisePinKind.ParentBusOut && inPin.Kind == WwisePinKind.HierarchyIn &&
                 srcKey.Namespace == WwiseHircNamespace.Bus && dstKey.Namespace == WwiseHircNamespace.Bus)
        {
            if (WouldCreateBusCycle(editorState.Draft, srcId, dstId))
                StatusText = "Cannot parent Bus: would create a bus hierarchy cycle.";
            else
                CommitEdit($"Set Bus {srcId} Parent → Bus {dstId}", bank =>
                {
                    if (WwiseBankOperations.FindItem(bank, srcKey)?.Item is Bus bus && srcId != dstId)
                    {
                        bus.OverrideBusId = dstId;
                        // IdDeviceShareset only serializes on Master Buses (OverrideBusId == 0)
                        bus.IdDeviceShareset = 0;
                    }
                });
        }
        // 3. Variable connections
        else if (outPin.Kind == WwisePinKind.EffectFxOut && inPin.Kind == WwisePinKind.EffectFxIn)
        {
            bool isShareSet = inPin.Owner.HircType == HircType.FxShareSet;
            var draftSrc = WwiseBankOperations.FindItem(editorState.Draft, srcKey)?.Item;
            if (draftSrc is not (Action { ActionParams: SetFX }))
            {
                List<FxChunk> draftChunks = draftSrc switch
                {
                    IHasNode hn => hn.NodeBaseParameters.FxParams?.FxChunks,
                    Bus bus => bus.FxParams?.FxChunks,
                    _ => null
                };
                if (draftChunks == null) return;
                if (draftChunks.Any(fx => fx.Id == dstId && fx.IsShareSet == isShareSet))
                {
                    StatusText = $"Effect FX {dstId} is already attached to {srcId}.";
                    return;
                }
                if (draftChunks.Count >= 4)
                {
                    StatusText = "Cannot attach Effect FX: all 4 insert FX slots are already occupied.";
                    return;
                }
            }

            CommitEdit($"Attach Effect FX {dstId} to {srcId}", bank =>
                ApplyEffectFxConnection(bank, srcKey, dstId, isShareSet));
        }
        else if (outPin.Kind == WwisePinKind.AttenuationOut && inPin.Kind == WwisePinKind.AttenuationIn)
        {
            CommitEdit($"Set Attenuation {dstId} on {srcId}", bank =>
                ApplyAttenuationConnection(bank, srcKey, dstId));
        }
        else if (outPin.Kind == WwisePinKind.AuxBusOut && inPin.Kind == WwisePinKind.BusRouteIn)
        {
            AuxParams draftAux = (WwiseBankOperations.FindItem(editorState.Draft, srcKey)?.Item as Bus)?.AuxParams;
            if (draftAux == null) return;
            uint[] existingIds = draftAux.AuxId ?? [];
            if (draftAux.HasAux && existingIds.Contains(dstId))
            {
                StatusText = $"Aux Bus {dstId} is already assigned on {srcId}.";
                return;
            }
            if (draftAux.HasAux && existingIds.Length >= 4 && Array.IndexOf(existingIds, 0u) < 0)
            {
                StatusText = "Cannot add Aux Bus send: all 4 Aux Bus slots are already occupied.";
                return;
            }

            CommitEdit($"Add Aux Bus {dstId} on {srcId}", bank =>
                ApplyAuxBusConnection(bank, srcKey, dstId));
        }
        else if (outPin.Kind == WwisePinKind.DeviceOut && inPin.Kind == WwisePinKind.DeviceIn)
        {
            if (WwiseBankOperations.FindItem(editorState.Draft, srcKey)?.Item is not Bus draftBus) return;
            if (draftBus.OverrideBusId != 0)
            {
                StatusText = "Audio Device ShareSets can only be assigned to a Master Bus (OverrideBusId = 0).";
                return;
            }
            CommitEdit($"Set Audio Device {dstId} on Bus {srcId}", bank =>
            {
                if (WwiseBankOperations.FindItem(bank, srcKey)?.Item is Bus bus && bus.OverrideBusId == 0)
                    bus.IdDeviceShareset = dstId;
            });
        }
        else if (outPin.Kind == WwisePinKind.DuckOut && inPin.Kind == WwisePinKind.BusRouteIn)
        {
            if (WwiseBankOperations.FindItem(editorState.Draft, srcKey)?.Item is not Bus draftBus) return;
            if (draftBus.Ducks != null && draftBus.Ducks.Any(d => d.BusId == dstId))
            {
                StatusText = $"Bus {dstId} is already in {srcId}'s Auto-Duck list.";
                return;
            }
            CommitEdit($"Add Auto-Duck Target {dstId} on Bus {srcId}", bank =>
            {
                if (WwiseBankOperations.FindItem(bank, srcKey)?.Item is Bus bus)
                {
                    bus.Ducks ??= [];
                    if (!bus.Ducks.Any(d => d.BusId == dstId))
                        bus.Ducks.Add(new DuckInfo { BusId = dstId, DuckVolume = -6f, FadeOutTime = 100, FadeInTime = 200 });
                }
            });
        }
        else if (outPin.Kind == WwisePinKind.StateOut && inPin.Kind == WwisePinKind.StateIn)
        {
            StatusText = "States require a State Group & State ID — assign them in the Inspector's State Groups section.";
        }
        else if (outPin.Category != inPin.Category)
        {
            StatusText = $"Cannot connect {outPin.Category} '{outPin.Title}' to {inPin.Category} '{inPin.Title}' — match Flow, Hierarchy, or Variable slots.";
        }
        else
        {
            StatusText = $"Cannot connect {outPin.Title} to {inPin.Title}.";
        }
    }

    private bool IsEventLinkEditable(WwiseExportReference ev) =>
        ev.Export == null || WwisePackageSync.CanPairEvent(ev.Export, editorState.BankExport);

    private bool CanEditEventLink(WwiseExportReference ev)
    {
        if (IsEventLinkEditable(ev)) return true;
        StatusText = $"{ev.Name} belongs to another bank.";
        return false;
    }

    private void ConnectMedia(WwiseGraphNode owner, WwiseGraphNode target)
    {
        uint id = target.Id;
        var draft = editorState.Draft;
        var item = WwiseBankOperations.FindItem(draft, owner.HircKey)?.Item;
        if (id == 0 || item is not (Sound or MusicTrack)) return;
        FxBase fx = null;
        if (!target.IsExportNode)
        {
            fx = WwiseBankOperations.FindItem(draft, target.HircKey)?.Item as FxBase;
            if (fx?.Plugin.PluginType != 2) return;
            if (fx is FxShareSet &&
                WwiseBankOperations.FindItem(draft, id, WwiseHircNamespace.FxCustom)?.Item is FxCustom custom &&
                custom.Plugin.PluginId == fx.Plugin.PluginId)
            {
                StatusText = $"Source {id} has the same plugin in FX Custom and FX ShareSet. Give the ShareSet a unique ID first.";
                return;
            }
        }

        if (item is MusicTrack track && track.Sources.Any(s => s.MediaInformation.SourceId == id))
        {
            StatusText = $"Source {id} is already on Music Track {owner.Id}.";
            return;
        }
        if (item is Sound sound && MatchesMedia(sound.BankSourceData, id, fx != null) &&
            (fx == null || sound.BankSourceData.Plugin.PluginId == fx.Plugin.PluginId)) return;

        CommitEdit($"Link {owner.TypeLabel} {owner.Id} to {target.Title}", bank =>
        {
            var source = WwiseBankFactory.CreateMediaSource(id);
            if (fx == null) WwiseBankOperations.UseExistingPrefetch(bank, source);
            else
            {
                source.StreamType.Value = StreamType.StreamTypeInner.DataBnk;
                source.Plugin.PluginId = fx.Plugin.PluginId;
                // Source parameters are serialized inline. Keep them independent of the FX object.
                uint version = bank.BKHD.BankGeneratorVersion;
                byte[] bytes = fx.PluginParameters.GetRawBytes(version);
                source.PluginParameters.PluginParams = PluginParamRegistry.Deserialize(fx.Plugin.PluginId, bytes, version)
                    ?? new EmptyPluginParams { Data = bytes };
            }
            if (item is Sound snd)
            {
                source.MediaInformation.Flags = snd.BankSourceData.MediaInformation.Flags &
                    (MediaInformation.MediaInformationFlags.IsLanguageSpecific | MediaInformation.MediaInformationFlags.NonCachable);
                snd.BankSourceData = source;
            }
            else if (item is MusicTrack mt)
                mt.Sources.Add(source);
        });
    }

    private static bool MatchesMedia(BankSourceData source, uint id, bool plugin) =>
        source.MediaInformation.SourceId == id && WwiseBankOperations.IsSourcePlugin(source) == plugin &&
        (plugin || source.StreamType.Value != StreamType.StreamTypeInner.DataBnk);

    internal static void ApplyEffectFxConnection(WwiserBank bank, WwiseHircKey srcKey, uint dstId, bool isShareSet)
    {
        var srcItem = WwiseBankOperations.FindItem(bank, srcKey)?.Item;
        if (srcItem is Action act && act.ActionParams is SetFX setFx)
        {
            setFx.FXId = dstId;
            setFx.IsShared = isShareSet;
            return;
        }

        List<FxChunk> chunks = srcItem switch
        {
            IHasNode hn => hn.NodeBaseParameters.FxParams?.FxChunks,
            Bus bus => bus.FxParams?.FxChunks,
            _ => null
        };
        if (chunks == null || chunks.Count >= 4 || chunks.Any(fx => fx.Id == dstId && fx.IsShareSet == isShareSet))
            return;

        byte nextSlot = 0;
        while (nextSlot < 4 && chunks.Any(fx => fx.FxIndex == nextSlot)) nextSlot++;
        chunks.Add(new FxChunk { FxIndex = nextSlot, Id = dstId, IsShareSet = isShareSet });
    }

    internal static void ApplyAttenuationConnection(WwiserBank bank, WwiseHircKey srcKey, uint dstId)
    {
        var srcItem = WwiseBankOperations.FindItem(bank, srcKey)?.Item;
        if (srcItem is IHasNode hn)
        {
            var ip = hn.NodeBaseParameters.InitialParams62;
            if (ip != null)
            {
                int idx = ip.ParameterIds.FindIndex(p => p.PropValue == PropId.AttenuationID);
                if (idx >= 0 && idx < ip.ParameterValues.Count)
                    ip.ParameterValues[idx] = InitialParamsV62.ParameterValue.FromRawUInt(dstId);
                else
                    ip.AddParameter(PropId.AttenuationID, InitialParamsV62.ParameterValue.FromRawUInt(dstId));
            }
            if (hn.NodeBaseParameters.PositioningChunk != null && hn.NodeBaseParameters.PositioningChunk.AttenuationId != 0)
                hn.NodeBaseParameters.PositioningChunk.AttenuationId = dstId;
        }
        else if (srcItem is Bus bus)
        {
            if (bus.PropBundle != null)
            {
                int idx = bus.PropBundle.ParameterIds.FindIndex(p => p.PropValue == PropId.AttenuationID);
                if (idx >= 0 && idx < bus.PropBundle.ParameterValues.Count)
                    bus.PropBundle.ParameterValues[idx] = InitialParamsV62.ParameterValue.FromRawUInt(dstId);
                else
                    bus.PropBundle.AddParameter(PropId.AttenuationID, InitialParamsV62.ParameterValue.FromRawUInt(dstId));
            }
            if (bus.PositioningChunk != null && bus.PositioningChunk.AttenuationId != 0)
                bus.PositioningChunk.AttenuationId = dstId;
        }
    }

    internal static void ApplyAuxBusConnection(WwiserBank bank, WwiseHircKey srcKey, uint dstId)
    {
        AuxParams aux = (WwiseBankOperations.FindItem(bank, srcKey)?.Item as Bus)?.AuxParams;
        if (aux == null) return;
        uint[] slots = aux.AuxId is { Length: >= 4 } existing
            ? existing
            : new uint[4];
        if (!aux.HasAux)
        {
            // Freshly enabling user aux sends: clear any stale unserialized values before writing slot 0
            Array.Clear(slots, 0, slots.Length);
        }
        if (slots.Contains(dstId)) return;
        int freeIdx = Array.IndexOf(slots, 0u);
        if (freeIdx < 0) return;
        slots[freeIdx] = dstId;
        aux.AuxId = slots;
        aux.HasAux = true;
    }

    internal static void RemoveConnectionFromBank(WwiserBank b, WwiseGraphConnection conn)
    {
        if (b == null || conn == null || conn.From.Owner.IsExportNode) return;

        uint fromId = conn.From.Owner.Id;
        uint toId = conn.To.Owner.Id;
        var fromKey = conn.From.Owner.HircKey;

        static void RemovePropUInt(List<SmartPropId> ids, List<InitialParamsV62.ParameterValue> vals, PropId targetProp, uint targetVal)
        {
            if (ids == null || vals == null) return;
            for (int i = Math.Min(ids.Count, vals.Count) - 1; i >= 0; i--)
            {
                if (ids[i].PropValue == targetProp && vals[i].RawUInt == targetVal)
                {
                    ids.RemoveAt(i);
                    vals.RemoveAt(i);
                }
            }
        }

        static void RemoveStateInstance(StateChunk sc, uint stateId)
        {
            if (sc?.GroupChunks == null) return;
            foreach (var gc in sc.GroupChunks)
                gc.StateGroup?.States?.RemoveAll(s => s.StateInstanceId == stateId);
            sc.GroupChunks.RemoveAll(gc => gc.StateGroup?.States == null || gc.StateGroup.States.Count == 0);
        }

        switch (conn.Kind)
        {
            case WwiseConnectionKind.MediaStream:
            case WwiseConnectionKind.SourcePlugin:
            {
                bool Matches(BankSourceData source) => MatchesMedia(source, toId, conn.Kind == WwiseConnectionKind.SourcePlugin);
                var item = WwiseBankOperations.FindItem(b, fromKey)?.Item;
                if (item is Sound snd && Matches(snd.BankSourceData))
                {
                    snd.BankSourceData = WwiseBankFactory.CreateMediaSource(0, StreamType.StreamTypeInner.DataBnk);
                }
                else if (item is MusicTrack mt && mt.Sources.RemoveAll(Matches) > 0 &&
                         !mt.Sources.Any(s => s.MediaInformation.SourceId == toId))
                {
                    // Keep timing and automation indexes intact for reassignment in the Inspector.
                    foreach (var clip in mt.Playlist.Where(c => c.SourceId == toId)) clip.SourceId = 0;
                }
                break;
            }

            case WwiseConnectionKind.EventToAction:
                WwiseBankOperations.UnlinkEventFromAction(b, fromId, toId);
                break;

            case WwiseConnectionKind.ActionToTarget:
                if (WwiseBankOperations.FindItem(b, fromId, WwiseHircNamespace.Action)?.Item is Action act && act.TargetId == toId)
                    act.TargetId = 0;
                break;

            case WwiseConnectionKind.PlaybackChild:
            case WwiseConnectionKind.HierarchyParent:
                WwiseBankOperations.SetDirectParent(b, toId, 0);
                break;

            case WwiseConnectionKind.BusHierarchy:
                if (WwiseBankOperations.FindItem(b, fromKey)?.Item is Bus busH && busH.OverrideBusId == toId)
                    busH.OverrideBusId = 0;
                break;

            case WwiseConnectionKind.EffectFx:
            {
                bool isShareSet = conn.To.Owner.HircType == HircType.FxShareSet;
                var item = WwiseBankOperations.FindItem(b, fromKey)?.Item;
                switch (item)
                {
                    case Action actFx when actFx.ActionParams is SetFX setFx && setFx.FXId == toId && setFx.IsShared == isShareSet:
                        setFx.FXId = 0;
                        break;
                    case IHasNode hnFx:
                        hnFx.NodeBaseParameters.FxParams?.FxChunks?.RemoveAll(fx => fx.Id == toId && fx.IsShareSet == isShareSet);
                        if (isShareSet)
                            RemovePropUInt(hnFx.NodeBaseParameters.InitialParams62?.ParameterIds,
                                hnFx.NodeBaseParameters.InitialParams62?.ParameterValues, PropId.AttachedPluginFXID, toId);
                        break;
                    case Bus busFx:
                        busFx.FxParams?.FxChunks?.RemoveAll(fx => fx.Id == toId && fx.IsShareSet == isShareSet);
                        if (busFx.FxParams != null && busFx.FxParams.FxId0 == toId && busFx.FxParams.IsShareSet0 == isShareSet)
                            busFx.FxParams.FxId0 = 0;
                        if (isShareSet)
                            RemovePropUInt(busFx.PropBundle?.ParameterIds, busFx.PropBundle?.ParameterValues, PropId.AttachedPluginFXID, toId);
                        break;
                }
                break;
            }

            case WwiseConnectionKind.AttenuationLink:
            {
                var item = WwiseBankOperations.FindItem(b, fromKey)?.Item;
                if (item is IHasNode hnAtt)
                {
                    RemovePropUInt(hnAtt.NodeBaseParameters.InitialParams62?.ParameterIds,
                        hnAtt.NodeBaseParameters.InitialParams62?.ParameterValues, PropId.AttenuationID, toId);
                    if (hnAtt.NodeBaseParameters.PositioningChunk != null && hnAtt.NodeBaseParameters.PositioningChunk.AttenuationId == toId)
                        hnAtt.NodeBaseParameters.PositioningChunk.AttenuationId = 0;
                }
                else if (item is Bus busAtt)
                {
                    RemovePropUInt(busAtt.PropBundle?.ParameterIds, busAtt.PropBundle?.ParameterValues, PropId.AttenuationID, toId);
                    if (busAtt.PositioningChunk != null && busAtt.PositioningChunk.AttenuationId == toId)
                        busAtt.PositioningChunk.AttenuationId = 0;
                }
                break;
            }

            case WwiseConnectionKind.StateLink:
            {
                var item = WwiseBankOperations.FindItem(b, fromKey)?.Item;
                switch (item)
                {
                    case IHasNode hnSt: RemoveStateInstance(hnSt.NodeBaseParameters.StateChunk, toId); break;
                    case Bus busSt: RemoveStateInstance(busSt.StateChunk, toId); break;
                    case FxBase fxSt: RemoveStateInstance(fxSt.StateChunk, toId); break;
                }
                break;
            }

            case WwiseConnectionKind.AuxBusRoute:
            {
                AuxParams aux = (WwiseBankOperations.FindItem(b, fromKey)?.Item as Bus)?.AuxParams;
                if (aux == null) break;
                if (aux.AuxId != null)
                {
                    for (int i = 0; i < aux.AuxId.Length; i++)
                        if (aux.AuxId[i] == toId) aux.AuxId[i] = 0;
                }
                if (aux.ReflectionsAuxBus == toId) aux.ReflectionsAuxBus = 0;
                break;
            }

            case WwiseConnectionKind.AudioDeviceLink:
                if (WwiseBankOperations.FindItem(b, fromKey)?.Item is Bus busDev && busDev.IdDeviceShareset == toId)
                    busDev.IdDeviceShareset = 0;
                break;

            case WwiseConnectionKind.DuckTarget:
                if (WwiseBankOperations.FindItem(b, fromKey)?.Item is Bus busDuck)
                    busDuck.Ducks?.RemoveAll(d => d.BusId == toId);
                break;
        }
    }

    // Nodify reports each link a cut crosses, then completes the cut. Every commit serializes the bank and refreshes
    // all views, so the links are collected and removed in one edit.
    private List<WwiseGraphConnection> cuttingBatch;

    private void CompleteGraphCutting()
    {
        var cut = cuttingBatch;
        cuttingBatch = null;
        if (cut is { Count: > 0 }) RemoveGraphConnections(cut, $"Cut {cut.Count} links");
    }

    private void HandleGraphRemoveConnection(object param)
    {
        if (!CanEditCurrentBank || param is not WwiseGraphConnection conn || DescribeRemoval(conn) == null) return;
        if (cuttingBatch == null) RemoveGraphConnections([conn], null);
        else if (!cuttingBatch.Contains(conn)) cuttingBatch.Add(conn);
    }

    private void RemoveGraphConnections(List<WwiseGraphConnection> connections, string description)
    {
        description = connections.Count == 1 ? DescribeRemoval(connections[0]) : description;
        var links = connections.Where(c => c.Kind == WwiseConnectionKind.ExportLink)
            .Select(c => new PendingEventLink(c.From.Owner.ExportReference, 0)).ToList();
        if (links.Any(link => !CanEditEventLink(link.Source))) return;
        foreach (var conn in connections)
        {
            if (conn.Kind == WwiseConnectionKind.ExportLink) KeepExportInScope(conn.From.Owner.ExportReference);
            if (conn.Kind == WwiseConnectionKind.MediaStream) KeepExportInScope(conn.To.Owner.ExportReference);
            if (conn.Kind == WwiseConnectionKind.SourcePlugin && IsScopedGraphMode) addedInScope.Add(conn.To.Owner.HircKey);
        }
        CommitEdit(description, b =>
        {
            foreach (var conn in connections)
                RemoveConnectionFromBank(b, conn);
        }, links.Count == 0 ? null : new PendingPackageChange(description) { EventLinks = links });
    }

    /// <summary>Describes breaking a link, or returns null when the link can't be broken in the graph.</summary>
    private static string DescribeRemoval(WwiseGraphConnection conn)
    {
        uint fromId = conn.From.Owner.Id;
        uint toId = conn.To.Owner.Id;
        return conn.Kind switch
        {
            WwiseConnectionKind.ExportLink => $"Unpair {conn.From.Owner.Title} from Event {toId}",
            WwiseConnectionKind.MediaStream or WwiseConnectionKind.SourcePlugin => $"Disconnect source {toId} from {fromId}",
            WwiseConnectionKind.EventToAction => $"Unlink Event {fromId} → Action {toId}",
            WwiseConnectionKind.ActionToTarget => $"Clear Action {fromId} Target",
            WwiseConnectionKind.PlaybackChild or WwiseConnectionKind.HierarchyParent => $"Detach {toId} from {fromId}",
            WwiseConnectionKind.BusHierarchy => $"Clear Parent Bus on {fromId}",
            WwiseConnectionKind.EffectFx => $"Detach Effect FX {toId} from {fromId}",
            WwiseConnectionKind.AttenuationLink => $"Clear Attenuation {toId} on {fromId}",
            WwiseConnectionKind.StateLink => $"Remove State {toId} from {fromId}",
            WwiseConnectionKind.AuxBusRoute => $"Clear Aux Bus {toId} on {fromId}",
            WwiseConnectionKind.AudioDeviceLink => $"Clear Audio Device on Bus {fromId}",
            WwiseConnectionKind.DuckTarget => $"Remove Auto-Duck Target {toId} from Bus {fromId}",
            _ => null
        };
    }

    private void HandleGraphDisconnectConnector(object param)
    {
        if (!CanEditCurrentBank || param is not WwiseGraphPin pin) return;
        var toRemove = GraphConnections
            .Where(c => (c.From == pin || c.To == pin) && DescribeRemoval(c) != null)
            .ToList();
        if (toRemove.Count > 0)
            RemoveGraphConnections(toRemove, $"Disconnect {pin.Title} ({toRemove.Count} links)");
    }

    private void GraphCanvas_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!CanEditCurrentBank) return;
        // Only show canvas quick-add menu when right-clicking empty background (not a node or connection)
        if (FindVisualAncestor<ItemContainer>(e.OriginalSource as DependencyObject) != null ||
            FindVisualAncestor<BaseConnection>(e.OriginalSource as DependencyObject) != null)
            return;

        e.Handled = true;
        BuildGraphContextMenu(GraphCanvas.GetLocationInsideEditor(e)).IsOpen = true;
    }

    internal ContextMenu BuildGraphContextMenu(Point position)
    {
        var menu = new ContextMenu { PlacementTarget = GraphCanvas };
        if (PasteNodesCommand.CanExecute(position))
        {
            menu.Items.Add(new MenuItem { Header = "Paste", Command = PasteNodesCommand, CommandParameter = position, InputGestureText = "Ctrl+V" });
            menu.Items.Add(new Separator());
        }
        foreach (var item in AddHircMenu.Items.OfType<MenuItem>())
        {
            if (item.Tag is not HircType type) continue;
            var add = new MenuItem { Header = $"Add {item.Header}", Tag = type };
            add.Click += (_, _) => AddNewHircItem(type, position);
            menu.Items.Add(add);
        }
        menu.Items.Add(new Separator());
        if (draftExports.Streams.Count > 0 || draftExports.EventRows.Any())
        {
            var showExport = new MenuItem { Header = "Show WwiseStream or WwiseEvent…" };
            showExport.Click += (_, _) => ShowPackageExport(position);
            menu.Items.Add(showExport);
        }
        var importItem = new MenuItem { Header = "Import Audio as New Sound Event…" };
        importItem.Click += QuickImportSoundEvent_Click;
        menu.Items.Add(importItem);
        return menu;
    }

    private sealed record MenuEntry(string Header, bool Usable, System.Action Run, string Gesture = null);

    /// <summary>A menu of the usable entries. Null entries separate groups.</summary>
    private static ContextMenu BuildContextMenu(params MenuEntry[] entries)
    {
        var menu = new ContextMenu();
        bool separate = false;
        foreach (var entry in entries)
        {
            if (entry == null)
            {
                separate = menu.Items.Count > 0;
                continue;
            }
            if (!entry.Usable) continue;
            if (separate) menu.Items.Add(new Separator());
            separate = false;
            var item = new MenuItem { Header = entry.Header, InputGestureText = entry.Gesture };
            item.Click += (_, _) => entry.Run();
            menu.Items.Add(item);
        }
        return menu;
    }

    private static void OpenContextMenu(ContextMenu menu, object target, ContextMenuEventArgs e)
    {
        e.Handled = true;
        if (menu.Items.Count == 0) return;
        menu.PlacementTarget = (UIElement)target;
        if (e.CursorLeft < 0 && e.CursorTop < 0)
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Center;
        menu.IsOpen = true;
    }

    private void GraphNode_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: WwiseGraphNode node })
            OpenContextMenu(BuildNodeContextMenu(node), sender, e);
    }

    private void GraphConnection_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: WwiseGraphConnection connection })
            OpenContextMenu(BuildConnectionContextMenu(connection), sender, e);
    }

    private void HierarchyTreeView_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var row = e.CursorLeft < 0 && e.CursorTop < 0
            ? HierarchyTreeView.SelectedItem as WwiseTreeItem
            : FindVisualAncestor<TreeViewItem>(e.OriginalSource as DependencyObject)?.DataContext as WwiseTreeItem;
        OpenContextMenu(BuildTreeContextMenu(row), sender, e);
    }

    internal ContextMenu BuildNodeContextMenu(WwiseGraphNode node)
    {
        bool isHirc = !node.IsExportNode;
        bool canEdit = CanEditCurrentBank && isHirc;
        bool canTarget = canEdit && node.HircContainer?.Item is IHasNode;
        return BuildContextMenu(
            new("Focus Flow Graph Here", true, () => FocusScopeNodeCommand.Execute(node)),
            new("Play Audio", node.CanPlayAudio, () => PlayNodeCommand.Execute(node)),
            new("Export Audio with Effects…", isHirc && node.CanPlayAudio, () => ExportNodeAudio(node.Id, node.PlayableSourceId, node.Title)),
            new("Create Play Event…", canTarget, () => CreateEventForNode(node.Id, ActionTypeValue.Play)),
            new("Create Stop Event…", canTarget, () => CreateEventForNode(node.Id, ActionTypeValue.Stop)),
            null,
            new("Copy", CopyNodesCommand.CanExecute(node), () => CopyNodesCommand.Execute(node), "Ctrl+C"),
            new("Clone", canEdit, () => CloneHirc(node.HircKey, false)),
            new("Clone Subtree", canEdit && HasSubtree(node.HircKey), () => CloneHirc(node.HircKey, true)),
            null,
            new("Delete", canEdit, () => DeleteHirc(node.HircKey)));
    }

    internal ContextMenu BuildConnectionContextMenu(WwiseGraphConnection connection) => BuildContextMenu(
        new MenuEntry("Disconnect", CanEditCurrentBank && DescribeRemoval(connection) != null &&
            (connection.Kind != WwiseConnectionKind.ExportLink || IsEventLinkEditable(connection.From.Owner.ExportReference)),
            () => GraphRemoveConnectionCommand.Execute(connection)));

    internal ContextMenu BuildTreeContextMenu(WwiseTreeItem row)
    {
        // Group rows leave the last object selected in the editor, so this goes by the row itself
        bool isHirc = row?.HircKey != null;
        var key = row?.HircKey ?? default;
        bool canEdit = CanEditCurrentBank && isHirc;
        bool playable = isHirc && HasPlayableAudio(key);
        return BuildContextMenu(
            new("Focus in Graph", isHirc, () => FocusInFlowGraph(key)),
            new("Play Audio", playable, () => PlayHirc(key)),
            new("Export Audio with Effects…", playable, () => ExportNodeAudio(key.Id, GetHircSource(key), nameResolver.FormatId(key.Id))),
            null,
            new("Copy", canEdit && graphIndex.ItemsByKey.ContainsKey(key), () => CopyHircKeys([key]), "Ctrl+C"),
            new("Paste", PasteNodesCommand.CanExecute(null), () => PasteNodesCommand.Execute(null), "Ctrl+V"),
            null,
            new("Clone", canEdit, () => CloneHirc(key, false)),
            new("Clone Subtree", canEdit && HasSubtree(key), () => CloneHirc(key, true)),
            new("Delete", canEdit, () => DeleteHirc(key)));
    }

    /// <summary>Whether cloning the object's subtree would clone more than the object.</summary>
    private bool HasSubtree(WwiseHircKey key) => graphIndex.ItemsByKey.GetValueOrDefault(key)?.Item switch
    {
        null => false,
        Event ev => ev.ActionIds.Any(id => graphIndex.ItemsByKey.ContainsKey(new WwiseHircKey(id, WwiseHircNamespace.Action))),
        Action act => ResolveActionTargetKey(act) is { } target && target != key,
        var item => WwiseBankOperations.GetChildrenList(item)?.Any(id =>
            new WwiseHircKey(id, WwiseHircNamespace.AudioNode) is var child && child != key && graphIndex.ItemsByKey.ContainsKey(child)) == true
    };

    private WwiseHircKey? ResolveActionTargetKey(Action act)
    {
        if (act.TargetId == 0) return null;
        var preferred = WwiseBankOperations.ActionTargetNamespace(act);
        var direct = new WwiseHircKey(act.TargetId, preferred);
        if (graphIndex.ItemsByKey.ContainsKey(direct)) return direct;
        return preferred is WwiseHircNamespace.Bus or WwiseHircNamespace.AudioNode
            ? graphIndex.ResolveKey(act.TargetId)
            : null;
    }

    private void EditMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        CloneSelectedMenuItem.IsEnabled = DeleteSelectedMenuItem.IsEnabled = selectedHircKey.HasValue;
        CloneSelectedSubtreeMenuItem.IsEnabled = selectedHircKey is { } key && HasSubtree(key);
    }

    private void ShowPackageExport(Point position)
    {
        var choices = draftExports.Streams.Values.Concat(draftExports.EventRows)
            .ToDictionary(e => WwisePickerItem.Create(e.Id, e.Name, e.IsEvent ? "WwiseEvent" : "WwiseStream",
                e.Label, e.Export?.InstancedFullPath ?? e.Storage,
                e.IsEvent ? EFontAwesomeIcon.Solid_Cube : EFontAwesomeIcon.Solid_FileAudio,
                e.IsEvent ? WwisePalette.UeEventBrush : WwisePalette.UeStreamBrush));
        var dialog = new WwiseObjectPickerDialog("Show Package Export", 0, choices.Keys.ToList(),
            allowClearToZero: false, allowCustomId: false) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.SelectedItem is not { } selected) return;
        ShowExportInGraph(choices[selected], position);
    }

    internal void ShowExportInGraph(WwiseExportReference export, Point position)
    {
        KeepExportInScope(export);
        var existing = GraphNodes.FirstOrDefault(n => n.NodeKey == export.NodeKey);
        if (existing == null)
        {
            savedNodePositions[export.NodeKey] = position;
            RebuildGraph();
        }
        else GraphCanvas.BringIntoView(existing.Location + new Vector(90, 40));
        SelectExport(export);
    }

    private Dictionary<WwiseGraphNode, Size> MeasureGraphNodes()
    {
        var sizes = new Dictionary<WwiseGraphNode, Size>(GraphNodes.Count);
        if (GraphCanvas == null || GraphNodes.Count == 0) return sizes;
        GraphCanvas.UpdateLayout();
        for (int i = 0; i < GraphNodes.Count; i++)
        {
            var node = GraphNodes[i];
            if (GraphCanvas.ItemContainerGenerator.ContainerFromIndex(i) is ItemContainer container
                && container.ActualWidth > 10 && container.ActualHeight > 10)
            {
                sizes[node] = new Size(container.ActualWidth, container.ActualHeight);
            }
            else
            {
                sizes[node] = WwiseGraphLayout.EstimateNodeSize(node);
            }
        }
        return sizes;
    }

    private void FrameGraph()
    {
        if (GraphNodes.Count == 0) return;
        var sizes = MeasureGraphNodes();
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (var n in GraphNodes)
        {
            var sz = sizes.TryGetValue(n, out var s) ? s : WwiseGraphLayout.EstimateNodeSize(n);
            if (n.Location.X < minX) minX = n.Location.X;
            if (n.Location.Y < minY) minY = n.Location.Y;
            if (n.Location.X + sz.Width > maxX) maxX = n.Location.X + sz.Width;
            if (n.Location.Y + sz.Height > maxY) maxY = n.Location.Y + sz.Height;
        }
        var area = new Rect(minX - 40, minY - 40, Math.Max(300, maxX - minX + 80), Math.Max(200, maxY - minY + 80));
        GraphCanvas.FitToScreen(area);
    }

    private void FocusNodeInGraph(uint hircId)
    {
        var key = graphIndex.ResolveKey(hircId);
        if (key.HasValue) FocusNodeInGraph(key.Value);
    }

    private void FocusNodeInGraph(WwiseHircKey hircKey)
    {
        var node = GraphNodes.FirstOrDefault(n => !n.IsExportNode && n.HircKey == hircKey);
        if (node == null) return;
        GraphCanvas.BringIntoView(node.Location + new Vector(110, 50));
    }

    #endregion

    #region Menu, Toolbar, Tree & List Handlers

    private void PerformUndo(int count)
    {
        if (editorState.Undo(count))
            StatusText = $"Undid {count} edit{(count == 1 ? "" : "s")}.";
    }

    private void PerformRedo(int count)
    {
        if (editorState.Redo(count))
            StatusText = $"Redid {count} edit{(count == 1 ? "" : "s")}.";
    }

    private void AddHircButton_Click(object sender, RoutedEventArgs e)
    {
        AddHircButton.ContextMenu.PlacementTarget = AddHircButton;
        AddHircButton.ContextMenu.IsOpen = true;
    }

    private void AddHircMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: HircType type })
            AddNewHircItem(type, null);
    }

    private void AddNewHircItem(HircType type, Point? graphPosition)
    {
        if (!CanEditCurrentBank) return;
        uint parentId = 0;

        // If a container is currently selected and we're adding a child-capable node, parent it automatically!
        if (selectedHircKey.HasValue)
        {
            var sel = WwiseBankOperations.FindItem(editorState.Draft, selectedHircKey.Value)?.Item;
            if (sel != null && WwiseBankOperations.CanHaveChildren(sel) &&
                type is HircType.Sound or HircType.RandomSequenceContainer or HircType.SwitchContainer
                    or HircType.ActorMixer or HircType.LayerContainer or HircType.MusicTrack or HircType.MusicSegment)
            {
                parentId = sel.Id;
            }
        }

        uint newId = WwiseBankFactory.GenerateUniqueId(editorState.Draft);
        var newKey = new WwiseHircKey(newId, WwiseBankOperations.GetHircNamespace(type));
        // Keep newly added objects alongside the current flow until they can be connected.
        if (IsScopedGraphMode) addedInScope.Add(newKey);
        if (graphPosition.HasValue)
            savedNodePositions[WwiseGraphNode.KeyFor(newKey)] = graphPosition.Value;

        bool committed = CommitEdit($"Add {type}", b =>
        {
            b.HIRC ??= new ME3Tweaks.Wwiser.Model.HierarchyChunk { Items = [] };
            var item = WwiseBankFactory.CreateItem(type, newId, parentId);
            b.HIRC.Items.Add(item);
            if (parentId != 0)
                WwiseBankOperations.AddChildToContainer(WwiseBankOperations.FindItem(b, parentId, WwiseHircNamespace.AudioNode)?.Item, newId);
        });

        if (!committed)
        {
            addedInScope.Remove(newKey);
            savedNodePositions.Remove(WwiseGraphNode.KeyFor(newKey));
            return;
        }

        SelectHirc(newKey, syncTree: true, rescope: false);
        if (!graphPosition.HasValue) FocusNodeInGraph(newKey);
    }

    private void CloneSelected_Click(object sender, RoutedEventArgs e)
    {
        if (selectedHircKey.HasValue) CloneHirc(selectedHircKey.Value, false);
    }

    private void CloneSelectedSubtree_Click(object sender, RoutedEventArgs e)
    {
        if (selectedHircKey.HasValue) CloneHirc(selectedHircKey.Value, true);
    }

    private void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        if (selectedHircKey.HasValue) DeleteHirc(selectedHircKey.Value);
    }

    private void PlayHirc(WwiseHircKey? key)
    {
        uint sid = GetHircSource(key);
        if (sid != 0) this.PlayNode(key.Value.Id, sid, nameResolver.FormatId(key.Value.Id));
    }

    /// <summary>Whether the object is a Sound or Music Track whose media is in the bank or package, as in the graph.</summary>
    private bool HasPlayableAudio(WwiseHircKey key)
    {
        uint sid = GetHircSource(key);
        return sid != 0 && (editorState.Draft.EmbeddedFiles.Any(f => f.Id == sid) || draftExports.StreamIds.Contains(sid));
    }

    /// <summary>The media a Sound or Music Track plays, or 0.</summary>
    private uint GetHircSource(WwiseHircKey? key)
    {
        if (!key.HasValue || editorState.Draft == null) return 0;
        return WwiseBankOperations.FindItem(editorState.Draft, key.Value)?.Item switch
        {
            Sound s when !WwiseBankOperations.IsSourcePlugin(s.BankSourceData) => s.BankSourceData.MediaInformation.SourceId,
            MusicTrack mt => mt.Sources.FirstOrDefault(s => !WwiseBankOperations.IsSourcePlugin(s))?.MediaInformation.SourceId ?? 0,
            _ => 0
        };
    }

    private void LayoutMode_Click(object sender, RoutedEventArgs e)
    {
        string mode = (sender as FrameworkElement)?.Tag as string ?? "Split";
        switch (mode)
        {
            case "Tree":
                BrowserColumn.Width = new GridLength(1, GridUnitType.Star);
                BrowserSplitterColumn.Width = new GridLength(0);
                GraphColumn.Width = new GridLength(0);
                BrowserSplitter.Visibility = Visibility.Collapsed;
                GraphBorder.Visibility = Visibility.Collapsed;
                BrowserTabControl.Visibility = Visibility.Visible;
                ModeTreeBtn.IsChecked = true;
                break;
            case "Graph":
                BrowserColumn.Width = new GridLength(0);
                BrowserSplitterColumn.Width = new GridLength(0);
                GraphColumn.Width = new GridLength(1, GridUnitType.Star);
                BrowserSplitter.Visibility = Visibility.Collapsed;
                BrowserTabControl.Visibility = Visibility.Collapsed;
                GraphBorder.Visibility = Visibility.Visible;
                ModeGraphBtn.IsChecked = true;
                break;
            default:
                BrowserColumn.Width = new GridLength(320);
                BrowserSplitterColumn.Width = new GridLength(5);
                GraphColumn.Width = new GridLength(1, GridUnitType.Star);
                BrowserSplitter.Visibility = Visibility.Visible;
                BrowserTabControl.Visibility = Visibility.Visible;
                GraphBorder.Visibility = Visibility.Visible;
                ModeSplitBtn.IsChecked = true;
                break;
        }
    }

    private void FrameGraph_Click(object sender, RoutedEventArgs e) => FrameGraph();

    private void AutoLayout_Click(object sender, RoutedEventArgs e)
    {
        savedNodePositions.Clear();
        var measured = MeasureGraphNodes();
        WwiseGraphAndTreeBuilder.AutoLayout(GraphNodes, GraphConnections, measured);
        CaptureCurrentGraphPositions();
        FrameGraph();
    }

    private void ShowValidationTab_Click(object sender, RoutedEventArgs e)
    {
        if (BrowserTabControl.Visibility != Visibility.Visible)
            LayoutMode_Click(ModeSplitBtn, e);
        BrowserTabControl.SelectedItem = ValidationTabItem;
    }

    private void ApplyBank_Click(object sender, RoutedEventArgs e) => TryApplyBank();

    internal bool TryApplyBank()
    {
        bool createsExports = editorState.HasPendingPackageChanges;
        List<WwiseValidationIssue> issues;
        handlingExternalBankChange = true;
        try
        {
            issues = editorState.ApplyToPackage();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to apply bank:\n{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
            if (createsExports) RefreshAfterPackageExportsChanged();
            return false;
        }
        finally
        {
            handlingExternalBankChange = false;
        }
        var errors = issues.Where(i => i.Severity == WwiseValidationSeverity.Error).ToList();
        if (errors.Count > 0)
        {
            MessageBox.Show(this,
                "Cannot apply bank because validation found errors:\n\n" + string.Join("\n", errors.Select(e => "• " + e.Message)),
                "Validation Failed", MessageBoxButton.OK, MessageBoxImage.Error);
            BrowserTabControl.SelectedItem = ValidationTabItem;
            return false;
        }

        if (createsExports) RefreshAfterPackageExportsChanged();

        var appliedExport = editorState.BankExport;
        foreach (var b in allBanks)
        {
            if (b.Export == appliedExport) b.RefreshDetails();
            else b.RefreshModified();
        }
        StatusText = $"Applied changes to {appliedExport.ObjectName.Instanced}. Press Ctrl+S to save the package.";
        return true;
    }

    private void RefreshPackageIndex()
    {
        var package = editorState.BankExport?.FileRef ?? Pcc;
        nameResolver.SetPackageNames(GetPackageNames(package));
        packageIndex = BuildPackageWwiseIndex(package);
    }

    private void RefreshAfterPackageExportsChanged()
    {
        RefreshPackageIndex();
        if (editorState.IsLoaded)
            RefreshAllViews(preserveGraphPositions: true);
    }

    private void RevertBank_Click(object sender, RoutedEventArgs e)
    {
        if (!editorState.IsDirty) return;
        if (MessageBox.Show(this, "Discard all uncommitted edits to this SoundBank?", "Revert SoundBank",
                MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
        {
            editorState.Revert();
            StatusText = "Reverted SoundBank to package state.";
        }
    }

    private void NewBankMenu_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        button.ContextMenu.PlacementTarget = button;
        button.ContextMenu.IsOpen = true;
    }

    private void NewBank_Click(object sender, RoutedEventArgs e) => NewBank(false);
    private void NewDialogueBank_Click(object sender, RoutedEventArgs e) => NewBank(true);

    private void NewBank(bool dialogue)
    {
        if (Pcc == null || !WwisePackageSync.IsSupportedGame(Pcc.Game))
        {
            MessageBox.Show(this, "Creating new WwiseBanks is supported in LE2, LE3, and LMP packages.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!ConfirmDiscardOrApplyDirtyBank()) return;

        var package = Pcc;
        try
        {
            Func<ExportEntry> create;
            if (dialogue)
            {
                var dialog = new WwiseNewDialogueBankDialog(package.Game, path => package.FindEntry(path) != null)
                    { Owner = this };
                if (dialog.ShowDialog() != true) return;
                create = () => WwisePackageSync.CreateDialogueBankExport(package, dialog.Setup, dialog.PreparedBank);
            }
            else
            {
                var dialog = new PromptDialog("Enter a name for the new sound/music bank.",
                    "New Sound/Music bank", "Wwise_Custom_Bank") { Owner = this };
                if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.ResponseText)) return;
                create = () => WwisePackageSync.CreateNewBankExport(package, dialog.ResponseText.Trim());
            }

            if (Pcc != package) return;
            using var scope = PackageEditScope.Begin(package);
            var exp = create();
            scope.Complete();
            suppressingBankSwitch = true;
            try
            {
                BankSearchBox.Text = "";
                RebuildBankList();
                SelectedBankItem = allBanks.FirstOrDefault(b => b.UIndex == exp.UIndex);
            }
            finally
            {
                suppressingBankSwitch = false;
            }
            _ = LoadSelectedBankAsync(exp, initialScope: WwiseGraphScopeMode.FullBank);
            StatusText = $"Created new WwiseBank #{exp.UIndex} ({exp.ObjectName.Instanced}).";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to create WwiseBank:\n{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SyncAllPackageEvents_Click(object sender, RoutedEventArgs e)
    {
        if (Pcc == null || editorState.BankExport == null || !editorState.IsLoaded) return;
        var change = new PendingPackageChange("Sync paired UE WwiseEvent exports") { SyncAllEvents = true };
        if (CommitEdit(change.Description, _ => { }, change))
            StatusText = "Apply to sync matching UE WwiseEvents. Events belonging to other banks will be skipped.";
    }

    private void ReIdBank_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEditCurrentBank || Pcc == null || editorState.BankExport == null) return;

        var bank = editorState.Draft;
        var hircEventIds = new HashSet<uint>((bank.HIRC?.Items ?? []).Where(i => i.Item is Event).Select(i => i.Item.Id));
        var bankStreamIds = new HashSet<uint>();
        foreach (var item in bank.HIRC?.Items ?? [])
        {
            foreach (var src in WwiseBankOperations.GetMediaSources(item.Item))
            {
                if (src.StreamType.Value != StreamType.StreamTypeInner.DataBnk && src.MediaInformation.SourceId != 0)
                    bankStreamIds.Add(src.MediaInformation.SourceId);
            }
        }

        // Collect matched UE WwiseEvent & WwiseStream exports for preview & optional rename
        var matchedEvents = new List<(uint Id, string Name)>();
        foreach (uint eid in hircEventIds)
        {
            if (draftExports.Events.TryGetValue(eid, out var events))
                matchedEvents.Add((eid, events[0].Name));
        }
        var matchedStreams = new List<(uint Id, string Name)>();
        foreach (uint sid in bankStreamIds)
        {
            if (draftExports.Streams.TryGetValue(sid, out var stream))
                matchedStreams.Add((sid, stream.Name));
        }

        var dlg = new WwiseReIdBankDialog(
            DraftBankName,
            bank.BKHD.SoundBankId,
            bank.HIRC?.Items.Count ?? 0,
            bank.EmbeddedFiles.Count,
            bankStreamIds.Count,
            matchedEvents,
            matchedStreams)
        { Owner = this };

        if (dlg.ShowDialog() != true) return;

        string newBankName = dlg.NewBankName;
        var eventIdOverrides = new Dictionary<uint, uint>();
        var renamedEventNames = new Dictionary<uint, string>();
        var renamedStreamNames = new Dictionary<uint, string>();

        if (dlg.RenameExports)
        {
            foreach (var (oldId, oldName) in matchedEvents)
            {
                string renamed = dlg.TransformExportName(oldName);
                if (!string.IsNullOrWhiteSpace(renamed) && !renamed.Equals(oldName, StringComparison.Ordinal))
                {
                    renamedEventNames[oldId] = renamed;
                    eventIdOverrides[oldId] = WwiseHelper.GetId(renamed);
                }
            }
            foreach (var (oldId, oldName) in matchedStreams)
            {
                string renamed = dlg.TransformExportName(oldName);
                if (!string.IsNullOrWhiteSpace(renamed) && !renamed.Equals(oldName, StringComparison.Ordinal))
                    renamedStreamNames[oldId] = renamed;
            }
        }

        // Gather all existing package IDs so newly generated IDs never collide with other banks in the package
        var externalIds = new HashSet<uint>(draftExports.StreamIds);
        externalIds.UnionWith(packageIndex.Exports.EventIds);
        externalIds.UnionWith(draftExports.EventIds);
        externalIds.UnionWith(packageIndex.CrossBankIndex.AllHircIds);

        var options = new WwiseBankReIdOptions
        {
            NewBankName = newBankName,
            LocalStreamIds = draftExports.StreamIds,
            EventIdOverrides = eventIdOverrides,
            ExistingExternalIds = externalIds
        };

        WwiseBankReIdResult reIdResult = null;
        var packageChange = new PendingPackageChange($"Rename & Re-ID exports for '{newBankName}'");

        suppressingStateRefresh = true;
        bool committed;
        try
        {
            committed = CommitEdit($"Clone Bank → '{newBankName}'", b =>
            {
                reIdResult = WwiseBankOperations.ReIdBank(b, options);
                packageChange.ReId = new PendingBankReId(newBankName, reIdResult, renamedEventNames, renamedStreamNames);
            }, packageChange);
        }
        finally
        {
            suppressingStateRefresh = false;
        }
        if (!committed || reIdResult == null) return;

        foreach (var (oldId, newName) in renamedEventNames)
        {
            if (reIdResult.HircIdMap.TryGetValue(oldId, out uint newId))
                nameResolver.SetUserLabel(newId, newName);
        }

        savedNodePositions.Clear();
        RefreshAllViews(preserveGraphPositions: false);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new System.Action(FrameGraph));
        StatusText = $"Cloned bank as '{newBankName}' ({reIdResult.HircIdMap.Count} HIRC, {reIdResult.EmbeddedMediaIdMap.Count} WEM, {reIdResult.StreamSourceIdMap.Count} stream IDs). Click Apply to Package to update paired exports.";
    }

    private async void AddDialogueLine_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEditCurrentBank || Pcc == null || editorState.BankExport == null) return;

        var draft = editorState.Draft;
        var bankExport = editorState.BankExport;
        var game = WwisePackageSync.MediaGame(Pcc.Game);
        var templates = new List<WwiseTemplateSoundOption>();
        var eventIds = new HashSet<uint>(draftExports.EventIds);
        var mixers = new HashSet<uint>();
        var streamTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string bankName = DraftBankName;
        string defaultAfc = null;
        foreach (var c in draft.HIRC?.Items ?? [])
        {
            if (c.Item is Event) eventIds.Add(c.Item.Id);
            if (c.Item is ActorMixer mixer) mixers.Add(mixer.Id);
            if (c.Item is not Sound sound) continue;
            string label = nameResolver.TryResolve(WwiseBankOperations.GetHircKey(c), out string n) ? n : $"Sound {sound.Id}";
            if (draftExports.Streams.TryGetValue(sound.BankSourceData.MediaInformation.SourceId, out var stream))
            {
                label = stream.Name;
                if (WwiseDialogueRoute.TagFromStreamName(game, bankName, stream.Name) is string tagFromStream)
                    streamTags.Add(tagFromStream);
                string afc = stream.PendingStream?.AfcName ?? stream.Export?.GetProperty<NameProperty>("Filename")?.Value.Instanced;
                if (!string.IsNullOrWhiteSpace(afc)) defaultAfc ??= afc;
            }
            templates.Add(new(sound.Id, $"{label} · Sound {sound.Id} · Parent {sound.NodeBaseParameters.DirectParentId}"));
        }
        defaultAfc ??= bankName + (game == MEGame.LE2 ? "_S_Int" : "_D_Int");
        bool HasRoot(bool ambient) => mixers.Contains(WwiseDialogueRoute.Root(game, ambient, false))
            || mixers.Contains(WwiseDialogueRoute.Root(game, ambient, true));
        bool defaultAmbient = HasRoot(true) && !HasRoot(false);
        var dlg = new WwiseAddDialogueLineDialog(defaultAfc, templates, GetBusOptions(), game, eventIds, defaultAmbient,
            conversationTags: WwiseDialogueRoute.BankNpcTags(game, false, mixers, editorState.Labels, streamTags),
            ambientTags: WwiseDialogueRoute.BankNpcTags(game, true, mixers, editorState.Labels, streamTags))
            { Owner = this };
        if (dlg.ShowDialog() != true) return;

        int tlk = dlg.TlkStringRef;
        var takes = dlg.Takes;
        var effect = dlg.DialogueEffect;
        string tag = dlg.SpeakerTag;
        bool ambient = dlg.Ambient;
        int rate = dlg.SampleRate;
        string afcName = dlg.UseExternalAfc ? dlg.AfcName : null;
        float? gain = dlg.VolumeDb;
        uint bus = dlg.OverrideBusId, maleTemplate = dlg.TemplateSoundId, femaleTemplate = dlg.FemaleTemplateId;
        var exports = draftExports;
        try
        {
            IsBusy = true;
            BusyText = $"Preparing dialogue audio for TLK {tlk}…";
            var male = takes == DialogueTakes.Female ? null : await AudioImport.LoadWemAsync(game, dlg.MaleFilePath, rate);
            var female = takes is DialogueTakes.Female or DialogueTakes.Both
                ? await AudioImport.LoadWemAsync(game, dlg.FemaleFilePath, rate) : null;

            BusyText = "Preparing speaker mixers and effects…";
            var edit = await Task.Run(() => new WwiseDialogueEdit(draft, exports, game, bankName, tlk, tag, ambient,
                takes, male, female, afcName, gain, bus, maleTemplate, femaleTemplate, effect));
            if (editorState.BankExport != bankExport || editorState.Draft != draft || draftExports != exports)
                throw new InvalidOperationException("The bank changed during import. Please add the line again.");
            if (!CommitEdit(edit.Change.Description, edit.Apply, edit.Change)) return;
            foreach (var ev in edit.Change.Events) nameResolver.SetUserLabel(ev.Id, ev.Name);
            uint first = edit.Change.Events[0].Id;
            SelectHircById(first);
            FocusNodeInGraph(first);
            StatusText = $"Added TLK {tlk}. Apply to create the localized WwiseEvent and WwiseStream exports.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to add dialogue line:\n{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void FixSymmetry_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEditCurrentBank) return;
        int count = 0;
        CommitEdit("Fix Parent/Child Symmetry", b => count = WwiseBankOperations.FixHierarchySymmetry(b));
        StatusText = count > 0 ? $"Fixed {count} parent/child symmetry issue(s)." : "Hierarchy symmetry is already clean.";
    }

    private void FixMediaSizes_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEditCurrentBank) return;
        int count = 0;
        CommitEdit("Fix Embedded Media Sizes", b => count = WwiseBankOperations.FixAllEmbeddedMediaSizes(b));
        StatusText = count > 0 ? $"Updated {count} InMemoryMediaSize field(s)." : "All embedded media sizes already match.";
    }

    private void ExportRawBank_Click(object sender, RoutedEventArgs e)
    {
        if (!editorState.IsLoaded) return;
        var dlg = new SaveFileDialog
        {
            Filter = "Wwise SoundBank (*.bnk)|*.bnk",
            FileName = $"{DraftBankName}.bnk"
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            using var bytes = new MemoryStream();
            WwiseBankSerializer.Serialize(editorState.Draft, bytes);
            File.WriteAllBytes(dlg.FileName, bytes.GetBuffer().AsSpan(0, (int)bytes.Length));
            StatusText = $"Exported raw SoundBank to {Path.GetFileName(dlg.FileName)}.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to export SoundBank:\n{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OpenBankInPackageEditor_Click(object sender, RoutedEventArgs e)
    {
        if (editorState.BankExport != null) OpenExportInPackageEditor(editorState.BankExport);
    }

    private void OpenBankInSoundplorer_Click(object sender, RoutedEventArgs e)
    {
        if (editorState.BankExport == null) return;
        var sp = new SoundplorerWPF(editorState.BankExport);
        sp.Show();
        sp.Activate();
    }

    private void LoadAdditionalWwiseNames_Click(object sender, RoutedEventArgs e)
    {
        var choice = MessageBox.Show(this,
            "Select Yes to scan another package file for Wwise names, or No to load a text file (one name per line).",
            "Load Additional Wwise Names", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (choice == MessageBoxResult.Cancel) return;

        var dlg = new OpenFileDialog
        {
            Filter = choice == MessageBoxResult.Yes ? GameFileFilters.ME3ME2SaveFileFilter : "Text files (*.txt)|*.txt|All files (*.*)|*.*",
            CustomPlaces = AppDirectories.GameCustomPlaces
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            IEnumerable<string> names;
            if (choice == MessageBoxResult.Yes)
            {
                using var pkg = MEPackageHandler.OpenMEPackage(dlg.FileName);
                names = GetPackageNames(pkg).ToList();
            }
            else
            {
                names = File.ReadLines(dlg.FileName);
            }
            int added = nameResolver.AddSupplementalNames(names);
            RefreshAllViews(preserveGraphPositions: true);
            StatusText = $"Loaded {added:N0} additional Wwise names.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to load names:\n{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void HircFilter_Changed(object sender, EventArgs e) => RebuildHierarchyTree();

    private void HierarchyTreeView_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (!suppressingSelectionSync && e.NewValue is WwiseTreeItem item)
            SelectTreeItem(item);
    }

    private void TreeHeader_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Clicking the same row after panning away doesn't raise SelectedItemChanged.
        if (graphScopeMode == WwiseGraphScopeMode.FullBank &&
            sender is FrameworkElement { DataContext: WwiseTreeItem { IsSelected: true } item })
            SelectTreeItem(item);
    }

    private void SelectTreeItem(WwiseTreeItem item)
    {
        if (item.HircKey.HasValue)
            SelectHirc(item.HircKey.Value, syncTree: false);
        else if (item.HircId.HasValue)
            SelectHircById(item.HircId.Value);
        else
            return;

        if (graphScopeMode != WwiseGraphScopeMode.FullBank || SelectedGraphNodes.FirstOrDefault() is not { } node)
            return;

        var size = GraphCanvas.ItemContainerGenerator.ContainerFromItem(node) is ItemContainer { ActualWidth: > 0, ActualHeight: > 0 } container
            ? container.RenderSize
            : WwiseGraphLayout.EstimateNodeSize(node);
        var viewport = new Rect(GraphCanvas.ViewportLocation, GraphCanvas.ViewportSize);
        if (!viewport.Contains(new Rect(node.Location, size)))
            GraphCanvas.BringIntoView(node.Location + new Vector(size.Width / 2, size.Height / 2), animated: false);
    }

    private void TreeItem_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is TreeViewItem item) item.IsSelected = true;
    }

    private void FlatHircListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (suppressingSelectionSync) return;
        if (FlatHircListBox.SelectedItem is WwiseHircListRow row)
        {
            SelectHirc(row.HircKey);
        }
    }

    private void ValidationListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ValidationListBox.SelectedItem is WwiseValidationIssue issue)
        {
            if (issue.ObjectKey.HasValue)
            {
                SelectHirc(issue.ObjectKey.Value);
                FocusNodeInGraph(issue.ObjectKey.Value);
            }
            else if (issue.ObjectId.HasValue)
            {
                SelectHircById(issue.ObjectId.Value);
                FocusNodeInGraph(issue.ObjectId.Value);
            }
        }
    }

    private void BkhdField_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!CanEditCurrentBank) return;
        var bkhd = editorState.Draft.BKHD;
        if (uint.TryParse(BkhdIdBox.Text?.Trim(), out uint newId) && newId != bkhd.SoundBankId)
            CommitEdit($"Change Bank ID → {newId}", b => b.BKHD.SoundBankId = newId);
        if (uint.TryParse(BkhdLangBox.Text?.Trim(), out uint newLang) && newLang != bkhd.LanguageIdStringHash)
            CommitEdit($"Change Bank Language Hash → {newLang}", b => b.BKHD.LanguageIdStringHash = newLang);
        if (uint.TryParse(BkhdProjectIdBox.Text?.Trim(), out uint newProj) && newProj != bkhd.ProjectId)
            CommitEdit($"Change Bank Project ID → {newProj}", b => b.BKHD.ProjectId = newProj);
    }

    #endregion

    #region Audio Import, Export & Embedded Media Management

    private async void ConvertFolderToWwise_Clicked(object sender, RoutedEventArgs e) =>
        await SoundReplaceOptionsDialog.ConvertFolderAsync(this, WwisePackageSync.MediaGame(Pcc?.Game ?? MEGame.LE3));

    private async void QuickImportSoundEvent_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEditCurrentBank) return;
        var dlg = new WwiseQuickImportDialog(DraftBankName, GetBusOptions(),
            createEventMode: true, initialStorage: WwiseImportStorageMode.Embedded,
            dialogTitle: "Import Audio as New Sound Event")
        { Owner = this };

        if (dlg.ShowDialog() != true) return;
        await ExecuteAudioImportAsync(dlg, assignToHircId: null, musicTrackSourceIndex: -1);
    }

    private async void ImportEmbeddedWem_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEditCurrentBank) return;
        var dlg = new WwiseQuickImportDialog(DraftBankName, GetBusOptions(),
            createEventMode: false, initialStorage: WwiseImportStorageMode.Embedded,
            dialogTitle: "Import Audio as Embedded WEM", standalone: true)
        { Owner = this };

        if (dlg.ShowDialog() != true) return;
        await ExecuteAudioImportAsync(dlg, assignToHircId: null, musicTrackSourceIndex: -1, createEventOverride: false);
    }

    internal async Task ExecuteAudioImportAsync(WwiseQuickImportDialog dlg, uint? assignToHircId, int musicTrackSourceIndex, bool? createEventOverride = null)
    {
        bool createEvent = createEventOverride ?? !assignToHircId.HasValue;
        string path = dlg.SelectedFilePath;
        int sampleRate = dlg.SampleRate;
        var storage = dlg.StorageMode;
        string afcName = dlg.AfcName;
        string eventName = dlg.EventName;
        bool createStopEvent = createEvent && dlg.CreateStopEvent;
        string stopEventName = dlg.StopEventName;
        float volumeDb = dlg.VolumeDb;
        bool loopIndefinitely = dlg.LoopIndefinitely;
        uint busId = dlg.SelectedBusId;
        bool createUeEvent = dlg.CreateUeEventExport;

        try
        {
            IsBusy = true;
            BusyText = AudioImport.IsWem(path)
                ? "Loading WEM audio…"
                : $"Encoding {Path.GetFileName(path)} to LE Vorbis ({sampleRate} Hz)…";

            byte[] wemBytes = await AudioImport.LoadWemAsync(editorState.BankExport.Game, path, sampleRate);

            uint mediaId;
            do
            {
                mediaId = WwiseBankFactory.GenerateUniqueId(editorState.Draft);
            } while (draftExports.StreamIds.Contains(mediaId));
            bool embedded = storage == WwiseImportStorageMode.Embedded;
            int? prefetch = dlg.PrefetchBytes;
            var streamType = embedded ? StreamType.StreamTypeInner.DataBnk :
                prefetch.HasValue ? StreamType.StreamTypeInner.PrefetchStreaming : StreamType.StreamTypeInner.Streaming;
            uint inMemSize = embedded ? (uint)wemBytes.Length : 0;
            string streamName = Path.GetFileNameWithoutExtension(path);
            string streamAfc = storage == WwiseImportStorageMode.AfcStream ? afcName : null;
            var audioInfo = WwiseMedia.GetAudioInfo(wemBytes);

            if (!assignToHircId.HasValue && !createEvent && !prefetch.HasValue)
            {
                if (embedded)
                {
                    CommitEdit($"Add Embedded WEM 0x{mediaId:X8}", b => WwiseBankOperations.AddOrReplaceEmbeddedWem(b, mediaId, wemBytes));
                }
                else
                {
                    // Nothing in the bank refers to a lone stream, so it's a package edit of its own.
                    WwisePackageSync.CreateWwiseStreamExport(Pcc, editorState.BankExport, streamName, mediaId, wemBytes, streamAfc);
                    RefreshPackageIndex();
                    RefreshAllViews(preserveGraphPositions: true);
                }
                StatusText = $"Imported {Path.GetFileName(path)} (Source 0x{mediaId:X8}).";
                return;
            }

            // Exports the bank edit refers to are created when it is applied, so undoing or discarding the edit
            // first leaves the package and its AFCs untouched.
            uint eventId = createEvent ? WwiseHelper.GetId(eventName) : 0;
            bool needsUeEvent = createEvent && createUeEvent;
            PendingPackageChange packageChange = null;
            if (!embedded || needsUeEvent)
            {
                var events = new List<PendingWwiseEvent>();
                if (needsUeEvent)
                {
                    float? durSec = audioInfo != null && !loopIndefinitely ? (float)audioInfo.GetLength().TotalSeconds : null;
                    events.Add(new PendingWwiseEvent(eventId, eventName, durSec));
                    if (createStopEvent && !string.IsNullOrWhiteSpace(stopEventName))
                        events.Add(new PendingWwiseEvent(WwiseHelper.GetId(stopEventName), stopEventName, LinkStreams: false, EstimateDuration: false));
                }
                packageChange = new PendingPackageChange($"Create exports for {Path.GetFileName(path)}")
                {
                    Streams = embedded ? [] : [new PendingWwiseStream(mediaId, streamName, wemBytes, streamAfc) { Prefetch = prefetch.HasValue }],
                    Events = events
                };
            }

            void StoreBankMedia(WwiserBank bank)
            {
                if (embedded) WwiseBankOperations.AddOrReplaceEmbeddedWem(bank, mediaId, wemBytes);
                if (prefetch is int target) WwiseBankOperations.SetPrefetch(bank, mediaId, wemBytes, target);
            }

            uint focusId;
            if (!assignToHircId.HasValue && !createEvent)
            {
                focusId = WwiseBankFactory.GenerateUniqueId(editorState.Draft);
                if (!CommitEdit("Import prefetched Sound", b =>
                {
                    b.HIRC.Items.Add(WwiseBankFactory.CreateSound(focusId, mediaId, streamType, 0));
                    StoreBankMedia(b);
                }, packageChange)) return;
            }
            else if (assignToHircId.HasValue)
            {
                bool committed = CommitEdit($"Import & assign audio to HIRC {assignToHircId.Value}", b =>
                {
                    var target = WwiseBankOperations.FindItem(b, assignToHircId.Value, WwiseHircNamespace.AudioNode)?.Item;
                    var source = WwiseBankFactory.CreateMediaSource(mediaId, streamType, inMemSize);
                    if (target is Sound snd)
                    {
                        source.MediaInformation.Flags = snd.BankSourceData.MediaInformation.Flags & ~MediaInformation.MediaInformationFlags.Prefetch;
                        snd.BankSourceData = source;
                    }
                    else if (target is MusicTrack mt && musicTrackSourceIndex >= 0 && musicTrackSourceIndex < mt.Sources.Count)
                    {
                        var old = mt.Sources[musicTrackSourceIndex].MediaInformation;
                        uint oldSid = old.SourceId;
                        source.MediaInformation.Flags = old.Flags & ~MediaInformation.MediaInformationFlags.Prefetch;
                        mt.Sources[musicTrackSourceIndex] = source;
                        foreach (var clip in mt.Playlist.Where(c => c.SourceId == oldSid))
                        {
                            clip.SourceId = mediaId;
                            if (audioInfo != null) clip.SrcDuration = audioInfo.GetLength().TotalMilliseconds;
                        }
                    }
                    else throw new InvalidOperationException("The selected source no longer exists.");
                    StoreBankMedia(b);
                }, packageChange);
                if (!committed) return;
                focusId = assignToHircId.Value;
            }
            else
            {
                nameResolver.SetUserLabel(WwiseHelper.GetId(eventName), eventName);
                if (createStopEvent && !string.IsNullOrWhiteSpace(stopEventName))
                    nameResolver.SetUserLabel(WwiseHelper.GetId(stopEventName), stopEventName);

                bool committed = CommitEdit($"Import Audio & Create Event '{eventName}'", b =>
                {
                    var (evItem, _, sndItem) = WwiseBankOperations.CreateSoundEventChain(b, eventName, mediaId, streamType, inMemSize, busId);
                    StoreBankMedia(b);
                    eventId = evItem.Item.Id;
                    WwiseBankOperations.SetNodeVolumeAndLoop((Sound)sndItem.Item,
                        volumeDb: Math.Abs(volumeDb) > 0.001f ? volumeDb : null,
                        loopIndefinitely: loopIndefinitely ? true : null);

                    if (createStopEvent && !string.IsNullOrWhiteSpace(stopEventName))
                    {
                        WwiseBankOperations.CreateEventForTarget(b, sndItem.Item.Id, ActionTypeValue.Stop, stopEventName);
                    }
                }, packageChange);
                if (!committed) return;
                focusId = eventId;
            }

            SelectHircById(focusId);
            FocusNodeInGraph(focusId);
            StatusText = packageChange == null
                ? $"Imported {Path.GetFileName(path)} (Source 0x{mediaId:X8})."
                : $"Imported {Path.GetFileName(path)} (Source 0x{mediaId:X8}). Its package exports are created when you apply the bank.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Audio import failed:\n{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async void ReplaceSelectedStream_Click(object sender, RoutedEventArgs e)
    {
        if (CanEditCurrentBank && PackageStreamsListBox.SelectedItem is WwiseStreamListEntry entry)
            await ReplaceStreamAsync(entry);
    }

    private async Task ReplaceStreamAsync(WwiseStreamListEntry entry)
    {
        if (entry.Export == null)
        {
            StatusText = "Apply the bank before replacing this stream, or undo its import.";
            return;
        }
        bool prefetch = WwiseBankOperations.IsPrefetch(editorState.Draft, entry.Id);
        int? prefix = prefetch ? editorState.Draft.EmbeddedFiles.FirstOrDefault(f => f.Id == entry.Id)?.Data.Length ?? 2048 : null;
        var pending = draftExports.Streams.GetValueOrDefault(entry.Id)?.PendingStream;
        string existingAfc = pending != null ? pending.AfcName : entry.Export.GetProperty<NameProperty>("Filename")?.Value.Instanced;
        var initialStorage = string.IsNullOrWhiteSpace(existingAfc)
            ? WwiseImportStorageMode.PccStream
            : WwiseImportStorageMode.AfcStream;

        var dlg = new WwiseQuickImportDialog(existingAfc ?? DraftBankName, GetBusOptions(),
            createEventMode: false, initialStorage: initialStorage,
            dialogTitle: $"Replace WwiseStream '{entry.Name}'", replaceStream: true, replacePrefix: prefix)
        { Owner = this };

        if (dlg.ShowDialog() != true) return;
        if (dlg.StorageMode == WwiseImportStorageMode.Embedded)
        {
            MessageBox.Show(this, "Choose either 'External AFC WwiseStream' or 'PCC-Stored WwiseStream' to replace a WwiseStream export.",
                Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string path = dlg.SelectedFilePath;
        int sampleRate = dlg.SampleRate;
        string afcName = dlg.StorageMode == WwiseImportStorageMode.AfcStream ? dlg.AfcName : null;

        try
        {
            IsBusy = true;
            BusyText = AudioImport.IsWem(path)
                ? $"Loading replacement WEM for {entry.Name}…"
                : $"Encoding {Path.GetFileName(path)} ({sampleRate} Hz) for {entry.Name}…";

            byte[] wemBytes = await AudioImport.LoadWemAsync(Pcc.Game, path, sampleRate);

            CaptureCurrentGraphPositions();
            if (editorState.ReplaceStream(entry.Id, wemBytes, afcName, prefetch ? dlg.PrefetchBytes.Value : null))
                StatusText = $"Replaced {entry.Name} in the draft. Apply to update the stream and its paired events.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to replace WwiseStream audio:\n{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async void ReplaceSelectedWem_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEditCurrentBank || EmbeddedMediaListBox.SelectedItem is not WwiseMediaEntry entry) return;
        if (entry.IsPrefetch)
        {
            var matches = PackageStreams.Where(s => s.Id == entry.Id).ToList();
            if (matches.Count == 1 && WwiseBankOperations.IsPrefetch(editorState.Draft, entry.Id))
                await ReplaceStreamAsync(matches[0]);
            else
                StatusText = "Replacing a prefetch requires a unique local WwiseStream. External streams cannot be replaced here.";
            return;
        }
        var dlg = WwiseQuickImportDialog.ForEmbeddedReplacement(entry.IdHex);
        dlg.Owner = this;
        if (dlg.ShowDialog() != true) return;

        try
        {
            IsBusy = true;
            BusyText = $"Encoding replacement for {entry.IdHex}…";
            int sr = WwiseMedia.GetAudioInfo(entry.Data)?.SampleRate is uint existingSr and > 0 ? (int)existingSr : 48000;
            byte[] wemBytes = await AudioImport.LoadWemAsync(Pcc.Game, dlg.SelectedFilePath, sr);

            CommitEdit($"Replace Embedded WEM {entry.IdHex}", b => WwiseBankOperations.AddOrReplaceEmbeddedWem(b, entry.Id, wemBytes));
            StatusText = $"Replaced Embedded WEM {entry.IdHex} ({wemBytes.Length:N0} bytes).";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to replace WEM:\n{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ExportSelectedWem_Click(object sender, RoutedEventArgs e)
    {
        if (EmbeddedMediaListBox.SelectedItem is not WwiseMediaEntry entry) return;
        var dlg = new SaveFileDialog
        {
            Filter = "PCM WAV (*.wav)|*.wav|Raw Wwise WEM (*.wem)|*.wem",
            FileName = $"{DraftBankName}_{entry.IdHex}.wav"
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            if (Path.GetExtension(dlg.FileName).Equals(".wem", StringComparison.OrdinalIgnoreCase))
                File.WriteAllBytes(dlg.FileName, entry.Data);
            else
                WwiseAudio.ExportWave(entry.Data, dlg.FileName);
            StatusText = $"Exported {entry.IdHex} to {Path.GetFileName(dlg.FileName)}.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Export failed:\n{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void ExportNodeAudio(uint nodeId, uint sourceId, string name)
    {
        if (IsBusy) return;
        var dlg = new SaveFileDialog
        {
            Filter = "PCM WAV (*.wav)|*.wav",
            FileName = $"{name.GetPathWithoutInvalids()}_Effects.wav"
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            SetBusy($"Exporting {Path.GetFileName(dlg.FileName)}…");
            await ExportNodeAudioAsync(nodeId, sourceId, dlg.FileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Export failed:\n{ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndBusy();
        }
    }

    /// <summary>Writes a WAV of what playing the node previews, reporting anything the preview leaves out.</summary>
    internal async Task ExportNodeAudioAsync(uint nodeId, uint sourceId, string path)
    {
        byte[] media = ResolvePlayableMedia(sourceId, out string mediaLabel)
            ?? throw new FileNotFoundException($"Audio source 0x{sourceId:X8} could not be located in this bank or package.");
        var chain = WwiseFxChain.Resolve(editorState.Draft, nodeId, editorState.BankExport?.Game ?? MEGame.Unknown);
        var notes = chain.Notes.ToList();
        await Task.Run(() =>
        {
            using var wave = WwiseAudio.DecodeWave(media);
            File.WriteAllBytes(path, VoiceEffectSamples.RenderWave(wave, chain.Effects, (_, ex) => notes.Add(ex.Message)));
        });
        string status = $"Exported {Path.GetFileName(path)}";
        if (mediaLabel?.StartsWith("Prefetch only ", StringComparison.Ordinal) == true) status += " (Prefetch only)";
        if (notes.Count > 0) status += $" · Effects not included: {string.Join("; ", notes)}";
        else if (chain.Effects.Count == 0) status += " · No effects apply to this node";
        StatusText = status;
    }

    private void DeleteSelectedWem_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEditCurrentBank || EmbeddedMediaListBox.SelectedItem is not WwiseMediaEntry entry) return;
        if (WwiseBankOperations.IsPrefetch(editorState.Draft, entry.Id))
        {
            StatusText = "Cannot remove a referenced prefetch. Reassign its sources first.";
            return;
        }
        if (entry.ReferenceCount > 0 && MessageBox.Show(this,
                $"Embedded WEM {entry.IdHex} is still referenced by {entry.ReferenceCount} HIRC object(s). Remove it anyway?",
                "Remove Embedded WEM", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        CommitEdit($"Remove Embedded WEM {entry.IdHex}", b => WwiseBankOperations.RemoveEmbeddedWem(b, entry.Id));
    }

    private void PlayMediaRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: uint id })
            PlayMediaSource(id, $"0x{id:X8}");
    }

    private void EmbeddedMediaListBox_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (EmbeddedMediaListBox.SelectedItem is WwiseMediaEntry entry)
            PlayMediaSource(entry.Id, $"Embedded {entry.IdHex}");
    }

    private void PackageStreamsListBox_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (PackageStreamsListBox.SelectedItem is WwiseStreamListEntry entry)
            PlayMediaSource(entry.Id, entry.Name);
    }

    #endregion

    #region Inline Audio Preview Player

    public void PlayMediaSource(uint sourceId, string label, IReadOnlyList<IPluginParams> effect = null)
    {
        if (sourceId == 0) return;
        try
        {
            byte[] rawMedia = ResolvePlayableMedia(sourceId, out string resolvedLabel);
            if (rawMedia == null)
            {
                StatusText = $"Audio source 0x{sourceId:X8} could not be located in this bank or package.";
                return;
            }
            bool prefetchFallback = resolvedLabel?.StartsWith("Prefetch only ", StringComparison.Ordinal) == true;
            bool annotated = effect != null || label?.Contains(" · Not previewed: ", StringComparison.Ordinal) == true;
            string displayLabel = string.IsNullOrEmpty(label) || (!annotated && WwiseBankOperations.IsPrefetch(editorState.Draft, sourceId))
                ? resolvedLabel
                : prefetchFallback && !label.EndsWith(" (Prefetch only)", StringComparison.Ordinal) ? $"{label} (Prefetch only)" : label;
            _ = PlayAudioAsync(sourceId, displayLabel, () => WwiseAudio.DecodeWave(rawMedia), effect);
        }
        catch (Exception ex)
        {
            StatusText = $"Playback error: {ex.Message}";
        }
    }

    internal async Task PlayAudioAsync(uint sourceId, string label, Func<Stream> decode,
        IReadOnlyList<IPluginParams> effect = null)
    {
        StopAudioPlayback();
        int generation = audioGeneration;
        currentAudioSourceId = sourceId;
        currentAudioEffect = effect;
        NowPlayingText = label;

        // Decode one preview at a time. Skip superseded selections before launching another decoder.
        await audioDecodeLock.WaitAsync();
        try
        {
            if (generation != audioGeneration) return;
            var stream = await Task.Run(decode);
            if (generation != audioGeneration)
            {
                stream.Dispose();
                return;
            }
            StartAudioStream(stream);
        }
        catch (Exception ex)
        {
            if (generation != audioGeneration) return;
            StopAudioPlayback();
            StatusText = $"Playback error: {ex.Message}";
        }
        finally
        {
            audioDecodeLock.Release();
        }
    }

    internal byte[] ResolvePlayableMedia(uint sourceId, out string resolvedLabel)
    {
        var emb = editorState.Draft?.EmbeddedFiles.FirstOrDefault(f => f.Id == sourceId);
        bool prefetch = WwiseBankOperations.IsPrefetch(editorState.Draft, sourceId);
        if ((prefetch || emb == null) && draftExports.Streams.TryGetValue(sourceId, out var stream))
        {
            try
            {
                resolvedLabel = stream.Name;
                return stream.PendingStream?.Wem ?? stream.Export.GetBinaryData<WwiseStream>().ReadRaw();
            }
            catch (Exception ex) when (emb != null && ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                // Unavailable external recording. Decode a size-corrected copy of the prefix only.
            }
        }
        if (emb is { Data.Length: > 0 })
        {
            resolvedLabel = prefetch ? $"Prefetch only 0x{sourceId:X8}" : $"Embedded WEM 0x{sourceId:X8}";
            return emb.Data;
        }

        resolvedLabel = null;
        return null;
    }

    private void StartAudioStream(Stream stream)
    {
        SoundpanelAudioPlayer player = null;
        try
        {
            stream.Position = 0;
            var effect = currentAudioEffect;
            List<string> skipped = null;
            player = new SoundpanelAudioPlayer(stream, CreateAudioOutput(), effect == null ? null : s => s.WithVoiceEffect(effect, (_, ex) =>
            {
                skipped ??= [];
                skipped.Add(ex.Message);
            }));
            if (skipped != null)
                StatusText = $"Effect not previewed: {string.Join("; ", skipped)}";
            player.PlaybackStopped += () =>
            {
                if (Dispatcher.CheckAccess()) AudioPlayerStopped(player, stream);
                else Dispatcher.BeginInvoke(() => AudioPlayerStopped(player, stream));
            };
            audioPlayer = player;
            AudioDuration = player.GetLengthInSeconds();
            player.Play(PlaybackState.Stopped, AudioVolume);
            PlayPauseIcon = EFontAwesomeIcon.Solid_Pause;
            audioTimer.Start();
        }
        catch (Exception ex)
        {
            audioPlayer = null;
            player?.Dispose();
            stream.Dispose();
            StopAudioPlayback();
            StatusText = $"Playback error: {ex.Message}";
        }
    }

    private void AudioPlayerStopped(SoundpanelAudioPlayer player, Stream stream)
    {
        // Stop is asynchronous. An old player's completion must never reset or loop its replacement.
        if (player != audioPlayer)
        {
            stream.Dispose();
            return;
        }

        audioPlayer = null;
        ResetAudioControls();
        if (player.PlaybackError != null)
            StatusText = $"Playback error: {player.PlaybackError.Message}";
        else if (LoopAudio)
        {
            StartAudioStream(stream);
            return;
        }
        stream.Dispose();
    }

    internal void StopAudioPlayback(bool clearSource = true)
    {
        ++audioGeneration;
        var player = audioPlayer;
        audioPlayer = null;
        ResetAudioControls();
        if (clearSource)
        {
            currentAudioSourceId = null;
            currentAudioEffect = null;
            NowPlayingText = "No audio loaded";
            AudioDuration = 0;
        }
        try
        {
            player?.Stop();
        }
        catch (Exception ex)
        {
            player.Dispose();
            StatusText = $"Playback error: {ex.Message}";
        }
    }

    private void ResetAudioControls()
    {
        audioTimer.Stop();
        isPaused = false;
        AudioPosition = 0;
        PlayPauseIcon = EFontAwesomeIcon.Solid_Play;
    }

    private void AudioPlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (audioPlayer == null)
        {
            if (currentAudioSourceId.HasValue)
                PlayMediaSource(currentAudioSourceId.Value, NowPlayingText, currentAudioEffect);
            else
                PlayHirc(selectedHircKey);
            return;
        }

        try
        {
            if (isPaused)
                audioPlayer.Play(PlaybackState.Paused, AudioVolume);
            else
                audioPlayer.Pause();
            isPaused = !isPaused;
            PlayPauseIcon = isPaused ? EFontAwesomeIcon.Solid_Play : EFontAwesomeIcon.Solid_Pause;
        }
        catch (Exception ex)
        {
            StopAudioPlayback(clearSource: false);
            StatusText = $"Playback error: {ex.Message}";
        }
    }

    private void AudioStop_Click(object sender, RoutedEventArgs e) => StopAudioPlayback(clearSource: false);

    private void AudioVolume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        audioPlayer?.SetVolume((float)e.NewValue);
    }

    private void AudioSeekSlider_MouseUp(object sender, MouseButtonEventArgs e)
    {
        audioPlayer?.SetPosition(AudioSeekSlider.Value);
    }

    private void AudioTimer_Tick(object sender, EventArgs e)
    {
        if (audioPlayer != null && !isPaused && !AudioSeekSlider.IsMouseCaptureWithin &&
            !(AudioSeekSlider.IsMouseOver && Mouse.LeftButton == MouseButtonState.Pressed))
            AudioPosition = audioPlayer.GetPositionInSeconds();
    }

    #endregion

    #region Drag-Drop, Keyboard Shortcuts & Helpers

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files &&
            files[0].RepresentsPackageFilePath())
        {
            LoadFile(files[0]);
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase or PasswordBox) return;

        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.C or Key.V)
        {
            var command = e.Key == Key.C ? CopyNodesCommand : PasteNodesCommand;
            if (!command.CanExecute(null)) return;
            command.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.None && IsBankLoaded)
        {
            FrameGraph();
            e.Handled = true;
        }
        else if (e.Key == Key.L && Keyboard.Modifiers == ModifierKeys.None && IsBankLoaded)
        {
            AutoLayout_Click(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.D && Keyboard.Modifiers == ModifierKeys.Control && CanEditCurrentBank && selectedHircKey.HasValue)
        {
            CloneHirc(selectedHircKey.Value, false);
            e.Handled = true;
        }
        else if (e.Key == Key.D && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && CanEditCurrentBank && selectedHircKey.HasValue)
        {
            CloneHirc(selectedHircKey.Value, true);
            e.Handled = true;
        }
        else if (e.Key == Key.Delete && CanEditCurrentBank && selectedHircKey.HasValue)
        {
            DeleteHirc(selectedHircKey.Value);
            e.Handled = true;
        }
    }

    private IReadOnlyList<WwiseBusOption> GetBusOptions()
    {
        var list = new List<WwiseBusOption>();
        var seen = new HashSet<uint> { 0 };
        foreach (var bus in editorState.Draft?.HIRC?.Items.Where(x => x.Item is Bus) ?? [])
        {
            if (seen.Add(bus.Item.Id))
                list.Add(new WwiseBusOption(bus.Item.Id, $"[Bank] {nameResolver.FormatId(bus.Item.Id)}"));
        }
        foreach (var kv in nameResolver.BusNames.OrderBy(k => k.Value, StringComparer.OrdinalIgnoreCase))
        {
            if (seen.Add(kv.Key))
                list.Add(new WwiseBusOption(kv.Key, $"{kv.Value} ({kv.Key})"));
        }
        return list;
    }

    private static IEnumerable<string> GetPackageNames(IMEPackage package) =>
        package.Names
            .Concat(package.Exports.Select(e => e.ObjectName.Instanced))
            .Concat(package.Imports.Select(i => i.ObjectName.Instanced));

    private static T FindVisualAncestor<T>(DependencyObject obj) where T : DependencyObject
    {
        while (obj != null)
        {
            if (obj is T match) return match;
            obj = obj is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(obj)
                : LogicalTreeHelper.GetParent(obj);
        }
        return null;
    }

    public void PropogateRecentsChange(string propogationSource, IEnumerable<RecentsControl.RecentItem> newRecents)
    {
        RecentsController.PropogateRecentsChange(false, newRecents);
    }

    public string Toolname => "WwiseBankEditor";

    #endregion
}
