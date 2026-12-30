using LegendaryExplorer.Misc;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using LegendaryExplorerCore.Packages;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// Chooses the color each type of volume is drawn in (<see cref="VolumeColors"/>): the open levels' volume classes and the classes they extend, as a
/// tree, and any class a color was chosen for before. Choices are drawn as they're made; Cancel puts back the colors there were
/// </summary>
public partial class VolumeColorsWindow : Window
{
    private readonly IReadOnlyDictionary<string, Color> original;
    private readonly Dictionary<string, Color> chosen;
    //each class's superclass, and the color its game draws a volume of the class in
    private readonly Dictionary<string, string> superclasses = [];
    private readonly Dictionary<string, Color> gameColors = [];
    private readonly List<Row> rows = [];

    internal VolumeColorsWindow(IEnumerable<ActorProxy> volumes)
    {
        InitializeComponent();
        EditorTitleBar.Apply(this);
        original = new Dictionary<string, Color>(VolumeColors.Overrides);
        chosen = new Dictionary<string, Color>(original);

        var counts = new Dictionary<string, int>();
        foreach (var volume in volumes)
        {
            var chain = VolumeColors.ClassChain(volume.ActorClass, volume.Pcc.Game).ToList();
            if (chain.Count == 0) continue;
            counts[chain[0]] = counts.GetValueOrDefault(chain[0]) + 1;
            gameColors.TryAdd(chain[0], VolumeColors.GameColor(volume));
            // its superclasses', which may have no volume open, from their class defaults
            var cache = volume.Editor?.RenderContext.PackageCache;
            IEntry type = volume.ActorClass;
            foreach (string superclass in chain.Skip(1))
            {
                type = EffectiveLightingProperties.Resolve(type, cache)?.SuperClass;
                if (type?.ObjectName.Name != superclass) break;
                if (!gameColors.ContainsKey(superclass)) gameColors[superclass] = VolumeColors.GameColor(type, cache);
            }
            for (int i = 0; i < chain.Count; i++) superclasses.TryAdd(chain[i], i + 1 < chain.Count ? chain[i + 1] : null);
        }
        foreach (string className in chosen.Keys) superclasses.TryAdd(className, null);

        var children = superclasses.Where(p => p.Value is not null && superclasses.ContainsKey(p.Value)).ToLookup(p => p.Value, p => p.Key);
        void Add(string className, int depth)
        {
            int count = counts.GetValueOrDefault(className);
            rows.Add(new Row(this, className, depth, count switch
            {
                0 => "No volumes of this type are open",
                1 => "1 volume",
                _ => $"{count} volumes"
            }));
            foreach (string child in children[className].Order()) Add(child, depth + 1);
        }
        foreach (string root in superclasses.Keys.Where(c => superclasses[c] is not { } super || !superclasses.ContainsKey(super)).Order()) Add(root, 0);
        RowList.ItemsSource = rows;
    }

    /// <summary>The color <paramref name="className"/>'s volumes are drawn in: chosen for it or the nearest superclass, else its game's</summary>
    private Color ColorOf(string className)
    {
        for (string current = className; current is not null; current = superclasses.GetValueOrDefault(current))
        {
            if (chosen.TryGetValue(current, out Color color)) return color;
        }
        return gameColors.TryGetValue(className, out Color game) ? game : VolumeColors.DefaultColor;
    }

    private void Choose(string className, Color? color)
    {
        if (color is { } value) chosen[className] = value;
        else chosen.Remove(className);
        VolumeColors.SetOverrides(chosen);
        foreach (var row in rows) row.Refresh();
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is Row row) Choose(row.Name, null);
    }

    private void ResetAll_Click(object sender, RoutedEventArgs e)
    {
        chosen.Clear();
        VolumeColors.SetOverrides(chosen);
        foreach (var row in rows) row.Refresh();
    }

    private void Done_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    //Cancel, Escape or the close button
    protected override void OnClosed(System.EventArgs e)
    {
        if (DialogResult != true && !chosen.OrderBy(p => p.Key).SequenceEqual(original.OrderBy(p => p.Key))) VolumeColors.SetOverrides(original);
        base.OnClosed(e);
    }

    private sealed class Row(VolumeColorsWindow window, string name, int depth, string note) : NotifyPropertyChangedBase
    {
        public string Name { get; } = name;
        public string Note { get; } = note;
        public Thickness Indent { get; } = new(depth * 18, 0, 0, 2);
        public bool IsChosen => window.chosen.ContainsKey(Name);
        public Visibility ResetVisibility => IsChosen ? Visibility.Visible : Visibility.Collapsed;
        public FontWeight NameWeight => IsChosen ? FontWeights.SemiBold : FontWeights.Normal;

        public Color? Color
        {
            get => window.ColorOf(Name);
            set
            {
                //(the picker sets what it was shown when it's refreshed: only a different color is a choice)
                if (value is not { } color || color == window.ColorOf(Name)) return;
                window.Choose(Name, color);
            }
        }

        public void Refresh()
        {
            OnPropertyChanged(nameof(Color));
            OnPropertyChanged(nameof(IsChosen));
            OnPropertyChanged(nameof(ResetVisibility));
            OnPropertyChanged(nameof(NameWeight));
        }
    }
}
