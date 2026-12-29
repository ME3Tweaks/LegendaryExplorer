using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using FontAwesome5;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>
/// Presentation and pin behavior for one draft node. Serialized properties remain in the document,
/// so undo, duplication and saving never copy UI objects or outstanding preview work.
/// </summary>
public abstract class MaterialGraphNode : INotifyPropertyChanged, IDisposable
{
    internal MaterialGraphDocument.Node Node { get; }
    internal MaterialGraphNodeContext Context { get; }
    internal bool IsDisposed { get; private set; }

    internal MaterialGraphNode(MaterialGraphDocument.Node node, MaterialGraphNodeContext context)
    {
        Node = node;
        Context = context;
    }

    public virtual string Title => ShortName(Node.ClassName);
    public string Caption { get; private set; }
    public virtual Brush Accent => MaterialGraphBrushes.Default;
    public object Preview { get; protected set; }
    public virtual string BodyTemplateKey => "ExpressionBody";
    public List<MaterialGraphPin> Inputs { get; } = [];
    public List<MaterialGraphPin> Outputs { get; } = [];
    public System.Collections.IEnumerable Editors => editors;
    private readonly List<MaterialGraphPropertyEditor> editors = [];
    internal virtual bool HasChannelOutputs => false;
    internal string OutputError { get; set; }

    private string error;
    /// <summary>Why the graph's last build failed here, if it did: the node is outlined, with this as its tooltip</summary>
    public string Error
    {
        get => error;
        internal set
        {
            if (value == error) return;
            error = value;
            Notify(nameof(Error));
            Notify(nameof(HasError));
        }
    }
    public bool HasError => error != null;
    /// <summary>Whether it's one of the graph's expressions, which can be duplicated or deleted: not its output</summary>
    public bool IsExpression => Node.Id != 0;
    public bool IsComment => Node.IsComment;
    public virtual int ZIndex => 0;

    /// <summary>The expression's Desc comment property, shown above non-comment expression nodes when set</summary>
    public string Desc => IsExpression && !IsComment ? Node.Properties.GetProp<StrProperty>("Desc")?.Value ?? "" : "";
    public bool HasDesc => !string.IsNullOrEmpty(Desc);
    public bool CanEditInlineComment => IsExpression;
    public bool ShowDescBubble => IsExpression && !IsComment && (HasDesc || IsEditingInline);

    private bool isEditingInline;
    public bool IsEditingInline
    {
        get => isEditingInline;
        set
        {
            if (value == isEditingInline || (value && !CanEditInlineComment)) return;
            isEditingInline = value;
            Notify(nameof(IsEditingInline));
            Notify(nameof(ShowDescBubble));
        }
    }

    internal virtual string InlineCommentText => Desc;

    internal virtual void CommitInlineComment(string value) => SetDesc(value);

    /// <summary>Sets the expression's Desc, removing it when cleared; the bubble and the details pane both edit it here</summary>
    internal void SetDesc(string value)
    {
        if (!IsExpression || IsComment) return;
        string normalized = value ?? "";
        if (normalized == Desc) return;
        Edit(() =>
        {
            if (normalized.Length == 0) Node.Properties.RemoveNamedProperty("Desc");
            else Node.Properties.AddOrReplaceProp(new StrProperty(normalized, "Desc"));
        }, affectsShaders: false, field: "Description");
    }

    public Point Location
    {
        get => Node.Position;
        set
        {
            if (value == Node.Position) return;
            Node.Position = value;
            Notify(nameof(Location));
        }
    }

    internal void Initialize()
    {
        CreatePins();
        CreateOutputs();
        editors.AddRange(CreateEditors());
        RefreshAppearance();
    }

    internal virtual IEnumerable<MaterialGraphPropertyEditor> CreateEditors() => [];

    private protected T Editor<T>(string propertyName) where T : MaterialGraphPropertyEditor =>
        editors.OfType<T>().Single(editor => editor.PropertyName == propertyName);

    internal virtual string PropertyLabel(string name) => name;

    private readonly Dictionary<NameReference, MaterialGraphPropertyEditor[]> paneEditors = [];

    /// <summary>
    /// The details pane's editors for one of its editable properties that it has none of its own for: made once, so the pane keeps them, and what they
    /// list, from one selection to the next
    /// </summary>
    internal IReadOnlyList<MaterialGraphPropertyEditor> PaneEditors(MaterialGraphEditableProperties.Editable editable) =>
        paneEditors.TryGetValue(editable.Name, out var made) ? made : paneEditors[editable.Name] = [..CreatePaneEditors(editable)];

    internal virtual IEnumerable<MaterialGraphPropertyEditor> CreatePaneEditors(MaterialGraphEditableProperties.Editable editable) =>
        MaterialGraphPropertyEditor.For(this, editable);

    /// <summary>The details pane's editors made for it so far (<see cref="PaneEditors"/>)</summary>
    internal IEnumerable<MaterialGraphPropertyEditor> MadePaneEditors => paneEditors.Values.SelectMany(made => made);

    /// <param name="affectsShaders">Whether it changes something the material's shaders are compiled from, so the preview compiles them again</param>
    internal void Edit(Action mutation, bool affectsShaders = true, string field = null)
    {
        if (IsDisposed) return;
        if (Context.Edit != null) Context.Edit(this, mutation, affectsShaders, field);
        else
        {
            mutation();
            RefreshAppearance();
        }
    }

    /// <summary>Edits a node in a way that changes its pins or connections (such as custom inputs), rebuilding the graph view.</summary>
    internal void EditStructure(Action mutation, bool affectsShaders = true)
    {
        if (!IsDisposed) Context.EditStructure?.Invoke(this, mutation, affectsShaders);
    }

