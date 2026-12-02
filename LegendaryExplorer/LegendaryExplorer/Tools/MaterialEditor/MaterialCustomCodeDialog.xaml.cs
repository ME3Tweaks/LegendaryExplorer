using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LegendaryExplorer.SharedUI.Bases;

namespace LegendaryExplorer.Tools.MaterialEditor;

public partial class MaterialCustomCodeDialog : TrackingNotifyPropertyChangedWindowBase
{
    private readonly IReadOnlyList<MaterialCustomShaderContext.Group> allContextGroups;
    private readonly string shaderDirectory;
    private readonly string originalCode;
    private bool commonUsfLoaded;
    private bool materialTemplateLoaded;
    private int materialTemplateSpliceLine = 1;
    private GridLength savedContextWidth = new(370);

    public string Code { get; private set; }

    private MaterialCustomCodeDialog(
        string title,
        string signature,
        string code,
        IReadOnlyList<MaterialCustomShaderContext.InputInfo> inputs,
        string shaderDirectory) : base("Material Custom Code", true)
    {
        this.shaderDirectory = shaderDirectory;
        allContextGroups = MaterialCustomShaderContext.BuildGroups(inputs);

        InitializeComponent();
        Title = string.IsNullOrWhiteSpace(title) ? "Custom HLSL" : $"{title} — Custom HLSL";
        SignatureText.Text = signature;
        originalCode = code ?? "";
        CodeEditor.Text = originalCode;
        CodeEditor.Options.IndentationSize = 4;

        RefreshContextGroups();
        ConfigureShaderSourceTabs();

        Loaded += (_, _) =>
        {
            CodeEditor.Focus();
            CodeEditor.CaretOffset = CodeEditor.Text.Length;
        };
    }

    internal static string Edit(
        Window owner,
        string title,
        string signature,
        string code,
        IReadOnlyList<MaterialCustomShaderContext.InputInfo> inputs = null,
        string shaderDirectory = null)
    {
        var dialog = new MaterialCustomCodeDialog(title, signature, code, inputs, shaderDirectory) { Owner = owner };
        return dialog.ShowDialog() == true ? dialog.Code : null;
    }

    private void ConfigureShaderSourceTabs()
    {
        if (string.IsNullOrWhiteSpace(shaderDirectory)) return;
        if (File.Exists(Path.Combine(shaderDirectory, "Common.usf")))
            CommonUsfTab.Visibility = Visibility.Visible;
        if (File.Exists(Path.Combine(shaderDirectory, "MaterialTemplate.usf")))
            MaterialTemplateTab.Visibility = Visibility.Visible;
    }

    private void RefreshContextGroups()
    {
        var groups = MaterialCustomShaderContext.FilterGroups(allContextGroups, ContextSearch?.Text);
        ContextGroups.ItemsSource = groups;
        ContextEmpty.Visibility = groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ContextSearch_TextChanged(object sender, TextChangedEventArgs e) => RefreshContextGroups();

    private void ContextToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (ContextPane == null || ContextSplitter == null || ContextPaneColumn == null) return;
        bool visible = ContextToggle.IsChecked == true;
        if (visible)
        {
            ContextPane.Visibility = Visibility.Visible;
            ContextSplitter.Visibility = Visibility.Visible;
            ContextPaneColumn.MinWidth = 250;
            ContextPaneColumn.Width = savedContextWidth.Value >= 250 ? savedContextWidth : new GridLength(370);
        }
        else
        {
            if (ContextPaneColumn.ActualWidth >= 250)
                savedContextWidth = new GridLength(ContextPaneColumn.ActualWidth);
            ContextPane.Visibility = Visibility.Collapsed;
            ContextSplitter.Visibility = Visibility.Collapsed;
            ContextPaneColumn.MinWidth = 0;
            ContextPaneColumn.Width = new GridLength(0);
        }
    }

    private void ContextTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, ContextTabs)) return;
        if (ReferenceEquals(ContextTabs.SelectedItem, CommonUsfTab) && !commonUsfLoaded)
        {
            commonUsfLoaded = true;
            CommonUsfViewer.Text = MaterialCustomShaderContext.ReadShaderSource(shaderDirectory, "Common.usf") ?? "";
        }
        else if (ReferenceEquals(ContextTabs.SelectedItem, MaterialTemplateTab) && !materialTemplateLoaded)
        {
            materialTemplateLoaded = true;
            string source = MaterialCustomShaderContext.ReadShaderSource(shaderDirectory, "MaterialTemplate.usf") ?? "";
            MaterialTemplateViewer.Text = source;
            materialTemplateSpliceLine = MaterialCustomShaderContext.FindMaterialTemplateSpliceLine(source);
            Dispatcher.BeginInvoke(() => ScrollMaterialTemplateToSplice());
        }
    }

    private void JumpToSplice_Click(object sender, RoutedEventArgs e) => ScrollMaterialTemplateToSplice();

    private void ScrollMaterialTemplateToSplice()
    {
        if (MaterialTemplateViewer.Document == null || materialTemplateSpliceLine < 1
            || materialTemplateSpliceLine > MaterialTemplateViewer.Document.LineCount)
            return;
        var line = MaterialTemplateViewer.Document.GetLineByNumber(materialTemplateSpliceLine);
        MaterialTemplateViewer.Select(line.Offset, line.Length);
        MaterialTemplateViewer.ScrollToLine(materialTemplateSpliceLine);
    }

    private void ContextEntry_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && sender is FrameworkElement { DataContext: MaterialCustomShaderContext.Entry entry })
        {
            InsertSnippet(entry.InsertText);
            e.Handled = true;
        }
    }

    private void InsertContextEntry_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: MaterialCustomShaderContext.Entry entry })
            InsertSnippet(entry.InsertText);
    }

    private void InsertSnippet(string snippet)
    {
        if (string.IsNullOrEmpty(snippet)) return;
        int start = CodeEditor.SelectionStart;
        CodeEditor.Document.Replace(start, CodeEditor.SelectionLength, snippet);
        int openParen = snippet.IndexOf('(');
        int caretOffset = openParen >= 0 && snippet.IndexOf(')', openParen) > openParen
            ? start + openParen + 1
            : start + snippet.Length;
        CodeEditor.CaretOffset = caretOffset;
        CodeEditor.Focus();
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        Code = CodeEditor.Text ?? "";
        DialogResult = true;
    }

    //closing any way but Apply (Cancel, Esc, the close button) asks before discarding edits
    protected override void OnClosing(CancelEventArgs e)
    {
        if (DialogResult != true && CodeEditor.Text != originalCode &&
            MessageBox.Show(this, "Discard your changes to this HLSL?", Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
        }
        base.OnClosing(e);
    }

    private void Dialog_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            Apply_Click(sender, e);
            e.Handled = true;
        }
    }
}
