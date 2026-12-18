using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using LegendaryExplorer.Tools.MaterialEditor;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Unreal;

namespace LegendaryExplorer.Tools.LevelEditor;

/// <summary>
/// A place a material is chosen for (a static mesh's material slot, a spline point's DeformMeshMaterials override, a decal's DecalMaterial), which the
/// material editor is opened from: to edit its material, make a new one for it, or make an instance of its material for it
/// </summary>
/// <param name="Actor">The actor it's of</param>
/// <param name="Current">The material it's drawn with now, as the actor's package refers to it; null for none</param>
/// <param name="Label">What it is, for messages</param>
/// <param name="NewClass">The class of a new material for it: DecalMaterial for a decal's, Material otherwise</param>
/// <param name="Usage">What a new material for it is marked as used with, so the game draws it there (<see cref="MaterialUsage"/>)</param>
/// <param name="Choose">Chooses another material for it, as its Choose button does: an undo step, or why it can't be, shown</param>
internal sealed record MaterialTarget(ActorProxy Actor, AssetReference Current, string Label, string NewClass, string[] Usage, Action<AssetReference> Choose)
{
    public IMEPackage Package => Actor.Package;

    /// <summary>Whether the material editor edits <paramref name="package"/>'s materials: it's an LE1, LE2, LE3 or LMP PC package</summary>
    public static bool IsSupported(IMEPackage package) => package is { Platform: MEPackage.GamePlatform.PC } && MaterialGraphDocument.IsSupportedGame(package.Game);
}

public partial class LevelEditor
{
    /// <summary>
    /// The material editor opened for a place a material is chosen for, on its level's uncommitted materials (<see cref="MaterialWorkspace"/>). Until it
    /// closes, nothing else changes the scene; then what it changed is one undo step
    /// </summary>
    private sealed class MaterialSession
    {
        public OpenLevelFile File;
        public MaterialWorkspace Workspace;
        public MaterialTarget Target;
        public MaterialEditorDialog Dialog;
        public string Description;
        //the workspace as it was before, and its materials' hashes once what's edited was brought in, which a save changes
        public MaterialWorkspace.State Before;
        public Dictionary<string, byte[]> Baseline;
        //what was opened (null for a new material), and what it's of in the level (the level's export or import; null for another file's or a new one)
        public ExportEntry Opened;
        public IEntry Original;
        //what the target is drawn with now (an import's export, from the file it's in), which the editor's preview is drawn in place of; null for none
        public ExportEntry Drawn;
        //what the target is given when it closes: what was saved from what was opened, as a new material; or a new instance made for it, which is Made
        public AssetReference ForTarget;
        public ExportEntry Made;
        //whether the level's references to the original are changed to a copy of it, which the target's are then too
        public bool Swapped;
    }

    /// <summary>What a material session opens (<see cref="StartMaterialSession"/>), made ready among the uncommitted materials</summary>
    /// <param name="Opened">What the editor opens: null for a new material</param>
    /// <param name="Original">What it's of in the level: the level's export or import; null for another file's, or a new one</param>
    /// <param name="Drawn">What the target is drawn with now, which the editor's preview is drawn in place of; null for none</param>
    /// <param name="ForTarget">What the target is given once the editor closes, whether or not it saved anything; null for what it saves</param>
    /// <param name="Made">What was made for the target (a new instance), which it's given: not committed if a copy of it is saved for it instead</param>
    private readonly record struct MaterialToOpen(ExportEntry Opened, IEntry Original, ExportEntry Drawn = null, AssetReference ForTarget = null, ExportEntry Made = null);

    private MaterialSession activeMaterialSession;
    //the material editor's, while it's open
    private MaterialSession ActiveMaterialSession
    {
        get => activeMaterialSession;
        set => ChangeMaterialEditing(() => activeMaterialSession = value);
    }

    //what the material editor saved, still to be given to what it was opened for, once nothing else is changing the scene (GiveChosenMaterial)
    private (MaterialTarget Target, AssetReference Material)? pendingMaterialChoice;

    private void ChangeMaterialEditing(Action change)
    {
        bool wasEditing = IsMaterialEditing;
        change();
        if (wasEditing != IsMaterialEditing) MaterialEditingChanged();
    }

    /// <summary>
    /// The material editor is open, or what it saved is still to be given to what it was opened for: nothing else can be edited until then (every file is
    /// read-only, <see cref="OpenLevelFile.IsReadOnly"/>), as its session is one undo step, and what it edits is drawn without the selection's tint
    /// </summary>
    public bool IsMaterialEditing => activeMaterialSession is not null || pendingMaterialChoice is not null;

    internal const string MaterialEditingRefusal = "Editing is disabled while the Material Editor is open (and until what it saved is in place). Close it first.";

    private void MaterialEditingChanged()
    {
        if (IsMaterialEditing)
        {
            CancelViewportDrag();
            EndPlacement();
            EndSculpting();
            EndActorPicking();
        }
        OnPropertyChanged(nameof(IsMaterialEditing));
        foreach (var file in OpenFiles) file.NotifyReadOnlyChanged();
        UpdatePlacementOptions();
        RefreshCommandStates();
    }
    //the material editor's preview, which the levels draw in place of the material it edits: that one (in the workspace), the level's copy of the package
    //the preview's in, and what's drawn from it
    private ExportEntry livePreviewEdited, livePreviewDrawn;
    private IMEPackage livePreviewPackage;
    //packages the scene may still draw from, let go of once the preview refresh that remakes what's drawn from them has run (ProcessPreviewUpdates), each
    //with the level it's a copy of the uncommitted materials of
    private readonly List<(IMEPackage Package, IMEPackage Level, IDisposable Owner)> retiredMaterialPackages = [];
    private IMEPackage livePreviewLevel;
    //the latest preview the material editor showed: a copy made of an earlier one is dropped
    private int livePreviewRequest;

