using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LegendaryExplorer.Dialogs;
using LegendaryExplorer.Misc;
using LegendaryExplorer.Misc.AppSettings;
using LegendaryExplorer.Misc.Themes;
using LegendaryExplorer.SharedUI;
using LegendaryExplorer.Tools.CustomFilesManager;
using LegendaryExplorer.Tools.LiveLevelEditor;
using LegendaryExplorer.Tools.PackageEditor;
using LegendaryExplorer.Tools.PackageEditor.Experiments;
using LegendaryExplorer.UserControls.ExportLoaderControls;
using LegendaryExplorerCore.GameFilesystem;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Misc;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Textures;
using LegendaryExplorerCore.TLK.ME1;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using LegendaryExplorerCore.UnrealScript;
using LegendaryExplorerCore.UnrealScript.Compiling.Errors;
using LegendaryExplorerCore.UnrealScript.Language.Tree;
using Microsoft.Win32;
using Microsoft.WindowsAPICodePack.Dialogs;
using Newtonsoft.Json;

namespace LegendaryExplorer.UserControls.PackageEditorControls
{
    /// <summary>
    /// Class that holds toolset development experiments. Actual experiment code should be in the Experiments classes
    /// </summary>
    public partial class ExperimentsMenuControl : MenuItem
    {
        private readonly KeyGestureConverter keyGestureConverter = new();
        private readonly Dictionary<KeyBinding, MenuItem> boundExperimentKeyBindings = [];

        public ExperimentsMenuControl()
        {
            LoadCommands();
            InitializeComponent();
            Loaded += ExperimentsMenuControl_Loaded;
            Unloaded += ExperimentsMenuControl_Unloaded;
            ThemeManager.ThemeChanged += ThemeManager_ThemeChanged;
        }

        public ICommand ForceReloadPackageCommand { get; set; }

        private void LoadCommands()
        {
            ForceReloadPackageCommand = new GenericCommand(ForceReloadPackageWithoutSharing, CanForceReload);
        }

        private void ThemeManager_ThemeChanged(object sender, EventArgs e) => ApplyMenuItemTheme();

        // MenuItem subclasses don't reliably pick up the implicit {x:Type MenuItem} theme Style via normal
        // DefaultStyleKey inheritance (same unexplained issue seen with ListBoxScroll : ListBox elsewhere in
        // this app), so it has to be applied explicitly - TryFindResource does a live runtime lookup (unlike
        // BasedOn/StaticResource), so this correctly finds the theme dictionaries merged into the window's
        // resources whether or not dark mode is currently on. Must run on Loaded, not the constructor - the
        // constructor runs while the parent window's own InitializeComponent() is still executing, before
        // ThemeManager has merged the theme dictionaries into the window's resources on its own Loaded, so
        // TryFindResource would find nothing that early.
        private void ApplyMenuItemTheme()
        {
            Style = TryFindResource(typeof(MenuItem)) as Style;
        }

        private void ExperimentsMenuControl_Loaded(object sender, RoutedEventArgs e)
        {
            ApplyMenuItemTheme();
            ApplyBoundExperimentKeyBindings();
        }

        private void ExperimentsMenuControl_Unloaded(object sender, RoutedEventArgs e)
        {
            RemoveBoundExperimentKeyBindings();
            ThemeManager.ThemeChanged -= ThemeManager_ThemeChanged;
        }

