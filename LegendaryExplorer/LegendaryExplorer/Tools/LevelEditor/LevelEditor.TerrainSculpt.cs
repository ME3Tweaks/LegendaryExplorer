using System;
using System.Windows.Input;
using FontAwesome5;
using LegendaryExplorer.Misc;
using LegendaryExplorer.SharedUI;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>Sculpting and painting terrains (<see cref="TerrainSculptMode"/>): one tool at a time, chosen in the Terrain editor</summary>
public partial class LevelEditor
{
    /// <summary>A tool in the Terrain editor</summary>
    public sealed class SculptOption(TerrainSculptTool tool, string name, string description, EFontAwesomeIcon icon) : NotifyPropertyChangedBase
    {
        public TerrainSculptTool Tool { get; } = tool;
        public string Name { get; } = name;
        public string Description { get; } = description;
        public EFontAwesomeIcon Icon { get; } = icon;

        private bool isActive;
        /// <summary>Whether it's the tool a drag on a terrain applies now</summary>
        public bool IsActive
        {
            get => isActive;
            set => SetProperty(ref isActive, value);
        }
    }

    public SculptOption[] SculptOptions { get; } =
    [
        new(TerrainSculptTool.Paint, "Raise / lower", "Shift-Click to lower.", EFontAwesomeIcon.Solid_Mountain),
        new(TerrainSculptTool.Smooth, "Smooth", "Shift-Click to sharpen (kinda useless ngl).", EFontAwesomeIcon.Solid_Water),
        new(TerrainSculptTool.Flatten, "Flatten", "Flattens terrain. No Shift-click.", EFontAwesomeIcon.Solid_GripLines),
        new(TerrainSculptTool.Holes, "Holes", "Cuts holes. Shift-Click fills them.", EFontAwesomeIcon.Solid_DotCircle),
    ];

    /// <summary>The Paint tab's tool</summary>
    public SculptOption PaintOption { get; } =
        new(TerrainSculptTool.Layer, "Paint", "Paints the selected terrain's selected layer under the brush; Shift erases it.", EFontAwesomeIcon.Solid_PaintBrush);

    private readonly TerrainSculptMode sculptMode = new();
    private SculptOption sculpting;

    //(the Terrain editor's boxes keep these at 0 or more)

    /// <inheritdoc cref="TerrainSculptMode.Radius"/>
    public float SculptRadius
    {
        get => sculptMode.Radius;
        set
        {
            if (sculptMode.Radius == value) return;
            sculptMode.Radius = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SculptBrushRadiusScale));
        }
    }

    /// <inheritdoc cref="TerrainSculptMode.Falloff"/>
    public float SculptFalloff
    {
        get => sculptMode.Falloff;
        set
        {
            if (sculptMode.Falloff == value) return;
            sculptMode.Falloff = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SculptBrushRadiusScale));
        }
    }

    /// <summary>Whether the tool in use is Holes, whose brush is a square of whole patches with no falloff or strength</summary>
    public bool IsHolesBrush => sculpting?.Tool == TerrainSculptTool.Holes;

    /// <summary>The radius as a share of the brush's whole reach (radius and falloff), for the Terrain editor's drawing of it</summary>
    public double SculptBrushRadiusScale => SculptRadius + SculptFalloff > 0 ? SculptRadius / (SculptRadius + SculptFalloff) : 1;

    /// <inheritdoc cref="TerrainSculptMode.Strength"/>
    public float SculptStrength
    {
        get => sculptMode.Strength;
        set
        {
            if (sculptMode.Strength == value) return;
            sculptMode.Strength = value;
            OnPropertyChanged();
        }
    }

    private string sculptStatus;
    public string SculptStatus
    {
        get => sculptStatus;
        private set => SetProperty(ref sculptStatus, value);
    }

    private ICommand toggleSculptCommand;
    /// <summary>Starts sculpting with a tool, or stops if it's the one in use</summary>
    public ICommand ToggleSculptCommand => toggleSculptCommand ??= new RelayCommand(parameter =>
    {
        var option = (SculptOption)parameter;
        if (option.IsActive) EndSculpting();
        else BeginSculpting(option);
    });

    private void InitTerrainSculpting()
    {
        sculptMode.Refusal = terrain => SceneMutationRefusal is { } busy ? busy
            : terrain.OwningFile is not { IsReadOnly: false } ? $"{terrain.DisplayText} is in a read-only file, so it can't be edited."
            : null;
        // (a layer of the selected terrain, chosen in the Terrain editor)
        sculptMode.PaintLayer = terrain => terrain != selectedActor ? (0, $"Select {terrain.DisplayText} to paint its layers.")
            : terrain.Shading is { } shading ? (shading.PaintLayer, null)
            : (0, terrain.ShadingRefusal ?? $"{terrain.DisplayText}'s layers can't be painted.");
        sculptMode.OnRefused = refusal => SculptStatus = refusal;
        sculptMode.OnStrokeComplete = action =>
        {
            UndoHistory.Push(action);
            //(back to what to do, which stays true through undo and commit, from any refusal before it)
            if (sculpting is not null) SculptStatus = SculptInstructions(sculpting);
        };
    }

    private void BeginSculpting(SculptOption option)
    {
        if (!CanMutateScene)
        {
            SculptStatus = SceneMutationRefusal;
            return;
        }
        CancelViewportDrag();
        EndPlacement();
        EndSculpting();
        EndActorPicking();
        sculpting = option;
        option.IsActive = true;
        sculptMode.Tool = option.Tool;
        RenderContext.TerrainSculpt = sculptMode;
        SculptStatus = SculptInstructions(option);
        OnPropertyChanged(nameof(IsHolesBrush));
    }

    private static string SculptInstructions(SculptOption option) =>
        $"{option.Name}: drag on a terrain. {option.Description} Dragging anywhere else moves the camera. Esc stops.";

    private void EndSculpting()
    {
        if (sculpting is null) return;
        CancelViewportDrag();
        sculpting.IsActive = false;
        sculpting = null;
        RenderContext.TerrainSculpt = null;
        SculptStatus = null;
        OnPropertyChanged(nameof(IsHolesBrush));
    }
}
