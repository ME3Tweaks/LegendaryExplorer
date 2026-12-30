using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Sound.Wwise;
using ME3Tweaks.Wwiser;

namespace LegendaryExplorer.Tools.WwiseEditor;

public partial class WwiseNewDialogueBankDialog : Window
{
    private readonly MEGame game;
    private readonly Func<string, bool> pathExists;
    public WwiseDialogueBankSetup Setup { get; private set; }
    public WwiseBank PreparedBank { get; private set; }

    public WwiseNewDialogueBankDialog(MEGame game, Func<string, bool> pathExists)
    {
        this.game = WwisePackageSync.MediaGame(game);
        this.pathExists = pathExists;
        InitializeComponent();
        Title += $" · {game}";
        PresetBox.ItemsSource = WwiseDialogueRoute.NpcTags(this.game, false)
            .Union(WwiseDialogueRoute.NpcTags(this.game, true)).Order(StringComparer.Ordinal).ToArray();
        WwiseNpcTagPicker.EnableSearch(PresetBox);
        NameBox.Text = "custom_conversation_d";
        NameBox.SelectAll();
        NameBox.Focus();
    }

    private static string[] SplitTags(string text) =>
        text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private void AddTag_Click(object sender, RoutedEventArgs e)
    {
        var added = SplitTags(PresetBox.Text);
        if (added.Length == 0) return;
        var tags = SplitTags(TagsBox.Text).Concat(added.Select(tag => tag.Replace(' ', '_')));
        TagsBox.Text = string.Join(", ", tags.Distinct(StringComparer.OrdinalIgnoreCase));
        PresetBox.SelectedIndex = -1;
        PresetBox.Text = "";
    }

    private void PresetBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || PresetBox.IsDropDownOpen) return;
        e.Handled = true;
        AddTag_Click(sender, e);
    }

    private void Inputs_Changed(object sender, RoutedEventArgs e)
    {
        if (CreateButton == null) return;
        try
        {
            Setup = new WwiseDialogueBankSetup(game, NameBox.Text, ConversationBox.IsChecked == true,
                AmbientBox.IsChecked == true, NpcBox.IsChecked == true, ShepardBox.IsChecked == true, SplitTags(TagsBox.Text));
            if (pathExists(Setup.ExportPath)) throw new ArgumentException("This bank already exists in the package.");
            PathPreview.Text = Setup.ExportPath;
            int roots = Setup.Roots.Count;
            int speakers = Setup.Speakers.Count;
            int total = roots + 2 * speakers;
            Preview.Text = $"{total} Actor-Mixer{(total == 1 ? "" : "s")} · {roots} root{(roots == 1 ? "" : "s")} · " +
                $"{speakers} speaker branch{(speakers == 1 ? "" : "es")}";
            Details.Text = (game == MEGame.LE2 ? "NPCs and Shepard share a root per delivery type. " :
                "NPCs and Shepard use separate roots. ") +
                "Loads routing, effects and attenuation from the installed game. Add Dialogue Line adds the audio.";
            var custom = Setup.Speakers.Where(s => s.IsCustom).Select(s => s.Tag).Distinct().ToList();
            if (custom.Count > 0)
                Details.Text += $" Where no preset exists, {string.Join(", ", custom)} will inherit the root settings.";
            CreateButton.IsEnabled = true;
        }
        catch (ArgumentException ex)
        {
            Setup = null;
            PathPreview.Text = "";
            Preview.Text = ex.Message;
            Details.Text = "";
            CreateButton.IsEnabled = false;
        }
    }

    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        if (Setup == null || !CreateButton.IsEnabled) return;
        Inputs.IsEnabled = CreateButton.IsEnabled = false;
        Preview.Text = "Loading dialogue mixers…";
        var setup = Setup;
        try
        {
            PreparedBank = await Task.Run(setup.Build);
            if (IsVisible) DialogResult = true;
        }
        catch (Exception ex)
        {
            Preview.Text = "Could not prepare the dialogue bank.";
            Details.Text = ex.Message;
            Inputs.IsEnabled = CreateButton.IsEnabled = true;
        }
    }
}