    private MaterialTarget TargetOf(MeshMaterialSlot slot)
    {
        var mesh = slot.Mesh;
        return new(mesh.Actor, slot.Material, $"slot {slot.Index} of {mesh.HistoryName}", "Material",
            mesh.NewMaterialUsage,
            material =>
            {
                if (!MaterialChangeRefused(mesh)) ChangeMaterials(() => mesh.ChooseMaterial(slot.Index, material));
            });
    }

    private MaterialTarget TargetOf(SplineMaterialSlot slot)
    {
        var point = slot.Point;
        return new(point, slot.Material, $"DeformMeshMaterials slot {slot.Index} of {point.HistoryName}", "Material",
            point.SplineMeshComps.Any(c => c.HasStaticLighting) ? ["bUsedWithSplineMeshes", "bUsedWithStaticLighting"] : ["bUsedWithSplineMeshes"],
            material =>
            {
                var values = point.DeformMeshMaterials.ToList();
                if (slot.Index >= values.Count)
                {
                    MessageBox.Show(this, $"{point.ActorName} has no DeformMeshMaterials slot {slot.Index} now: choose {material.Name} for the slot it should be in.", "DeformMeshMaterials");
                    return;
                }
                if (RefuseSplineMaterial(point, material)) return;
                values[slot.Index] = material;
                if (point.SetDeformMesh(point.DeformMesh, values) is null)
                    MessageBox.Show(this, $"{material.Name} couldn't be given to DeformMeshMaterials slot {slot.Index} of {point.ActorName}: " +
                        (point.IsReadOnly ? OpenLevelFile.ReadOnlyRefusalOf(point.OwningFile) : "it can't use it."), "DeformMeshMaterials");
            });
    }

    private MaterialTarget TargetOf(DecalActorProxy actor, EditableDecal decal) =>
        new(actor, decal.Settings.Material, $"DecalMaterial on {actor.HistoryName}", "DecalMaterial", [],
            material =>
            {
                if (decal.SetMaterial(material) is { } problem) MessageBox.Show(this, problem, "DecalMaterial");
            });