        private void BindExperimentToKey_Click(object sender, RoutedEventArgs e)
        {
            var experiments = GetExperimentShortcutTargets();
            if (!experiments.Any())
            {
                MessageBox.Show(GetPEWindow(), "No bindable experiments were found.", "Bind Experiment to Key", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var dialog = ExperimentKeyBindingDialog.Show(this, experiments, Settings.PackageEditor_BoundExperimentShortcuts);
            if (!dialog.ShouldSaveBindings)
            {
                return;
            }

            var conflictingShortcut = dialog.Bindings.Values.FirstOrDefault(IsShortcutAlreadyUsed);
            if (conflictingShortcut != null)
            {
                MessageBox.Show(GetPEWindow(), $"{conflictingShortcut} is already used by Package Editor.", "Bind Experiment to Key", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            Settings.PackageEditor_BoundExperimentShortcuts = new Dictionary<string, string>(dialog.Bindings);
            Settings.Save();
            ApplyBoundExperimentKeyBindings();
        }

        private void ApplyBoundExperimentKeyBindings()
        {
            RemoveBoundExperimentKeyBindings();

            var experiments = GetExperimentShortcutTargets();
            foreach (var binding in Settings.PackageEditor_BoundExperimentShortcuts)
            {
                var target = experiments.FirstOrDefault(x => x.StoredPath == binding.Key);
                if (target == null || !TryParseKeyGesture(binding.Value, out var gesture))
                {
                    continue;
                }

                target.MenuItem.InputGestureText = binding.Value;
                var menuItem = target.MenuItem;
                var keyBinding = new KeyBinding(new GenericCommand(() => ExecuteBoundExperiment(menuItem), () => CanExecuteBoundExperiment(menuItem)), gesture);
                GetPEWindow()?.InputBindings.Add(keyBinding);
                boundExperimentKeyBindings[keyBinding] = menuItem;
            }
        }

        private void RemoveBoundExperimentKeyBindings()
        {
            if (GetPEWindow() is { } peWindow)
            {
                foreach (var keyBinding in boundExperimentKeyBindings.Keys)
                {
                    peWindow.InputBindings.Remove(keyBinding);
                }
            }

            boundExperimentKeyBindings.Clear();

            foreach (var target in GetExperimentShortcutTargets())
            {
                target.MenuItem.InputGestureText = "";
            }
        }

        private bool CanExecuteBoundExperiment(MenuItem menuItem)
        {
            return GetPEWindow()?.ShowExperiments == true
                   && menuItem?.IsEnabled == true
                   && (menuItem.Command == null || menuItem.Command.CanExecute(menuItem.CommandParameter));
        }

        private static void ExecuteBoundExperiment(MenuItem menuItem)
        {
            if (menuItem == null)
            {
                return;
            }

            if (menuItem.Command != null)
            {
                var parameter = menuItem.CommandParameter;
                if (menuItem.Command.CanExecute(parameter))
                {
                    menuItem.Command.Execute(parameter);
                }

                return;
            }

            menuItem.RaiseEvent(new RoutedEventArgs(ClickEvent, menuItem));
        }

        private List<ExperimentShortcutTarget> GetExperimentShortcutTargets()
        {
            var targets = new List<ExperimentShortcutTarget>();
            foreach (var item in Items.OfType<MenuItem>())
            {
                CollectExperimentShortcutTargets(item, [], targets);
            }

            return targets;
        }

        private void CollectExperimentShortcutTargets(MenuItem item, List<string> parentPath, List<ExperimentShortcutTarget> targets)
        {
            if (item == BindExperimentToKey_MenuItem || item.Visibility != Visibility.Visible || (!item.IsEnabled && item.Command == null))
            {
                return;
            }

            var header = GetMenuItemHeader(item);
            if (string.IsNullOrWhiteSpace(header))
            {
                return;
            }

            var path = parentPath.Append(header).ToList();
            var childMenuItems = item.Items.OfType<MenuItem>().Where(x => x.Visibility == Visibility.Visible).ToList();
            if (childMenuItems.Any())
            {
                foreach (var child in childMenuItems)
                {
                    CollectExperimentShortcutTargets(child, path, targets);
                }
            }
            else
            {
                targets.Add(new ExperimentShortcutTarget(string.Join(" > ", path), JsonConvert.SerializeObject(path), item));
            }
        }

        private static string GetMenuItemHeader(MenuItem item)
        {
            return item.Header?.ToString();
        }

        private bool TryParseKeyGesture(string gestureText, out KeyGesture gesture)
        {
            gesture = null;
            if (string.IsNullOrWhiteSpace(gestureText))
            {
                return false;
            }

            try
            {
                gesture = keyGestureConverter.ConvertFromString(null, CultureInfo.InvariantCulture, gestureText) as KeyGesture;
                return gesture != null;
            }
            catch (NotSupportedException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        private bool IsShortcutAlreadyUsed(string gestureText)
        {
            if (!TryParseKeyGesture(gestureText, out var newGesture) || GetPEWindow() is not { } peWindow)
            {
                return false;
            }

            foreach (var keyBinding in peWindow.InputBindings.OfType<KeyBinding>())
            {
                if (boundExperimentKeyBindings.ContainsKey(keyBinding) || keyBinding.Gesture is not KeyGesture existingGesture)
                {
                    continue;
                }

                if (existingGesture.Key == newGesture.Key && existingGesture.Modifiers == newGesture.Modifiers)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool warnedOfReload = false;

        /// <summary>
        /// Forcibly reloads the package from disk. The package loaded in this instance will no longer be shared.
        /// </summary>
        internal void ForceReloadPackageWithoutSharing()
        {
            var peWindow = GetPEWindow();
            var fileOnDisk = peWindow.Pcc.FilePath;
            if (fileOnDisk != null && File.Exists(fileOnDisk))
            {
                if (peWindow.Pcc.IsModified)
                {
                    var warningResult = MessageBox.Show(GetPEWindow(), "The current package is modified. Reloading the package will cause you to lose all changes to this package.\n\nReload anyways?", "Warning", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                    if (warningResult != MessageBoxResult.Yes)
                        return; // Do not continue!
                }

                if (!warnedOfReload)
                {
                    var warningResult = MessageBox.Show(GetPEWindow(), "Forcibly reloading a package will drop it out of tool sharing - making changes to this package in other will not be reflected in this window, and changes to this window will not be reflected in other windows. THIS MEANS SAVING WILL OVERWRITE CHANGES FROM OTHER WINDOWS. Only continue if you know what you are doing.\n\nReload anyways?", "Warning", MessageBoxButton.YesNo, MessageBoxImage.Error);
                    if (warningResult != MessageBoxResult.Yes)
                        return; // Do not continue!
                    warnedOfReload = true;
                }

                peWindow.GetSelected(out var selectedIndex);
                using var fStream = File.OpenRead(fileOnDisk);
                peWindow.LoadFileFromStream(fStream, fileOnDisk, selectedIndex);
                peWindow.Title += " (NOT SHARED WITH OTHER WINDOWS)";
            }
        }

        internal bool CanForceReload() => GetPEWindow()?.Pcc != null;

        public PackageEditorWindow GetPEWindow()
        {
            if (Window.GetWindow(this) is PackageEditorWindow pew)
            {
                return pew;
            }

            return null;
        }

        // EXPERIMENTS: GENERAL--------------------------------------------------------------------

        #region General Toolset experiments/debug stuff

        private void RefreshProperties_Clicked(object sender, RoutedEventArgs e)
        {
            var exp = GetPEWindow().InterpreterTab_Interpreter.CurrentLoadedExport;
            var properties = exp?.GetProperties();
        }

        private void BuildME1ObjectInfo_Clicked(object sender, RoutedEventArgs e)
        {
            ME1UnrealObjectInfo.generateInfo(Path.Combine(AppDirectories.ExecFolder, "ME1ObjectInfo.json"));
            GetPEWindow().RestoreAndBringToFront();
            MessageBox.Show(GetPEWindow(), "Done");
        }

        private void BuildME2ObjectInfo_Clicked(object sender, RoutedEventArgs e)
        {
            ME2UnrealObjectInfo.generateInfo(Path.Combine(AppDirectories.ExecFolder, "ME2ObjectInfo.json"));
            GetPEWindow().RestoreAndBringToFront();
            MessageBox.Show(GetPEWindow(), "Done");
        }

        private void BuildME3ObjectInfo_Clicked(object sender, RoutedEventArgs e)
        {
            ME3UnrealObjectInfo.generateInfo(Path.Combine(AppDirectories.ExecFolder, "ME3ObjectInfo.json"));
            GetPEWindow().RestoreAndBringToFront();
            MessageBox.Show(GetPEWindow(), "Done");
        }

        private void BuildAllObjectInfoOT_Clicked(object sender, RoutedEventArgs e)
        {
            ME1UnrealObjectInfo.generateInfo(Path.Combine(AppDirectories.ExecFolder, "ME1ObjectInfo.json"));
            ME2UnrealObjectInfo.generateInfo(Path.Combine(AppDirectories.ExecFolder, "ME2ObjectInfo.json"));
            ME3UnrealObjectInfo.generateInfo(Path.Combine(AppDirectories.ExecFolder, "ME3ObjectInfo.json"));
            GetPEWindow().RestoreAndBringToFront();
            MessageBox.Show(GetPEWindow(), "Done");
        }

        private void BuildLE1ObjectInfo_Clicked(object sender, RoutedEventArgs e)
        {
            var pew = GetPEWindow();
            pew.BusyText = "Building LE1 Object Info";
            pew.IsBusy = true;

            void setProgress(int done, int total)
            {
                Application.Current.Dispatcher.InvokeAsync(() => { pew.BusyText = $"Building LE1 Object Info [{done}/{total}]"; });
            }

            Task.Run(() => { LE1UnrealObjectInfo.generateInfo(Path.Combine(AppDirectories.ExecFolder, "LE1ObjectInfo.json"), true, setProgress); }).ContinueWithOnUIThread(x =>
            {
                pew.IsBusy = false;
                pew.RestoreAndBringToFront();
                MessageBox.Show(GetPEWindow(), "Done");
            });
        }

        private void BuildLE2ObjectInfo_Clicked(object sender, RoutedEventArgs e)
        {
            var pew = GetPEWindow();
            pew.BusyText = "Building LE2 Object Info";
            pew.IsBusy = true;

            void setProgress(int done, int total)
            {
                Application.Current.Dispatcher.InvokeAsync(() => { pew.BusyText = $"Building LE2 Object Info [{done}/{total}]"; });
            }

            Task.Run(() => { LE2UnrealObjectInfo.generateInfo(Path.Combine(AppDirectories.ExecFolder, "LE2ObjectInfo.json"), true, setProgress); }).ContinueWithOnUIThread(x =>
            {
                pew.IsBusy = false;
                pew.RestoreAndBringToFront();
                MessageBox.Show(GetPEWindow(), "Done");
            });
        }

        private void BuildLE3ObjectInfo_Clicked(object sender, RoutedEventArgs e)
        {
            var pew = GetPEWindow();
            pew.BusyText = "Building LE3 Object Info";
            pew.IsBusy = true;

            void setProgress(int done, int total)
            {
                Application.Current.Dispatcher.InvokeAsync(() => { pew.BusyText = $"Building LE3 Object Info [{done}/{total}]"; });
            }

            Task.Run(() => { LE3UnrealObjectInfo.generateInfo(Path.Combine(AppDirectories.ExecFolder, "LE3ObjectInfo.json"), true, setProgress); }).ContinueWithOnUIThread(x =>
            {
                pew.IsBusy = false;
                pew.RestoreAndBringToFront();
                MessageBox.Show(GetPEWindow(), "Done");
            });
        }

        private void BuildLMPObjectInfo_Clicked(object sender, RoutedEventArgs e)
        {
            var pew = GetPEWindow();
            pew.BusyText = "Building LMP Object Info";
            pew.IsBusy = true;

            void setProgress(int done, int total)
            {
                Application.Current.Dispatcher.InvokeAsync(() => { pew.BusyText = $"Building LMP Object Info [{done}/{total}]"; });
            }

            Task.Run(() => { LMPUnrealObjectInfo.generateInfo(Path.Combine(AppDirectories.ExecFolder, "LMPObjectInfo.json"), true, setProgress); }).ContinueWithOnUIThread(x =>
            {
                pew.IsBusy = false;
                pew.RestoreAndBringToFront();
                MessageBox.Show(GetPEWindow(), "Done");
            });
        }

        private void BuildUDKObjectInfo_Clicked(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(UDKDirectory.DefaultGamePath))
            {
                MessageBox.Show(GetPEWindow(), "Specify a UDK path in the settings first.");
                return;
            }
            var pew = GetPEWindow();
            pew.BusyText = "Building UDK Object Info";
            pew.IsBusy = true;

            void setProgress(int done, int total)
            {
                Application.Current.Dispatcher.InvokeAsync(() => { pew.BusyText = $"Building UDK Object Info [{done}/{total}]"; });
            }

            Task.Run(() =>
            {
                UDKUnrealObjectInfo.generateInfo(Path.Combine(AppDirectories.ExecFolder, "UDKObjectInfo.json"), true, setProgress);
            }).ContinueWithOnUIThread(x =>
            {
                pew.IsBusy = false;
                pew.RestoreAndBringToFront();
                MessageBox.Show(GetPEWindow(), "Done");
            });
        }

        private void BuildAllObjectInfoLE_Clicked(object sender, RoutedEventArgs e)
        {
            var pew = GetPEWindow();
            pew.BusyText = "Building LE Object Info";
            pew.IsBusy = true;

            MEGame currentGame = MEGame.LE1;

            void setProgress(int done, int total)
            {
                Application.Current.Dispatcher.InvokeAsync(() => { pew.BusyText = $"Building {currentGame} Object Info [{done}/{total}]"; });
            }

            Stopwatch sw = new Stopwatch();

            Task.Run(() =>
            {
                sw.Start();
                LE1UnrealObjectInfo.generateInfo(Path.Combine(AppDirectories.ExecFolder, "LE1ObjectInfo.json"), true, setProgress);
                currentGame = MEGame.LE2;
                LE2UnrealObjectInfo.generateInfo(Path.Combine(AppDirectories.ExecFolder, "LE2ObjectInfo.json"), true, setProgress);
                currentGame = MEGame.LE3;
                LE3UnrealObjectInfo.generateInfo(Path.Combine(AppDirectories.ExecFolder, "LE3ObjectInfo.json"), true, setProgress);
                sw.Stop();
            }).ContinueWithOnUIThread(x =>
            {
                pew.IsBusy = false;
                pew.RestoreAndBringToFront();
                MessageBox.Show(GetPEWindow(), $"Done. Took {sw.Elapsed.TotalSeconds} seconds");
            });



        }

        private void BuildAllObjectInfo_Clicked(object sender, RoutedEventArgs e)
        {
            var pew = GetPEWindow();
            pew.BusyText = "Building Object Info";
            pew.IsBusy = true;

            var currentGame = MEGame.ME1;
            void setProgress(int done, int total)
            {
                Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    pew.BusyText = $"Building {currentGame} Object Info [{done}/{total}]";
                });
            }
            var sw = new Stopwatch();

            Task.Run(() =>
            {
                sw.Start();
                ME1UnrealObjectInfo.generateInfo(Path.Combine(AppDirectories.ExecFolder, "ME1ObjectInfo.json"), true, setProgress);
                currentGame = MEGame.ME2;
                ME2UnrealObjectInfo.generateInfo(Path.Combine(AppDirectories.ExecFolder, "ME2ObjectInfo.json"), true, setProgress);
                currentGame = MEGame.ME3;
                ME3UnrealObjectInfo.generateInfo(Path.Combine(AppDirectories.ExecFolder, "ME3ObjectInfo.json"), true, setProgress);
                currentGame = MEGame.LE1;
                LE1UnrealObjectInfo.generateInfo(Path.Combine(AppDirectories.ExecFolder, "LE1ObjectInfo.json"), true, setProgress);
                currentGame = MEGame.LE2;
                LE2UnrealObjectInfo.generateInfo(Path.Combine(AppDirectories.ExecFolder, "LE2ObjectInfo.json"), true, setProgress);
                currentGame = MEGame.LE3;
                LE3UnrealObjectInfo.generateInfo(Path.Combine(AppDirectories.ExecFolder, "LE3ObjectInfo.json"), true, setProgress);
                sw.Stop();
            }).ContinueWithOnUIThread(x =>
            {
                pew.IsBusy = false;
                pew.RestoreAndBringToFront();
                MessageBox.Show(GetPEWindow(), $"Done. Took {sw.Elapsed.TotalSeconds} seconds");
            });
        }

        private void ObjectInstanceDBSearch_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.SearchObjectDB(GetPEWindow());
        }

        private void ObjectInfosSearch_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.SearchObjectInfos(GetPEWindow());
        }

        private void ReInventoryCustomClasses_Click(object sender, RoutedEventArgs e)
        {
            // Todo: Move this into a 'general' class
            PackageEditorExperimentsM.RebuildInternalResourceClassInformations(GetPEWindow());
        }

        private void GenerateObjectInfoDiff_Click(object sender, RoutedEventArgs e)
        {
            // SirC experiment?
            var enumsDiff = new Dictionary<string, (List<NameReference>, List<NameReference>)>();
            var structsDiff = new Dictionary<string, (ClassInfo, ClassInfo)>();
            var classesDiff = new Dictionary<string, (ClassInfo, ClassInfo)>();

            var immutableME1Structs = ME1UnrealObjectInfo.ObjectInfo.Structs
                .Where(kvp => ME1UnrealObjectInfo.IsImmutableStruct(kvp.Key))
                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
            var immutableME2Structs = ME2UnrealObjectInfo.ObjectInfo.Structs
                .Where(kvp => ME2UnrealObjectInfo.IsImmutableStruct(kvp.Key))
                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
            var immutableME3Structs = ME2UnrealObjectInfo.ObjectInfo.Structs
                .Where(kvp => ME3UnrealObjectInfo.IsImmutableStruct(kvp.Key))
                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);

            foreach ((string className, ClassInfo classInfo) in immutableME1Structs)
            {
                if (immutableME2Structs.TryGetValue(className, out ClassInfo classInfo2) &&
                    (!classInfo.properties.SequenceEqual(classInfo2.properties) ||
                     classInfo.baseClass != classInfo2.baseClass))
                {
                    structsDiff.Add(className, (classInfo, classInfo2));
                }

                if (immutableME3Structs.TryGetValue(className, out ClassInfo classInfo3) &&
                    (!classInfo.properties.SequenceEqual(classInfo3.properties) ||
                     classInfo.baseClass != classInfo3.baseClass))
                {
                    structsDiff.Add(className, (classInfo, classInfo3));
                }
            }

            foreach ((string className, ClassInfo classInfo) in immutableME2Structs)
            {
                if (immutableME3Structs.TryGetValue(className, out ClassInfo classInfo3) &&
                    (!classInfo.properties.SequenceEqual(classInfo3.properties) ||
                     classInfo.baseClass != classInfo3.baseClass))
                {
                    structsDiff.Add(className, (classInfo, classInfo3));
                }
            }

            File.WriteAllText(System.IO.Path.Combine(AppDirectories.ExecFolder, "Diff.json"),
                JsonConvert.SerializeObject((immutableME1Structs, immutableME2Structs, immutableME3Structs),
                    Formatting.Indented));
            return;

            var srcEnums = ME2UnrealObjectInfo.ObjectInfo.Enums;
            var compareEnums = ME3UnrealObjectInfo.ObjectInfo.Enums;
            var srcStructs = ME2UnrealObjectInfo.ObjectInfo.Structs;
            var compareStructs = ME3UnrealObjectInfo.ObjectInfo.Structs;
            var srcClasses = ME2UnrealObjectInfo.ObjectInfo.Classes;
            var compareClasses = ME3UnrealObjectInfo.ObjectInfo.Classes;

            foreach ((string enumName, List<NameReference> values) in srcEnums)
            {
                if (!compareEnums.TryGetValue(enumName, out var values2) || !values.SubsetOf(values2))
                {
                    enumsDiff.Add(enumName, (values, values2));
                }
            }

            foreach ((string className, ClassInfo classInfo) in srcStructs)
            {
                if (!compareStructs.TryGetValue(className, out var classInfo2) ||
                    !classInfo.properties.SubsetOf(classInfo2.properties) ||
                    classInfo.baseClass != classInfo2.baseClass)
                {
                    structsDiff.Add(className, (classInfo, classInfo2));
                }
            }

            foreach ((string className, ClassInfo classInfo) in srcClasses)
            {
                if (!compareClasses.TryGetValue(className, out var classInfo2) ||
                    !classInfo.properties.SubsetOf(classInfo2.properties) ||
                    classInfo.baseClass != classInfo2.baseClass)
                {
                    classesDiff.Add(className, (classInfo, classInfo2));
                }
            }

            File.WriteAllText(System.IO.Path.Combine(AppDirectories.ExecFolder, "Diff.json"),
                JsonConvert.SerializeObject(new { enumsDiff, structsDiff, classesDiff }, Formatting.Indented));
        }

        #endregion

        // EXPERIMENTS: MGAMERZ---------------------------------------------------

        #region Mgamerz's Experiments

        private void MoveBankAudioToNewAFC_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.ExternalizeBankAudio(GetPEWindow());
        }

        private void LEXCustomFilesManager_Click(object sender, RoutedEventArgs e)
        {
            new CustomFilesManagerWindow().Show();
        }

        private void TestTLKSystem_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.TestTLKSystem(GetPEWindow());
        }
        
        private void DetectInconsistentForcedExport_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.FindBadForcedExport(GetPEWindow());
        }

