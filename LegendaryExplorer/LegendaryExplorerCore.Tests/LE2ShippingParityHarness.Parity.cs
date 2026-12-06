using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LegendaryExplorerCore.GameFilesystem;
using LegendaryExplorerCore.Gammtek.Extensions;
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Shaders;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.BinaryConverters.Shaders;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static LegendaryExplorerCore.Shaders.MaterialShaderCompiler;

namespace LegendaryExplorerCore.Tests;

public partial class LE2ShippingParityHarness
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MaterialResource, string[]> ShippingTexturePaths = new();

    private static void RecordShippingTexturePaths(MaterialResource resource, IMEPackage cookedPackage) =>
        ShippingTexturePaths.AddOrUpdate(resource, (resource.UniformExpressionTextures ?? [])
            .Select(u => cookedPackage.GetEntry(u)?.InstancedFullPath ?? $"<missing {u}>").ToArray());

    private static readonly bool ResourceOnly = Environment.GetEnvironmentVariable("LE2_PARITY_RESOURCE_ONLY") == "1";
    private static readonly bool MembershipOnly = Environment.GetEnvironmentVariable("LE2_PARITY_MEMBERSHIP_ONLY") == "1";
    private static readonly bool CheckBindings = Environment.GetEnvironmentVariable("LE2_PARITY_CHECK_BINDINGS") == "1";

    private enum JobKind
    {
        CompileFailed,
        NotInShippingMap,
        ShippingBytecodeMissing,
        IdenticalBytes,
        IdenticalDisassembly,
        Different,
        DisassemblyError
    }

    private sealed class JobOutcome
    {
        public JobKind Kind;
        public string ShaderType, VertexFactory;
        public string Detail;
        public int OursInstr, TheirsInstr;
        public bool SameOpcodeSequence;
        public string FirstDiffExample;
        public string OursDisasm, TheirsDisasm;
        public string BindError;
    }

    private sealed class Group
    {
        public int Count;
        public string Example;
    }

    private sealed class Stats
    {
        public int Packages, PackagesFailedToOpen, Materials;
        public int TranslateFailed, PlanFailed, CompilePartial, FullyCompiled;
        public int MembershipMatch, MembershipMismatch, PlanSubsetOfShipping, UniformMatch, UniformMismatch, UniformNotComparable;
        public int MaterialsAllJobsMatchBytes, MaterialsAllJobsMatchDisasm, MaterialsWithAnyDifferent;
        public int BindFailedJobs, Exceptions;
        public long MissingPermutations, UnexpectedPermutations;
        public int JobsTotal;
        public readonly Dictionary<JobKind, int> JobKinds = new();
        public int InstrEqual, InstrOursLess, InstrOursMore, DiffSameOpcodes;
        public readonly Dictionary<string, Group> Failures = new();
        public readonly Dictionary<string, Group> DiffPatterns = new();
        public readonly Dictionary<string, Group> UniformDiffPatterns = new();
        public readonly Dictionary<string, int> MissingByType = new();
        public readonly Dictionary<string, int> UnexpectedByType = new();
        public readonly Dictionary<string, int> FailedCompileByType = new();
        public readonly List<string> MembershipExamples = new();
        public readonly List<string> UniformExamples = new();
        public readonly List<string> SkippedReasons = new();
        public int ExactHit, NotInDb, CookedExportMissing, CookedIdEmpty, CookedKeyNoMap, CookedOpenErrors;
        public int InstanceParentMissing, InstanceGraphMissing, InstanceLocalMaps;
        public readonly Dictionary<string, List<string>> Samples = new();
        public void Sample(string kind, string text)
        {
            if (!Samples.TryGetValue(kind, out var l)) Samples[kind] = l = new List<string>();
            if (l.Count < 3) l.Add(text);
        }
        public readonly Dictionary<string, long> PhaseMs = new();
        public readonly List<string> FullMatchExamples = new();
        public readonly List<string> DifferentMaterialInventory = new();
        public readonly List<string> UniformDifferenceInventory = new();
        public readonly Dictionary<string, int> ResourceFields = new();
        public readonly Dictionary<string, Group> ResourceFieldExamples = new();

        public void Merge(Stats o)
        {
            Packages += o.Packages; PackagesFailedToOpen += o.PackagesFailedToOpen; Materials += o.Materials;
            TranslateFailed += o.TranslateFailed; PlanFailed += o.PlanFailed; CompilePartial += o.CompilePartial; FullyCompiled += o.FullyCompiled;
            MembershipMatch += o.MembershipMatch; MembershipMismatch += o.MembershipMismatch; PlanSubsetOfShipping += o.PlanSubsetOfShipping;
            UniformMatch += o.UniformMatch; UniformMismatch += o.UniformMismatch; UniformNotComparable += o.UniformNotComparable;
            MaterialsAllJobsMatchBytes += o.MaterialsAllJobsMatchBytes; MaterialsAllJobsMatchDisasm += o.MaterialsAllJobsMatchDisasm;
            MaterialsWithAnyDifferent += o.MaterialsWithAnyDifferent; BindFailedJobs += o.BindFailedJobs; Exceptions += o.Exceptions;
            MissingPermutations += o.MissingPermutations; UnexpectedPermutations += o.UnexpectedPermutations; JobsTotal += o.JobsTotal;
            InstrEqual += o.InstrEqual; InstrOursLess += o.InstrOursLess; InstrOursMore += o.InstrOursMore; DiffSameOpcodes += o.DiffSameOpcodes;
            ExactHit += o.ExactHit; NotInDb += o.NotInDb; CookedExportMissing += o.CookedExportMissing; CookedIdEmpty += o.CookedIdEmpty;
            CookedKeyNoMap += o.CookedKeyNoMap; CookedOpenErrors += o.CookedOpenErrors;
            InstanceParentMissing += o.InstanceParentMissing; InstanceGraphMissing += o.InstanceGraphMissing; InstanceLocalMaps += o.InstanceLocalMaps;
            foreach (var kv in o.Samples) foreach (var t in kv.Value) Sample(kv.Key, t);
            foreach (var p in o.JobKinds) JobKinds[p.Key] = JobKinds.GetValueOrDefault(p.Key) + p.Value;
            MergeGroups(Failures, o.Failures); MergeGroups(DiffPatterns, o.DiffPatterns); MergeGroups(UniformDiffPatterns, o.UniformDiffPatterns);
            MergeInts(ResourceFields, o.ResourceFields); MergeGroups(ResourceFieldExamples, o.ResourceFieldExamples);
            MergeInts(MissingByType, o.MissingByType); MergeInts(UnexpectedByType, o.UnexpectedByType); MergeInts(FailedCompileByType, o.FailedCompileByType);
            foreach (var p in o.PhaseMs) PhaseMs[p.Key] = PhaseMs.GetValueOrDefault(p.Key) + p.Value;
            AddUpTo(MembershipExamples, o.MembershipExamples, 5); AddUpTo(UniformExamples, o.UniformExamples, 5);
            AddUpTo(FullMatchExamples, o.FullMatchExamples, 5);
            DifferentMaterialInventory.AddRange(o.DifferentMaterialInventory);
            UniformDifferenceInventory.AddRange(o.UniformDifferenceInventory);
            AddUpTo(SkippedReasons, o.SkippedReasons, 20);
        }

        private static void MergeGroups(Dictionary<string, Group> to, Dictionary<string, Group> from)
        {
            foreach (var p in from)
            {
                if (to.TryGetValue(p.Key, out var g)) g.Count += p.Value.Count;
                else to[p.Key] = new Group { Count = p.Value.Count, Example = p.Value.Example };
            }
        }
        private static void MergeInts(Dictionary<string, int> to, Dictionary<string, int> from)
        {
            foreach (var p in from) to[p.Key] = to.GetValueOrDefault(p.Key) + p.Value;
        }
        private static void AddUpTo(List<string> to, List<string> from, int max)
        {
            foreach (var x in from) if (to.Count < max) to.Add(x);
        }
    }

    [TestMethod]
    [TestCategory("ShippingParity")]
    public void CompareOfflineCompilerWithShippingShaderMaps()
    {
        WithInstalledGame(gameRoot =>
        {
            string archiveOverride = Environment.GetEnvironmentVariable("LE2_PARITY_GRAPH_ARCHIVE");
            using var archive = string.IsNullOrWhiteSpace(archiveOverride)
                ? new MaterialGraphArchive(MEGame.LE2)
                : new MaterialGraphArchive(MEGame.LE2, new MemoryStream(File.ReadAllBytes(archiveOverride)));
            CompareOfflineCompilerWithShippingShaderMaps(gameRoot, archive);
        });
    }

    private static void CompareOfflineCompilerWithShippingShaderMaps(string gameRoot, MaterialGraphArchive archive)
    {
        int maxPackages = EnvInt("LE2_PARITY_MAX_PACKAGES", int.MaxValue);
        int maxMaterials = EnvInt("LE2_PARITY_MAX_MATERIALS", int.MaxValue);
        int skipPackages = EnvInt("LE2_PARITY_SKIP_PACKAGES", 0);
        int threads = EnvInt("LE2_PARITY_THREADS", 4);
        int packageThreads = EnvInt("LE2_PARITY_PACKAGE_THREADS", Math.Max(1, Environment.ProcessorCount / 2));
        double maxMinutes = EnvInt("LE2_PARITY_MAX_MINUTES", 30);
        string reportPath = Environment.GetEnvironmentVariable("LE2_PARITY_REPORT");
        if (string.IsNullOrWhiteSpace(reportPath)) reportPath = Path.Combine(Path.GetTempPath(), "le2_parity_report.txt");
        string dumpDir = Environment.GetEnvironmentVariable("LE2_PARITY_DUMP_DIR");

        string cachePath = RefShaderCacheReader.ShaderFilePath(MEGame.LE2);
        Assert.IsTrue(cachePath != null && File.Exists(cachePath), "Shipping shader cache not found: " + cachePath);
        string shaderDir = Path.Combine(gameRoot, "Engine", "Shaders");
        Assert.IsTrue(Directory.Exists(shaderDir), "Shader sources not found: " + shaderDir);

        var total = Stopwatch.StartNew();
        var snapshot = LE3ShaderSourceSnapshot.FromDirectory(shaderDir, 1252);

        var sw = Stopwatch.StartNew();
        RefShaderCacheReader.PopulateOffsets(MEGame.LE2);
        var index = ShippingIndex.Build();
        long setupMs = sw.ElapsedMilliseconds;

        bool instanceMode = Environment.GetEnvironmentVariable("LE2_PARITY_INSTANCES") == "1";
        using var cooked = new CookedResolver(gameRoot, archive);
        var graphBlocks = archive.Blocks.ToDictionary(block => $"{block.Number}/{block.SourcePackage}.pcc",
            StringComparer.OrdinalIgnoreCase);
        IMEPackage OpenGraphs(string path) => archive.OpenGraphPackage(graphBlocks[path]);
        IEnumerable<string> allPackagePaths = (instanceMode ? cooked.InstalledPackages : graphBlocks.Keys)
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).ThenBy(path => path, StringComparer.OrdinalIgnoreCase);

        var onlyPackages = Environment.GetEnvironmentVariable("LE2_PARITY_PACKAGES")?
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var onlyMaterials = Environment.GetEnvironmentVariable("LE2_PARITY_MATERIALS")?
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        IEnumerable<string> selected = allPackagePaths;
        if (onlyPackages is { Length: > 0 })
            selected = selected.Where(x => onlyPackages.Contains(Path.GetFileName(x), StringComparer.OrdinalIgnoreCase));
        var packagePaths = selected.GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .Skip(skipPackages).Take(maxPackages).SelectMany(group => group).ToList();

        string mode = (instanceMode ? "INSTANCE PERMUTATIONS (exact cooked static key)" : "unique-named base materials") +
            (MembershipOnly ? "; MEMBERSHIP ONLY" : "") +
            (ResourceOnly ? "; RESOURCE ONLY" : "") +
            (CheckBindings ? "; CHECK BINDINGS" : "");

        var firstShippingInfo = new FirstShaderInfo();
        var compileCache = instanceMode ? new InstanceCompileCache() : null;
        using var resolver = new TextureResolver(gameRoot, cooked.FindTextureDonorFiles, findPrimaryFile: cooked.FindInstalledFile);
        using var shippingShaders = CheckBindings ? new ShippingShaderComparer() : null;
        string progressPath = reportPath + ".progress";
        bool budgetHit = false;
        int materialsStarted = 0, packagesDone = 0;
        var dump = new DumpCounter();
        var gate = new object();
        var lastReport = Stopwatch.StartNew();
        var look = new Stats(); var compared = new Stats();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);

        string Report(bool budget, bool partial) => BuildReport(look, compared, firstShippingInfo, resolver, cooked, mode, packagePaths.Count,
            total.Elapsed, setupMs, index, budget, threads, gameRoot, partial, instanceMode, archive.MaterialCount);

        Parallel.ForEach(packagePaths, new ParallelOptions { MaxDegreeOfParallelism = packageThreads }, (packagePath, loopState) =>
        {
            if (Volatile.Read(ref materialsStarted) >= maxMaterials) { loopState.Stop(); return; }
            if (total.Elapsed.TotalMinutes >= maxMinutes) { budgetHit = true; loopState.Stop(); return; }
            var l = new Stats(); var a = new Stats();
            var psw = Stopwatch.StartNew();
            try
            {
                using IMEPackage package = instanceMode ? OpenInstancePackage(packagePath) : OpenGraphs(packagePath);
                using var imports = instanceMode ? new PackageCache() : null;
                var localCache = new Lazy<ShaderCache>(() => package.FindExport("SeekFreeShaderCache", "ShaderCache") is { } export
                    ? ObjectBinary.From<ShaderCache>(export) : null);
                if (package.Game != MEGame.LE2)
                {
                    l.SkippedReasons.Add("not LE2: " + Path.GetFileName(packagePath));
                }
                else
                {
                    AddMs(l, "open", psw);
                    l.Packages++;
                    var materials = package.Exports
                        .Where(e => !e.IsDefaultObject && (instanceMode
                                ? e.IsA("MaterialInstance") && e.GetProperties().GetProp<BoolProperty>("bHasStaticPermutationResource")?.Value == true
                                : e.ClassName == "Material" || e.ClassName == "DecalMaterial") &&
                            (onlyMaterials is not { Length: > 0 } || onlyMaterials.Contains(e.InstancedFullPath, StringComparer.OrdinalIgnoreCase) ||
                             onlyMaterials.Contains($"{e.FileRef.FileNameNoExtension}.{e.InstancedFullPath}", StringComparer.OrdinalIgnoreCase)))
                        .ToList();
                    foreach (var material in materials)
                    {
                        if (Interlocked.Increment(ref materialsStarted) > maxMaterials) break;
                        if (total.Elapsed.TotalMinutes >= maxMinutes) { budgetHit = true; break; }
                        if (instanceMode)
                        {
                            ProcessInstance(material, imports, localCache, archive, index, cooked, snapshot, resolver, shippingShaders, l, a,
                                firstShippingInfo, threads, dumpDir, dump, compileCache);
                            continue;
                        }
                        try
                        {
                            var (map, resource, effectsStaticMeshes) = ResolveMaterial(material, index, cooked, l);
                            if (map == null) continue;
                            a.Materials++;
                            try
                            {
                                ProcessMaterial(material, snapshot, map, resource, resolver, shippingShaders, a, firstShippingInfo, threads, dumpDir, dump,
                                    effectsOwnerSupportsStaticMeshes: effectsStaticMeshes);
                            }
                            catch (Exception e)
                            {
                                a.Exceptions++;
                                AddGroup(a.Failures, "harness-exception: " + Normalize(e.GetType().Name + " " + FirstLine(e.Message)), material.InstancedFullPath + " @ " + Path.GetFileName(packagePath));
                            }
                        }
                        catch (Exception e)
                        {
                            l.Exceptions++;
                            AddGroup(l.Failures, "lookup-exception: " + Normalize(e.GetType().Name + " " + FirstLine(e.Message)), material.InstancedFullPath + " @ " + Path.GetFileName(packagePath));
                        }
                    }
                }
            }
            catch (Exception e)
            {
                l.PackagesFailedToOpen++;
                AddGroup(l.Failures, "open-package: " + Normalize(e.GetType().Name + " " + FirstLine(e.Message)), packagePath);
            }
            lock (gate)
            {
                look.Merge(l); compared.Merge(a);
                packagesDone++;
                try
                {
                    File.WriteAllText(progressPath, $"{DateTime.Now:T} packages {packagesDone}/{packagePaths.Count} materials {look.Materials} exact {compared.Materials} jobs {compared.JobsTotal} elapsed {total.Elapsed.TotalSeconds:F0}s");
                    if (lastReport.Elapsed.TotalSeconds > 60)
                    {
                        lastReport.Restart();
                        File.WriteAllText(reportPath, Report(false, true));
                    }
                }
                catch { }
            }
        });

        string report = Report(budgetHit, false);
        File.WriteAllText(reportPath, report);
        Console.WriteLine(report.Length > 6000 ? report[..6000] : report);
        Console.WriteLine("Report: " + reportPath);
    }

    private sealed class DumpCounter { public int N; }

    private static bool IsMaterialExport(ExportEntry export) =>
        export.ClassName is "Material" or "DecalMaterial" || export.IsA("MaterialInstance");

    private static IMEPackage OpenInstancePackage(string path) => MEPackageHandler.UnsafePartialLoad(path,
        export => export.ClassName == "ShaderCache" || IsMaterialExport(export));

    private sealed record InstanceTarget(ExportEntry BaseMaterial, StaticParameterSet Key, IReadOnlyList<ExportEntry> Chain,
        ShaderCache LocalShaders, string CookedBaseFile);

    private static ExportEntry FindCookedBase(ExportEntry instance, PackageCache imports, CookedResolver cooked,
        List<ExportEntry> chain, out string reason)
    {
        reason = null;
        var current = instance;
        for (int depth = 0; depth < 32; depth++)
        {
            if (current.ClassName is "Material" or "DecalMaterial") return current;
            if (!current.IsA("MaterialInstance")) { reason = $"chain reaches {current.ClassName}"; return null; }
            chain.Add(current);
            int parentIndex = current.GetProperties().GetProp<ObjectProperty>("Parent")?.Value ?? 0;
            if (!current.FileRef.TryGetEntry(parentIndex, out var parent) || parent == null) { reason = "no Parent"; return null; }
            current = parent as ExportEntry ?? cooked.ResolveParent((ImportEntry)parent, imports);
            if (current == null) { reason = $"unresolved import {parent.InstancedFullPath}"; return null; }
        }
        reason = "parent chain too deep";
        return null;
    }

    private static void ProcessInstance(ExportEntry instance, PackageCache imports, Lazy<ShaderCache> localCache,
        MaterialGraphArchive archive, ShippingIndex index,
        CookedResolver cooked, LE3ShaderSourceSnapshot snapshot, TextureResolver resolver, ShippingShaderComparer shippingShaders, Stats look, Stats target, FirstShaderInfo first,
        int threads, string dumpDir, DumpCounter dump, InstanceCompileCache compileCache)
    {
        string where = instance.InstancedFullPath + " @ " + Path.GetFileName(instance.FileRef.FilePath);
        look.Materials++;
        var sw = Stopwatch.StartNew();
        Stats failures = look;
        try
        {
            var binary = ObjectBinary.From<MaterialInstance>(instance);
            StaticParameterSet key = binary.SM3StaticParameterSet;
            MaterialResource resource = binary.SM3StaticPermutationResource;
            if (key == null || resource == null || key.BaseMaterialId == Guid.Empty)
            {
                look.CookedIdEmpty++;
                look.Sample("instance has no valid static permutation key", where);
                return;
            }
            ShaderCache local = localCache.Value;
            MaterialShaderMap map;
            if (local?.MaterialShaderMaps.TryGetValue(key, out map) != true)
            {
                local = null;
                if (!index.ByStaticKey.TryGetValue(key, out map))
                {
                    look.CookedKeyNoMap++;
                    look.Sample("cooked key has no shipping map", $"{where} [{key.BaseMaterialId}]");
                    return;
                }
            }

            var chain = new List<ExportEntry>();
            ExportEntry cookedBase = FindCookedBase(instance, imports, cooked, chain, out string reason);
            if (cookedBase == null)
            {
                look.InstanceParentMissing++;
                look.Sample("instance parent unresolved", $"{where} [{reason}]");
                return;
            }
            using IMEPackage graphPackage = archive.OpenGraphPackage(cookedBase, out ExportEntry graph);
            if (graph == null)
            {
                look.InstanceGraphMissing++;
                look.Sample("base graph absent from archive", $"{where} -> {cookedBase.MemoryFullPath}");
                return;
            }
            cooked.PrepareGraph(cookedBase, graph, ObjectBinary.From<Material>(cookedBase).SM3MaterialResource);
            RecordShippingTexturePaths(resource, instance.FileRef);
            look.ExactHit++;
            if (local != null) look.InstanceLocalMaps++;
            look.Sample("exact", $"{where} -> {cookedBase.MemoryFullPath} [{(local != null ? "seek-free" : "reference")}]");
            target.Materials++;
            failures = target;
            sw.Stop();
            ProcessMaterial(instance, snapshot, map, resource, resolver, shippingShaders, target, first, threads, dumpDir, dump,
                new InstanceTarget(graph, key, chain, local, cookedBase.FileRef.FilePath), compileCache,
                effectsOwnerSupportsStaticMeshes: cookedBase.Parent is ExportEntry effOwner && effOwner.IsA("RvrEffectsMaterialUser")
                    ? effOwner.GetProperties().GetProp<BoolProperty>("m_bSupportsStaticMeshes")?.Value == true : null);
        }
        catch (Exception e)
        {
            failures.Exceptions++;
            AddGroup(failures.Failures, "instance-exception: " + Normalize(e.GetType().Name + " " + FirstLine(e.Message)), where);
        }
        finally
        {
            AddMs(look, "lookup", sw);
        }
    }

    private static (MaterialShaderMap Map, MaterialResource Resource, bool? EffectsOwnerSupportsStaticMeshes) ResolveMaterial(ExportEntry export, ShippingIndex index,
        CookedResolver cooked, Stats look)
    {
        string where = export.InstancedFullPath + " @ " + Path.GetFileName(export.FileRef.FilePath);
        look.Materials++;
        var sw = Stopwatch.StartNew();
        var (outcome, map, resource, effectsStaticMeshes, note) = cooked.Resolve(export, index);
        AddMs(look, "lookup", sw);
        switch (outcome)
        {
            case CookedOutcome.Hit:
                look.ExactHit++; look.Sample("exact", where + note);
                return (map, resource, effectsStaticMeshes);
            case CookedOutcome.NoMap:
                look.CookedKeyNoMap++; look.Sample("cooked key has no shipping map", where + note);
                break;
            case CookedOutcome.IdEmpty:
                look.CookedIdEmpty++; look.Sample("cooked ID empty", where);
                break;
            case CookedOutcome.OpenError:
                look.CookedOpenErrors++; look.Sample("cooked open/read error", where + note);
                break;
            case CookedOutcome.NotInDb:
                look.NotInDb++; look.Sample("no exact cooked export", where + note);
                break;
            case CookedOutcome.ExportMissing:
                look.CookedExportMissing++; look.Sample("no exact cooked export", where + note);
                break;
        }
        return (null, null, null);
    }

    private static void ProcessMaterial(ExportEntry export, LE3ShaderSourceSnapshot snapshot, MaterialShaderMap map,
        MaterialResource resource, TextureResolver resolver, ShippingShaderComparer shippingShaders, Stats stats, FirstShaderInfo first, int threads,
        string dumpDir, DumpCounter dump, InstanceTarget instance = null, InstanceCompileCache compileCache = null,
        bool? effectsOwnerSupportsStaticMeshes = null)
    {
        string where = export.InstancedFullPath + " @ " + Path.GetFileName(export.FileRef.FilePath);
        var sw = Stopwatch.StartNew();
        var graphPackage = (instance?.BaseMaterial ?? export).FileRef;
        var compiler = new MaterialShaderCompiler(instance == null ? new ResolvedMaterialCompilationInput(export)
            : new ResolvedMaterialCompilationInput(instance.BaseMaterial, instance.Key, requestedMaterialInstance: export),
            null, instance == null ? resolver.Get : texture => resolver.Get(texture, instance.CookedBaseFile, export.FileRef.FilePath), null,
            (path, className) => graphPackage.GetEntryOrAddImport(path, className, "Engine"));
        TranslationResult translation;
        try
        {
            translation = compiler.TranslateMaterialResourceHlsl(snapshot);
        }
        catch (Exception e)
        {
            stats.TranslateFailed++;
            AddGroup(stats.Failures, "translate(exception): " + Normalize(e.GetType().Name + " " + FirstLine(e.Message)), where);
            return;
        }
        AddMs(stats, "translate", sw);
        if (!translation.Success)
        {
            stats.TranslateFailed++;
            foreach (var key2 in (translation.Errors.Count == 0 ? new[] { "no HLSL produced" } : translation.Errors.ToArray()).Select(m => "translate: " + Normalize(m)).Distinct())
                AddGroup(stats.Failures, key2, where);
            return;
        }

        CompareResourceFields(stats, where, resource, translation, instance?.Chain, map, instance != null);
        if (ResourceOnly) { stats.FullyCompiled++; return; }

        sw.Restart();
        try
        {
            var uniform = CompareUniformExpressionsWithShaderMap(translation, map);
            if (uniform.MatchesExpectedUniformExpressions) stats.UniformMatch++;
            else
            {
                stats.UniformMismatch++;
                foreach (string difference in uniform.Differences)
                    stats.UniformDifferenceInventory.Add(where + ": " + difference);
                foreach (string error in uniform.Errors)
                    stats.UniformDifferenceInventory.Add(where + ": error: " + error);
                string firstDiff = uniform.Differences.Count > 0 ? uniform.Differences[0] : (uniform.Errors.Count > 0 ? "error: " + uniform.Errors[0] : "unknown");
                AddGroup(stats.UniformDiffPatterns, Normalize(firstDiff), where);
                if (stats.UniformExamples.Count < 5)
                    stats.UniformExamples.Add($"{where}: expected {uniform.ExpectedExpressionCount} translated {uniform.TranslatedExpressionCount}; {Trunc(firstDiff, 220)}");
            }
        }
        catch (Exception e)
        {
            stats.UniformNotComparable++;
            AddGroup(stats.Failures, "uniform-compare(exception): " + Normalize(e.GetType().Name + " " + FirstLine(e.Message)), where);
        }
        AddMs(stats, "uniform-compare", sw);

        sw.Restart();
        ShaderCompilePlan plan;
        try
        {
            Func<ResolvedMaterialCompilationInput, ShaderCompileTarget, bool?> resourceShouldCache =
                effectsOwnerSupportsStaticMeshes is bool supportsStatic
                    ? (_, target) => target.VertexFactoryTypeName != "FLocalVertexFactory" || supportsStatic
                    : null;
            plan = compiler.BuildKnownSubsetCompilePlan(translation, resource, materialResourceShouldCache: resourceShouldCache);
        }
        catch (Exception e)
        {
            stats.PlanFailed++;
            AddGroup(stats.Failures, "plan(exception): " + Normalize(e.GetType().Name + " " + FirstLine(e.Message)), where);
            return;
        }
        AddMs(stats, "plan", sw);
        if (!plan.Success)
        {
            stats.PlanFailed++;
            foreach (var key2 in (plan.Errors.Count == 0 ? new[] { "plan failed without message" } : plan.Errors.ToArray()).Select(m => "plan: " + Normalize(StripIdentity(m))).Distinct())
                AddGroup(stats.Failures, key2, where);
            return;
        }

        var membership = ComparePlannedPermutationsWithShaderMap(plan, map);
        if (membership.PlanSucceeded && membership.Errors.Count == 0 && membership.UnexpectedPermutations.Count == 0) stats.PlanSubsetOfShipping++;
        if (membership.MatchesExpectedPermutations) stats.MembershipMatch++;
        else
        {
            stats.MembershipMismatch++;
            stats.MissingPermutations += membership.MissingPermutations.Count;
            stats.UnexpectedPermutations += membership.UnexpectedPermutations.Count;
            foreach (var p in membership.MissingPermutations) Bump(stats.MissingByType, p.ShaderTypeName + (p.VertexFactoryTypeName == null ? "" : "/" + p.VertexFactoryTypeName));
            foreach (var p in membership.UnexpectedPermutations) Bump(stats.UnexpectedByType, p.ShaderTypeName + (p.VertexFactoryTypeName == null ? "" : "/" + p.VertexFactoryTypeName));
            if (stats.MembershipExamples.Count < 5)
                stats.MembershipExamples.Add($"{where}: planned {membership.PlannedPermutationCount} vs shipping {membership.ExpectedPermutationCount}; missing(from plan) {membership.MissingPermutations.Count} e.g. [{string.Join(", ", membership.MissingPermutations.Take(3).Select(Describe))}]; unexpected(plan-only) {membership.UnexpectedPermutations.Count} e.g. [{string.Join(", ", membership.UnexpectedPermutations.Take(3).Select(Describe))}]");
        }

        if (MembershipOnly) return;

        sw.Restart();
        var lookup = BuildShippingLookup(map);
        var outcomes = new JobOutcome[plan.Jobs.Count];
        var cachedJobs = compileCache?.ForMaterial(translation.MaterialHlsl);
        Parallel.For(0, plan.Jobs.Count, new ParallelOptions { MaxDegreeOfParallelism = threads }, i =>
        {
            outcomes[i] = ProcessJob(compiler, translation, plan.Jobs[i], snapshot, lookup, first, instance?.LocalShaders, shippingShaders, cachedJobs);
        });
        AddMs(stats, "compile+compare", sw);

        stats.JobsTotal += outcomes.Length;
        int compileFailures = 0, matchBytes = 0, matchDisasm = 0;
        foreach (var o in outcomes)
        {
            stats.JobKinds[o.Kind] = stats.JobKinds.GetValueOrDefault(o.Kind) + 1;
            if (o.BindError != null)
            {
                stats.BindFailedJobs++;
                AddGroup(stats.Failures, "bind: " + Normalize(o.BindError), where + $" [{o.ShaderType}{(o.VertexFactory == null ? "" : "/" + o.VertexFactory)}]");
            }
            switch (o.Kind)
            {
                case JobKind.CompileFailed:
                    compileFailures++;
                    Bump(stats.FailedCompileByType, o.ShaderType + (o.VertexFactory == null ? "" : "/" + o.VertexFactory));
                    AddGroup(stats.Failures, "compile: " + o.Detail, where + $" [{o.ShaderType}{(o.VertexFactory == null ? "" : "/" + o.VertexFactory)}]");
                    continue;
                case JobKind.IdenticalBytes: matchBytes++; matchDisasm++; break;
                case JobKind.IdenticalDisassembly: matchDisasm++; break;
                case JobKind.Different:
                    AddGroup(stats.DiffPatterns, o.Detail, $"{where} [{o.ShaderType}{(o.VertexFactory == null ? "" : "/" + o.VertexFactory)}]: {o.FirstDiffExample}");
                    if (o.SameOpcodeSequence) stats.DiffSameOpcodes++;
                    int dumpSlot = -1;
                    if (dumpDir != null && (dumpSlot = Interlocked.Increment(ref dump.N) - 1) < 8)
                    {
                        Directory.CreateDirectory(dumpDir);
                        string stem = Path.Combine(dumpDir, $"diff_{dumpSlot}_{Sanitize(export.ObjectName.Instanced)}_{Sanitize(o.ShaderType)}_{Sanitize(o.VertexFactory ?? "nonmesh")}");
                        File.WriteAllText(stem + "_ours.txt", o.OursDisasm ?? "");
                        File.WriteAllText(stem + "_shipping.txt", o.TheirsDisasm ?? "");
                        File.WriteAllText(stem + "_material.usf", translation.MaterialHlsl ?? "");
                    }
                    break;
                case JobKind.DisassemblyError:
                    AddGroup(stats.Failures, "disassembly: " + o.Detail, where);
                    break;
            }
            if (o.Kind is JobKind.IdenticalBytes or JobKind.IdenticalDisassembly or JobKind.Different)
            {
                if (o.OursInstr == o.TheirsInstr) stats.InstrEqual++;
                else if (o.OursInstr < o.TheirsInstr) stats.InstrOursLess++;
                else stats.InstrOursMore++;
            }
        }
        if (compileFailures == 0) stats.FullyCompiled++; else stats.CompilePartial++;
        if (outcomes.Any(o => o.Kind == JobKind.Different))
        {
            stats.MaterialsWithAnyDifferent++;
            stats.DifferentMaterialInventory.Add(where + $": {outcomes.Count(o => o.Kind == JobKind.Different)}/{outcomes.Length} jobs differ; " +
                outcomes.First(o => o.Kind == JobKind.Different).FirstDiffExample);
        }
        if (outcomes.Length > 0 && matchBytes == outcomes.Length) stats.MaterialsAllJobsMatchBytes++;
        if (outcomes.Length > 0 && matchDisasm == outcomes.Length)
        {
            stats.MaterialsAllJobsMatchDisasm++;
            if (stats.FullMatchExamples.Count < 5) stats.FullMatchExamples.Add(where + $" ({outcomes.Length} jobs)");
        }
    }

    private readonly record struct CompiledShader(ShaderCompilationResult Result, string Failure, Shader ConstructedShader, string BindError)
    {
        public static CompiledShader Compile(MaterialShaderCompiler compiler, TranslationResult translation,
            ShaderCompileJob job, LE3ShaderSourceSnapshot snapshot)
        {
            var result = compiler.CompileShader(job, snapshot);
            if (!result.Success)
                return new CompiledShader(result, Normalize(FirstErrorLine(result.Diagnostics)), null, null);
            Shader constructedShader = null;
            string bindError = null;
            if (CheckBindings)
            {
                try
                {
                    var constructed = compiler.ConstructKnownShader(translation, result);
                    if (!constructed.Success) bindError = string.Join("; ", constructed.Errors);
                    else constructedShader = constructed.Shader;
                }
                catch (Exception e)
                {
                    bindError = e.GetType().Name + ": " + FirstLine(e.Message);
                }
            }
            return new CompiledShader(result, null, constructedShader, bindError);
        }
    }

    private sealed class InstanceCompileCache
    {
        private const int MaterialCapacity = 192;
        private readonly Dictionary<string, LinkedListNode<(string Hlsl, ShaderJobCache Jobs)>> materials = new(StringComparer.Ordinal);
        private readonly LinkedList<(string Hlsl, ShaderJobCache Jobs)> order = new();

        public ShaderJobCache ForMaterial(string hlsl)
        {
            lock (materials)
            {
                if (materials.TryGetValue(hlsl, out var node))
                {
                    order.Remove(node);
                    order.AddLast(node);
                    return node.Value.Jobs;
                }
                if (materials.Count == MaterialCapacity)
                {
                    materials.Remove(order.First.Value.Hlsl);
                    order.RemoveFirst();
                }
                var jobs = new ShaderJobCache();
                materials.Add(hlsl, order.AddLast((hlsl, jobs)));
                return jobs;
            }
        }
    }

    private sealed class ShaderJobCache
    {
        private readonly ConcurrentDictionary<(ShaderCompileTarget Target, string Macros), CompiledShader> jobs = new();

        public CompiledShader GetOrCompile(MaterialShaderCompiler compiler, TranslationResult translation, ShaderCompileJob job, LE3ShaderSourceSnapshot snapshot)
        {
            var macros = new StringBuilder();
            foreach (var (name, value) in job.Macros)
                macros.Append(name.Length).Append(':').Append(name).Append(value?.Length ?? -1).Append(':').Append(value);
            return jobs.GetOrAdd((job.Target, macros.ToString()), _ => CompiledShader.Compile(compiler, translation, job, snapshot));
        }
    }

    private static JobOutcome ProcessJob(MaterialShaderCompiler compiler, TranslationResult translation, ShaderCompileJob job, LE3ShaderSourceSnapshot snapshot,
        Dictionary<string, ShippingShaderEntry> lookup, FirstShaderInfo first, ShaderCache localShaders, ShippingShaderComparer shippingShaders, ShaderJobCache cachedJobs)
    {
        string type = job.Target.ShaderTypeName, vf = job.Target.VertexFactoryTypeName;
        var outcome = new JobOutcome { ShaderType = type, VertexFactory = vf };
        CompiledShader compiled;
        try
        {
            compiled = cachedJobs?.GetOrCompile(compiler, translation, job, snapshot) ?? CompiledShader.Compile(compiler, translation, job, snapshot);
        }
        catch (Exception e)
        {
            outcome.Kind = JobKind.CompileFailed;
            outcome.Detail = "exception " + Normalize(e.GetType().Name + " " + FirstLine(e.Message));
            return outcome;
        }
        if (compiled.Failure != null)
        {
            outcome.Kind = JobKind.CompileFailed;
            outcome.Detail = compiled.Failure;
            return outcome;
        }
        var result = compiled.Result;
        outcome.OursInstr = result.InstructionCount;

        Shader constructedShader = compiled.ConstructedShader;
        if (compiled.BindError != null)
            outcome.BindError = compiled.BindError;

        string lookupKey = vf == null ? type : vf + "|" + type;
        if (!lookup.TryGetValue(lookupKey, out var shipping))
        {
            outcome.Kind = JobKind.NotInShippingMap;
            return outcome;
        }
        Shader localShaderObj = null;
        byte[] theirs = localShaders?.Shaders.TryGetValue(shipping.Guid, out localShaderObj) == true
            ? localShaderObj.ShaderByteCode : RefShaderCacheReader.GetShaderBytecode(MEGame.LE2, shipping.Guid);
        if (theirs == null || theirs.Length == 0)
        {
            outcome.Kind = JobKind.ShippingBytecodeMissing;
            return outcome;
        }
        if (CheckBindings && outcome.BindError == null && constructedShader != null && shippingShaders != null)
        {
            string bindDiff = shippingShaders.CompareBindings(constructedShader, localShaderObj, shipping.Guid);
            if (bindDiff != null) outcome.BindError = bindDiff;
        }
        first.OfferPair(result.Bytecode, theirs, type, vf);
        outcome.TheirsInstr = ReadStatInstructionCount(theirs) ?? -1;

        if (result.Bytecode.AsSpan().SequenceEqual(theirs))
        {
            outcome.Kind = JobKind.IdenticalBytes;
            return outcome;
        }
        List<string> a, b;
        try
        {
            outcome.OursDisasm = Disassemble(result.Bytecode);
            outcome.TheirsDisasm = Disassemble(theirs);
            a = NormalizeDisassembly(outcome.OursDisasm);
            b = NormalizeDisassembly(outcome.TheirsDisasm);
        }
        catch (Exception e)
        {
            outcome.Kind = JobKind.DisassemblyError;
            outcome.Detail = Normalize(e.GetType().Name + " " + FirstLine(e.Message));
            return outcome;
        }
        if (a.SequenceEqual(b))
        {
            outcome.Kind = JobKind.IdenticalDisassembly;
            outcome.OursDisasm = outcome.TheirsDisasm = null;
            return outcome;
        }
        outcome.Kind = JobKind.Different;
        outcome.SameOpcodeSequence = a.Select(Opcode).SequenceEqual(b.Select(Opcode));
        int n = Math.Min(a.Count, b.Count), idx = 0;
        while (idx < n && a[idx] == b[idx]) idx++;
        string la = idx < a.Count ? a[idx] : "<end of ours>", lb = idx < b.Count ? b[idx] : "<end of shipping>";
        outcome.FirstDiffExample = $"line {idx}: ours `{Trunc(la, 90)}` vs shipping `{Trunc(lb, 90)}` (ours {a.Count} lines, shipping {b.Count})";
        outcome.Detail = (outcome.SameOpcodeSequence ? "[same-opcodes] " : "[diff-opcodes] ") + "ours `" + PatternOf(la) + "` | shipping `" + PatternOf(lb) + "`";
        return outcome;
    }

    private sealed class ShippingIndex
    {
        public int TotalMaps, BaseMaps, DuplicateIds;
        public readonly Dictionary<Guid, MaterialShaderMap> ById = new();
        public readonly Dictionary<StaticParameterSet, MaterialShaderMap> ByStaticKey = new();

        public static ShippingIndex Build()
        {
            var index = new ShippingIndex();
            foreach (var (sps, map, err) in RefShaderCacheReader.EnumerateMaterialShaderMaps(MEGame.LE2))
            {
                if (err != null || map == null) continue;
                index.TotalMaps++;
                bool isBase = (sps.StaticSwitchParameters?.Length ?? 0) == 0 && (sps.StaticComponentMaskParameters?.Length ?? 0) == 0 &&
                              (sps.NormalParameters?.Length ?? 0) == 0 && (sps.TerrainWeightParameters?.Length ?? 0) == 0;
                if (!index.ByStaticKey.TryAdd(sps, map) && !isBase) index.DuplicateIds++;
                if (!isBase) continue;
                index.BaseMaps++;
                if (!index.ById.TryAdd(sps.BaseMaterialId, map)) index.DuplicateIds++;
            }
            return index;
        }
    }

    private sealed class ShippingShaderComparer : IDisposable
    {
        private readonly FileStream fs;
        private readonly IMEPackage refPkg;
        private readonly SerializingContainer reader;
        private readonly Dictionary<Guid, int> offsets;
        private readonly IMEPackage writePkg;

        public ShippingShaderComparer()
        {
            var readerType = typeof(RefShaderCacheReader);
            const BindingFlags priv = BindingFlags.NonPublic | BindingFlags.Static;
            RefShaderCacheReader.PopulateOffsets(MEGame.LE2);
            offsets = (Dictionary<Guid, int>)readerType.GetField("LE2ShaderOffsets", priv)!.GetValue(null)!;
            string cachePath = RefShaderCacheReader.ShaderFilePath(MEGame.LE2);
            fs = File.OpenRead(cachePath);
            refPkg = MEPackageHandler.OpenMEPackageFromStream(fs, quickLoad: true);
            readerType.GetMethod("ReadNames", priv)!.Invoke(null, [fs, refPkg]);
            reader = new SerializingContainer(fs, refPkg, true);
            writePkg = MEPackageHandler.CreateMemoryEmptyPackage("le2_shader_cmp.pcc", MEGame.LE2);
        }

        public Shader LoadShipping(Guid shippingGuid)
        {
            lock (this)
            {
                if (!offsets.TryGetValue(shippingGuid, out int byteCodeOffset)) return null;
                reader.ms.JumpTo(byteCodeOffset - 30);
                Shader theirs = null;
                reader.Serialize(ref theirs);
                return theirs;
            }
        }

        public string CompareBindings(Shader ours, Shader localShipping, Guid shippingGuid)
        {
            lock (this)
            {
                Shader theirs = localShipping;
                if (theirs == null)
                {
                    if (!offsets.TryGetValue(shippingGuid, out int byteCodeOffset)) return null;
                    reader.ms.JumpTo(byteCodeOffset - 30);
                    reader.Serialize(ref theirs);
                }
                if (theirs == null || theirs is UnparsedShader) return null;
                if (ours.GetType() != theirs.GetType())
                    return $"shader class mismatch: ours={ours.GetType().Name} ship={theirs.GetType().Name}";
                if (ours.ParameterMapCRC != theirs.ParameterMapCRC)
                    return $"ParameterMapCRC mismatch: ours=0x{ours.ParameterMapCRC:X8} ship=0x{theirs.ParameterMapCRC:X8}";
                if (ours.InstructionCount != theirs.InstructionCount)
                    return $"InstructionCount mismatch: ours={ours.InstructionCount} ship={theirs.InstructionCount}";
                if (ours.Platform != theirs.Platform || ours.Frequency != theirs.Frequency)
                    return $"target mismatch: ours=({ours.Platform},{ours.Frequency}) ship=({theirs.Platform},{theirs.Frequency})";

                byte[] a = SerializeNormalized(ours, ours.VertexFactoryType);
                byte[] b = SerializeNormalized(theirs, ours.VertexFactoryType);
                if (a.AsSpan().SequenceEqual(b)) return null;
                int firstDiff = 0;
                int minLen = Math.Min(a.Length, b.Length);
                while (firstDiff < minLen && a[firstDiff] == b[firstDiff]) firstDiff++;
                string oursHex = BitConverter.ToString(a, firstDiff, Math.Min(16, a.Length - firstDiff));
                string shipHex = BitConverter.ToString(b, firstDiff, Math.Min(16, b.Length - firstDiff));
                return $"serialized shader binding diff at byte {firstDiff} (ours {a.Length}B [{oursHex}] vs ship {b.Length}B [{shipHex}], type={ours.GetType().Name})";
            }
        }

        private byte[] SerializeNormalized(Shader shader, NameReference? canonicalVfType)
        {
            var clone = shader.Clone();
            clone.Guid = Guid.Empty;
            clone.ShaderByteCode = [];
            ZeroUnboundShaderParameters(clone, canonicalVfType);
            using var ms = new MemoryStream();
            var sc = new SerializingContainer(ms, writePkg, isLoading: false);
            sc.Serialize(ref clone);
            return ms.ToArray();
        }

        private static void ZeroUnboundShaderParameters(object obj, NameReference? canonicalVfType)
        {
            if (obj == null) return;
            var t = obj.GetType();
            if (t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(Guid) || t == typeof(NameReference) || t == typeof(byte[]))
                return;
            if (obj is Array arr)
            {
                for (int i = 0; i < arr.Length; i++)
                {
                    object el = arr.GetValue(i);
                    if (el == null) continue;
                    object cleaned = CleanValue(el);
                    if (!ReferenceEquals(cleaned, el)) arr.SetValue(cleaned, i);
                }
                return;
            }
            for (var cur = t; cur != null && cur != typeof(object); cur = cur.BaseType)
            {
                foreach (var f in cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (f.IsInitOnly) continue;
                    object val = f.GetValue(obj);
                    if (val == null) continue;
                    object cleaned = CleanValue(val);
                    if (f.FieldType.IsValueType || !ReferenceEquals(cleaned, val))
                        f.SetValue(obj, cleaned);
                }
            }

            object CleanValue(object val)
            {
                if (val is FShaderParameter sp)
                    return sp.NumBytes == 0 ? default(FShaderParameter) : sp;
                if (val is FShaderResourceParameter srp)
                    return srp.NumResources == 0 ? default(FShaderResourceParameter) : srp;
                if (val is FVertexFactoryParameterRef vfr)
                {
                    // RefShaderCache deduplicates shaders with identical bytecode & ParameterMapCRC across
                    // sibling vertex factories sharing the same parameter class (e.g. FLocalVertexFactory /
                    // FLocalVertexFactoryApex, FFluidVertexFactory / FFluidTessellationVertexFactory).
                    if (canonicalVfType is { } vf && vfr.VertexFactoryType != vf)
                        vfr.VertexFactoryType = vf;
                    ZeroUnboundShaderParameters(vfr.Parameters, canonicalVfType);
                    return vfr;
                }
                var vt = val.GetType();
                if (vt.IsValueType)
                {
                    if (vt.IsPrimitive || vt.IsEnum || vt == typeof(Guid) || vt == typeof(NameReference)) return val;
                    object boxed = val;
                    ZeroUnboundShaderParameters(boxed, canonicalVfType);
                    return boxed;
                }
                ZeroUnboundShaderParameters(val, canonicalVfType);
                return val;
            }
        }

        public void Dispose()
        {
            writePkg.Dispose();
            refPkg.Dispose();
            fs.Dispose();
        }
    }

    private enum CookedOutcome { NotInDb = 0, ExportMissing = 1, OpenError = 2, IdEmpty = 3, NoMap = 4, Hit = 5 }

    private sealed class CookedResolver : IDisposable
    {
        private readonly Dictionary<string, List<string>> objectFiles = new(StringComparer.OrdinalIgnoreCase);
        private readonly string gameRoot;
        private readonly MaterialGraphArchive archive;
        private readonly Dictionary<string, string> installedFiles;
        private readonly HashSet<string> installedPaths;
        private readonly Dictionary<string, IMEPackage> cache = new(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<string> order = new();
        public string SampleRelativePath;
        public int CandidateFilesTotal, MaterialsWithMultipleFiles, DistinctOpened;
        public int FlagOverlayMaterials, FlagOverlayCount;
        public readonly ConcurrentDictionary<string, int> FlagOverlayNames = new();
        private static readonly bool OverlayCookedFlags = Environment.GetEnvironmentVariable("LE2_PARITY_COOKED_FLAGS") != "0";

        public CookedResolver(string gameRoot, MaterialGraphArchive archive)
        {
            this.gameRoot = gameRoot;
            this.archive = archive;
            installedFiles = MELoadedFiles.GetFilesLoadedInGame(MEGame.LE2, gameRootOverride: gameRoot, includeModDLC: false)
                .Where(pair => pair.Key.EndsWith(".pcc", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(pair => pair.Key, pair => Path.GetFullPath(pair.Value), StringComparer.OrdinalIgnoreCase);
            installedPaths = installedFiles.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);

            string cacheDb = Environment.GetEnvironmentVariable("LE2_PARITY_OBJDB") ?? Path.Combine(Path.GetTempPath(), "le2_parity_objidx.txt");
            if (File.Exists(cacheDb))
            {
                foreach (string line in File.ReadLines(cacheDb))
                {
                    int tab = line.IndexOf('\t');
                    if (tab <= 0) continue;
                    string objPath = line[..tab];
                    var files = line[(tab + 1)..].Split('|', StringSplitOptions.RemoveEmptyEntries)
                        .Where(installedPaths.Contains).ToList();
                    if (files.Count > 0) objectFiles[objPath] = files;
                }
            }
            else
            {
                var bag = new ConcurrentDictionary<string, ConcurrentBag<string>>(StringComparer.OrdinalIgnoreCase);
                Parallel.ForEach(installedPaths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase),
                    new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, path =>
                {
                    using IMEPackage package = MEPackageHandler.UnsafePartialLoad(path, _ => false);
                    foreach (var e in package.Exports)
                    {
                        if (e.IsDefaultObject) continue;
                        if (e.ClassName is "Material" or "DecalMaterial" || e.IsA("Texture") || e.IsA("Font"))
                            bag.GetOrAdd(e.MemoryFullPath, _ => []).Add(path);
                    }
                });
                foreach (var (objPath, files) in bag)
                    objectFiles[objPath] = files.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(cacheDb))!);
                    using var writer = new StreamWriter(cacheDb, false, Encoding.UTF8);
                    foreach (var (objPath, files) in objectFiles.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
                        writer.WriteLine($"{objPath}\t{string.Join('|', files)}");
                }
                catch { }
            }
        }

        public string FindInstalledFile(string fileName) => installedFiles.GetValueOrDefault(fileName);
        public IEnumerable<string> InstalledPackages => installedPaths;

        public ExportEntry ResolveParent(ImportEntry parent, PackageCache imports)
        {
            var export = EntryImporter.ResolveImport(parent, imports, unsafeLoad: true, localDirFiles: [],
                unsafeLoadDelegate: IsMaterialExport, fileResolver: (fileName, cache) =>
                    cache.GetCachedPackage(FindInstalledFile(fileName),
                        openPackageMethod: path => MEPackageHandler.UnsafePartialLoad(path, IsMaterialExport)));
            return export != null && installedPaths.Contains(export.FileRef.FilePath) ? export : null;
        }

        private IEnumerable<string> FindIndexedFiles(string objectPath) =>
            objectFiles.TryGetValue(objectPath, out var files) ? files : [];

        public IEnumerable<string> FindTextureDonorFiles(string objectPath)
        {
            lock (this)
                return FindIndexedFiles(objectPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        public (CookedOutcome Outcome, MaterialShaderMap Map, MaterialResource Resource, bool? EffectsOwnerSupportsStaticMeshes, string Note) Resolve(ExportEntry export, ShippingIndex index)
        {
            lock (this)
            {
                string ifp = export.InstancedFullPath;
                string sourceFile = Path.GetFileName(export.FileRef.FilePath ?? "");
                string qualifiedPath = $"{export.FileRef.FileNameNoExtension}.{ifp}";
                var files = new[] { FindInstalledFile(sourceFile) }.Where(path => path != null).Concat(FindIndexedFiles(qualifiedPath))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (files.Count == 0) return (CookedOutcome.NotInDb, null, null, null, "");
                SampleRelativePath ??= files[0];
                CandidateFilesTotal += files.Count;
                if (files.Count > 1) MaterialsWithMultipleFiles++;
                var ordered = files.OrderByDescending(f => string.Equals(Path.GetFileName(f), sourceFile, StringComparison.OrdinalIgnoreCase))
                    .ThenBy(f => f, StringComparer.OrdinalIgnoreCase);
                var best = CookedOutcome.ExportMissing;
                string note = "";
                foreach (string full in ordered)
                {
                    IMEPackage package;
                    try { package = Open(full); }
                    catch (Exception e)
                    {
                        best = (CookedOutcome)Math.Max((int)best, (int)CookedOutcome.OpenError);
                        note = $" [{Path.GetFileName(full)}: {e.GetType().Name}]";
                        continue;
                    }
                    var cookedExport = package.FindExport(qualifiedPath, export.ClassName) ?? package.FindExport(ifp, export.ClassName);
                    if (cookedExport == null) continue;
                    if (!string.Equals(cookedExport.MemoryFullPath, qualifiedPath, StringComparison.OrdinalIgnoreCase)) continue;
                    MaterialResource resource;
                    try { resource = ObjectBinary.From<Material>(cookedExport).SM3MaterialResource; }
                    catch (Exception e)
                    {
                        best = (CookedOutcome)Math.Max((int)best, (int)CookedOutcome.OpenError);
                        note = $" [{Path.GetFileName(full)} binary: {e.GetType().Name}]";
                        continue;
                    }
                    if (resource == null || resource.ID == Guid.Empty) { best = (CookedOutcome)Math.Max((int)best, (int)CookedOutcome.IdEmpty); continue; }
                    Guid id = resource.ID;
                    if (index.ById.TryGetValue(id, out var map))
                    {
                        PrepareGraph(cookedExport, export, resource);
                        RecordShippingTexturePaths(resource, cookedExport.FileRef);
                        bool? effectsStatic = cookedExport.Parent is ExportEntry effOwner && effOwner.IsA("RvrEffectsMaterialUser")
                            ? effOwner.GetProperties().GetProp<BoolProperty>("m_bSupportsStaticMeshes")?.Value == true
                            : null;
                        return (CookedOutcome.Hit, map, resource, effectsStatic, $" [cooked {Path.GetFileName(full)}, id {id}]");
                    }
                    best = (CookedOutcome)Math.Max((int)best, (int)CookedOutcome.NoMap);
                    note = $" [cooked {Path.GetFileName(full)}, id {id}]";
                }
                return (best, null, null, null, note);
            }
        }

        public void PrepareGraph(ExportEntry cookedBase, ExportEntry graph, MaterialResource baseResource)
        {
            if (baseResource != null) archive.ResolveLocalTextureGroups(graph, cookedBase, baseResource);
            if (OverlayCookedFlags) OverlayUsageFlags(cookedBase, graph);
        }

        private void OverlayUsageFlags(ExportEntry cookedExport, ExportEntry graph)
        {
            static bool IsUsageFlag(string name) => name.StartsWith("bUsedWith", StringComparison.Ordinal) || name == "bUsedAsSpecialEngineMaterial";
            var cookedProps = cookedExport.GetProperties();
            var graphProps = graph.GetProperties();
            var names = cookedProps.OfType<BoolProperty>().Select(p => p.Name.Name)
                .Concat(graphProps.OfType<BoolProperty>().Select(p => p.Name.Name)).Where(IsUsageFlag).Distinct().ToList();
            int changed = 0;
            foreach (string name in names)
            {
                bool cookedValue = cookedProps.GetProp<BoolProperty>(name)?.Value == true;
                bool graphValue = graphProps.GetProp<BoolProperty>(name)?.Value == true;
                if (cookedValue == graphValue) continue;
                graphProps.AddOrReplaceProp(new BoolProperty(cookedValue, name));
                FlagOverlayNames.AddOrUpdate($"{name}={cookedValue}", 1, (_, n) => n + 1);
                changed++;
            }
            if (changed == 0) return;
            graph.WriteProperties(graphProps);
            Interlocked.Increment(ref FlagOverlayMaterials);
            Interlocked.Add(ref FlagOverlayCount, changed);
        }

        private IMEPackage Open(string path)
        {
            if (cache.TryGetValue(path, out var p)) return p;
            p = MEPackageHandler.UnsafePartialLoad(path, e => e.ClassName is "Material" or "DecalMaterial" or "RvrEffectsMaterialUser");
            DistinctOpened++;
            cache[path] = p;
            order.Enqueue(path);
            while (order.Count > 12)
            {
                string old = order.Dequeue();
                if (cache.Remove(old, out var oldPackage)) oldPackage.Dispose();
            }
            return p;
        }

        public void Dispose()
        {
            foreach (var p in cache.Values) p.Dispose();
            cache.Clear();
        }
    }

    private readonly record struct ShippingShaderEntry(Guid Guid);

    private static Dictionary<string, ShippingShaderEntry> BuildShippingLookup(MaterialShaderMap map)
    {
        var d = new Dictionary<string, ShippingShaderEntry>(StringComparer.Ordinal);
        foreach (var pair in map.Shaders)
            if (pair.Value != null) d.TryAdd(pair.Key.Instanced, new ShippingShaderEntry(pair.Value.Id));
        if (map.MeshShaderMaps != null)
            foreach (var mesh in map.MeshShaderMaps)
                foreach (var pair in mesh.Shaders)
                    if (pair.Value != null) d.TryAdd(mesh.VertexFactoryType.Instanced + "|" + pair.Key.Instanced, new ShippingShaderEntry(pair.Value.Id));
        return d;
    }

    private static string Disassemble(byte[] bytecode)
    {
        using var bc = new global::SharpDX.D3DCompiler.ShaderBytecode(bytecode);
        return bc.Disassemble();
    }

    private static List<string> NormalizeDisassembly(string text) =>
        text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("//", StringComparison.Ordinal)).ToList();

    private static string Opcode(string line)
    {
        int i = 0;
        while (i < line.Length && !char.IsWhiteSpace(line[i])) i++;
        return line[..i];
    }

    private static readonly Regex NumberRx = new(@"-?\d+(\.\d+)?([eE][+-]?\d+)?", RegexOptions.Compiled);
    private static string PatternOf(string line) => Trunc(NumberRx.Replace(line, "#"), 90);

    private static List<(string Tag, int Offset, int Size)> ReadChunks(byte[] dxbc)
    {
        var list = new List<(string, int, int)>();
        if (dxbc.Length < 32 || dxbc[0] != 'D' || dxbc[1] != 'X' || dxbc[2] != 'B' || dxbc[3] != 'C') return list;
        int count = BitConverter.ToInt32(dxbc, 28);
        for (int i = 0; i < count && 32 + i * 4 + 4 <= dxbc.Length; i++)
        {
            int off = BitConverter.ToInt32(dxbc, 32 + i * 4);
            if (off < 0 || off + 8 > dxbc.Length) break;
            list.Add((Encoding.ASCII.GetString(dxbc, off, 4), off + 8, BitConverter.ToInt32(dxbc, off + 4)));
        }
        return list;
    }

    private static int? ReadStatInstructionCount(byte[] dxbc)
    {
        foreach (var (tag, off, size) in ReadChunks(dxbc))
            if (tag == "STAT" && size >= 4 && off + 4 <= dxbc.Length) return BitConverter.ToInt32(dxbc, off);
        return null;
    }

    private sealed class FirstShaderInfo
    {
        private readonly object gate = new();
        public byte[] Shipping, Ours;
        public string ShippingName;
        public void OfferPair(byte[] ours, byte[] shipping, string type, string vf)
        {
            lock (gate) { if (Shipping == null) { Shipping = shipping; Ours = ours; ShippingName = type + (vf == null ? "" : "/" + vf); } }
        }
    }

    private sealed class TextureResolver : IDisposable
    {
        private readonly string folder;
        private readonly Func<string, IEnumerable<string>> findDonorFiles;
        private readonly Func<string, string> findPrimaryFile;
        private readonly Dictionary<string, TextureMetadataReader> readers = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(string FullPath, bool Cube), TextureCompilationMetadata> resolvedCache = new();
        private readonly Queue<string> order = new();
        private readonly HashSet<string> missingPackages = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, int> Outcomes = new();
        public readonly List<string> MetadataErrors = new();
        public readonly List<string> MissingMetadataRequests = new();

        public TextureResolver(string folder, Func<string, IEnumerable<string>> findDonorFiles = null, Func<string, string> findPrimaryFile = null)
        {
            this.folder = Path.GetFullPath(folder);
            this.findDonorFiles = findDonorFiles;
            this.findPrimaryFile = findPrimaryFile ?? (name => Path.Combine(this.folder, name));
        }

        private void Count(string what) => Outcomes[what] = Outcomes.GetValueOrDefault(what) + 1;

        public TextureCompilationMetadata Get(IEntry texture) => Get(texture, null, null);

        public TextureCompilationMetadata Get(IEntry texture, string cookedBaseFile, string cookedInstanceFile)
        {
            lock (this) return GetCore(texture, cookedBaseFile, cookedInstanceFile);
        }

        private TextureCompilationMetadata GetCore(IEntry texture, string cookedBaseFile, string cookedInstanceFile)
        {
            try
            {
                bool cube = GetMaterialTextureDimension(texture) == TextureDimension.TextureCube;
                var defaultMeta = new TextureCompilationMetadata(cube ? TextureDimension.TextureCube : TextureDimension.Texture2D);
                if (texture is ExportEntry local)
                {
                    if (GetMaterialTextureDimension(local) != null)
                    {
                        Count("local export read");
                        return WithFlipBookScale(TextureCompilationMetadata.FromExport(local), local);
                    }
                    Count("local non-Texture2D (default metadata): " + local.ClassName);
                    return defaultMeta;
                }
                var import = (ImportEntry)texture;
                IEntry top = import;
                while (top.Parent != null) top = top.Parent;
                string package = top.ObjectName.Instanced;
                string full = import.InstancedFullPath;
                if (cookedBaseFile == null && cookedInstanceFile == null && resolvedCache.TryGetValue((full.ToLowerInvariant(), cube), out var cachedMeta))
                {
                    Count("import cache hit");
                    return cachedMeta;
                }
                string inner = full.StartsWith(package + ".", StringComparison.OrdinalIgnoreCase) ? full[(package.Length + 1)..] : full;
                string primaryPath = findPrimaryFile(package + ".pcc");
                var primary = primaryPath == null ? null : ReadImportCandidate(primaryPath, full, inner, cube, primary: true);
                if (primary != null) { Count("import read ok"); if (cookedBaseFile == null && cookedInstanceFile == null) resolvedCache[(full.ToLowerInvariant(), cube)] = primary; return primary; }
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (primaryPath != null) seen.Add(primaryPath);
                foreach (string path in new[] { cookedBaseFile, cookedInstanceFile })
                {
                    if (path == null || !seen.Add(path)) continue;
                    var metadata = ReadImportCandidate(path, full, inner, cube, primary: false);
                    if (metadata == null) continue;
                    Count("import read ok (instance or base package)");
                    return metadata;
                }
                foreach (string donorPath in findDonorFiles?.Invoke(full) ?? [])
                {
                    string candidatePath = Path.GetFullPath(donorPath);
                    if (!seen.Add(candidatePath)) continue;
                    var metadata = ReadImportCandidate(candidatePath, full, inner, cube, primary: false);
                    if (metadata == null) continue;
                    Count("import read ok (object DB donor)");
                    if (cookedBaseFile == null && cookedInstanceFile == null) resolvedCache[(full.ToLowerInvariant(), cube)] = metadata;
                    return metadata;
                }
                Count("import: no authoritative metadata donor");
                MissingMetadataRequests.Add($"{full} ({import.ClassName}) requested by {Path.GetFileName(import.FileRef.FilePath)}; candidate packages: " +
                    string.Join(", ", seen.OrderBy(path => path, StringComparer.OrdinalIgnoreCase)));
                return null;
            }
            catch (Exception e)
            {
                Count("error " + e.GetType().Name);
                if (MetadataErrors.Count < 5) MetadataErrors.Add(texture?.InstancedFullPath + ": " + e);
                return null;
            }
        }

        private TextureCompilationMetadata ReadImportCandidate(string path, string full, string inner, bool cube, bool primary)
        {
            var reader = GetReader(path);
            if (reader == null) { Count(primary ? "import: source package unavailable" : "donor: unavailable package"); return null; }
            var export = reader.Package.FindExport(full) ?? (primary ? reader.Package.FindExport(inner) : null);
            if (export == null) { Count("import: export not found in package"); return null; }
            if (GetMaterialTextureDimension(export) != (cube ? TextureDimension.TextureCube : TextureDimension.Texture2D))
            { Count("import: incompatible texture class " + export.ClassName); return null; }
            try
            {
                return WithFlipBookScale(reader.Read(export), export, reader);
            }
            catch (Exception exception)
            {
                Count("donor metadata error " + exception.GetType().Name);
                if (MetadataErrors.Count < 5) MetadataErrors.Add(full + " @ " + path + ": " + exception);
                return null;
            }
        }

        private TextureCompilationMetadata WithFlipBookScale(TextureCompilationMetadata meta, ExportEntry texture,
            TextureMetadataReader reader = null)
        {
            if (meta == null || meta.FlipBookScale != null || !texture.IsA("TextureFlipBook")) return meta;
            PropertyCollection props;
            if (reader == null) props = texture.GetProperties();
            else
            {
                using var data = reader.Package.OpenExportDataStream(texture);
                data.Position = texture.GetPropertyStart();
                props = PropertyCollection.ReadProps(texture, data, texture.ClassName, includeNoneProperty: true,
                    entry: texture.IsDefaultObject ? texture.Class : texture);
            }
            static float ImageCount(Property p) => p switch { IntProperty i => i.Value, ByteProperty b => b.Value, FloatProperty f => f.Value, _ => 1 };
            float h = ImageCount(props.GetProp<Property>("HorizontalImages")), v = ImageCount(props.GetProp<Property>("VerticalImages"));
            Count("flipbook scale derived");
            return new TextureCompilationMetadata(meta.Dimension, meta.CompressionSettings, meta.UnpackMin, meta.UnpackMax,
                new System.Numerics.Vector2(1f / h, 1f / v), meta.Format);
        }

        private TextureMetadataReader GetReader(string path)
        {
            if (readers.TryGetValue(path, out var r)) return r;
            if (missingPackages.Contains(path)) return null;
            if (!File.Exists(path)) { missingPackages.Add(path); return null; }
            try { r = TextureMetadataReader.Open(path); }
            catch { missingPackages.Add(path); return null; }
            readers[path] = r;
            order.Enqueue(path);
            while (order.Count > 24)
            {
                string old = order.Dequeue();
                if (readers.Remove(old, out var oldReader)) oldReader.Dispose();
            }
            return r;
        }

        public void Dispose()
        {
            foreach (var r in readers.Values) r.Dispose();
            readers.Clear();
        }
    }

    private static string BuildReport(Stats look, Stats compared, FirstShaderInfo first, TextureResolver resolver, CookedResolver cooked,
        string mode, int packagesPlanned, TimeSpan elapsed, long setupMs,
        ShippingIndex index, bool budgetHit, int threads, string gameRoot, bool partial, bool instanceMode, int archiveMaterialCount)
    {
        var sb = new StringBuilder();
        sb.AppendLine("LE2 OFFLINE COMPILER vs SHIPPING SHADER MAPS - PARITY REPORT" + (partial ? "  [PARTIAL SNAPSHOT - run still in progress]" : ""));
        sb.AppendLine($"Game: {gameRoot}  compile threads/material: {threads}  scope: {mode}");
        sb.AppendLine($"Elapsed {elapsed.TotalMinutes:F1} min (setup {setupMs} ms){(budgetHit ? "  [STOPPED: time budget reached]" : "")}");
        sb.AppendLine($"Reference shader maps: {index.TotalMaps} ({index.BaseMaps} base; duplicate keys {index.DuplicateIds}). Archived base graphs: {archiveMaterialCount}.");
        var phases = new Dictionary<string, long>();
        foreach (var st in new[] { look, compared }) foreach (var p in st.PhaseMs) phases[p.Key] = phases.GetValueOrDefault(p.Key) + p.Value;
        sb.AppendLine($"{(instanceMode ? "Cooked packages" : "Graph blocks")} processed {look.Packages}/{packagesPlanned} (open failures {look.PackagesFailedToOpen}); phase ms: " +
                      string.Join(", ", phases.OrderByDescending(p => p.Value).Select(p => $"{p.Key} {p.Value}")));
        sb.AppendLine();

        sb.AppendLine("== MATERIAL LOOKUP ==");
        sb.AppendLine($"{(instanceMode ? "Static instances" : "Materials")} examined: {look.Materials}   exact key and graph: {compared.Materials}   excluded: {look.Materials - compared.Materials}");
        if (instanceMode)
        {
            sb.AppendLine($"  shader maps compared: seek-free {look.InstanceLocalMaps}; reference {look.ExactHit - look.InstanceLocalMaps}");
            sb.AppendLine($"  exclusions: no shipping map {look.CookedKeyNoMap}; invalid static key {look.CookedIdEmpty}; parent unresolved {look.InstanceParentMissing}; base graph absent {look.InstanceGraphMissing}; lookup errors {look.Exceptions}");
        }
        else
        {
            sb.AppendLine($"  cooked-copy path: exact-key hit {look.ExactHit}; object not in DB {look.NotInDb}; cooked export missing {look.CookedExportMissing}; cooked ID empty {look.CookedIdEmpty}; cooked key with no shipping map {look.CookedKeyNoMap}; cooked open/read errors {look.CookedOpenErrors}");
            sb.AppendLine($"  object DB: sample \"{cooked.SampleRelativePath}\"; materials in >1 file {cooked.MaterialsWithMultipleFiles}; distinct cooked packages opened {cooked.DistinctOpened}");
        }
        sb.AppendLine($"  cooked usage-flag overlay: {cooked.FlagOverlayMaterials} materials, {cooked.FlagOverlayCount} flags; top: " +
            string.Join(", ", cooked.FlagOverlayNames.OrderByDescending(x => x.Value).Take(8).Select(x => $"{x.Key} x{x.Value}")));
        foreach (var kv in look.Samples.OrderBy(k => k.Key)) foreach (var t in kv.Value.Take(2)) sb.AppendLine($"    sample [{kv.Key}]: {Trunc(t, 170)}");
        foreach (var g in look.Failures) sb.AppendLine($"  lookup/harness failure x{g.Value.Count}: {g.Key} e.g. {Trunc(g.Value.Example, 120)}");
        sb.AppendLine("  Texture metadata resolution: " + string.Join("; ", resolver.Outcomes.OrderByDescending(p => p.Value).Select(p => $"{p.Key} {p.Value}")));
        foreach (string error in resolver.MetadataErrors) sb.AppendLine("    metadata error: " + error);
        foreach (string request in resolver.MissingMetadataRequests.Take(30)) sb.AppendLine("    unresolved texture: " + request);
        if (resolver.MissingMetadataRequests.Count > 30) sb.AppendLine($"    ... and {resolver.MissingMetadataRequests.Count - 30} more unresolved textures");
        sb.AppendLine();

        AppendGroup(sb, "EXACT COOKED KEY", compared, 15, 10);

        sb.AppendLine("== COMPLETE DIFFERING-MATERIAL INVENTORY ==");
        foreach (var row in compared.DifferentMaterialInventory.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) sb.AppendLine("  exact: " + row);
        sb.AppendLine("== COMPLETE ORDERED-UNIFORM DIFFERENCE INVENTORY ==");
        foreach (var row in compared.UniformDifferenceInventory.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) sb.AppendLine("  exact: " + row);

        return sb.ToString();
    }

    private static void AppendGroup(StringBuilder sb, string title, Stats s, int topFailures, int topDiffs)
    {
        sb.AppendLine($"=========== {title} ===========");
        sb.AppendLine($"Materials: {s.Materials}; harness exceptions {s.Exceptions}");
        sb.AppendLine($"  translate failed: {s.TranslateFailed}; plan failed: {s.PlanFailed}; planned & compiled: {s.FullyCompiled + s.CompilePartial} (all jobs compiled {s.FullyCompiled}, some job failed {s.CompilePartial})");
        if (CheckBindings) sb.AppendLine($"  bind failed jobs: {s.BindFailedJobs}");
        sb.AppendLine($"  uniform arrays: match {s.UniformMatch}, mismatch {s.UniformMismatch}, not comparable {s.UniformNotComparable}");
        sb.AppendLine($"  required set present (plan subset of shipping): {s.PlanSubsetOfShipping}; plan-only permutations {s.UnexpectedPermutations}");
        sb.AppendLine($"  membership: match {s.MembershipMatch}, mismatch {s.MembershipMismatch} (shipping-only permutations {s.MissingPermutations}; plan-only {s.UnexpectedPermutations})");
        sb.AppendLine($"  materials with every job byte-identical {s.MaterialsAllJobsMatchBytes}; every job identical incl. disassembly {s.MaterialsAllJobsMatchDisasm}; with >=1 different job {s.MaterialsWithAnyDifferent}");
        sb.AppendLine($"  per-job bytecode ({s.JobsTotal} jobs): " + string.Join(", ", Enum.GetValues<JobKind>().Select(k => $"{k} {s.JobKinds.GetValueOrDefault(k)}")));
        sb.AppendLine($"  instruction counts over compared pairs: equal {s.InstrEqual}, ours fewer {s.InstrOursLess}, ours more {s.InstrOursMore}; different pairs with same opcode sequence {s.DiffSameOpcodes}");
        sb.AppendLine("  Resource fields (installer view):");
        foreach (var kv in s.ResourceFields.OrderBy(k => k.Key, StringComparer.Ordinal)) sb.AppendLine($"    {kv.Key}: {kv.Value}");
        WriteGroups(sb, s.ResourceFieldExamples, 12);
        sb.AppendLine("  Top failure groups (materials; compile = jobs):");
        WriteGroups(sb, s.Failures, topFailures);
        sb.AppendLine("  Membership mismatch examples:");
        foreach (var e in s.MembershipExamples) sb.AppendLine("    " + Trunc(e, 330));
        sb.AppendLine("    top shipping-only: " + string.Join("; ", s.MissingByType.OrderByDescending(p => p.Value).Take(8).Select(p => $"{p.Key} x{p.Value}")));
        sb.AppendLine("    top plan-only: " + string.Join("; ", s.UnexpectedByType.OrderByDescending(p => p.Value).Take(8).Select(p => $"{p.Key} x{p.Value}")));
        sb.AppendLine("  Uniform mismatch patterns:");
        foreach (var e in s.UniformExamples.Take(3)) sb.AppendLine("    " + Trunc(e, 260));
        WriteGroups(sb, s.UniformDiffPatterns, 8);
        sb.AppendLine("  'Different' bytecode - most common first-differing-line patterns:");
        WriteGroups(sb, s.DiffPatterns, topDiffs);
        sb.AppendLine();
    }

    private static void WriteGroups(StringBuilder sb, Dictionary<string, Group> groups, int top)
    {
        if (groups.Count == 0) { sb.AppendLine("  (none)"); return; }
        foreach (var g in groups.OrderByDescending(p => p.Value.Count).Take(top))
        {
            sb.AppendLine($"  {g.Value.Count,6}x {Trunc(g.Key, 230)}");
            sb.AppendLine($"          e.g. {Trunc(g.Value.Example, 260)}");
        }
        if (groups.Count > top) sb.AppendLine($"  ... and {groups.Count - top} more groups");
    }

    private static string StripIdentity(string message)
    {
        int i = message.IndexOf(": ", StringComparison.Ordinal);
        return i > 0 && message[..i].Contains(" / ", StringComparison.Ordinal) ? message[(i + 2)..] : message;
    }

    private static string Describe(ShaderPermutationIdentity p) => p.ShaderTypeName + (p.VertexFactoryTypeName == null ? "" : "/" + p.VertexFactoryTypeName);
    private static void AddMs(Stats s, string phase, Stopwatch sw) => s.PhaseMs[phase] = s.PhaseMs.GetValueOrDefault(phase) + sw.ElapsedMilliseconds;

    private static void CompareResourceFields(Stats stats, string where, MaterialResource shipping, TranslationResult t,
        IReadOnlyList<ExportEntry> instanceChain, MaterialShaderMap map, bool isInstance)
    {
        void Check(string field, object ours, object ship)
        {
            bool same = Equals(ours, ship);
            Bump(stats.ResourceFields, field + (same ? ": match" : ": mismatch"));
            if (!same) AddGroup(stats.ResourceFieldExamples, $"{field}: ours {ours} shipping {ship}", where);
        }
        var built = MaterialResourceBuilder.Build(t, shipping.ID);
        Check("bit0 SceneColor", built.bUsesSceneColor, shipping.bUsesSceneColor);
        Check("bit1 SceneDepth", built.bUsesSceneDepth, shipping.bUsesSceneDepth);
        Check("bit2 Time", built.bUsesDynamicParameter, shipping.bUsesDynamicParameter);
        Check("bit3 DynamicParameter", built.bUsesLightmapUVs, shipping.bUsesLightmapUVs);
        Check("bit4 LightmapUVs", built.bUsesMaterialVertexPositionOffset, shipping.bUsesMaterialVertexPositionOffset);
        Check("bit5 WPO connected", built.bUsesVertexColor, shipping.bUsesVertexColor);
        Check("NumUserTexCoords", built.NumUserTexCoords, shipping.NumUserTexCoords);
        Check("UsingTransforms", built.UsingTransforms, shipping.UsingTransforms);
        if (!isInstance)
            Check("ID is map BaseMaterialId", true, map.StaticParameters?.BaseMaterialId == shipping.ID);
        else
            Check("instance ID non-empty", true, shipping.ID != Guid.Empty);
        Check("MaxTextureDependencyLength", built.MaxTextureDependencyLength, shipping.MaxTextureDependencyLength);
        static string Lookups(MaterialResource r) => string.Join(" ", (r.TextureLookups ?? [])
            .Select(l => $"({l.TexCoordIndex},{l.TextureIndex},{l.UScale:R},{l.VScale:R},{l.MaterialPropertyMask})"));
        Check("TextureLookups", Lookups(built), Lookups(shipping));
        Check("CompileErrors empty", true, (shipping.CompileErrors?.Length ?? 0) == 0);
        Check("TextureDependencyLengthMap empty", true, (shipping.TextureDependencyLengthMap?.Count ?? 0) == 0);
        Check("DroppedFallbackComponents", built.DummyDroppedFallbackComponents, shipping.DummyDroppedFallbackComponents);

        var ours = MaterialResourceBuilder.GetUniformExpressionTexturePaths(t).Select(p => p.ToLowerInvariant()).ToArray();
        if (!ShippingTexturePaths.TryGetValue(shipping, out var shippingPaths)) { Bump(stats.ResourceFields, "UniformExpressionTextures: shipping paths unknown"); return; }
        var ship = shippingPaths.Select(p => p.ToLowerInvariant()).ToArray();
        for (int i = 0; i < ship.Length; i++)
        {
            string match = ours.FirstOrDefault(o => o.EndsWith("." + ship[i], StringComparison.Ordinal));
            if (match != null) ship[i] = match;
        }
        string relation = ours.SequenceEqual(ship) ? "identical"
            : ours.Length < ship.Length && ship.Take(ours.Length).SequenceEqual(ours) ? "ours is a prefix of shipping"
            : ship.Length < ours.Length && ours.Take(ship.Length).SequenceEqual(ship) ? "shipping is a prefix of ours"
            : ours.ToHashSet().SetEquals(ship) ? "same set, other order"
            : ours.All(ship.Contains) ? "ours is a subset of shipping"
            : ship.All(ours.Contains) ? "shipping is a subset of ours"
            : "different";
        Bump(stats.ResourceFields, "UniformExpressionTextures: " + relation);
        if (relation != "identical" && instanceChain == null)
        {
            int first = Enumerable.Range(0, Math.Min(ours.Length, ship.Length)).FirstOrDefault(i => ours[i] != ship[i], -1);
            AddGroup(stats.ResourceFieldExamples, "UniformExpressionTextures: " + relation,
                $"{where}: counts {ours.Length}/{ship.Length}" + (first < 0 ? "" : $", first difference at {first}: ours {ours[first]} shipping {ship[first]}"));
        }
    }

    private static void Bump(Dictionary<string, int> d, string k) => d[k] = d.GetValueOrDefault(k) + 1;
    private static void AddGroup(Dictionary<string, Group> d, string key, string example)
    {
        if (!d.TryGetValue(key, out var g)) d[key] = g = new Group { Example = example };
        g.Count++;
    }
    private static int EnvInt(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out int v) && v > 0 ? v : fallback;
    private static string Trunc(string s, int n) => s == null ? "" : s.Length <= n ? s : s[..n] + "...";
    private static string FirstLine(string s) => (s ?? "").Split('\n')[0].Trim();
    private static string Sanitize(string s) => Regex.Replace(s ?? "", @"[^\w\-]", "_");
    private static string FirstErrorLine(string diagnostics)
    {
        if (string.IsNullOrWhiteSpace(diagnostics)) return "compile failed without diagnostics";
        var lines = diagnostics.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        return lines.FirstOrDefault(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)) ?? lines[0];
    }

    private static readonly Regex WinPathRx = new(@"[A-Za-z]:[\\/][^\s'""]*", RegexOptions.Compiled);
    private static readonly Regex QuotedRx = new(@"'[^']*'|""[^""]*""|`[^`]*`", RegexOptions.Compiled);
    private static readonly Regex DottedRx = new(@"\b[\w$]+(?:\.[\w$]+)+\b", RegexOptions.Compiled);
    private static readonly Regex FileLineRx = new(@"\b[\w.\-]+\.(usf|hlsl|fx)\(\d+(,\d+(-\d+)?)?\)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex InstancedRx = new(@"\b\w+_\d+\b", RegexOptions.Compiled);
    private static readonly Regex NumRx = new(@"\b\d+\b", RegexOptions.Compiled);

    private static string Normalize(string message)
    {
        if (string.IsNullOrEmpty(message)) return "(empty)";
        string m = FirstLine(message);
        m = FileLineRx.Replace(m, "<file>(#)");
        m = WinPathRx.Replace(m, "<path>");
        m = QuotedRx.Replace(m, "'<n>'");
        m = DottedRx.Replace(m, "<path>");
        m = InstancedRx.Replace(m, "<name>");
        m = NumRx.Replace(m, "#");
        return Trunc(m, 200);
    }
}
