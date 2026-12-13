using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using FontAwesome5;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>One click applies the next step. The arrow chooses how many steps to apply, starting with that one.</summary>
public partial class HistoryButton : UserControl
{
    public static readonly DependencyProperty CommandProperty =
        DependencyProperty.Register(nameof(Command), typeof(ICommand), typeof(HistoryButton));
    public static readonly DependencyProperty DescriptionsProperty =
        DependencyProperty.Register(nameof(Descriptions), typeof(IEnumerable<string>), typeof(HistoryButton),
            new PropertyMetadata((sender, _) => ((HistoryButton)sender).Refresh()));

    public ICommand Command
    {
        get => (ICommand)GetValue(CommandProperty);
        set => SetValue(CommandProperty, value);
    }

    public IEnumerable<string> Descriptions
    {
        get => (IEnumerable<string>)GetValue(DescriptionsProperty);
        set => SetValue(DescriptionsProperty, value);
    }

    public bool IsRedo
    {
        get;
        set
        {
            field = value;
            Refresh();
        }
    }

    public bool IsSelectionHistory
    {
        get;
        set
        {
            field = value;
            Refresh();
        }
    }

    private string Operation => (IsSelectionHistory, IsRedo) switch
    {
        (true, true) => "Selection forward",
        (true, false) => "Selection back",
        (false, true) => "Redo",
        _ => "Undo"
    };

    public HistoryButton()
    {
        InitializeComponent();
        Refresh();
    }

    private void Refresh()
    {
        // An edit or a pruned history invalidates the counts in an open list.
        Arrow.IsChecked = false;
        Icon.Icon = (IsSelectionHistory, IsRedo) switch
        {
            (true, true) => EFontAwesomeIcon.Solid_ArrowRight,
            (true, false) => EFontAwesomeIcon.Solid_ArrowLeft,
            (false, true) => EFontAwesomeIcon.Solid_Redo,
            _ => EFontAwesomeIcon.Solid_Undo
        };
        AutomationProperties.SetName(SingleStep, Operation);
        AutomationProperties.SetName(Arrow, $"{Operation} history");
        Arrow.ToolTip = $"{Operation} history";
        string next = Descriptions?.FirstOrDefault();
        IsEnabled = next != null;
        string shortcut = IsRedo ? "Ctrl+Y" : "Ctrl+Z";
        if (IsSelectionHistory)
        {
            string action = IsRedo ? "Next selection (Mouse Forward)" : "Previous selection (Mouse Back)";
            SingleStep.ToolTip = next is null ? action : $"{action}\n{next}";
        }
        else
        {
            SingleStep.ToolTip = next == null ? $"{Operation} ({shortcut})" : $"{Operation} {next} ({shortcut})";
        }
    }

    private void History_Opened(object sender, EventArgs e)
    {
        if (!IsEnabled) return;
        Arrow.IsHitTestVisible = false;
        // Enumerate the full history only on demand. Equal descriptions are still distinct steps.
        Steps.ItemsSource = Descriptions.Select((description, index) => new { Count = index + 1, Description = description }).ToArray();
        Steps.SelectedIndex = 0;
        Steps.ScrollIntoView(Steps.SelectedItem);
        Steps.Focus();
    }

    private void History_Closed(object sender, EventArgs e)
    {
        Arrow.IsHitTestVisible = true;
        Steps.ItemsSource = null;
    }

    private void Steps_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        int count = Steps.SelectedIndex + 1;
        Summary.Text = IsSelectionHistory
            ? $"Go {(IsRedo ? "forward" : "back")} {count} {(count == 1 ? "selection" : "selections")}"
            : $"{Operation} {count} {(count == 1 ? "step" : "steps")}";
    }

    private void Steps_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (Steps.ContainerFromElement(e.OriginalSource as DependencyObject) is ListBoxItem row)
            row.IsSelected = true;
    }

    private void Steps_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (Steps.ContainerFromElement(e.OriginalSource as DependencyObject) is not ListBoxItem row) return;
        e.Handled = true;
        Apply(Steps.ItemContainerGenerator.IndexFromContainer(row) + 1);
    }

    private void Steps_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Arrow.IsChecked = false;
        else if (e.Key is Key.Enter or Key.Space) Apply(Steps.SelectedIndex + 1);
        else return;
        e.Handled = true;
    }

    private void Apply(int count)
    {
        Arrow.IsChecked = false;
        if (count > 0 && Command?.CanExecute(count) == true) Command.Execute(count);
    }
}

// Shade the steps before the chosen one. The list's selection color marks the endpoint.
public sealed class HistoryRangeConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values is [int count, int selectedIndex] && count <= selectedIndex;

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
