using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using LegendaryExplorer.UnrealExtensions;
using LegendaryExplorerCore.Sound.Wwise;
using Microsoft.Win32;

namespace LegendaryExplorer.Tools.WwiseEditor;

public enum WwiseImportStorageMode
{
    Embedded,
    AfcStream,
    PccStream
}

public sealed record WwiseBusOption(uint Id, string Display);

public partial class WwiseQuickImportDialog : Window
{
    private readonly bool createEventMode;
    private bool stopEventNameManuallyEdited;
    private bool updatingStopEventName;

    public string SelectedFilePath => FilePathBox.Text;
    public WwiseImportStorageMode StorageMode => ((ComboBoxItem)StorageModeBox.SelectedItem)?.Tag as string switch
    {
        "AfcStream" => WwiseImportStorageMode.AfcStream,
        "PccStream" => WwiseImportStorageMode.PccStream,
        _ => WwiseImportStorageMode.Embedded
    };
    public int? PrefetchBytes => StorageMode != WwiseImportStorageMode.Embedded && PrefetchBox.IsChecked == true
        ? int.TryParse(PrefetchBytesBox.Text, out int value) ? value : 0
        : null;

    public int SampleRate => int.TryParse(((ComboBoxItem)SampleRateBox.SelectedItem)?.Tag as string, out int sr) ? sr : 48000;
    public string AfcName => AfcNameBox.Text?.Trim();
    public string EventName => EventNameBox.Text?.Trim();
    public bool CreateStopEvent => CreateStopEventCheckBox.IsChecked == true;
    public string StopEventName => StopEventNameBox.Text?.Trim();
    public float VolumeDb => float.TryParse(VolumeDbBox.Text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : 0f;
    public bool LoopIndefinitely => LoopCheckBox.IsChecked == true;
    public uint SelectedBusId => BusComboBox.SelectedValue is uint id ? id : 0;
    public bool CreateUeEventExport => CreateUeEventCheckBox.IsChecked == true;

    public WwiseQuickImportDialog(
        string defaultBankName,
        IReadOnlyList<WwiseBusOption> busOptions,
        bool createEventMode = true,
        WwiseImportStorageMode initialStorage = WwiseImportStorageMode.Embedded,
        string dialogTitle = null, bool standalone = false, int? replacePrefix = null, bool replaceStream = false)
    {
        this.createEventMode = createEventMode;
        InitializeComponent();
        Closed += (_, _) => Preview.Clear();

        if (!string.IsNullOrEmpty(dialogTitle))
            Title = dialogTitle;

        if (!createEventMode)
        {
            SubtitleText.Text = "Audio is encoded to LE2/LE3 Vorbis. WEM files are imported as-is.";
            EventSection.Visibility = Visibility.Collapsed;
        }

        AfcNameBox.Text = string.IsNullOrWhiteSpace(defaultBankName) ? "CustomAudio" : defaultBankName;

        var buses = new List<WwiseBusOption> { new(0, "(None / Inherit Master Audio Bus)") };
        if (busOptions != null) buses.AddRange(busOptions);
        BusComboBox.ItemsSource = buses;
        BusComboBox.SelectedIndex = 0;

        foreach (ComboBoxItem item in StorageModeBox.Items)
        {
            string tag = item.Tag as string;
            if ((initialStorage == WwiseImportStorageMode.Embedded && tag == "Embedded") ||
                (initialStorage == WwiseImportStorageMode.AfcStream && tag == "AfcStream") ||
                (initialStorage == WwiseImportStorageMode.PccStream && tag == "PccStream"))
            {
                StorageModeBox.SelectedItem = item;
                break;
            }
        }
        if (standalone)
            PrefetchHint.Text = "Prefetch also creates a Sound in this bank. Apply to write both parts.";
        if (replaceStream)
        {
            ImportLabel.Text = "Replace";
            ((ComboBoxItem)StorageModeBox.Items[0]).IsEnabled = false;
            PrefetchBox.IsEnabled = false;
            PrefetchBox.IsChecked = replacePrefix.HasValue;
            if (replacePrefix.HasValue)
            {
                PrefetchBytesBox.Text = replacePrefix.Value.ToString(CultureInfo.InvariantCulture);
                PrefetchHint.Text = "Apply updates the full stream and all references to this prefetch.";
            }
            else PrefetchPanel.IsEnabled = false;
        }
        UpdateAfcVisibility();
        UpdateHashPreview();
    }

    internal static WwiseQuickImportDialog ForEmbeddedReplacement(string id)
    {
        var dialog = new WwiseQuickImportDialog(null, null, createEventMode: false,
            dialogTitle: $"Replace Embedded WEM {id}");
        dialog.EncodingPanel.Visibility = Visibility.Collapsed;
        dialog.SubtitleText.Text = "Source audio will be encoded at the original sample rate. WEM files are imported as-is.";
        dialog.ImportLabel.Text = "Replace";
        return dialog;
    }

    private async void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select audio or WEM file",
            Filter = AudioImport.WwiseFilter
        };
        if (dlg.ShowDialog(this) != true) return;

