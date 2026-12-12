using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Nodify;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>Keep node controls' mouse and keyboard gestures out of graph dragging and shortcuts, and drive inline comment editing.</summary>
public static class MaterialGraphInlineEditing
{
    public static readonly DependencyProperty IsEditorProperty = DependencyProperty.RegisterAttached(
        "IsEditor", typeof(bool), typeof(MaterialGraphInlineEditing), new PropertyMetadata(false, Changed));
    public static bool GetIsEditor(DependencyObject element) => (bool)element.GetValue(IsEditorProperty);
    public static void SetIsEditor(DependencyObject element, bool value) => element.SetValue(IsEditorProperty, value);

    public static readonly DependencyProperty ActivateOnDoubleClickProperty = DependencyProperty.RegisterAttached(
        "ActivateOnDoubleClick", typeof(bool), typeof(MaterialGraphInlineEditing), new PropertyMetadata(false, ActivateOnDoubleClickChanged));
    public static bool GetActivateOnDoubleClick(DependencyObject element) => (bool)element.GetValue(ActivateOnDoubleClickProperty);
    public static void SetActivateOnDoubleClick(DependencyObject element, bool value) => element.SetValue(ActivateOnDoubleClickProperty, value);

    public static readonly DependencyProperty InlineEditProperty = DependencyProperty.RegisterAttached(
        "InlineEdit", typeof(MaterialGraphNode), typeof(MaterialGraphInlineEditing), new PropertyMetadata(null, InlineEditChanged));
    public static MaterialGraphNode GetInlineEdit(DependencyObject element) => (MaterialGraphNode)element.GetValue(InlineEditProperty);
    public static void SetInlineEdit(DependencyObject element, MaterialGraphNode value) => element.SetValue(InlineEditProperty, value);

    private static readonly DependencyProperty SessionProperty = DependencyProperty.RegisterAttached(
        "Session", typeof(InlineEditSession), typeof(MaterialGraphInlineEditing), new PropertyMetadata(null));

    private static void Changed(DependencyObject obj, DependencyPropertyChangedEventArgs args)
    {
        if (obj is not UIElement element) return;
        if ((bool)args.NewValue)
        {
            element.MouseDown += StopMouse;
            element.MouseUp += StopMouse;
            element.MouseWheel += StopMouse;
        }
        else
        {
            element.MouseDown -= StopMouse;
            element.MouseUp -= StopMouse;
            element.MouseWheel -= StopMouse;
        }
    }

    private static void ActivateOnDoubleClickChanged(DependencyObject obj, DependencyPropertyChangedEventArgs args)
    {
        if (obj is not UIElement element) return;
        if ((bool)args.NewValue) element.PreviewMouseLeftButtonDown += OnDoubleClickActivate;
        else element.PreviewMouseLeftButtonDown -= OnDoubleClickActivate;
    }

    private static void OnDoubleClickActivate(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || sender is not FrameworkElement { DataContext: MaterialGraphNode { CanEditInlineComment: true, IsEditingInline: false } node })
            return;
        node.IsEditingInline = true;
        e.Handled = true;
    }

    // The templates make an inline text box only while its node is being edited, so a session starts editing as its box is made
    private static void InlineEditChanged(DependencyObject obj, DependencyPropertyChangedEventArgs args)
    {
        if (obj is not TextBox textBox) return;
        (textBox.GetValue(SessionProperty) as InlineEditSession)?.Detach();
        textBox.ClearValue(SessionProperty);
        if (args.NewValue is MaterialGraphNode node)
            textBox.SetValue(SessionProperty, new InlineEditSession(textBox, node));
    }

    private static void StopMouse(object sender, MouseEventArgs e) => e.Handled = true;

    internal static bool IsInlineCommentBox(DependencyObject element) => element is TextBox && GetInlineEdit(element) != null;

    internal static bool IsEditing(DependencyObject source)
    {
        for (var current = source; current != null; current = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current))
            if (GetIsEditor(current)) return true;
        return false;
    }

    private sealed class InlineEditSession
    {
        private readonly TextBox textBox;
        private readonly MaterialGraphNode node;
        private bool detached;

        internal InlineEditSession(TextBox textBox, MaterialGraphNode node)
        {
            this.textBox = textBox;
            this.node = node;
            textBox.Text = node.InlineCommentText ?? "";
            textBox.PreviewKeyDown += OnPreviewKeyDown;
            textBox.LostKeyboardFocus += OnLostKeyboardFocus;
            textBox.Loaded += OnLoaded;
            textBox.Unloaded += OnUnloaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e) => textBox.Dispatcher.InvokeAsync(() =>
        {
            if (detached || !node.IsEditingInline || !textBox.IsVisible) return;
            Keyboard.Focus(textBox);
            textBox.SelectAll();
        }, DispatcherPriority.Input);

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            if (!detached && node.IsEditingInline) CommitAndExit();
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (detached || !node.IsEditingInline) return;
            if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
            {
                var editor = Editor();
                CommitAndExit();
                editor?.Focus();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                var editor = Editor();
                node.IsEditingInline = false;
                editor?.Focus();
                e.Handled = true;
            }
        }

        private void OnLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (detached || !node.IsEditingInline) return;
            CommitAndExit();
        }

        private void CommitAndExit()
        {
            string value = textBox.Text;
            node.IsEditingInline = false;
            node.CommitInlineComment(value);
        }

        // (found before editing ends, which removes the text box)
        private NodifyEditor Editor()
        {
            for (DependencyObject current = textBox; current != null; current = VisualTreeHelper.GetParent(current))
                if (current is NodifyEditor editor) return editor;
            return null;
        }

        internal void Detach()
        {
            if (detached) return;
            detached = true;
            textBox.PreviewKeyDown -= OnPreviewKeyDown;
            textBox.LostKeyboardFocus -= OnLostKeyboardFocus;
            textBox.Loaded -= OnLoaded;
            textBox.Unloaded -= OnUnloaded;
        }
    }
}
