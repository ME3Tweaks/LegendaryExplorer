using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;
using LegendaryExplorer.SharedUI;
using LegendaryExplorer.Tools.MaterialEditor.Expressions;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.ObjectInfo;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>
/// Opens the HLSL editor popup dialog for <see cref="MaterialExpressionCustom.Code"/> from the Details pane.
/// </summary>
internal sealed class MaterialCodeEditor : MaterialGraphPropertyEditor
{
    private readonly MaterialExpressionCustom custom;

    internal MaterialCodeEditor(MaterialExpressionCustom owner, Property template) : base(owner, template)
    {
        custom = owner;
        ExpandCommand = new GenericCommand(Expand);
    }

    public string ButtonLabel
    {
        get
        {
            int lines = custom.CodeLines.Length;
            if (lines == 0) return "Edit HLSL…";
            return lines == 1 ? "Edit HLSL (1 line)" : $"Edit HLSL ({lines} lines)";
        }
    }

    public ICommand ExpandCommand { get; }

    private void Expand() => custom.OpenCodeDialog();
}

/// <summary>
/// Manages the <c>Inputs</c> (<c>array&lt;CustomInput&gt;</c>) property on a <see cref="MaterialExpressionCustom"/>:
/// adding, renaming, reordering, and removing named inputs while rebuilding the node's pins and preserving connected wires.
/// </summary>
internal sealed class MaterialCustomInputsEditor : MaterialGraphPropertyEditor
{
    internal MaterialCustomInputsEditor(MaterialExpressionCustom owner, Property template) : base(owner, template)
    {
        AddCommand = new GenericCommand(AddInput);
    }

    public ICommand AddCommand { get; }

    private List<CustomInputItem> items = [];

    /// <summary>
    /// One row per input. The same rows are returned while they still match the inputs, so refreshing the pane after a rename doesn't remake them
    /// (which would lose the click that moved focus out of the renamed box)
    /// </summary>
    public IReadOnlyList<CustomInputItem> Items
    {
        get
        {
            var array = Owner.Node.Properties.GetProp<ArrayProperty<StructProperty>>("Inputs");
            int count = array?.Count ?? 0;
            bool current = items.Count == count;
            for (int i = 0; current && i < count; i++)
                current = items[i].Element == array[i] && items[i].Name == NameOf(array[i]);
            if (!current)
            {
                items = new List<CustomInputItem>(count);
                for (int i = 0; i < count; i++)
                    items.Add(new CustomInputItem(this, array[i], i, count, NameOf(array[i])));
            }
            return items;
        }
    }

    private static string NameOf(StructProperty input) => input.GetProp<StrProperty>("InputName")?.Value ?? "";

    public override bool IsModified => Owner.Node.Properties.GetProp<ArrayProperty<StructProperty>>("Inputs") is { Count: > 0 };

    internal override void Reset()
    {
        if (!IsModified) return;
        Owner.EditStructure(() => Owner.Node.Properties.RemoveNamedProperty("Inputs"));
    }

    internal void AddInput()
    {
        Owner.EditStructure(() =>
        {
            var array = GetOrCreateInputs();
            string name = NextDefaultName(array);
            array.Add(CreateCustomInput(name, Owner.Context.Package?.Game ?? MEGame.LE3));
        });
    }

    /// <summary>Renames an input: only its pin's label changes, so the graph's pins and wires are kept rather than rebuilt</summary>
    internal void RenameInput(CustomInputItem item, string newName)
    {
        //(a view replaced since, by an undo say, edits nothing: its document node is gone)
        if (Owner.IsDisposed || NameOf(item.Element) == newName) return;
        Owner.Edit(() => item.Element.Properties.AddOrReplaceProp(new StrProperty(newName, "InputName")));
        if (Owner.Inputs.FirstOrDefault(pin => pin.Input?.Container == item.Element.Properties) is { } pin)
            pin.Title = MaterialGraphDocument.CustomInputLabel(newName, item.Index);
    }

    internal void MoveInput(int index, int delta)
    {
        int target = index + delta;
        var array = Owner.Node.Properties.GetProp<ArrayProperty<StructProperty>>("Inputs");
        if (array == null || index < 0 || index >= array.Count || target < 0 || target >= array.Count) return;
        Owner.EditStructure(() => (array[index], array[target]) = (array[target], array[index]));
    }

    internal void RemoveInput(int index)
    {
        var array = Owner.Node.Properties.GetProp<ArrayProperty<StructProperty>>("Inputs");
        if (array == null || index < 0 || index >= array.Count) return;
        Owner.EditStructure(() =>
        {
            array.RemoveAt(index);
            if (array.Count == 0) Owner.Node.Properties.RemoveNamedProperty("Inputs");
        });
    }

    private ArrayProperty<StructProperty> GetOrCreateInputs()
    {
        if (Owner.Node.Properties.GetProp<ArrayProperty<StructProperty>>("Inputs") is { } existing)
            return existing;
        var created = new ArrayProperty<StructProperty>("Inputs");
        Owner.Node.Properties.AddOrReplaceProp(created);
        return created;
    }

    private static string NextDefaultName(ArrayProperty<StructProperty> array)
    {
        var used = array.Select(item => item.GetProp<StrProperty>("InputName")?.Value ?? "")
            .ToHashSet(StringComparer.Ordinal);
        if (!used.Contains("Input")) return "Input";
        for (int n = 1; ; n++)
        {
            string candidate = $"Input{n}";
            if (!used.Contains(candidate)) return candidate;
        }
    }

    internal static StructProperty CreateCustomInput(string name, MEGame game = MEGame.LE3)
    {
        var inputDefaults = GlobalUnrealObjectInfo.getDefaultStructValue(game, "ExpressionInput", true, null);
        inputDefaults?.RemoveAll(p => p is NoneProperty);
        var inputStruct = new StructProperty("ExpressionInput", inputDefaults ?? [new ObjectProperty(0, "Expression")], "Input",
            GlobalUnrealObjectInfo.IsImmutable("ExpressionInput", game));
        return new StructProperty("CustomInput",
        [
            new StrProperty(name ?? "", "InputName"),
            inputStruct
        ]);
    }
}

internal sealed class CustomInputItem
{
    private readonly MaterialCustomInputsEditor editor;

    internal CustomInputItem(MaterialCustomInputsEditor editor, StructProperty element, int index, int count, string name)
    {
        this.editor = editor;
        Element = element;
        Index = index;
        this.name = name;
        CanMoveUp = index > 0;
        CanMoveDown = index < count - 1;
        MoveUpCommand = new GenericCommand(() => editor.MoveInput(index, -1));
        MoveDownCommand = new GenericCommand(() => editor.MoveInput(index, +1));
        RemoveCommand = new GenericCommand(() => editor.RemoveInput(index));
    }

    /// <summary>The input's element of the Inputs array</summary>
    internal StructProperty Element { get; }
    public int Index { get; }
    public string SlotLabel => $"#{Index + 1}";
    public bool CanMoveUp { get; }
    public bool CanMoveDown { get; }
    public ICommand MoveUpCommand { get; }
    public ICommand MoveDownCommand { get; }
    public ICommand RemoveCommand { get; }

    private string name;
    public string Name
    {
        get => name;
        set
        {
            string normalized = value ?? "";
            if (normalized == name) return;
            name = normalized;
            editor.RenameInput(this, normalized);
        }
    }
}