    protected virtual void CreatePins() { }

    protected virtual void CreateOutputs() { }

    // Legacy graphs identify a channel by mask with OutputIndex left at zero.
    // Resolving a wire must never change an expression's declared output set.
    internal MaterialGraphPin GetOutput(int index, int mask)
    {
        var output = Outputs.FirstOrDefault(p => p.Index == index && p.Mask == mask);
        if (output == null && index == 0 && mask != 0)
            output = Outputs.FirstOrDefault(p => p.Mask == mask);
        // Unmasked authored connections still originate at the indexed pin. Their serialized
        // mask is kept on the input; merely displaying a graph does not rewrite its wiring.
        if (output == null && mask == 0)
            output = Outputs.FirstOrDefault(p => p.Index == index);
        return output;
    }

    protected virtual string GetCaption() => null;

    /// <summary>Reads its texture's thumbnail again, if it shows one</summary>
    internal virtual void ReloadTexturePreview() { }

    internal virtual void RefreshAppearance()
    {
        Caption = GetCaption();
        Notify(null); // Includes the concrete expression's editable CLR properties.
        // (the details pane's too, which only it refreshes)
        foreach (var editor in editors.Concat(MadePaneEditors)) editor.Refresh();
    }

    internal static string ShortName(string className) => className.StartsWith("MaterialExpression", StringComparison.Ordinal)
        ? className["MaterialExpression".Length..] : className;

    protected void Notify(string name) => PropertyChanged?.Invoke(this, new(name));
    public event PropertyChangedEventHandler PropertyChanged;
    public virtual void Dispose()
    {
        isEditingInline = false;
        IsDisposed = true;
    }
}

internal static class MaterialGraphBrushes
{
    internal static readonly Brush Output = FromHex("#A16F48");
    internal static readonly Brush Texture = FromHex("#427F86");
    internal static readonly Brush Parameter = FromHex("#71689B");
    internal static readonly Brush Value = FromHex("#668251");
    internal static readonly Brush Default = FromHex("#526075");

    internal static Brush FromHex(string color) => Freeze((Color)ColorConverter.ConvertFromString(color));
    internal static Brush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}

public static class MaterialClassAppearance
{
    public static readonly EFontAwesomeIcon MaterialIcon = EFontAwesomeIcon.Solid_Palette;
    public static readonly EFontAwesomeIcon DecalIcon = EFontAwesomeIcon.Solid_Stamp;
    public static readonly EFontAwesomeIcon ConstantInstanceIcon = EFontAwesomeIcon.Solid_SlidersH;
    public static readonly EFontAwesomeIcon TimeVaryingInstanceIcon = EFontAwesomeIcon.Solid_Stopwatch;

    public static readonly Brush MaterialBrush = MaterialGraphBrushes.FromHex("#6FA8DC");
    public static readonly Brush DecalBrush = MaterialGraphBrushes.FromHex("#DE8AAE");
    public static readonly Brush ConstantInstanceBrush = MaterialGraphBrushes.FromHex("#8BC47E");
    public static readonly Brush TimeVaryingInstanceBrush = MaterialGraphBrushes.FromHex("#B88FDB");

    public static (EFontAwesomeIcon Icon, Brush Brush) For(ExportEntry entry) => entry?.ClassName switch
    {
        "DecalMaterial" => (DecalIcon, DecalBrush),
        "MaterialInstanceTimeVarying" => (TimeVaryingInstanceIcon, TimeVaryingInstanceBrush),
        _ when entry?.IsA("MaterialInstance") == true => (ConstantInstanceIcon, ConstantInstanceBrush),
        _ => (MaterialIcon, MaterialBrush)
    };
}

public sealed class MaterialGraphPin : INotifyPropertyChanged
{
    private static readonly Brush Neutral = MaterialGraphBrushes.FromHex("#D6D9DF");
    private static readonly Brush Red = MaterialGraphBrushes.FromHex("#F08075");
    private static readonly Brush Green = MaterialGraphBrushes.FromHex("#94CE8D");
    private static readonly Brush Blue = MaterialGraphBrushes.FromHex("#81B4F3");
    private static readonly Brush Alpha = MaterialGraphBrushes.FromHex("#C8ABD9");

    internal MaterialGraphPin(MaterialGraphNode owner, string title, MaterialGraphDocument.Input input = null, int index = 0, int mask = 0)
    {
        Owner = owner;
        Title = title;
        Input = input;
        Index = index;
        Mask = mask;
    }

    internal MaterialGraphNode Owner { get; }
    internal MaterialGraphDocument.Input Input { get; }
    internal int Index { get; }
    internal int Mask { get; }

    private string title;
    public string Title
    {
        get => title;
        internal set
        {
            if (title == value) return;
            title = value;
            PropertyChanged?.Invoke(this, new(nameof(Title)));
        }
    }

    public bool IsInput => Input != null;
    public bool IsConnected { get; internal set; }
    public Brush Color => Mask switch { 1 => Red, 2 => Green, 4 => Blue, 8 => Alpha, _ => Neutral };

    private Point anchor;
    public Point Anchor
    {
        get => anchor;
        set
        {
            if (anchor == value) return;
            anchor = value;
            PropertyChanged?.Invoke(this, new(nameof(Anchor)));
        }
    }
    public event PropertyChangedEventHandler PropertyChanged;
}

public sealed record MaterialGraphWire(MaterialGraphPin From, MaterialGraphPin To);
