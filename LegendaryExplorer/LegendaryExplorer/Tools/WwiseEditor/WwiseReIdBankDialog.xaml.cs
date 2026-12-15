using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using LegendaryExplorerCore.Sound.Wwise;

namespace LegendaryExplorer.Tools.WwiseEditor;

public partial class WwiseReIdBankDialog : Window
{
    private readonly string originalBankName;
    private readonly uint originalBankId;
    private readonly IReadOnlyList<(uint Id, string Name)> sampleEvents;
    private readonly IReadOnlyList<(uint Id, string Name)> sampleStreams;

    public string NewBankName => NewBankNameBox.Text?.Trim();
    public bool ReIdHircObjects => ReIdHircCheckBox.IsChecked == true;
    public bool ReIdEmbeddedMedia => ReIdEmbeddedCheckBox.IsChecked == true;
    public bool ReIdStreamingSources => ReIdStreamsCheckBox.IsChecked == true;
    public bool RenameExports => RenameExportsCheckBox.IsChecked == true;
    public string FindText => FindTextBox.Text;
    public string ReplaceText => ReplaceTextBox.Text ?? "";
    public string PrefixText => PrefixTextBox.Text?.Trim() ?? "";

    public WwiseReIdBankDialog(
        string currentBankName,
        uint currentBankId,
        int hircCount,
        int embeddedCount,
        int streamSourceCount,
        IReadOnlyList<(uint Id, string Name)> matchedEvents,
        IReadOnlyList<(uint Id, string Name)> matchedStreams)
    {
        originalBankName = currentBankName ?? "";
        originalBankId = currentBankId;
        sampleEvents = matchedEvents ?? [];
        sampleStreams = matchedStreams ?? [];

        InitializeComponent();

        SummaryText.Text = $"Bank '{originalBankName}' (ID {originalBankId}): {hircCount} HIRC objects · {embeddedCount} embedded WEMs · " +
                           $"{streamSourceCount} streaming sources · {sampleEvents.Count} paired UE WwiseEvents · {sampleStreams.Count} paired UE WwiseStreams.";

        NewBankNameBox.Text = originalBankName.StartsWith("Wwise_MOD_", StringComparison.OrdinalIgnoreCase)
            ? $"{originalBankName}_Copy"
            : $"{originalBankName}_Mod";
        FindTextBox.Text = originalBankName;
        ReplaceTextBox.Text = NewBankNameBox.Text;

        UpdatePreviews();
    }

    public string TransformExportName(string originalName)
    {
        if (string.IsNullOrWhiteSpace(originalName) || !RenameExports) return originalName;
        string find = FindText;
        if (!string.IsNullOrEmpty(find) && originalName.Contains(find, StringComparison.OrdinalIgnoreCase))
        {
            return originalName.Replace(find, ReplaceText, StringComparison.OrdinalIgnoreCase);
        }
        string prefix = PrefixText;
        if (!string.IsNullOrEmpty(prefix) && !originalName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return prefix + originalName;
        }
        return originalName;
    }

    private void Inputs_Changed(object sender, RoutedEventArgs e)
    {
        if (RenameOptionsPanel != null)
            RenameOptionsPanel.Visibility = RenameExports ? Visibility.Visible : Visibility.Collapsed;
        UpdatePreviews();
    }

    private void UpdatePreviews()
    {
        if (BankHashPreviewText == null) return;
        string name = NewBankName;
        if (string.IsNullOrEmpty(name))
        {
            BankHashPreviewText.Text = $"Current Bank ID: {originalBankId} (0x{originalBankId:X8}) — enter a new name";
        }
        else
        {
            uint newHash = WwiseHelper.GetId(name);
            BankHashPreviewText.Text = $"Old Bank ID: {originalBankId} (0x{originalBankId:X8})  →  New Bank ID: {newHash} (0x{newHash:X8})";
        }

        if (RenamePreviewText == null || !RenameExports) return;
        var lines = new List<string>();
        foreach (var (_, evName) in sampleEvents.Take(3))
        {
            string renamed = TransformExportName(evName);
            lines.Add($"Event:  {evName}  →  {renamed} (0x{WwiseHelper.GetId(renamed):X8})");
        }
        foreach (var (_, stName) in sampleStreams.Take(2))
        {
            string renamed = TransformExportName(stName);
            lines.Add($"Stream: {stName}  →  {renamed}");
        }
        RenamePreviewText.Text = lines.Count > 0
            ? string.Join("\n", lines)
            : "No paired WwiseEvent or WwiseStream exports found in this package.";
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(NewBankName))
        {
            MessageBox.Show(this, "Enter a name for the SoundBank.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!ReIdHircObjects && !ReIdEmbeddedMedia && !ReIdStreamingSources &&
            NewBankName.Equals(originalBankName, StringComparison.Ordinal))
        {
            MessageBox.Show(this, "Change the bank name or select at least one Re-ID option.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        DialogResult = true;
    }
}
