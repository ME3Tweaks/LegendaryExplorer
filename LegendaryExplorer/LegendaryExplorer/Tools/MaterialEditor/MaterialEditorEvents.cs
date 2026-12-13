using LegendaryExplorerCore.Packages;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>What the material editor draws the opened material as (<see cref="MaterialGraphEditor.PreviewChanged"/>)</summary>
/// <param name="Edited">The opened material, an export of the package being edited; null while nothing is open, or for a new material until it's saved</param>
/// <param name="Preview">
/// What it's drawn as: the draft's last compile, or an instance's with its draft's values, in a package of the editor's that it disposes once it's replaced.
/// Null when it's drawn as it is
/// </param>
internal sealed record MaterialPreview(ExportEntry Edited, ExportEntry Preview);

/// <summary>A save of the material editor's (<see cref="MaterialGraphEditor.Applied"/>)</summary>
/// <param name="Source">What was open: the material written in place, or the one a copy was made from; null for a new material</param>
/// <param name="Written">What was written: <paramref name="Source"/>, or a new export</param>
internal sealed record MaterialApplied(ExportEntry Source, ExportEntry Written)
{
    /// <summary>Whether it made a new export: a new material, or a copy</summary>
    public bool IsNew => Written != Source;
}
