using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using LegendaryExplorer.SharedUI;
using LegendaryExplorer.SharedUI.Bases;
using LegendaryExplorer.UnrealExtensions;
using Microsoft.WindowsAPICodePack.Dialogs;
using LegendaryExplorer.Misc;
using LegendaryExplorerCore.Misc;
using LegendaryExplorerCore.Packages;

namespace LegendaryExplorer.Dialogs
{
    /// <summary>
    /// Interaction logic for SoundReplaceOptionsDialog.xaml
    /// </summary>
    public partial class SoundReplaceOptionsDialog : NotifyPropertyChangedWindowBase
    {
        public ObservableCollectionExtended<int> SampleRates { get; } = new();
        private static readonly int[] AcceptedSampleRates = { 24000, 32000, 44100 }; //may add more later

        public ObservableCollectionExtended<MEGame> SupportedGames { get; } = new()
        {
            MEGame.ME3, MEGame.LE2, MEGame.LE3
        };

        private bool _showUpdateEventsCheckbox;

        public bool ShowUpdateEventsCheckbox
        {
            get => _showUpdateEventsCheckbox;
            set => SetProperty(ref _showUpdateEventsCheckbox, value);
        }

        private bool _showDestAFCFile;

        public bool ShowDestAFCFile
        {
            get => _showDestAFCFile;
            set => SetProperty(ref _showDestAFCFile, value);
        }

        private MEGame _selectedGame;

        public MEGame SelectedGame
        {
            get => _selectedGame;
            set
            {
                if (SupportedGames.Contains(value))
                {
                    SetProperty(ref _selectedGame, value);
                }
            }
        }

        public WwiseConversionSettingsPackage ChosenSettings;

        public SoundReplaceOptionsDialog(bool showUpdateEvents = true, MEGame game = MEGame.LE3, string destAFCFile = null)
        {
            DataContext = this;
            SampleRates.AddRange(AcceptedSampleRates);
            LoadCommands();
            InitializeComponent();
            ShowUpdateEventsCheckbox = showUpdateEvents;
            SelectedGame = game;
            SampleRate_Combobox.SelectedIndex = 0;
            AfcFileDest_TextBox.Text = destAFCFile;
            ShowDestAFCFile = !string.IsNullOrWhiteSpace(destAFCFile);
        }

        public SoundReplaceOptionsDialog(Window w, bool showUpdateEvents = true, MEGame game = MEGame.LE3, string destAFCFile = null) : this(showUpdateEvents, game, destAFCFile)
        {
            Owner = w;
            Game_Combobox.IsEnabled = false;
        }

        internal static async Task ConvertFolderAsync(WPFBase owner, MEGame game = MEGame.LE3)
        {
            using var folder = new CommonOpenFileDialog("Select a folder of audio files") { IsFolderPicker = true };
            if (folder.ShowDialog(owner) != CommonFileDialogResult.Ok) return;

            var dialog = new SoundReplaceOptionsDialog(showUpdateEvents: false, game: game)
            {
                Owner = owner,
                Title = "Convert audio folder"
            };
            if (dialog.ShowDialog() != true) return;
            var settings = dialog.ChosenSettings;
            if (!WwiseCliHandler.TryGetEncoderPath(settings.TargetGame, out var cliPath)) return;

            owner.SetBusy("Converting audio files");
            try
            {
                string output = await AudioImport.ConvertFolderAsync(settings.TargetGame, folder.FileName,
                    settings.TargetSamplerate, cliPath);
                MessageBox.Show(owner, $"Converted files are in\n{output}", dialog.Title);
            }
            catch (Exception ex)
            {
                MessageBox.Show(owner, ex.Message, "Wwise conversion failed", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                owner.EndBusy();
            }
        }

        public ICommand ConvertAudioCommand { get; private set; }

        void LoadCommands()
        {
            ConvertAudioCommand = new GenericCommand(ReturnSettings, CanReturnSettings);
        }

        private void ReturnSettings()
        {
            ChosenSettings = new WwiseConversionSettingsPackage
            {
                TargetSamplerate = (int)SampleRate_Combobox.SelectedItem,
                UpdateReferencedEvents = ShowUpdateEventsCheckbox && UpdateEvents_CheckBox.IsChecked.GetValueOrDefault(false),
                TargetGame = SelectedGame,
                DestinationAFCFile = Path.GetFileNameWithoutExtension(AfcFileDest_TextBox.Text) // Just remove it so we don't have to deal with it
            };
            DialogResult = true;
            Close();
        }

        private bool CanReturnSettings() => SampleRate_Combobox.SelectedIndex >= 0 && (!ShowDestAFCFile || !string.IsNullOrWhiteSpace(AfcFileDest_TextBox.Text));

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }
    }
    public class WwiseConversionSettingsPackage
    {
        public int TargetSamplerate = 0;
        public bool UpdateReferencedEvents = true;
        public MEGame TargetGame = MEGame.LE3;
        public string DestinationAFCFile; // No default to ensure it must be set.
    }
}
