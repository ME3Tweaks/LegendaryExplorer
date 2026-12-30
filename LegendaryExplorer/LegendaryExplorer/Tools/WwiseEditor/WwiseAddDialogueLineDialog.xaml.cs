using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using LegendaryExplorer.UnrealExtensions;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Sound.Wwise;
using Microsoft.Win32;

namespace LegendaryExplorer.Tools.WwiseEditor;

public sealed record WwiseTemplateSoundOption(uint Id, string Display);

public partial class WwiseAddDialogueLineDialog : Window
{
    public int TlkStringRef => int.TryParse(TlkIdBox.Text?.Trim(), out int id) ? id : 0;
    private readonly MEGame game;
    private readonly ISet<uint> eventIds;
    private readonly IReadOnlyList<string> conversationTags;
    private readonly IReadOnlyList<string> ambientTags;
    private string npcTag;
    private bool useDefaultTag;
    public string SpeakerTag => IsShepardLine ? null : SpeakerTagBox.Text.Trim().Replace(' ', '_');
    public WwiseDialogueEffect DialogueEffect => WwiseDialogueEffectPicker.Selected(EffectBox);
    public bool Ambient => DeliveryBox.SelectedIndex == 1;
    public DialogueTakes Takes => TakesBox.SelectedValue is DialogueTakes takes ? takes : DialogueTakes.Shared;
    public uint FemaleTemplateId => Takes != DialogueTakes.Male && FemaleTemplateBox.SelectedValue is uint id ? id : 0;
    public bool IsShepardLine => ShepardRadio.IsChecked == true;
    public string MaleFilePath => MaleFileBox.Text;
    public string FemaleFilePath => FemaleFileBox.Text;
    public uint TemplateSoundId => Takes != DialogueTakes.Female && TemplateSoundBox.SelectedValue is uint id ? id : 0;
    public uint OverrideBusId => BusComboBox.SelectedValue is uint id ? id : 0;
    public float? VolumeDb => float.TryParse(VolumeDbBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : null;
    public bool UseExternalAfc => ((ComboBoxItem)StorageModeBox.SelectedItem)?.Tag as string == "AfcStream";
    public int SampleRate => int.TryParse(((ComboBoxItem)SampleRateBox.SelectedItem)?.Tag as string, out int sr) ? sr : 44100;
    public string AfcName => AfcNameBox.Text?.Trim();

    public WwiseAddDialogueLineDialog(
        string defaultAfcName,
        IReadOnlyList<WwiseTemplateSoundOption> templateSounds,
        IReadOnlyList<WwiseBusOption> busOptions, MEGame game = MEGame.LE3, ISet<uint> eventIds = null, bool ambient = false,
        string defaultTag = null, IReadOnlyList<string> conversationTags = null, IReadOnlyList<string> ambientTags = null)
    {
        this.game = game;
        this.conversationTags = conversationTags ?? [];
        this.ambientTags = ambientTags ?? [];
        useDefaultTag = defaultTag == null;
        npcTag = defaultTag ?? BankTags(ambient).FirstOrDefault() ?? "npc";
        this.eventIds = eventIds;
        InitializeComponent();
        WwiseNpcTagPicker.EnableSearch(SpeakerTagBox);
        Title = $"Add Dialogue Line · {game}";
        EffectBox.Items.Add(new ComboBoxItem { Content = "Keep mixer or template effects" });
        WwiseDialogueEffectPicker.AddPresets(EffectBox, game);
        EffectBox.SelectedIndex = 0;
        DeliveryBox.SelectedIndex = ambient ? 1 : 0;
        DeliveryBox.SelectionChanged += Delivery_Changed;
        VolumeDbBox.Text = game == MEGame.LE2 ? "-6" : "-12";
        MalePreview.Starting += FemalePreview.Stop;
        FemalePreview.Starting += MalePreview.Stop;
        Closed += (_, _) =>
        {
            MalePreview.Clear();
            FemalePreview.Clear();
        };

        AfcNameBox.Text = string.IsNullOrWhiteSpace(defaultAfcName) ? "CustomDialogue_Int" : defaultAfcName;

        var templates = new List<WwiseTemplateSoundOption> { new(0, "Game default") };
        if (templateSounds != null) templates.AddRange(templateSounds);
        TemplateSoundBox.ItemsSource = templates;
        FemaleTemplateBox.ItemsSource = templates;
        TemplateSoundBox.SelectedIndex = FemaleTemplateBox.SelectedIndex = 0;

        var buses = new List<WwiseBusOption> { new(0, "(Keep template / Inherit parent bus)") };
        if (busOptions != null) buses.AddRange(busOptions);
        BusComboBox.ItemsSource = buses;
        BusComboBox.SelectedIndex = 0;

        SpeakerMode_Changed(null, null);
        TlkIdBox.Focus();
    }

    private async void Effect_Changed(object sender, SelectionChangedEventArgs e)
    {
        var effect = DialogueEffect;
        string description = effect != null
            ? $"{effect.Chain} · Replaces insert effects on this line’s Sounds only. Routing and gain are unchanged."
            : "Use the speaker’s effects unless a Sound template overrides them.";
        EffectPreview.Text = description;
        MalePreview.Effect = FemalePreview.Effect = null;
        if (effect == null) return;
        try
        {
            var chain = await VoiceEffectSamples.LoadAsync(effect);
            if (DialogueEffect != effect) return;
            MalePreview.Effect = FemalePreview.Effect = chain;
            EffectPreview.Text = $"{description}\nPreviews play through it.";
        }
        catch (Exception ex)
        {
            if (DialogueEffect == effect)
                EffectPreview.Text = $"{description}\nPreviews play without it. {ex.Message}";
        }
    }

    private IEnumerable<string> BankTags(bool ambient) =>
        ambient ? ambientTags.Concat(conversationTags) : conversationTags.Concat(ambientTags);

    private void Delivery_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsShepardLine) RememberNpcTag();
        if (useDefaultTag) npcTag = BankTags(Ambient).FirstOrDefault() ?? "npc";
        if (!IsShepardLine) SetNpcTags();
        UpdateEventPreview();
    }

    private void RememberNpcTag()
    {
        if (SpeakerTagBox.Text != npcTag) useDefaultTag = false;
        npcTag = SpeakerTagBox.Text;
    }

    private void SetNpcTags()
    {
        SpeakerTagBox.ItemsSource = BankTags(Ambient).Union(WwiseDialogueRoute.NpcTags(game, Ambient),
            StringComparer.OrdinalIgnoreCase).ToArray();
        SpeakerTagBox.SelectedItem = npcTag;
        SpeakerTagBox.Text = npcTag;
    }

    private void SpeakerMode_Changed(object sender, RoutedEventArgs e)
    {
        if (FemaleTemplateBox == null) return;
        if (IsShepardLine)
        {
            RememberNpcTag();
            SpeakerTagBox.ItemsSource = null;
            SpeakerTagBox.Text = "player_m / player_f";
        }
        else
        {
            SetNpcTags();
        }
        SpeakerTagBox.IsEnabled = !IsShepardLine;
        var options = new Dictionary<DialogueTakes, string>();
        if (!IsShepardLine) options.Add(DialogueTakes.Shared, "Shared take · both paths");
        options.Add(DialogueTakes.Both, "Separate male and female takes");
        options.Add(DialogueTakes.Male, "Male path only");
        options.Add(DialogueTakes.Female, "Female path only");
        TakesBox.DisplayMemberPath = "Value";
        TakesBox.SelectedValuePath = "Key";
        TakesBox.ItemsSource = options;
        TakesBox.SelectedIndex = 0;
    }

    private void Takes_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (FemaleTemplateBox == null) return;
        bool male = Takes != DialogueTakes.Female;
        bool female = Takes is DialogueTakes.Both or DialogueTakes.Female;
        if (!male) MalePreview.Stop();
        if (!female) FemalePreview.Stop();
        MaleFilePanel.Visibility = MaleTemplateLabel.Visibility = TemplateSoundBox.Visibility =
            male ? Visibility.Visible : Visibility.Collapsed;
        FemaleFilePanel.Visibility = female ? Visibility.Visible : Visibility.Collapsed;
        FemaleTemplateLabel.Visibility = FemaleTemplateBox.Visibility =
            Takes != DialogueTakes.Male ? Visibility.Visible : Visibility.Collapsed;
        MaleFileLabel.Text = Takes == DialogueTakes.Shared ? "Shared audio or WEM file" : "Male path audio or WEM file";
        UpdateEventPreview();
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
        var path = PickAudioFile("Select female path audio or WEM");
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

    private void SpeakerTag_Changed(object sender, TextChangedEventArgs e)
    {
        if (!IsShepardLine && (SpeakerTagBox.IsKeyboardFocusWithin || SpeakerTagBox.IsDropDownOpen))
            useDefaultTag = false;
        UpdateEventPreview();
    }

    private void StorageMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (AfcPanel == null) return;
        AfcPanel.Visibility = UseExternalAfc ? Visibility.Visible : Visibility.Collapsed;
    }

    private void TlkIdBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateEventPreview();

    private void UpdateEventPreview()
    {
        if (FemaleTemplateBox == null) return;
        try
        {
            var route = new WwiseDialogueRoute(game, Ambient, SpeakerTag ?? (Takes == DialogueTakes.Female ? "player_f" : "player_m"));
            string speaker = route.IsCustom ? "New speaker with inherited settings" : $"Speaker mixer {route.SpeakerId}";
            if (IsShepardLine && Takes == DialogueTakes.Both)
                speaker += $" / {new WwiseDialogueRoute(game, Ambient, "player_f").SpeakerId}";
            RoutePreview.Text = $"Root {route.RootId}  →  {speaker}  →  Bank-local mixer";
        }
        catch (ArgumentException ex) { RoutePreview.Text = ex.Message; }
        int tlk = TlkStringRef;
        if (tlk <= 0)
        {
            EventPreviewText.Text = "Enter a positive TLK StringRef to preview Event IDs.";
            return;
        }
        var previews = new List<string>();
        foreach (char sex in Takes.Sexes())
        {
            string name = $"VO_{tlk}_{sex}_Play";
            uint id = WwiseHelper.GetId(name);
            previews.Add($"{name} (0x{id:X8})" + (eventIds?.Contains(id) == true ? " already exists" : ""));
        }
        EventPreviewText.Text = string.Join("  ·  ", previews);
    }

    private void AddLine_Click(object sender, RoutedEventArgs e)
    {
        if (TlkStringRef <= 0)
        {
            MessageBox.Show(this, "Enter a valid positive integer TLK StringRef ID.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try
        {
            if (SpeakerTag?.ToLowerInvariant() is "player" or "player_m" or "player_f")
                throw new ArgumentException("Select Shepard for player dialogue.");
            _ = new WwiseDialogueRoute(game, Ambient, SpeakerTag ?? "player_m");
            foreach (char sex in Takes.Sexes())
            {
                string name = $"VO_{TlkStringRef}_{sex}_Play";
                if (eventIds?.Contains(WwiseHelper.GetId(name)) == true)
                    throw new ArgumentException($"{name} already exists. Choose another TLK ID.");
            }
        }
        catch (ArgumentException ex)
        {
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (Takes != DialogueTakes.Female && !File.Exists(MaleFilePath))
        {
            MessageBox.Show(this, "Select an existing audio or WEM file for the dialogue line.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if ((Takes is DialogueTakes.Both or DialogueTakes.Female) && !File.Exists(FemaleFilePath))
        {
            MessageBox.Show(this, "Select an existing audio or WEM file for the female path.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (UseExternalAfc && string.IsNullOrWhiteSpace(AfcName))
        {
            MessageBox.Show(this, "Enter a destination AFC filename.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!string.IsNullOrWhiteSpace(VolumeDbBox.Text) && (VolumeDb is not float gain || !float.IsFinite(gain)))
        {
            MessageBox.Show(this, "Enter a finite volume in dB or leave it blank to inherit.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        DialogResult = true;
    }
}
