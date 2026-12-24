using LegendaryExplorer.Tools.AssetDatabase;
using LegendaryExplorerCore.Packages;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace LegendaryExplorer.UserControls.SharedToolControls
{
    /// <summary>
    /// The shared animation-preview UI: a searchable, deduped mesh picker over an <see cref="AnimationPreviewControl"/>.
    /// Hosts supply the mesh choices (with a resolver that opens whatever packages they need) and the
    /// AnimSequence to preview; the pane owns the search box, the last-used-mesh memory, and loading
    /// the mesh and animation together, whenever the viewer becomes ready.
    /// </summary>
    public partial class AnimationPreviewPane : Misc.NotifyPropertyChangedControlBase
    {
        /// <summary>One entry of the mesh picker. <see cref="Resolve"/> returns the mesh export, opening
        /// packages as needed; <see cref="Release"/> disposes anything Resolve opened, once the preview
        /// has taken what it needs (or the choice is replaced).</summary>
        public sealed class PreviewMeshChoice
        {
            public string Label { get; init; }
            public string Details { get; init; }
            /// <summary>A stable identity for the choice, for the last-used-mesh memory across list rebuilds</summary>
            public string Key { get; init; }
            public Func<ExportEntry> Resolve { get; init; }
            public Action Release { get; init; }
        }

        /// <summary>A database-catalog asset as a choice: its package is opened when the choice is
        /// resolved and held until the preview has taken the export, since the viewer may not be ready yet.</summary>
        public static PreviewMeshChoice ForDatabaseAsset(IndexedAsset asset)
        {
            IMEPackage held = null;
            return new PreviewMeshChoice
            {
                Label = asset.Name,
                Details = asset.Details,
                Key = $"db:{asset.InstancedFullPath}",
                Resolve = () =>
                {
                    held?.Dispose();
                    held = MEPackageHandler.OpenMEPackage(asset.Source.File.FilePath);
                    return held.IsUExport(asset.Source.UIndex) ? held.GetUExport(asset.Source.UIndex) : null;
                },
                Release = () =>
                {
                    held?.Dispose();
                    held = null;
                }
            };
        }

        /// <summary>The game's default preview mesh (the Tali variants), used when nothing from the
        /// host's own files is available.</summary>
        public static string DefaultMeshName(MEGame game) => game switch
        {
            MEGame.LE1 or MEGame.ME1 => "QRN_FAC_ARM_LGTa_MDL",
            MEGame.LE2 or MEGame.ME2 => "QRN_TLI_LGTa_MDL",
            //LE3/ME3
            _ => "QRN_ARM_TLIa_MDL"
        };

        private ExportEntry _currentAnim;
        private ExportEntry _pendingMesh;
        private Action _pendingRelease;
        //Play once when an animation load applies, but not when only the mesh changes (the preview
        //control itself preserves playback state across a mesh swap)
        private bool _playOnApply;
        private bool _suppressSelection;
        private string _lastChoiceKey;

        public AnimationPreviewPane()
        {
            DataContext = this;
            InitializeComponent();
            //The viewer's device only exists once this control is loaded in the visual tree, so a load
            //requested while collapsed is applied when it becomes visible
            Loaded += (_, _) => TryApplyPending();
        }

        #region Mesh choices

        private List<PreviewMeshChoice> _allChoices;
        public List<PreviewMeshChoice> AllChoices
        {
            get => _allChoices;
            private set => SetProperty(ref _allChoices, value);
        }

        private List<PreviewMeshChoice> _filteredChoices;
        public List<PreviewMeshChoice> FilteredChoices
        {
            get => _filteredChoices;
            private set => SetProperty(ref _filteredChoices, value);
        }

        private string _searchText;
        public string SearchText
        {
            get => _searchText;
            set
            {
                if (!SetProperty(ref _searchText, value)) return;
                RebuildFilter();
            }
        }

        private PreviewMeshChoice _selectedChoice;
        public PreviewMeshChoice SelectedChoice
        {
            get => _selectedChoice;
            set
            {
                if (!SetProperty(ref _selectedChoice, value)) return;
                if (!_suppressSelection) SelectChoice();
            }
        }

        private void RebuildFilter()
        {
            if (AllChoices is null)
            {
                FilteredChoices = null;
                return;
            }
            FilteredChoices = string.IsNullOrWhiteSpace(_searchText)
                ? AllChoices
                : AllChoices.Where(c => c.Label.Contains(_searchText, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        /// <summary>
        /// Sets the picker's choices. The selection becomes the last-used choice if it's among them,
        /// else <paramref name="defaultChoice"/>, else the first — without resolving anything yet; the
        /// mesh loads with the next <see cref="LoadAnimation"/> or a user selection change.
        /// </summary>
        public void SetChoices(List<PreviewMeshChoice> choices, PreviewMeshChoice defaultChoice = null)
        {
            AllChoices = choices;
            RebuildFilter();
            PreviewMeshChoice choice = null;
            if (_lastChoiceKey is not null && choices is not null)
            {
                choice = choices.FirstOrDefault(c => c.Key == _lastChoiceKey);
            }
            choice ??= defaultChoice ?? (choices is { Count: > 0 } ? choices[0] : null);
            _suppressSelection = true;
            try
            {
                SelectedChoice = choice;
            }
            finally
            {
                _suppressSelection = false;
            }
        }

        /// <summary>Loads and plays <paramref name="anim"/> on the currently selected mesh.</summary>
        public void LoadAnimation(ExportEntry anim)
        {
            _currentAnim = anim;
            _playOnApply = true;
            SelectChoice();
        }

        /// <summary>Resolves the selected choice's mesh and hands it (and the animation, if one is loaded) to the preview.</summary>
        private void SelectChoice()
        {
            ReleasePending();
            if (SelectedChoice is not { Resolve: { } resolve }) return;
            ExportEntry mesh;
            try
            {
                mesh = resolve();
            }
            catch (Exception e)
            {
                ShowStatus($"The chosen preview mesh couldn't be opened: {e.Message}");
                return;
            }
            if (mesh is null)
            {
                ShowStatus("The chosen preview mesh couldn't be opened.");
                return;
            }
            _lastChoiceKey = SelectedChoice.Key;
            StatusVisibility = Visibility.Collapsed;
            _pendingMesh = mesh;
            _pendingRelease = SelectedChoice.Release;
            TryApplyPending();
        }

        private void ReleasePending()
        {
            _pendingMesh = null;
            _pendingRelease?.Invoke();
            _pendingRelease = null;
        }

        private void TryApplyPending()
        {
            if (_pendingMesh is null || !Preview.IsPreviewReady) return;
            Preview.LoadSkeletalMesh(_pendingMesh);
            if (_currentAnim is not null)
            {
                Preview.LoadAnimSequence(_currentAnim);
                if (_playOnApply) Preview.Play();
                _playOnApply = false;
            }
            ReleasePending();
        }

        #endregion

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

        /// <summary>Reports a non-fatal problem over the preview, for hosts whose own choice-building failed.</summary>
        public void ShowStatus(string text)
        {
            StatusText = text;
            StatusVisibility = Visibility.Visible;
        }

        #endregion

        /// <summary>Clears the previewed animation, keeping the mesh selection.</summary>
        public void Clear()
        {
            _currentAnim = null;
            _playOnApply = false;
            ReleasePending();
            Preview.Clear();
            StatusVisibility = Visibility.Collapsed;
        }

        public void Dispose()
        {
            ReleasePending();
            Preview.Dispose();
        }
    }
}