    //a material slot's Edit, New material and New instance buttons (by Tag)
    internal void MeshMaterialTool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: MeshMaterialSlot slot, Tag: string tool } && !MaterialChangeRefused(slot.Mesh)) UseMaterialTool(TargetOf(slot), tool);
    }

    internal void DecalMaterialTool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tool } && selectedActor is DecalActorProxy actor && SelectedDecal is { IsEditable: true } decal)
            UseMaterialTool(TargetOf(actor, decal), tool);
    }

    private void UseMaterialTool(MaterialTarget target, string tool)
    {
        switch (tool)
        {
            case "Edit": EditMaterial(target); break;
            case "New": NewMaterial(target); break;
            case "Instance": NewMaterialInstance(target); break;
        }
    }

    //says why the material editor can't be opened for target now, if it can't: its material is needed to edit it or make an instance of it
    private bool MaterialToolRefused(MaterialTarget target, bool needsMaterial, string caption)
    {
        string refusal = !MaterialTarget.IsSupported(target.Package) ? "The material editor edits LE1, LE2, LE3 and LMP levels' materials."
            : SceneMutationRefusal is { } busy ? busy
            : target.Actor.IsDisposed ? "It isn't in the scene."
            : target.Actor.PendingDeletion is not null ? "It's being deleted."
            : target.Actor.OwningFile is not { IsReadOnly: false } ? OpenLevelFile.ReadOnlyRefusalOf(target.Actor.OwningFile)
            : needsMaterial && target.Current is null ? $"{Capitalized(target.Label)} has no material of its own. Choose one, or make a new material."
            : null;
        if (refusal is not null)
        {
            if (ActiveMaterialSession?.Dialog is { } open) open.Activate();
            MessageBox.Show(this, refusal, caption);
        }
        return refusal is not null;
    }

    private static string Capitalized(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    /// <summary>
    /// Opens the target's material in the material editor, on its level's uncommitted materials: a level's own is edited in place, until a commit writes it,
    /// except a stock one, whose edits are saved as a copy; one the level imports, or another file's, is saved only as a copy. A copy is the target's once
    /// the editor closes, and the level's other uses of what it's a copy of can be changed to it too
    /// </summary>
    private void EditMaterial(MaterialTarget target)
    {
        if (MaterialToolRefused(target, needsMaterial: true, "Edit material")) return;
        var cache = RenderContext.PackageCache;
        StartMaterialSession(target, $"Edit material {target.Current.Name} on {target.Actor.HistoryName}", workspace =>
        {
            var opened = workspace.ToEdit(Committed(target, workspace, cache), cache, out var original);
            if (!MaterialGraphDocument.Supports(opened))
                throw new InvalidOperationException($"{opened.ObjectName.Instanced} is a {opened.ClassName}. The material editor edits materials, decal materials and material instances.");
            var drawn = target.Current.Find(cache) switch
            {
                ExportEntry export => export,
                ImportEntry import => EntryImporter.ResolveImport(import, cache),
                _ => null
            };
            return new MaterialToOpen(opened, original, drawn);
        });
    }

    /// <summary>Opens a new material for the target in the material editor, marked as used where the target is; once it's saved, the target uses it</summary>
    private void NewMaterial(MaterialTarget target)
    {
        if (MaterialToolRefused(target, needsMaterial: false, "New material")) return;
        var properties = new PropertyCollection();
        foreach (string usage in target.Usage) properties.Add(new BoolProperty(true, usage));
        StartMaterialSession(target, $"New material for {target.Label}", _ => new MaterialToOpen(null, null), target.NewClass, properties);
    }

    /// <summary>
    /// Makes a MaterialInstanceConstant of the target's material for it, among its level's uncommitted materials, and opens it in the material editor. It's
    /// local to the target's actor (an export in it, once committed) if the user says so; otherwise it's in one of the level's packages
    /// </summary>
    private void NewMaterialInstance(MaterialTarget target)
    {
        const string caption = "New material instance";
        if (MaterialToolRefused(target, needsMaterial: true, caption)) return;
        var actor = target.Actor;
        var level = target.Package;
        var parentRef = actor.OwningFile.Materials is { } existingWorkspace
            ? Committed(target, existingWorkspace, RenderContext.PackageCache)
            : target.Current;
        if (parentRef?.Find(RenderContext.PackageCache) is { } parentEntry &&
            !MaterialInstanceParameters.CanCreateInstance(parentEntry, out string refusal, RenderContext.PackageCache))
        {
            MessageBox.Show(this, refusal, caption, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var answer = MessageBox.Show(this, $"Make the instance of {target.Current.Name} local to {actor.ActorName}?\n\n" +
            $"Yes: it's saved inside {actor.ActorName}.\n" +
            $"No: it's saved as an asset in {TemporaryPackages.FileName(level.FilePath)}, where other actors can use it.",
            caption, MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Cancel) return;
        var owner = answer == MessageBoxResult.Yes ? actor.Export : null;
        if (answer == MessageBoxResult.Yes && owner is null)
        {
            MessageBox.Show(this, $"{actor.ActorName} is new: it has no export to keep an instance in until it's committed. Commit it first, or make the instance in a package.", caption);
            return;
        }
        MaterialWorkspace workspace;
        try
        {
            workspace = actor.OwningFile.GetOrCreateMaterials();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            MessageBox.Show(this, $"The level's uncommitted materials couldn't be made ready: {error.Message}", caption);
            return;
        }
        string path = owner?.InstancedFullPath ??
            (target.Current.Entry is ExportEntry { Parent: ExportEntry { ClassName: "Package" } package } ? package.InstancedFullPath : NewExportPath.DefaultPackage);
        Action<string> check = typed =>
        {
            if (owner is not null) RequireLocalPath(owner, typed);
            workspace.CheckNewPath(typed, owner is not null);
        };
        string name = MaterialSaveAsDialog.FreeName($"{target.Current.Name}_Inst", path, check);
        if (MaterialSaveAsDialog.Ask(this, caption, name, path, check) is not { } typedPath) return;
        StartMaterialSession(target, $"New instance of {target.Current.Name} for {target.Label}", ws =>
        {
            var instance = ws.CreateInstance(ws.ParentEntry(Committed(target, ws, RenderContext.PackageCache)), typedPath, owner);
            // (made, so the level gets it whether or not it's edited)
            ws.Save([instance.InstancedFullPath]);
            return new MaterialToOpen(instance, null, ForTarget: ws.ReferenceTo(instance), Made: instance);
        });
    }

    //the target's material as its level has it once committed: what its uncommitted materials swap in for it, or save in its place; or its own, as the
    //level refers to it (a draft's is of its own package: a pasted copy's, or a new decal's stand-in, so it's another file's to the level)
    private static AssetReference Committed(MaterialTarget target, MaterialWorkspace workspace, PackageCache cache)
    {
        var current = target.Current?.In(workspace.Level, cache);
        return current?.Entry is { } entry && workspace.ReplacementOf(entry) is { } replacement ? replacement : current;
    }

    /// <summary>Throws why <paramref name="typed"/> (as <see cref="NewExportPath.Combine"/> gives it) isn't the path of an object directly in <paramref name="actor"/> with a name that can be one</summary>
    private static void RequireLocalPath(ExportEntry actor, string typed)
    {
        string prefix = actor.InstancedFullPath + ".";
        if (!typed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || typed.Length == prefix.Length)
            throw new ArgumentException($"A local instance goes in {actor.ObjectName.Instanced}: keep its path, {actor.InstancedFullPath}.");
        string name = typed[prefix.Length..];
        if (!char.IsAsciiLetter(name[0]) || !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            throw new ArgumentException("Enter a name that starts with a letter and uses only letters, numbers and underscores.");
    }

    /// <summary>
    /// Opens the material editor on the target's level's uncommitted materials, on what <paramref name="prepare"/> makes ready there (null for a new
    /// material of <paramref name="newClass"/>, with <paramref name="newProperties"/>), and what that's of in the level. If it can't be, says why, and the
    /// uncommitted materials are as they were
    /// </summary>
    private void StartMaterialSession(MaterialTarget target, string description, Func<MaterialWorkspace, MaterialToOpen> prepare,
        string newClass = null, PropertyCollection newProperties = null)
    {
        //(again: a dialog asked before it, which lets a refresh start meanwhile)
        if (MaterialToolRefused(target, needsMaterial: false, description)) return;
        var file = target.Actor.OwningFile;
        MaterialWorkspace workspace;
        MaterialWorkspace.State before;
        try
        {
            workspace = file.GetOrCreateMaterials();
            //(what's drawn: only sessions change it, so it's what the last left it as, which the history already holds)
            before = workspace.Current;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            MessageBox.Show(this, $"The level's uncommitted materials couldn't be made ready: {error.Message}", description);
            return;
        }
        MaterialToOpen toOpen;
        Dictionary<string, byte[]> baseline;
        try
        {
            toOpen = prepare(workspace);
            baseline = workspace.MaterialHashes();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            //(what it brought in or made before it failed)
            RestoreEdited(file, before);
            MessageBox.Show(this, error.Message, description);
            return;
        }
        MaterialEditorDialog dialog;
        try
        {
            dialog = new MaterialEditorDialog($"Material Editor - {description}") { Owner = this };
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            RestoreEdited(file, before);
            MessageBox.Show(this, $"The material editor couldn't be opened: {error.Message}", description);
            return;
        }
        var session = ActiveMaterialSession = new MaterialSession
        {
            File = file, Workspace = workspace, Target = target, Description = description, Before = before, Dialog = dialog,
            Opened = toOpen.Opened, Original = toOpen.Original, Drawn = toOpen.Drawn, ForTarget = toOpen.ForTarget, Made = toOpen.Made, Baseline = baseline
        };
        var editor = dialog.GraphEditor;
        editor.PreviewsInLevel = true;
        editor.CopyOnly = session.Opened is { } opened && workspace.IsCopyOnly(opened);
        editor.NewExportPackage = NewExportPath.DefaultPackage;
        // (a copy of an actor's own instance can be the actor's too, but no other actor's: it's given to the target)
        editor.CheckNewExport = path =>
        {
            var outer = workspace.ActorOuterOf(path);
            if (outer is not null && outer != target.Actor.Export)
                throw new ArgumentException($"A copy local to an actor goes in {target.Actor.ActorName}, which it's given to: keep its path, {target.Actor.Export?.InstancedFullPath}.");
            workspace.CheckNewPath(path, local: outer is not null);
        };
        editor.AppliedHint = $"{file.FileName} gets it when the Level Editor commits.";
        editor.Applied += MaterialEditor_Applied;
        editor.PreviewChanged += MaterialEditor_PreviewChanged;
        dialog.Closed += MaterialDialog_Closed;
        try
        {
            dialog.Show();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            dialog.Closed -= MaterialDialog_Closed;
            editor.Applied -= MaterialEditor_Applied;
            editor.PreviewChanged -= MaterialEditor_PreviewChanged;
            ActiveMaterialSession = null;
            editor.Dispose();
            RestoreEdited(file, before);
            MessageBox.Show(this, $"The material editor couldn't be opened: {error.Message}", description);
            return;
        }
        _ = dialog.OpenAsync(workspace.Package, session.Opened, newClass, newProperties);
    }

    private void MaterialEditor_Applied(object sender, MaterialApplied applied)
    {
        var session = ActiveMaterialSession;
        // Once the editor has finished saving
        Dispatcher.InvokeAsync(() => UseAppliedMaterial(session, applied));
    }

    /// <summary>
    /// The material editor saved: a new material, or a copy of what was opened, is what the target gets once it closes. If the level uses what it's a copy
    /// of, the user is asked whether the level uses the copy everywhere instead, once committed (<see cref="MaterialWorkspace.AddSwap"/>)
    /// </summary>
    private void UseAppliedMaterial(MaterialSession session, MaterialApplied applied)
    {
        if (session is null || session != ActiveMaterialSession || !applied.IsNew || applied.Source != session.Opened) return;
        // What was made for the target isn't, now a copy of it is
        if (session.Made == applied.Source)
        {
            session.Workspace.Unsave(applied.Source.InstancedFullPath);
            session.Made = applied.Written;
        }
        session.Opened = applied.Written;
        session.ForTarget = session.Workspace.ReferenceTo(applied.Written);
        if (session.Original is not { } original) return;
        // What a swap would change besides the target's actor: not the instances with shaders of their own (or inherited from by them), which keep the original
        var (swapping, keeping) = MaterialWorkspace.SwapOf(original, applied.Written);
        var targetActor = session.Target.Actor.Export;
        if (!swapping.Any(user => targetActor is null || user != targetActor && !user.IsDescendantOf(targetActor))) return;
        string copyName = applied.Written.ObjectName.Instanced, originalName = original.ObjectName.Instanced;
        string kept = keeping.Count == 0 ? "" : $"\n\n{keeping.Count} instance{(keeping.Count == 1 ? "" : "s")} of it with shaders compiled for {originalName} " +
            $"(theirs, or those of instances of them) keep using {originalName}: {string.Join(", ", keeping.Take(5).Select(k => k.ObjectName.Instanced))}{(keeping.Count > 5 ? ", \u2026" : "")}.";
        var answer = MessageBox.Show(session.Dialog, $"Replace all references to {originalName} with {copyName}?\n\n" +
            $"Yes: once committed, every reference to {originalName} in the level is changed to {copyName}. Until then the level is drawn so.\n" +
            $"No: only {session.Target.Label} uses the new material. The level will not reflect the material editor's preview until it's closed and the new material is applied to {session.Target.Label}.{kept}",
            "Use the edited copy", MessageBoxButton.YesNo, MessageBoxImage.Question);
        session.Swapped = answer == MessageBoxResult.Yes;
        if (session.Swapped) session.Workspace.AddSwap(original, applied.Written, keeping);
        //(the original's users, drawn with the preview until now, keep the original)
        else session.Drawn = null;
        RefreshMaterialSubstitutes();
    }

    /// <summary>
    /// The material editor closed: what it saved is what the level gets at its commit (and is drawn now), all one undo step, which the target's new
    /// material, if it was given one, follows; if it saved nothing, the uncommitted materials are as they were
    /// </summary>
    private void MaterialDialog_Closed(object sender, EventArgs e)
    {
        var session = ActiveMaterialSession;
        ActiveMaterialSession = null;
        if (session is null) return;
        var editor = session.Dialog.GraphEditor;
        editor.Applied -= MaterialEditor_Applied;
        editor.PreviewChanged -= MaterialEditor_PreviewChanged;
        session.Dialog.Closed -= MaterialDialog_Closed;
        SetLivePreview(null, null, null);
        if (PreviewClosed || !OpenFiles.Contains(session.File)) return;
        var workspace = session.Workspace;
        MaterialWorkspace.State after;
        try
        {
            var changed = workspace.ChangedSince(session.Baseline).ToList();
            bool kept = changed.Count > 0 || !workspace.Saved.SequenceEqual(session.Before.Saved) || !workspace.Swaps.SequenceEqual(session.Before.Swaps);
            if (!kept)
            {
                RestoreEdited(session.File, session.Before);
                return;
            }
            // (what the editor brought in itself is checked at the commit too, as what it was brought in from)
            workspace.RecordBrought();
            workspace.Save(changed);
            // Drawn from now on, with the shaders saved with it, from a new copy: what was drawn from the one it replaces is drawn again
            var replaced = workspace.PublishSnapshot(out after);
            Retire(replaced, session.File.Package, replaced);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // As it was before the session, if it can be
            string restored;
            try
            {
                RestoreWorkspace(session.File, session.Before);
                restored = "The level's uncommitted materials are as they were before it was opened.";
            }
            catch (Exception again) when (again is not OutOfMemoryException)
            {
                restored = $"They couldn't be put back as they were either ({again.Message}): undo or reset the level's changes before committing.";
            }
            MessageBox.Show(this, $"What the material editor saved couldn't be kept: {error.Message}\n\n{restored}", session.Description);
            return;
        }
        session.File.RecalculateDirty();
        UndoHistory.Push(new MaterialSessionAction(this, session.File, session.Before, after, session.Description));
        if (session.ForTarget is not null && !session.Swapped)
        {
            ChangeMaterialEditing(() => pendingMaterialChoice = (session.Target, session.ForTarget));
            GiveChosenMaterial();
        }
    }

    /// <summary>
    /// Gives what the material editor saved to what it was opened for, once nothing else is changing the scene: now, or when what is (a preview refresh,
    /// a load) has ended (<see cref="EndBusy"/>). Until then nothing else can be edited (<see cref="IsMaterialEditing"/>): an undo would take back the
    /// session before it's given, a commit would write the level without
    /// </summary>
    private void GiveChosenMaterial()
    {
        if (pendingMaterialChoice is not var (target, material) || !SceneIsIdle) return;
        ChangeMaterialEditing(() => pendingMaterialChoice = null);
        if (PreviewClosed) return;
        string refusal = target.Actor.IsDisposed || !OpenFiles.Contains(target.Actor.OwningFile) ? $"{target.Actor.ActorName} isn't in the scene any more."
            : SceneMutationRefusal;
        if (refusal is not null)
        {
            MessageBox.Show(this, $"{material.Name} is saved, but {target.Label} couldn't be given it: {refusal} Choose it for {target.Label} with Choose\u2026.",
                "Material Editor");
            return;
        }
        target.Choose(material);
    }

    /// <summary>
    /// <paramref name="file"/>'s uncommitted materials as they were in <paramref name="state"/>: what's drawn from the package they replace is drawn again,
    /// and that's let go of once it has been
    /// </summary>
    private void RestoreWorkspace(OpenLevelFile file, MaterialWorkspace.State state)
    {
        var replaced = file.Materials.Restore(state);
        Retire(replaced, file.Package, replaced);
        file.RecalculateDirty();
    }

    /// <summary>
    /// <paramref name="file"/>'s uncommitted materials as they were in <paramref name="state"/>, the state that's drawn (<see cref="MaterialWorkspace.Current"/>),
    /// once a session that changed nothing, or couldn't start, has brought things in: nothing that's drawn changes, so nothing is drawn again
    /// </summary>
    private void RestoreEdited(OpenLevelFile file, MaterialWorkspace.State state)
    {
        try
        {
            file.Materials.RestoreEdited(state);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // (what's left brought in is never committed: only what's saved is)
            StatusBar_LeftMostText.Text = $"What the material editor brought into {file.FileName}'s uncommitted materials couldn't be put away: {error.Message}";
            Debug.WriteLine(error);
        }
        file.RecalculateDirty();
    }

    /// <summary>
    /// Lets go of <paramref name="package"/>, a package the scene may draw from, once the preview refresh that redraws what's drawn from it has run (it's
    /// queued now): its meshes are made again from what replaced it
    /// </summary>
    private void Retire(IMEPackage package, IMEPackage level, IDisposable owner)
    {
        retiredMaterialPackages.Add((package, level, owner));
        // (not its shader cache, whose change would remake every mesh: only what's drawn from its materials is)
        QueuePreviewUpdate(package, [.. package.Exports.Where(export => export.ClassName != "ShaderCache")
            .Select(export => new PackageUpdate(PackageChange.ExportData, export.UIndex))]);
        RefreshMaterialSubstitutes();
    }

    /// <summary>
    /// A request for a material for <paramref name="actor"/>, by <paramref name="check"/> (of the material as the actor's level has it once committed). One
    /// that lacks only a usage flag can be picked when the material editor edits the level's materials: <see cref="UseMaterialPick"/> adds it
    /// </summary>
    private static AssetPickRequest MaterialRequest(string title, ActorProxy actor, Func<IEntry, PackageCache, MaterialUsage.UsageCheck> check) =>
        new(title, actor.Package, AssetDatabase.AssetKind.Material)
        {
            Problem = (material, cache) => check(material, cache).Problem,
            MissingUsage = MaterialTarget.IsSupported(actor.Package) ? (material, cache) => check(material, cache).MissingUsage : null
        };

    /// <summary>
    /// For a material pick for <paramref name="actor"/> (<see cref="MaterialRequest"/>): <paramref name="use"/> uses the material picked, but one that lacks
    /// only a usage flag is first given it, as an undo step of its own (<see cref="WithUsage"/>), and what that makes is used. Nothing is if that's declined,
    /// cancelled or fails
    /// </summary>
    private void UseMaterialPick(AssetPickRequest request, ActorProxy actor, Action<AssetReference> use) => UsePick(request, picked =>
    {
        var cache = RenderContext.PackageCache;
        if (picked.Find(cache) is { } found && request.MissingUsage?.Invoke(found, cache) is { } usage)
        {
            if (WithUsage(actor, picked, usage) is not { } flagged) return;
            picked = flagged;
        }
        use(picked);
    });

    /// <summary>
    /// <paramref name="picked"/>, a material that lacks only the usage flag <paramref name="usage"/> where <paramref name="actor"/> uses it (as its level has it
    /// once committed), recompiled with it set among the level's uncommitted materials, as one undo step, as a material editor session is: in place if it's
    /// the level's own and not a stock material (or one made among them); otherwise, if the user agrees, as a copy with another name, where they say, since
    /// it isn't the level's to change. What the actor is to be given, or null if it was declined, cancelled or failed, which is said
    /// </summary>
    private AssetReference WithUsage(ActorProxy actor, AssetReference picked, string usage)
    {
        string caption = $"Add {usage}";
        var file = actor.OwningFile;
        string refusal = SceneMutationRefusal ?? (actor.IsDisposed ? $"{actor.ActorName} isn't in the scene any more."
            : file is not { IsReadOnly: false } ? OpenLevelFile.ReadOnlyRefusalOf(file) : null);
        if (refusal is not null)
        {
            MessageBox.Show(this, refusal, caption);
            return null;
        }
        MaterialWorkspace workspace;
        MaterialWorkspace.State before;
        try
        {
            workspace = file.GetOrCreateMaterials();
            //(what's drawn: only sessions change it, so it's what the last left it as, which the history already holds)
            before = workspace.Current;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            MessageBox.Show(this, $"The level's uncommitted materials couldn't be made ready: {error.Message}", caption);
            return null;
        }
        MaterialGraphDocument document = null;
        string description;
        ExportEntry applied = null;
        Dictionary<string, byte[]> baseline;
        try
        {
            // What the level will have for it: what its uncommitted materials replace it with, if they do
            var current = picked.Entry is { } entry && workspace.ReplacementOf(entry) is { } replacement ? replacement : picked;
            var opened = workspace.ToEdit(current, RenderContext.PackageCache, out _);
            baseline = workspace.MaterialHashes();
            document = new MaterialGraphDocument(opened);
            string name = opened.ObjectName.Instanced;
            if (!document.GraphAvailable)
                throw new InvalidOperationException($"{name} can't be recompiled with {usage}, since its graph isn't available: it was cooked, and isn't one of {opened.Game}'s own materials.");
            string newName = null;
            if (document.IsStock || workspace.IsCopyOnly(opened))
            {
                newName = AskUsageCopy(file, workspace, document, opened, usage, caption);
                if (newName is null)
                {
                    RestoreEdited(file, before);
                    return null;
                }
            }
            var graph = document.Snapshot();
            graph.Root.Properties.AddOrReplaceProp(new BoolProperty(true, usage));
            SetBusy($"Compiling {name} with {usage}...");
            bool built;
            try
            {
                built = ShaderBuildDialog.Run(this, $"{caption}: {name}", async (progress, token) =>
                {
                    // In place, with the level's static-permutation instances of it, which ToEdit brought in with it
                    using var build = await MaterialGraphBuild.CompileAsync(workspace.Package, document, graph, newName,
                        newName is null ? MaterialGraphBuildScope.MaterialAndInstances : MaterialGraphBuildScope.Material, progress, token);
                    applied = build.Apply(workspace.Package);
                });
            }
            finally { EndBusy(); }
            if (!built)
            {
                RestoreEdited(file, before);
                return null;
            }
            description = newName is null ? $"Add {usage} to {name}" : $"Copy {name} as {applied.ObjectName.Instanced} with {usage}";
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            //(what it brought in or made before it failed)
            RestoreEdited(file, before);
            MessageBox.Show(this, $"{error.Message}\n\nNothing was chosen.", caption);
            return null;
        }
        finally { document?.Dispose(); }
        // What a material editor session's close does with what it saved (MaterialDialog_Closed)
        MaterialWorkspace.State after;
        try
        {
            var changed = workspace.ChangedSince(baseline).ToList();
            workspace.RecordBrought();
            workspace.Save(changed);
            var replaced = workspace.PublishSnapshot(out after);
            Retire(replaced, file.Package, replaced);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            string restored;
            try
            {
                RestoreWorkspace(file, before);
                restored = "The level's uncommitted materials are as they were.";
            }
            catch (Exception again) when (again is not OutOfMemoryException)
            {
                restored = $"They couldn't be put back as they were either ({again.Message}): undo or reset the level's changes before committing.";
            }
            MessageBox.Show(this, $"The recompiled material couldn't be kept: {error.Message}\n\n{restored} Nothing was chosen.", caption);
            return null;
        }
        file.RecalculateDirty();
        UndoHistory.Push(new MaterialSessionAction(this, file, before, after, description));
        return workspace.ReferenceTo(applied);
    }

    /// <summary>
    /// Asks whether to make a copy of <paramref name="material"/> (among <paramref name="file"/>'s uncommitted materials, opened as <paramref name="document"/>)
    /// that's marked <paramref name="usage"/>, since it isn't the level's to change, and where: the path typed (<see cref="NewExportPath.Combine"/>), or null
    /// </summary>
    private string AskUsageCopy(OpenLevelFile file, MaterialWorkspace workspace, MaterialGraphDocument document, ExportEntry material, string usage, string caption)
    {
        string name = material.ObjectName.Instanced;
        string why = document.IsStock ? $"{name} is a stock material: the game loads its own wherever a level has one at its path, so it can't be changed."
            : $"{name} isn't {file.FileName}'s own material, so it isn't the level's to change.";
        if (MessageBox.Show(this, $"{why}\n\nMake a copy of it with another name, marked {usage}, and use that?", caption,
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return null;
        // As the material editor's Save as New suggests for it
        string path = document.IsStock ? MaterialSaveAsDialog.StockCopyPath(file.FilePath) : NewExportPath.DefaultPackage;
        Action<string> check = typed =>
        {
            document.CopyPath(workspace.Package, typed);
            workspace.CheckNewPath(typed, local: false);
        };
        const string usagePrefix = "bUsedWith";
        string suffix = usage.StartsWith(usagePrefix, StringComparison.Ordinal) ? usage[usagePrefix.Length..] : usage;
        return MaterialSaveAsDialog.Ask(this, $"Copy {name} with {usage}", MaterialSaveAsDialog.FreeName($"{material.ObjectName.Name}_{suffix}", path, check), path, check);
    }

    /// <summary>A material edit session, undone and redone as a whole: its level's uncommitted materials before and after it</summary>
    private sealed class MaterialSessionAction(LevelEditor editor, OpenLevelFile file, MaterialWorkspace.State before, MaterialWorkspace.State after,
        string description) : IFileUndoAction
    {
        public OpenLevelFile File => file;
        public string Description => description;
        public void Undo() => editor.RestoreWorkspace(file, before);
        public void Redo() => editor.RestoreWorkspace(file, after);
        public bool IsOrphaned => file.Materials is null || !editor.OpenFiles.Contains(file);
        //(no actor's)
        public IReadOnlyCollection<ActorId> Subjects => [];
        public IEnumerable<AssetReference> Assets => [];
    }

    /// <summary>
    /// What each level draws in place of what (<see cref="Scene3D.MeshRenderContext.MaterialSubstitutes"/>): its uncommitted materials' replacements
    /// (<see cref="MaterialWorkspace.Substitutions"/>), and in the level the material editor is open on, its preview in place of what it edits. Another
    /// level drawing the same material (one both import) draws it as it is. The meshes drawn with any that changed are drawn again
    /// </summary>
    private void RefreshMaterialSubstitutes()
    {
        var substitutes = new Dictionary<(IMEPackage Level, ExportEntry Material), Scene3D.MaterialSubstitute>();
        foreach (var file in OpenFiles.Where(f => f.Materials is not null))
            foreach (var (original, replacement, keptBy) in file.Materials.Substitutions(RenderContext.PackageCache))
                substitutes[(file.Package, original)] = new(replacement, keptBy);
        // In place of what the target is drawn with (the level's, an import's export, another file's or one of the uncommitted materials), and of the
        // published copy of what's edited, which others may be drawn with
        if (livePreviewEdited is { } edited && livePreviewDrawn is { } drawn && ActiveMaterialSession is { } session)
        {
            var level = session.File.Package;
            // (but as the parent of what a swap of it leaves on it)
            if (session.Drawn is { } shown)
                substitutes[(level, shown)] = new(drawn, substitutes.TryGetValue((level, shown), out var swapped) && swapped.KeptBy is not null ? swapped.KeptBy
                    : session.Swapped && session.Original is { } original ? session.Workspace.KeptBySwapOf(original) : null);
            if (session.Workspace.PublishedCopyOf(edited) is { } published) substitutes[(level, published)] = new(drawn);
        }
        var previous = RenderContext.MaterialSubstitutes;
        RenderContext.MaterialSubstitutes = substitutes;
        foreach (var material in previous.Keys.Concat(substitutes.Keys).Distinct()
                     .Where(key => OpenFiles.Any(f => f.Package == key.Level))
                     .Where(key => !previous.TryGetValue(key, out var was) || !substitutes.TryGetValue(key, out var now) || was != now)
                     .Select(key => key.Material).Distinct().ToList())
            QueuePreviewUpdate(material.FileRef, [new PackageUpdate(PackageChange.ExportData, material.UIndex)]);
        // (and the terrains drawn with them, whose own resources are compiled from them: once the substitutes stop changing for a moment, as a live
        // preview's do)
        QueueTerrainRefresh();
    }

    /// <summary>
    /// The material editor's preview changed: the levels draw what it draws in place of what it edits, from a copy of its package (the editor disposes its
    /// own once it replaces it)
    /// </summary>
    private async void MaterialEditor_PreviewChanged(object sender, MaterialPreview preview)
    {
        if (PreviewClosed || ActiveMaterialSession is not { } session) return;
        int request = ++livePreviewRequest;
        if (preview is not { Edited: { } edited, Preview: { } shown })
        {
            SetLivePreview(null, null, null);
            return;
        }
        IMEPackage copy = null;
        try
        {
            // Saved here, where the editor's package is used; opened on another thread
            byte[] data;
            using (var stream = shown.FileRef.SaveToStream(false)) data = stream.ToArray();
            string path = shown.FileRef.FilePath;
            copy = await Task.Run(() =>
            {
                using var stream = new MemoryStream(data);
                return MEPackageHandler.OpenMEPackageFromStream(stream, path);
            });
            //(a later preview replaces it, or the editor closed meanwhile)
            if (request != livePreviewRequest || session != ActiveMaterialSession || PreviewClosed)
            {
                copy.Dispose();
                return;
            }
            SetLivePreview(edited, copy.GetUExport(shown.UIndex), copy);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            copy?.Dispose();
            if (request != livePreviewRequest || session != ActiveMaterialSession) return;
            //it's drawn as it is, as when the editor has no preview
            StatusBar_LeftMostText.Text = $"The material editor's preview of {edited.ObjectName.Instanced} can't be shown in the level: {error.Message}";
            Debug.WriteLine(error);
            SetLivePreview(null, null, null);
        }
    }

    //draws drawn, of package (which this then owns), in place of edited; null for none
    private void SetLivePreview(ExportEntry edited, ExportEntry drawn, IMEPackage package)
    {
        if (livePreviewPackage is not null) retiredMaterialPackages.Add((livePreviewPackage, livePreviewLevel, livePreviewPackage));
        livePreviewPackage = package;
        livePreviewLevel = ActiveMaterialSession?.File.Package;
        livePreviewEdited = edited;
        livePreviewDrawn = drawn;
        RefreshMaterialSubstitutes();
    }

    /// <summary>Its uncommitted materials are dropped (its uncommitted changes are reset): what's drawn from them is drawn again, from what they replaced</summary>
    private void DiscardMaterialsOf(OpenLevelFile file)
    {
        if (file.DiscardMaterials() is { } discarded) Retire(discarded.Published, file.Package, discarded);
    }

    /// <summary>After a commit that wrote <paramref name="files"/>: their uncommitted materials are the level's now, and start again empty</summary>
    private void ClearCommittedMaterials(IEnumerable<OpenLevelFile> files)
    {
        foreach (var file in files.Where(f => f.Materials is { HasChanges: true }))
        {
            try
            {
                var replaced = file.Materials.Clear();
                Retire(replaced, file.Package, replaced);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // (the level has them: they'd be committed again)
                DiscardMaterialsOf(file);
                MessageBox.Show(this, $"{file.FileName}'s materials are committed, but its uncommitted materials couldn't start again: {error.Message}\n\nThey're dropped, and made afresh the next time the material editor opens.", "Commit Changes");
            }
            file.RecalculateDirty();
        }
    }

    //the packages replaced so far: a preview refresh starting now remakes every mesh drawn from them
    private List<(IMEPackage Package, IMEPackage Level, IDisposable Owner)> TakeRetiredMaterialPackages()
    {
        var retired = retiredMaterialPackages.ToList();
        retiredMaterialPackages.Clear();
        return retired;
    }

    private void ReleaseMaterialPackages(IEnumerable<(IMEPackage Package, IMEPackage Level, IDisposable Owner)> packages)
    {
        foreach (var (package, level, owner) in packages)
        {
            //(its shader cache, read for its materials' shaders, its textures, and its materials' dependencies, would keep it; a closed level has no textures
            //to read them from instead)
            RenderContext.ForgetMaterialPackage(package, TextureHomes(level));
            RenderContext.PackageCache.MaterialDependencies.Forget(package);
            owner.Dispose();
        }
    }

    //where textures first read from a copy of level's uncommitted materials are read from once it's let go of: the level, if it's open, then what's drawn
    //of its uncommitted materials now, and the editor's preview
    private IReadOnlyList<IMEPackage> TextureHomes(IMEPackage level) => OpenFiles.FirstOrDefault(f => f.Package == level) is not { } file ? []
        : new[] { file.Package, file.Materials?.Published, livePreviewLevel == level ? livePreviewPackage : null }.OfType<IMEPackage>().ToList();

    //once a level closes (never while the material editor is open: ConfirmCloseFiles, CloseFile), its uncommitted materials go with it (no other level's
    //meshes can use them)
    private void ForgetMaterialsOf(OpenLevelFile file)
    {
        Debug.Assert(!IsMaterialEditing, "Files are closed only once the material editor has");
        if (file.Materials is null) return;
        // (its own package goes with the file: OpenLevelFile.Dispose)
        RenderContext.ForgetMaterialPackage(file.Materials.Published, []);
        RenderContext.PackageCache.MaterialDependencies.Forget(file.Materials.Published);
    }
}