        FilePathBox.Text = dlg.FileName;
        SampleRateBox.IsEnabled = !AudioImport.IsWem(dlg.FileName);

        if (createEventMode && string.IsNullOrWhiteSpace(EventNameBox.Text))
        {
            string baseName = Path.GetFileNameWithoutExtension(dlg.FileName).Replace(' ', '_').Replace('.', '_');
            EventNameBox.Text = baseName.StartsWith("Play_", StringComparison.OrdinalIgnoreCase) ? baseName : $"Play_{baseName}";
        }
        await Preview.LoadAsync(dlg.FileName);
    }

    private void StorageModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateAfcVisibility();

    private void UpdateAfcVisibility()
    {
        if (AfcPanel == null) return;
        PrefetchPanel.Visibility = PrefetchPanel.IsEnabled && StorageMode != WwiseImportStorageMode.Embedded
            ? Visibility.Visible : Visibility.Collapsed;
        AfcPanel.Visibility = StorageMode == WwiseImportStorageMode.AfcStream ? Visibility.Visible : Visibility.Collapsed;
    }

    private void EventNameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!stopEventNameManuallyEdited && StopEventNameBox != null)
        {
            updatingStopEventName = true;
            StopEventNameBox.Text = DeriveStopEventName(EventNameBox.Text?.Trim());
            updatingStopEventName = false;
        }
        UpdateHashPreview();
    }

    private void CreateStopEvent_Changed(object sender, RoutedEventArgs e)
    {
        if (StopEventPanel == null) return;
        StopEventPanel.Visibility = CreateStopEvent ? Visibility.Visible : Visibility.Collapsed;
        if (CreateStopEvent && string.IsNullOrWhiteSpace(StopEventNameBox.Text))
        {
            updatingStopEventName = true;
            StopEventNameBox.Text = DeriveStopEventName(EventNameBox.Text?.Trim());
            updatingStopEventName = false;
        }
        UpdateHashPreview();
    }

    private void StopEventNameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!updatingStopEventName)
            stopEventNameManuallyEdited = !string.IsNullOrWhiteSpace(StopEventNameBox.Text);
        UpdateHashPreview();
    }

    private static string DeriveStopEventName(string playName)
    {
        if (string.IsNullOrWhiteSpace(playName)) return "";
        if (playName.StartsWith("Play_", StringComparison.OrdinalIgnoreCase))
            return "Stop_" + playName[5..];
        if (playName.EndsWith("_Play", StringComparison.OrdinalIgnoreCase))
            return playName[..^5] + "_Stop";
        return "Stop_" + playName;
    }

    private void UpdateHashPreview()
    {
        if (HashPreviewText == null) return;
        string name = EventNameBox.Text?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            HashPreviewText.Text = "Enter an event name (e.g. Play_MyCustomMusic)";
        }
        else
        {
            uint hash = WwiseHelper.GetId(name);
            HashPreviewText.Text = $"FNV-1 Event ID: {hash} (0x{hash:X8})";
        }

        if (StopHashPreviewText != null)
        {
            string stopName = StopEventNameBox?.Text?.Trim();
            if (string.IsNullOrEmpty(stopName))
            {
                StopHashPreviewText.Text = "Enter a Stop event name (e.g. Stop_MyCustomMusic)";
            }
            else
            {
                uint stopHash = WwiseHelper.GetId(stopName);
                StopHashPreviewText.Text = $"FNV-1 Stop Event ID: {stopHash} (0x{stopHash:X8})";
            }
        }
    }

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(SelectedFilePath) || !File.Exists(SelectedFilePath))
        {
            MessageBox.Show(this, "Select an existing audio or WEM file first.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (StorageMode == WwiseImportStorageMode.AfcStream && string.IsNullOrWhiteSpace(AfcName))
        {
            MessageBox.Show(this, "Enter an AFC filename for external streaming audio.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (PrefetchBytes is <= 0)
        {
            MessageBox.Show(this, "Enter a positive whole number of prefetch bytes.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (createEventMode && string.IsNullOrWhiteSpace(EventName))
        {
            MessageBox.Show(this, "Enter a Play Event name.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (createEventMode && CreateStopEvent && string.IsNullOrWhiteSpace(StopEventName))
        {
            MessageBox.Show(this, "Enter a Stop Event name (or uncheck 'Also create Stop Event').", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (createEventMode && !float.TryParse(VolumeDbBox.Text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out _))
        {
            MessageBox.Show(this, "Volume offset must be a valid number in dB (e.g. 0 or -6).", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        DialogResult = true;
    }
}