        private void FixInconsistentForcedExport_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.FixBadForcedExport(GetPEWindow());
        }

        private void GenerateTextureToInstancesMap_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.GenerateTextureToInstancesMap(GetPEWindow());
        }

        private void ImportStaticLighting_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.ImportStaticLighting(GetPEWindow());
        }

        private void AdjustUDKLevelBrightness_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.AdjustUDKLevelLighting(GetPEWindow().Pcc);
        }

        private void PortME1MaterialsIntoUDK_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.PortME1MaterialsIntoUDK();
        }

        private void ResynthesizePackage_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.ResynthesizePackage(GetPEWindow());
        }

        private void ImportWwiseBankTest_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.ImportBankTest(GetPEWindow());
        }

        private void GenerateBlankDocuDBs_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.GenerateBlankDocuDBs();
        }

        private void BuildPreviewLevel_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.BuildPreviewLevel(GetPEWindow());
        }

        private void SelfPackageRelink_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.SelfPackageRelink(GetPEWindow());
        }

        private void ExtractTextMap_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.ExtractTextMap(GetPEWindow());
        }

        private void OrganizeParticleSystemExports_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.OrganizeParticleSystems(GetPEWindow());
        }

        private void ConvertSLCALightToNonSLCA(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.ConvertSLCALightToNonSLCA(GetPEWindow());
        }

        private void GlobalShaderCacheResearch_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.GlobalShaderCacheResearch();
        }

        //private void MakeLE1MakoMap_Click(object sender, RoutedEventArgs e)
        //{
        //    PackageEditorExperimentsM.MakeMakoLevel(GetPEWindow());
        //}

        private void ImportUDKTerrain_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.ImportUDKTerrain(GetPEWindow());
        }

        /// <summary>
        /// If this proves useful, will graduate out of experiments
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void FindAppErrorFLocation_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.FindBadReference(GetPEWindow());
        }

        private void DumpUScriptFromPackage_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.DumpUScriptFromPackage(GetPEWindow());
        }

        private void MaterializeModel_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.MaterializeModel(GetPEWindow());
        }

        private void LE2ConvertToSFXPawn_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.LE2ConvertBioPawnToSFXPawn(GetPEWindow());
        }

        private void GenerateTextMesh_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.GenerateTextMesh(GetPEWindow());
        }


        private void GigaSDKGen_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.GenerateGigaChungusClassFileForSDKGen(GetPEWindow());
        }

        private void ExportDecookedObject_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.ExportDecookedObject(GetPEWindow());
        }

        private void MScanner_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.MScanner(GetPEWindow());
        }

        private void TestCurrentPackageBinary(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.TestCurrentPackageForUnknownBinary(GetPEWindow());
        }

        private void CheckNeverStream_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.CheckNeverstream(GetPEWindow());
        }

        private void GenerateMaterialInstanceConstant_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.GenerateMaterialInstanceConstantFromMaterial(GetPEWindow());
        }

        private void GenerateMipsForTexture_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.GenerateMipsForSelectedTexture(GetPEWindow());
        }

        private void GenerateSharpenedMipsForTexture_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.GenerateMipsForSelectedTexture(GetPEWindow(), MipGenerationOptions.HighQuality);
        }

        private void PrintTextureFormats_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.ShowTextureFormats(GetPEWindow());
        }

        private void MapMaterialIDs_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.MapMaterialIDs(GetPEWindow());
        }

        private void WwiseBankToProject_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.ConvertWwiseBankToProject(GetPEWindow());
        }

        private void CoalesceBioActorTypesLE1_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.CoalesceBioActorTypes(GetPEWindow());
        }

        private void RebuildSelectedMaterialExpressions(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.UpdateMaterialExpressionsList(GetPEWindow());
        }

        private async void SavePackageUnCompressed_Click(object sender, RoutedEventArgs e)
        {
            await GetPEWindow().Pcc.SaveAsync(compress: false);
        }

        private async void SavePackageCompressed_Click(object sender, RoutedEventArgs e)
        {
            await GetPEWindow().Pcc.SaveAsync(compress: true);
        }

        private void FindEmptyMips_Clicked(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.FindEmptyMips(GetPEWindow());
        }

        private void ExportTerrainCollisionDataToUDK_Clicked(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.ExpertTerrainDataToUDK(GetPEWindow());
        }

        private void DumpLE1TLK_Clicked(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.DumpAllLE1TLK(GetPEWindow());
        }

        private void ResolveAllGameImports_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.CheckAllGameImports(GetPEWindow().Pcc);
        }

        private void ListNetIndexes_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.ListNetIndexes(GetPEWindow());
        }


        private void FindAllFilesWithSpecificName(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.FindNamedObject(GetPEWindow());
        }

        private void FindAllME3PowerCustomAction_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.FindAllME3PowerCustomActions();
        }

        private void FindAllME2PowerCustomAction_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.FindAllME2Powers();
        }

        private void GenerateNewGUIDForPackageFile_Clicked(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.GenerateNewGUIDForFile(GetPEWindow());
        }

        // Probably not useful in legendary since GetPEWindow() only did stuff for MP
        private void GenerateGUIDCacheForFolder_Clicked(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.GenerateGUIDCacheForFolder(GetPEWindow());
        }

        private void PrintTerrainsBySize_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.PrintTerrainsBySize(GetPEWindow());
        }

        private void SetAllWwiseEventDurations_Click(object sender, RoutedEventArgs e)
        {
            var pew = GetPEWindow();
            pew.BusyText = "Scanning audio and updating events";
            pew.IsBusy = true;
            Task.Run(() => PackageEditorExperimentsM.SetAllWwiseEventDurations(pew.Pcc)).ContinueWithOnUIThread(prevTask =>
            {
                pew.IsBusy = false;
                MessageBox.Show("Wwiseevents updated.");
            });
        }

        private void ResetPackageTextures_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.ResetTexturesInFile(GetPEWindow().Pcc, GetPEWindow());
        }

        private void CramLevelFullOfEverything_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.CramLevelFullOfStuff(GetPEWindow().Pcc, GetPEWindow());
        }

        private void ResetVanillaPackagePart_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.ResetPackageVanillaPart(GetPEWindow().Pcc, GetPEWindow());
        }

        private void ResolveAllImports_Clicked(object sender, RoutedEventArgs e)
        {
            var pew = GetPEWindow();
            Task.Run(() => PackageEditorExperimentsM.CheckImports(pew.Pcc)).ContinueWithOnUIThread(prevTask => { pew.IsBusy = false; });
        }

        private void TintAllNormalizedAverageColor_Clicked(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.TintAllNormalizedAverageColors(GetPEWindow().Pcc);
        }

        private void BuildNativeTable_OnClick(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsS.BuildNativeTable(GetPEWindow());
        }

        private void ExtractPackageTextures_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.DumpPackageTextures(GetPEWindow().Pcc, GetPEWindow());
        }

        private void FindExternalizableTextures_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.FindExternalizableTextures(GetPEWindow());
        }

        private void ValidateNavpointChain_Clicked(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.ValidateNavpointChain(GetPEWindow().Pcc);
        }

        private void MakeLE1MakoMap_Click(object sender, RoutedEventArgs e)
        {

        }

        private void OpenHostedExportLoader_Shader_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.OpenHostedExportLoader(new ShaderExportLoader());
        }

        private void ViewTerrainMaterials_Click(object sender, RoutedEventArgs e)
        {
            if (GetPEWindow().TryGetSelectedExport(out var exp))
            {
                PackageEditorExperimentsM.ViewTerrainMaterials(exp);
            }
        }

        private void TriggerObjBinGetNames_Clicked(object sender, RoutedEventArgs e)
        {
            if (GetPEWindow().TryGetSelectedExport(out var exp))
            {
                ObjectBinary bin = ObjectBinary.From(exp);
                var names = bin.GetNames(exp.FileRef.Game);
                foreach (var n in names)
                {
                    Debug.WriteLine($"{n.Item1.Instanced} {n.Item2}");
                }
            }
        }

        private void TriggerObjBinGetUIndexes_Clicked(object sender, RoutedEventArgs e)
        {
            if (GetPEWindow().TryGetSelectedExport(out var exp))
            {
                ObjectBinary.From(exp).ForEachUIndex(exp.FileRef.Game, new UIndexDebugLogger());
            }
        }

        private readonly struct UIndexDebugLogger : IUIndexAction
        {
            public void Invoke(ref int uIndex, string propName)
            {
                Debug.WriteLine($"{uIndex} {propName}");
            }
        }

        private void PrintLoadedPackages_Clicked(object sender, RoutedEventArgs e)
        {
            MEPackageHandler.PrintOpenPackages();
        }

        private void ShiftME1AnimCutScene(object sender, RoutedEventArgs e)
        {
            var selected = GetPEWindow().TryGetSelectedExport(out var export);
            if (selected)
            {
                PackageEditorExperimentsM.ShiftME1AnimCutscene(export);
            }
        }

        private void ShiftInterpTrackMovePackageWide(object sender, RoutedEventArgs e)
        {
            var pccLoaded = GetPEWindow().Pcc != null;
            if (pccLoaded)
            {
                PackageEditorExperimentsM.ShiftInterpTrackMovesInPackage(GetPEWindow().Pcc, null);
            }
        }

        private void ShiftInterpTrackMovePackageWideNoAnchor(object sender, RoutedEventArgs e)
        {
            var pccLoaded = GetPEWindow().Pcc != null;
            if (pccLoaded)
            {
                PackageEditorExperimentsM.ShiftInterpTrackMovesInPackage(GetPEWindow().Pcc, x =>
                {
                    var prop = x.GetProperty<EnumProperty>("MoveFrame");
                    if (prop == null || prop.Value != "IMF_AnchorObject") return true;
                    return false; // IMF_AnchorObject
                });
            }
        }

        private void ShiftInterpTrackMove(object sender, RoutedEventArgs e)
        {
            var selected = GetPEWindow().TryGetSelectedExport(out var export);
            if (selected)
            {
                PackageEditorExperimentsM.ShiftInterpTrackMove(export);
            }
        }

        private void RandomizeTerrain_Click(object sender, RoutedEventArgs e)
        {
            if (GetPEWindow().Pcc == null) return;
            PackageEditorExperimentsM.RandomizeTerrain(GetPEWindow().Pcc);
        }

        private void StripLightmap_Click(object sender, RoutedEventArgs e)
        {
            if (GetPEWindow().Pcc == null) return;
            PackageEditorExperimentsM.StripLightmap(GetPEWindow());
        }

        private void ConvertExportToImport_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.ConvertExportToImport(GetPEWindow());
        }

        private void ConvertAllImportableExportsToImports_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.ConvertAllImportableExportsToImports(GetPEWindow());
        }

        private void FromPackageUScriptFromFolder_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.CompilePackageUScriptFromFolder(GetPEWindow());
        }

        #endregion

        // EXPERIMENTS: SIRCXYRTYX-----------------------------------------------------

        #region SirCxyrtyx's Experiments

        private void GenerateGhidraStructInsertionScript(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsS.GenerateGhidraStructInsertionScript(GetPEWindow());
        }

        private void CalculateProbeFuncs_OnClick(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsS.CalculateProbeNames(GetPEWindow());
        }

        private void MakeME1TextureFileList(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsS.MakeME1TextureFileList(GetPEWindow());
        }

        private void OpenMapInGame_Click(object sender, RoutedEventArgs e)
        {
            OpenMapInGame();
        }

        private void DumpAllShaders_Click(object sender, RoutedEventArgs e)
        {
            if (GetPEWindow().Pcc == null) return;
            PackageEditorExperimentsS.DumpAllShaders(GetPEWindow());
        }

        private void DumpGlobalShaders_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsS.DumpGlobalShaders(GetPEWindow());
        }

        private void ScanGameShaderRendererCompatibility_Click(object sender, RoutedEventArgs e)
        {
            GameShaderRendererScan.ScanRefShaderCache(GetPEWindow(), MEGame.LE3);
        }

        private void DumpMaterialShaders_Click(object sender, RoutedEventArgs e)
        {
            var pew = GetPEWindow();
            if (pew.TryGetSelectedExport(out ExportEntry matExport) && matExport.IsA("MaterialInterface"))
            {
                PackageEditorExperimentsS.DumpMaterialShaders(matExport);
            }
        }

        void OpenMapInGame()
        {
            const string tempMapName = "__ME3EXPDEBUGLOAD";
            var Pcc = GetPEWindow().Pcc;

            if (Pcc.Exports.All(exp => exp.ClassName != "Level"))
            {
                MessageBox.Show(GetPEWindow(), "GetPEWindow() file is not a map file!");
            }

            //only works for ME3?
            string mapName = System.IO.Path.GetFileNameWithoutExtension(Pcc.FilePath);

            string tempDir = MEDirectories.GetCookedPath(Pcc.Game);
            tempDir = Pcc.Game == MEGame.ME1 ? System.IO.Path.Combine(tempDir, "Maps") : tempDir;
            string tempFilePath = System.IO.Path.Combine(tempDir, $"{tempMapName}.{(Pcc.Game == MEGame.ME1 ? "SFM" : "pcc")}");

            Pcc.Save(tempFilePath);

            using (var tempPcc = MEPackageHandler.OpenMEPackage(tempFilePath, forceLoadFromDisk: true))
            {
                //insert PlayerStart if neccesary
                if (tempPcc.Exports.FirstOrDefault(exp => exp.ClassName == "PlayerStart") is null)
                {
                    var levelExport = tempPcc.Exports.First(exp => exp.ClassName == "Level");
                    Level level = ObjectBinary.From<Level>(levelExport);
                    float x = 0, y = 0, z = 0;
                    if (tempPcc.TryGetUExport(level.NavListStart, out ExportEntry firstNavPoint))
                    {
                        if (firstNavPoint.GetProperty<StructProperty>("Location") is StructProperty locProp)
                        {
                            (x, y, z) = CommonStructs.GetVector3(locProp);
                        }
                        else if (firstNavPoint.GetProperty<StructProperty>("location") is StructProperty locProp2)
                        {
                            (x, y, z) = CommonStructs.GetVector3(locProp2);
                        }
                    }

                    ExportEntry playerStart = new ExportEntry(tempPcc, levelExport, tempPcc.GetNextIndexedName("PlayerStart"), properties:
                    [
                        CommonStructs.Vector3Prop(x, y, z, "location")
                    ])
                    {
                        Class = tempPcc.GetEntryOrAddImport("Engine.PlayerStart", "Class")
                    };
                    tempPcc.AddExport(playerStart);
                    level.Actors.Add(playerStart.UIndex);
                    levelExport.WriteBinary(level);
                }

                tempPcc.Save();
            }

            Process.Start(MEDirectories.GetExecutablePath(Pcc.Game), $"{tempMapName} -nostartupmovies");
        }

        private void ConvertAllDialogueToSkippable_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsS.ConvertAllDialogueToSkippable(GetPEWindow());
        }

        private void CreateDynamicLighting(object sender, RoutedEventArgs e)
        {
            if (GetPEWindow().Pcc == null) return;
            PackageEditorExperimentsS.CreateDynamicLighting(GetPEWindow().Pcc);
        }

        private void ConvertToDifferentGameFormat_Click(object sender, RoutedEventArgs e)
        {
            // TODO: IMPLEMENT IN LEX
            //var pew = GetPEWindow();
            //if (pew.Pcc is MEPackage pcc)
            //{
            //    var gameString = InputComboBoxDialog.GetValue(GetPEWindow(), "Which game's format do you want to convert to?",
            //        "Game file converter",
            //        new[] { "ME1", "ME2", "ME3" }, "ME2");
            //    if (Enum.TryParse(gameString, out MEGame game))
            //    {
            //        pew.IsBusy = true;
            //        pew.BusyText = "Converting...";
            //        Task.Run(() => { pcc.ConvertTo(game); }).ContinueWithOnUIThread(prevTask =>
            //        {
            //            pew.IsBusy = false;
            //            pew.SaveFileAs();
            //            pew.Close();
            //        });
            //    }
            //}
            //else
            //{
            //    MessageBox.Show(GetPEWindow(), "Can only convert Mass Effect files!");
            //}
        }

        private void ReSerializeExport_Click(object sender, RoutedEventArgs e)
        {
            if (GetPEWindow().TryGetSelectedExport(out ExportEntry export))
            {
                PackageEditorExperimentsS.ReserializeExport(export);
            }
        }

        private void RunPropertyCollectionTest(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsS.RunPropertyCollectionTest(GetPEWindow());
        }

        private void UDKifyTest(object sender, RoutedEventArgs e)
        {
            if (GetPEWindow().Pcc != null)
            {
                PackageEditorExperimentsS.UDKifyTest(GetPEWindow());
            }
        }

        private void CondenseAllArchetypes(object sender, RoutedEventArgs e)
        {
            var pew = GetPEWindow();
            if (pew.Pcc != null && pew.Pcc.Exports.FirstOrDefault(exp => exp.ClassName == "Level") is ExportEntry level)
            {
                pew.IsBusy = true;
                pew.BusyText = "Condensing Archetypes";
                Task.Run(() =>
                {
                    foreach (ExportEntry export in level.GetAllDescendants().OfType<ExportEntry>())
                    {
                        export.CondenseArchetypes(false);
                    }

                    pew.IsBusy = false;
                });
            }
        }

        private void DumptTaggedWwiseStreams_OnClick(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsS.DumpSound(GetPEWindow());
        }

        private void ScanStuff_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsS.ScanStuff(GetPEWindow());
        }

        private void ReSerializeAllProperties_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsS.ReSerializeAllProperties(GetPEWindow());
        }

        private void CompileCompressionStats_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsS.CompileCompressionStats(GetPEWindow());
        }

        private void ReSerializeAllObjectBinary_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsS.ReSerializeAllObjectBinary(GetPEWindow());
        }

        private void ReSerializeAllObjectBinaryInFile_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsS.ReSerializeAllObjectBinaryInFile(GetPEWindow());
        }

        private void ConvertFileToME3(object sender, RoutedEventArgs e)
        {
            // TODO: IMPLEMENT IN LEX

            // This should be moved into a specific experiments class
            /*
            var pew = GetPEWindow();
            pew.BusyText = "Converting files";
            pew.IsBusy = true;
            string tfc = PromptDialog.Prompt(GetPEWindow(), "Enter Name of Target Textures File Cache (tfc) without extension",
                "Level Conversion Tool", "Textures_DLC_MOD_", false, PromptDialog.InputType.Text);

            if (pew.Pcc == null || tfc == null || tfc == "Textures_DLC_MOD_")
                return;
            tfc = Path.Combine(Path.GetDirectoryName(pew.Pcc.FilePath), $"{tfc}.tfc");

            if (pew.Pcc is MEPackage tgt && pew.Pcc.Game != MEGame.ME3)
            {
                Task.Run(() => tgt.ConvertTo(MEGame.ME3, tfc, true)).ContinueWithOnUIThread(prevTask =>
                {
                    pew.IsBusy = false;
                });
            }*/
        }

        private void RecompileAll_OnClick(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsS.RecompileAll(GetPEWindow());
        }

        private void FindOpCode_OnClick(object sender, RoutedEventArgs e)
        {
            var pew = GetPEWindow();
            if (pew.Pcc != null)
            {
                if (!short.TryParse(PromptDialog.Prompt(GetPEWindow(), "enter opcode"), out short opCode))
                {
                    return;
                }

                var exportsWithOpcode = new List<EntryStringPair>();
                foreach (ExportEntry export in pew.Pcc.Exports.Where(exp => exp.ClassName == "Function"))
                {
                    if (pew.Pcc.Game is MEGame.ME3)
                    {
                        (List<Token> tokens, _) = Bytecode.ParseBytecode(export.GetBinaryData<UFunction>().ScriptBytes, export);
                        if (tokens.Find(tok => tok.op == opCode) is Token token)
                        {
                            exportsWithOpcode.Add(new EntryStringPair(export, token.posStr));
                        }
                    }
                    else
                    {
                        var func = LegendaryExplorerCore.ME1.Unreal.UnhoodBytecode.UE3FunctionReader.ReadFunction(export);
                        func.Decompile(new LegendaryExplorerCore.ME1.Unreal.UnhoodBytecode.TextBuilder(), false, true);
                        if (func.Statements.statements.Count > 0
                            && func.Statements.statements[0].Reader.ReadTokens.Find(tok => (short)tok.OpCode == opCode) is { })
                        {
                            exportsWithOpcode.Add(new EntryStringPair(export, ""));
                        }
                    }
                }

                var dlg = new ListDialog(exportsWithOpcode, $"functions with opcode 0x{opCode:X}", "", GetPEWindow())
                {
                    DoubleClickEntryHandler = pew.GetEntryDoubleClickAction()
                };
                dlg.Show();
            }
        }

        private void DumpShaderTypes_OnClick(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsS.DumpShaderTypes(GetPEWindow());
        }

        private void ScanHeaders_OnCLick(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsS.ScanPackageHeader(GetPEWindow());
        }

        private void PortShadowMaps_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsS.PortShadowMaps(GetPEWindow());
        }
        private void CompileLooseClassFolder_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsS.CompileLooseClassFolder(GetPEWindow());
        }
        private void DumpClassSource_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsS.DumpClassSource(GetPEWindow());
        }
        private void RegenCachedPhysBrushData_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsS.RegenCachedPhysBrushData(GetPEWindow());
        }
        private void JSONSerialize_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsS.JSONSerialize(GetPEWindow());
        }
        private void CompileT3Ds_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsS.CompileT3Ds(GetPEWindow());
        }

        #endregion

        // EXPERIMENTS: KINKOJIRO ------------------------------------------------------------

        #region Kinkojiro's Experiments

        public void AutoEnumerateClassNetIndex(object sender, RoutedEventArgs e)
        {
            int baseindex = 0;
            var Pcc = GetPEWindow().Pcc;
            if (GetPEWindow().TryGetSelectedExport(out var classexp) && classexp.IsClass)
            {
                baseindex = classexp.NetIndex;
                var classbin = classexp.GetBinaryData<UClass>();
                ExportEntry defaultxp = classexp.FileRef.GetUExport(classbin.Defaults);
                defaultxp.NetIndex = baseindex + 1;
                EnumerateChildNetIndexes(classbin.Children);
            }

            void EnumerateChildNetIndexes(int child)
            {
                if (child > 0 && child <= Pcc.ExportCount)
                {
                    var childexp = Pcc.GetUExport(child);
                    baseindex--;
                    childexp.NetIndex = baseindex;
                    var childbin = ObjectBinary.From(childexp);
                    if (childbin is UFunction funcbin)
                    {
                        EnumerateChildNetIndexes(funcbin.Children);
                        EnumerateChildNetIndexes(funcbin.Next);
                    }
                    else if (childbin is UState statebin)
                    {
                        EnumerateChildNetIndexes(statebin.Children);
                        EnumerateChildNetIndexes(statebin.Next);
                    }
                    else if (childbin is UProperty propbin)
                    {
                        if (childbin is UArrayProperty arraybin)
                        {
                            EnumerateChildNetIndexes(arraybin.ElementType);
                        }

                        EnumerateChildNetIndexes(propbin.Next);
                    }
                }

                return;
            }
        }

        private void CopyPackageName(object sender, RoutedEventArgs e)
        {
            Clipboard.SetText(Path.GetFileNameWithoutExtension(GetPEWindow().Pcc?.FilePath));
        }

        private void SaveAsNewPackage(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsK.SaveAsNewPackage(GetPEWindow());
        }

        private void RunTrashCompactor(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsK.TrashCompactor(GetPEWindow(), GetPEWindow().Pcc);
        }

        private void NewSeekFreeFile(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsK.NewSeekFreeFile(GetPEWindow());
        }

        private void AddAssetsToReferencer(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsK.AddAllAssetsToReferencer(GetPEWindow());
        }

        private void ClassUpgrade(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsK.ChangeClassesGlobally(GetPEWindow());
        }

        private void BlowMeUp(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsK.ShaderDestroyer(GetPEWindow());
        }

        private void AddGrpsToInterpData(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsK.AddNewInterpGroups(GetPEWindow());
        }

        private void AddPreloadsToInterpData(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsK.CompileAudioPreloads(GetPEWindow());
        }

        private void ParseMapNamesToObjects(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsK.ParseMapNames(GetPEWindow());
        }
        private void ShiftInterpTrackMovePackageWideScene(object sender, RoutedEventArgs e)
        {
            var pccLoaded = GetPEWindow().Pcc != null;
            if (pccLoaded)
            {
                PackageEditorExperimentsK.ShiftInterpTrackMovesInPackageWithRotation(GetPEWindow().Pcc, x =>
                {
                    var prop = x.GetProperty<EnumProperty>("MoveFrame");
                    if (prop == null || prop.Value != "IMF_AnchorObject") return true;
                    return false; // IMF_AnchorObject
                });
            }
        }
        private void MakeInterpTrackMovesIntoAnchors(object sender, RoutedEventArgs e)
        {
            var pccLoaded = GetPEWindow().Pcc != null;
            if (pccLoaded)
            {
                PackageEditorExperimentsK.MakeInterpTrackMovesStageRelative(GetPEWindow().Pcc, x =>
                {
                    var prop = x.GetProperty<EnumProperty>("MoveFrame");
                    if (prop == null || prop.Value != "IMF_AnchorObject") return true;
                    return false; // IMF_AnchorObject
                });
            }
        }

        private void RenameFXA(object sender, RoutedEventArgs e)
        {
            var pccLoaded = GetPEWindow().Pcc != null;
            if (pccLoaded && GetPEWindow().SelectedItem.Entry is ExportEntry fxa && fxa.ClassName == "FaceFXAnimSet")
            {
                var fxas = new List<ExportEntry>();
                fxas.Add(fxa);
                string oldFxaName = "";
                if (fxa.ObjectNameString[^2..].ToLower() is "_m" or "_f")
                {
                    oldFxaName = fxa.ObjectNameString.Remove(fxa.ObjectNameString.Length - 2);
                }
                else
                {
                    // Most likely a NonSpkr, in which case we'll use the full name
                    if (fxa.ObjectNameString.EndsWith("_nonspkr", StringComparison.OrdinalIgnoreCase))
                    {
                        oldFxaName = fxa.ObjectNameString;
                    }
                }
                string newFXAName = PromptDialog.Prompt(null, "New conversation name:", "New name", oldFxaName);
                PackageEditorExperimentsO.RenameFXAs(GetPEWindow().Pcc,fxas, oldFxaName, newFXAName);
            }

        }
        private void ReplaceAllTlkRefs(object sender, RoutedEventArgs e)
        {
            var pccLoaded = GetPEWindow().Pcc != null;
            if (pccLoaded)
            {
                PackageEditorExperimentsK.ReplaceTLKRefs(GetPEWindow(),GetPEWindow().Pcc);
            }
        }

        private void ImportWwiseBankRefs_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsK.ImportBankRefsAndNewStreams(GetPEWindow());
        }

        #endregion

        // EXPERIMENTS: HENBAGLE ------------------------------------------------------------
        #region HenBagle's Experiments

        private void BuildME1SuperTLK_Clicked(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsH.BuildME1SuperTLKFile(GetPEWindow());
        }

        private void AssociateAllExtensions_Clicked(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsH.AssociateAllExtensions();
        }

        private void GenerateAudioFileInfo_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsH.CreateAudioSizeInfo(GetPEWindow(), MEGame.LE3);
        }

        private void GenerateWwiseId_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsH.GenerateWwiseId(GetPEWindow());
        }

        private void CreateTestTLKWithStringIDs_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsH.CreateTestTLKWithStringIDs(GetPEWindow());
        }

        private void UpdateLocalFunctions_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsH.UpdateLocalFunctions(GetPEWindow());
        }

        private void DumpTOC_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsH.DumpTOC();
        }

        private void ExportBioMorphFace_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsH.ExportMorphFace(GetPEWindow());
        }

        private void ReplaceAllWems_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsH.ReplaceAllWems(GetPEWindow());
        }
        
        private void DumpWwiseBanks_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsH.DumpAllWwiseBanks(GetPEWindow());
        }

        #endregion

        // EXPERIMENTS: DropTheSquid
        #region DropTheSquid's Experiments

        private void BulkImportTextures_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.BulkImportTextures(GetPEWindow());
        }

        private void GreenToAlpha_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.GreenToAlpha(GetPEWindow());
        }
        private void FixMorphTargets_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.FixMorphTargets(GetPEWindow());
        }

        private void GenerateM3to_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.GenerateM3to(GetPEWindow());
        }
        private void LazyDiffImport_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.LazyDiffImport(GetPEWindow());
        }

        private void LazyNormImport_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.LazyNormImport(GetPEWindow());
        }
        private void FixLE2LockerBug_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.FixLE2LockerBug(GetPEWindow());
        }
        private void TexturesToTfc_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.TexturesToTfc(GetPEWindow());
        }
        private void SelectedTextureToTfc_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.SelectedTextureToTfc(GetPEWindow());
        }
        private void TexturesToPackageStored_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.TexturesToPackageStored(GetPEWindow());
        }

        private void MakeLODs_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.MakeLODs(GetPEWindow());
        }

        private void RemoveLODs_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.RemoveLODs(GetPEWindow());
        }

        private void ImportAnimSet_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.ImportAnimSet(GetPEWindow());
        }

        // AMM specific things:
        private void MakeCustomMorphTargetSet_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.MakeCustomMorphTargetSet(GetPEWindow());
        }
        private void GetMeshMaterials_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.GetMeshMaterials(GetPEWindow());
        }

        // export mesh
        private void ExportGltf_Click(object sender, RoutedEventArgs args)
        {
            PackageEditorExperimentsSquid.ExportMeshToGltf(GetPEWindow());
        }

        private void ExportGltf_Textures_Click(object sender, RoutedEventArgs args)
        {
            PackageEditorExperimentsSquid.ExportMeshToGltf(GetPEWindow(), GLTF.MaterialExportLevel.Basic);
        }
        private void ExportSelectedToPsx_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.ExportSelectedToPsx(GetPEWindow());
        }

        private void ExportSelectedMaterial_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.ExportTexturesFromMaterial(GetPEWindow());
        }

        private void ExportRonToPsx_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.RonFileToPskx(GetPEWindow());
        }

        private void ImportPskOverMesh_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.ImportPskOverMesh(GetPEWindow());
        }

        // import a mesh like object
        private void ImportPskAsNewMesh_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.ImportPskAsNewMesh(GetPEWindow());
        }
        private void ImportGltf_Click(object sender, RoutedEventArgs args)
        {
            PackageEditorExperimentsSquid.ImportGltf(GetPEWindow());
        }

        private void MakeHeterochromia_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.MakeHeterochromiaMesh(GetPEWindow());
        }

        private void ImportRonToBmf_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.ImportRonToBmf(GetPEWindow());
        }

        private void UpdateRonFromPskAndPsa_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.UpdateRonFromPskAndPsa(GetPEWindow());
        }

        private void MorphFaceToMesh_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.BioMorphFaceToUniqueSkeletalMesh(GetPEWindow());
        }

        private void AddNewMorphTargetFromPskAndPsa_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.ImportPskAndPsaAsMorphTarget(GetPEWindow());
        }

        private void ImportPskAndPsaToBmf_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.ReplaceBMFDataFromPskAndPsa(GetPEWindow());
        }

        private void ExportBmfToRon_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.ExportBmfToRon(GetPEWindow());
        }

        private void SmoothMeshSeams_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.SmoothMeshSeams(GetPEWindow());
        }

        private void CalculateNormalBlue_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.CalculateNormalMapBlueChannel(GetPEWindow());
        }

        private void InvertGreenChannel_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.InvertGreenChannel(GetPEWindow());
        }

        private void MakeTransparent_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.MakeTransparent(GetPEWindow());
        }

        private void RemoveTranparency_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.RemoveTransparency(GetPEWindow());
        }

        private void FixMisalignedSkeleton_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsSquid.FixMisallignedSkeleton(GetPEWindow());
        }

        #endregion

        // EXPERIMENTS: OTHER PEOPLE ------------------------------------------------------------
        #region Other people's experiments
        private void ExportLevelToT3D_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.DumpPackageToT3D(GetPEWindow().Pcc);
        }

        private void AddPresetDirectorGroup_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.AddPresetGroup("Director", GetPEWindow());
        }

        private void AddPresetCameraGroup_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.AddPresetGroup("Camera", GetPEWindow());
        }

        private void AddPresetActorGroup_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.AddPresetGroup("Actor", GetPEWindow());
        }

        private void AddPresetGestureTrack_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.AddPresetTrack("Gesture", GetPEWindow());
        }

        private void AddPresetGestureTrack2_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.AddPresetTrack("Gesture2", GetPEWindow());
        }

        private void BatchPatchMaterialsParameters_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.BatchPatchMaterialsParameters(GetPEWindow());
        }

        private void BatchSetBoolPropVal_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.BatchSetBoolPropVal(GetPEWindow());
        }

        private void Baldinator_Click(object sender, RoutedEventArgs a)
        {
            PackageEditorExperimentsO.Baldinator(GetPEWindow());
        }

        private void Rollinator_Click(object sender, RoutedEventArgs a)
        {
            PackageEditorExperimentsO.Rollinator(GetPEWindow());
        }

        private void CopyProperty_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.CopyProperty(GetPEWindow());
        }

        private void CopyMatToBMOorMIC_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.CopyMatToBMOorMIC(GetPEWindow());
        }

        private void SMRefRemover_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.SMRefRemover(GetPEWindow());
        }

        private void CleanConvoDonor_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.CleanConvoDonor(GetPEWindow());
        }

        private void CleanSequence_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.CleanSequenceExperiment(GetPEWindow());
        }

        private void CleanSequenceInterpDatas_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.CleanSequenceInterpDatasExperiment(GetPEWindow());
        }

        private void ChangeConvoIDandConvNodeIDs_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.ChangeConvoIDandConvNodeIDsExperiment(GetPEWindow());
        }

        private void RenameConversation_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.RenameConversationExperiment(GetPEWindow());
        }

        private void RenameAudio_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.RenameAudioExperiment(GetPEWindow());
        }

        private void UpdateAmbPerfClass_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.UpdateAmbPerfClassExperiment(GetPEWindow());
        }

        private void BatchUpdateAmbPerfClass_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.BatchUpdateAmbPerfClassExperiment(GetPEWindow());
        }

        private void Replace1DLightMapColors_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.Replace1DLightMapColors(GetPEWindow());
        } 

        private void Replace1DLightMapColorsOfExports_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.Replace1DLightMapColorsOfExports(GetPEWindow());
        } 

        private void BatchReplace1DLightMapColors_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.BatchReplace1DLightMapColors(GetPEWindow());
        }

        private void MakeExportsForced_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.MakeExportsForced(GetPEWindow());
        }

        private void MakeExportsNonForced_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.MakeExportsNonForced(GetPEWindow());
        }

        private void CollectSMCsintoSMCA_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.CollectSMCsintoSMCA(GetPEWindow());
        }

        private void AddPrefabToLevel_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.AddPrefabToLevel(GetPEWindow());
        }

        private void AddStreamingKismet_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.AddStreamingKismetExperiment(GetPEWindow());
        }

        private void StreamFile_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.StreamFileExperiment(GetPEWindow());
        }
        private void CreateConvo_Click(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsO.CreateConversationExperiment(GetPEWindow());
        }
        #endregion

        // EXPERIMENTS: CHONKY DB---------------------------------------------------------
        #region Object Database
        // This is for cross-game porting
        private void ChonkyDB_BuildLE1GameDB(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.BuildAllObjectsGameDB(MEGame.LE1, GetPEWindow());
        }

        private void ChonkyDB_BuildME1GameDB(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.BuildAllObjectsGameDB(MEGame.ME1, GetPEWindow());
        }

        private void ChonkyDB_BuildLE2GameDB(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.BuildAllObjectsGameDB(MEGame.LE2, GetPEWindow());
        }

        private void ChonkyDB_BuildME2GameDB(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.BuildAllObjectsGameDB(MEGame.ME2, GetPEWindow());
        }

        private void ChonkyDB_BuildLE3GameDB(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.BuildAllObjectsGameDB(MEGame.LE3, GetPEWindow());
        }

        private void ChonkyDB_BuildME3GameDB(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.BuildAllObjectsGameDB(MEGame.ME3, GetPEWindow());
        }

        private void ChonkyDB_BuildMLMPGameDB(object sender, RoutedEventArgs e)
        {
            PackageEditorExperimentsM.BuildAllObjectsGameDB(MEGame.LMP, GetPEWindow());
        }

        #endregion

        // PLEASE MOVE YOUR EXPERIMENT HANDLER INTO YOUR SECTION ABOVE
    }
}
