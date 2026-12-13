using System.Linq;
using System.Windows;
using LegendaryExplorer.Misc;

namespace LegendaryExplorer.Tools.LevelEditor;

public partial class ControllerBindingsWindow : Window
{
    internal GamepadBindings Bindings { get; private set; }
    private readonly Row[] rows;

    internal ControllerBindingsWindow(GamepadBindings current)
    {
        InitializeComponent();
        EditorTitleBar.Apply(this);
        Bindings = new GamepadBindings(current.Save());
        DataContext = Bindings;
        rows = GamepadBindings.Actions.Select(action => new Row(this, action)).ToArray();
        CameraRows.ItemsSource = rows.Where(row => !row.Edit);
        EditRows.ItemsSource = rows.Where(row => row.Edit);
    }

    private record Choice(GamepadControl Control, string Name);

    private sealed class Row(ControllerBindingsWindow window, GamepadBindings.Binding binding) : NotifyPropertyChangedBase
    {
        public string Label => binding.Label;
        public bool Edit => binding.Edit;
        public Choice[] Choices { get; } = GamepadBindings.Options(binding)
            .Select(control => new Choice(control, GamepadBindings.Name(control))).ToArray();
        public GamepadControl Control
        {
            get => window.Bindings[binding.Action];
            set
            {
                if (value == Control) return;
                window.Bindings.Assign(binding, value);
                window.RefreshRows();
            }
        }
    }

    private void RefreshRows()
    {
        foreach (var row in rows) row.OnPropertyChanged(nameof(Row.Control));
    }

    private void RestoreDefaults_Click(object sender, RoutedEventArgs e)
    {
        Bindings = new GamepadBindings();
        DataContext = Bindings;
        RefreshRows();
    }

    private void Save_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
