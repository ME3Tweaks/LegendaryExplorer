using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows.Input;
using LegendaryExplorer.SharedUI;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>
/// What the details pane shows for a node: each of its editable properties that has an editor, in its declared category (the material's), or in one
/// section (an expression's, whose categories are only the classes declaring them). Rows use the node's own inline editors where it has them, so the node
/// and the pane edit the same way
/// </summary>
internal sealed class MaterialDetails
{
    internal MaterialGraphNode View { get; }
    public IReadOnlyList<MaterialDetailsSection> Sections { get; }
    internal IEnumerable<MaterialDetailsRow> Rows => Sections.SelectMany(section => section.Rows);

    /// <param name="expanded">Each section's expanded state by title, kept from one node to the next</param>
    internal MaterialDetails(MaterialGraphNode view, Dictionary<string, bool> expanded)
    {
        View = view;
        //by the node's properties they edit (a struct's, for each of its fields' editors)
        var own = view.Editors.Cast<MaterialGraphPropertyEditor>()
            .SelectMany(editor => editor.PropertyNames.Select(name => (name, editor)))
            .ToLookup(pair => pair.name, pair => pair.editor, StringComparer.Ordinal);

        var used = new HashSet<MaterialGraphPropertyEditor>();
        var sections = new List<(string Title, string Category, List<MaterialDetailsRow> Rows)>();
        foreach (var editable in MaterialGraphEditableProperties.For(view.Node, view.Context.Package?.Game ?? LegendaryExplorerCore.Packages.MEGame.LE3))
        {
            var editors = own.Contains(editable.Name.Instanced) ? own[editable.Name.Instanced] : view.PaneEditors(editable);
            string title = view.IsExpression ? null : editable.Category;
            foreach (var editor in editors)
            {
                if (!used.Add(editor)) continue;
                var section = sections.FirstOrDefault(s => s.Title == title);
                if (section.Rows == null) sections.Add(section = (title, editable.Category, []));
                section.Rows.Add(new(editor));
            }
        }
        Sections = [..sections.OrderBy(s => MaterialGraphEditableProperties.CategoryOrder(s.Category)).Select(s => new MaterialDetailsSection(s.Title, s.Rows, expanded))];
    }

    /// <summary>
    /// Shows the rows whose label or serialized names contain <paramref name="search"/>, and only modified ones if asked. Whether any are shown. Called
    /// when the search or the node changes, not after an edit, which would hide the row being edited (<see cref="Refresh"/>)
    /// </summary>
    internal bool Filter(string search, bool modifiedOnly)
    {
        search = search?.Trim() ?? "";
        foreach (var row in Rows)
            row.IsVisible = (!modifiedOnly || row.IsModified) && (search.Length == 0 ||
                row.Label.Contains(search, StringComparison.OrdinalIgnoreCase) || row.SerializedNames.Contains(search, StringComparison.OrdinalIgnoreCase));
        foreach (var section in Sections) section.Refresh();
        return Rows.Any(row => row.IsVisible);
    }

    /// <summary>Reads whether each row is modified again, after an edit, whose node refreshed the values. Which rows are shown is left as it was</summary>
    internal void Refresh()
    {
        foreach (var row in Rows) row.Refresh();
    }
}

internal sealed class MaterialDetailsSection(string title, IReadOnlyList<MaterialDetailsRow> rows, Dictionary<string, bool> expanded) : INotifyPropertyChanged
{
    /// <summary>Null for a node's only section, which has no header</summary>
    public string Title { get; } = title;
    public bool HasTitle => Title != null;
    public IReadOnlyList<MaterialDetailsRow> Rows { get; } = rows;
    public bool IsVisible => Rows.Any(row => row.IsVisible);

    public bool IsExpanded
    {
        get => Title == null || expanded.GetValueOrDefault(Title, true);
        set
        {
            if (Title == null || value == IsExpanded) return;
            expanded[Title] = value;
            PropertyChanged?.Invoke(this, new(nameof(IsExpanded)));
        }
    }

    internal void Refresh() => PropertyChanged?.Invoke(this, new(nameof(IsVisible)));
    public event PropertyChangedEventHandler PropertyChanged;
}

internal sealed class MaterialDetailsRow : INotifyPropertyChanged
{
    public MaterialGraphPropertyEditor Editor { get; }
    public string Label => Editor.Label;
    public string SerializedNames => Editor.SerializedNames;
    public string ResetToolTip => $"Revert {Label} to the default value";
    /// <summary>Whether it has a value other than its default, while which it has a revert button</summary>
    public bool IsModified => Editor.IsModified;
    public ICommand ResetCommand { get; }

    private bool isVisible = true;
    public bool IsVisible
    {
        get => isVisible;
        internal set
        {
            if (value == isVisible) return;
            isVisible = value;
            PropertyChanged?.Invoke(this, new(nameof(IsVisible)));
        }
    }

    internal MaterialDetailsRow(MaterialGraphPropertyEditor editor)
    {
        Editor = editor;
        // Visibility is bound to IsModified: the command checks it when it runs.
        ResetCommand = new GenericCommand(editor.Reset);
    }

    //(its editor is refreshed by its node, whose it is: MaterialGraphNode.RefreshAppearance)
    internal void Refresh() => PropertyChanged?.Invoke(this, new(nameof(IsModified)));

    public event PropertyChangedEventHandler PropertyChanged;
}
