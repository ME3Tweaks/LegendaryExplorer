using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using LegendaryExplorer.UnrealExtensions;
using LegendaryExplorerCore.Sound.Wwise;
using Microsoft.Win32;

namespace LegendaryExplorer.Tools.WwiseEditor;

public sealed record WwiseTemplateSoundOption(uint Id, string Display);

public partial class WwiseAddDialogueLineDialog : Window
{
    public int TlkStringRef => int.TryParse(TlkIdBox.Text?.Trim(), out int id) ? id : 0;
    public string SpeakerTag => string.IsNullOrWhiteSpace(SpeakerTagBox.Text) ? "npc" : SpeakerTagBox.Text.Trim().Replace(' ', '_');
    public bool IsShepardLine => ShepardRadio.IsChecked == true;
    public string MaleFilePath => MaleFileBox.Text;
    public string FemaleFilePath => FemaleFileBox.Text;
    public uint TemplateSoundId => TemplateSoundBox.SelectedValue is uint id ? id : 0;
    public uint OverrideBusId => BusComboBox.SelectedValue is uint id ? id : 0;
    public float VolumeDb => float.TryParse(VolumeDbBox.Text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : 0f;
    public bool UseExternalAfc => ((ComboBoxItem)StorageModeBox.SelectedItem)?.Tag as string == "AfcStream";
    public int SampleRate => int.TryParse(((ComboBoxItem)SampleRateBox.SelectedItem)?.Tag as string, out int sr) ? sr : 24000;
    public string AfcName => AfcNameBox.Text?.Trim();
    public bool CreateUeExports => CreateUeExportsCheckBox.IsChecked == true;

    public WwiseAddDialogueLineDialog(
        string defaultAfcName,
        IReadOnlyList<WwiseTemplateSoundOption> templateSounds,
        IReadOnlyList<WwiseBusOption> busOptions)
    {
        InitializeComponent();
        MalePreview.Starting += FemalePreview.Stop;
        FemalePreview.Starting += MalePreview.Stop;
        Closed += (_, _) =>
        {
            MalePreview.Clear();
            FemalePreview.Clear();
        };

        AfcNameBox.Text = string.IsNullOrWhiteSpace(defaultAfcName) ? "CustomDialogue_Int" : defaultAfcName;

        var templates = new List<WwiseTemplateSoundOption> { new(0, "(None — create a fresh Sound with selected Output Bus)") };
        if (templateSounds != null) templates.AddRange(templateSounds);
        TemplateSoundBox.ItemsSource = templates;
        TemplateSoundBox.SelectedIndex = templates.Count > 1 ? 1 : 0;

        var buses = new List<WwiseBusOption> { new(0, "(Keep template / Inherit parent bus)") };
        if (busOptions != null) buses.AddRange(busOptions);
        BusComboBox.ItemsSource = buses;
        BusComboBox.SelectedIndex = 0;

        UpdateEventPreview();
    }

    private void SpeakerMode_Changed(object sender, RoutedEventArgs e)
    {
        if (FemaleFilePanel == null || MaleFileLabel == null) return;
        bool shep = IsShepardLine;
        if (!shep) FemalePreview.Stop();
        FemaleFilePanel.Visibility = shep ? Visibility.Visible : Visibility.Collapsed;
        MaleFileLabel.Text = shep ? "Male Shepard audio or WEM file" : "Dialogue audio or WEM file";
        if (shep && SpeakerTagBox.Text.Equals("npc", StringComparison.OrdinalIgnoreCase))
            SpeakerTagBox.Text = "player";
        else if (!shep && SpeakerTagBox.Text.Equals("player", StringComparison.OrdinalIgnoreCase))
            SpeakerTagBox.Text = "npc";
    }

    private async void BrowseMale_Click(object sender, RoutedEventArgs e)
    {
        var path = PickAudioFile("Select Male / Dialogue audio or WEM");
        if (path == null) return;
        MaleFileBox.Text = path;
        await MalePreview.LoadAsync(path);
    }

    private async void BrowseFemale_Click(object sender, RoutedEventArgs e)
    {
        var path = PickAudioFile("Select Female Shepard audio or WEM");
        if (path == null) return;
        FemaleFileBox.Text = path;
        await FemalePreview.LoadAsync(path);
    }

    private string PickAudioFile(string title)
    {
        var dlg = new OpenFileDialog
        {
            Title = title,
            Filter = AudioImport.WwiseFilter
        };
        return dlg.ShowDialog(this) == true ? dlg.FileName : null;
    }

    private void TemplateSoundBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Keep bus override optional regardless of template choice
    }

    private void StorageMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (AfcPanel == null) return;
        AfcPanel.Visibility = UseExternalAfc ? Visibility.Visible : Visibility.Collapsed;
    }

    private void TlkIdBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateEventPreview();

    private void UpdateEventPreview()
    {
        if (EventPreviewText == null) return;
        int tlk = TlkStringRef;
        if (tlk <= 0)
        {
            EventPreviewText.Text = "Enter a positive TLK StringRef (e.g. 12345678) to preview both event IDs.";
            return;
        }
        string mEv = $"VO_{tlk}_m_Play";
        string fEv = $"VO_{tlk}_f_Play";
        EventPreviewText.Text = $"Events: {mEv} (0x{WwiseHelper.GetId(mEv):X8})  ·  {fEv} (0x{WwiseHelper.GetId(fEv):X8})";
    }

    private void AddLine_Click(object sender, RoutedEventArgs e)
    {
        if (TlkStringRef <= 0)
        {
            MessageBox.Show(this, "Enter a valid positive integer TLK StringRef ID.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (string.IsNullOrWhiteSpace(MaleFilePath) || !File.Exists(MaleFilePath))
        {
            MessageBox.Show(this, "Select an existing audio or WEM file for the dialogue line.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (IsShepardLine && (string.IsNullOrWhiteSpace(FemaleFilePath) || !File.Exists(FemaleFilePath)))
        {
            MessageBox.Show(this, "Select an existing audio or WEM file for the Female Shepard line.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (UseExternalAfc && string.IsNullOrWhiteSpace(AfcName))
        {
            MessageBox.Show(this, "Enter a destination AFC filename.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!float.TryParse(VolumeDbBox.Text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out _))
        {
            MessageBox.Show(this, "Volume offset must be a valid number in dB.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        DialogResult = true;
    }
}
