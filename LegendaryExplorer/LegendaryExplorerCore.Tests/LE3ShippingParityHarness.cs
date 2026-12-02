using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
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
using LegendaryExplorerCore.Unreal.ObjectInfo;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static LegendaryExplorerCore.Shaders.LE3MaterialShaderCompiler;

namespace LegendaryExplorerCore.Tests;

/// <summary>
/// Opt-in offline parity harness: compares the LE3 offline material shader compiler with the shipping
/// material shader maps from the detected LE3 installation, using the embedded base material graphs.
/// Skipped unless LE3_PARITY=1.
/// Set LE3_PARITY_INSTANCES=1 to sweep cooked material instances with their own static shader map.
/// Env vars: LE3_PARITY_MAX_PACKAGES, LE3_PARITY_MAX_MATERIALS,
/// LE3_PARITY_REPORT (report path), LE3_PARITY_GAME (…\Game\ME3 root), LE3_PARITY_THREADS (jobs per material),
/// LE3_PARITY_MAX_MINUTES (time budget, default 20), LE3_PARITY_DUMP_DIR (optional: dump a few differing pairs),
/// LE3_PARITY_MATERIALS (optional ';'-separated full object paths), LE3_PARITY_INSPECT_DIR (optional diagnostics),
/// LE3_PARITY_INSTANCE_LIST (one "object path @ package filename" per line),
/// LE3_PARITY_SHIPPING_PAIR (instance filter in "vertex factory|shader type" form), LE3_PARITY_MEMBERSHIP_ONLY,
/// LE3_PARITY_SKIP_PACKAGES (skip the first N packages).
/// </summary>
[TestClass]
[DoNotParallelize]
public partial class LE3ShippingParityHarness
{
    private static readonly string InspectionDirectory = Environment.GetEnvironmentVariable("LE3_PARITY_INSPECT_DIR");
    // Cooked resources index their own package; keep their textures as paths so they can be compared by identity.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MaterialResource, string[]> ShippingTexturePaths = new();

    private static void RecordShippingTexturePaths(MaterialResource resource, IMEPackage cookedPackage) =>
        ShippingTexturePaths.AddOrUpdate(resource, (resource.UniformExpressionTextures ?? [])
            .Select(u => cookedPackage.GetEntry(u)?.InstancedFullPath ?? $"<missing {u}>").ToArray());
    // Stop after the resource-field comparison: no uniform compare, plan or compile.
    private static readonly bool ResourceOnly = Environment.GetEnvironmentVariable("LE3_PARITY_RESOURCE_ONLY") == "1";
    private static readonly bool MembershipOnly = Environment.GetEnvironmentVariable("LE3_PARITY_MEMBERSHIP_ONLY") == "1";
    private static readonly string[] ShippingPair = Environment.GetEnvironmentVariable("LE3_PARITY_SHIPPING_PAIR")?.Split('|', 2);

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
        public string Detail;           // normalized compile diagnostic, or first-diff pattern
        public int OursInstr, TheirsInstr;
        public bool SameOpcodeSequence;
        public string FirstDiffExample; // raw first differing line pair
        public string OursDisasm, TheirsDisasm;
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
        public int Exceptions;
        public long MissingPermutations, UnexpectedPermutations;
        public int JobsTotal;
        public readonly Dictionary<JobKind, int> JobKinds = new();
        public int InstrEqual, InstrOursLess, InstrOursMore, DiffSameOpcodes;
        public readonly Dictionary<string, Group> Failures = new(); // "phase: message"
        public readonly Dictionary<string, Group> DiffPatterns = new();
        public readonly Dictionary<string, Group> UniformDiffPatterns = new();
        public readonly Dictionary<string, int> MissingByType = new();
        public readonly Dictionary<string, int> UnexpectedByType = new();
        public readonly Dictionary<string, int> FailedCompileByType = new();
        public readonly List<string> MembershipExamples = new();
        public readonly List<string> UniformExamples = new();
        public readonly List<string> SkippedReasons = new();
        // lookup counters (used on the lookup Stats instance)
        public int ExactHit, NotInDb, CookedExportMissing, CookedIdEmpty, CookedKeyNoMap, CookedOpenErrors;
        public int InstanceParentMissing, InstanceGraphMissing, InstanceLocalMaps;
        public readonly Dictionary<string, List<string>> Samples = new();
        public void Sample(string kind, string text)
        {
            if (!Samples.TryGetValue(kind, out var l)) Samples[kind] = l = new List<string>();
            if (l.Count < 2) l.Add(text);
        }
        public readonly List<string> NoMapSamples = new();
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
            MaterialsWithAnyDifferent += o.MaterialsWithAnyDifferent; Exceptions += o.Exceptions;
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
            AddUpTo(MembershipExamples, o.MembershipExamples, 3); AddUpTo(UniformExamples, o.UniformExamples, 3);
            AddUpTo(NoMapSamples, o.NoMapSamples, 4); AddUpTo(FullMatchExamples, o.FullMatchExamples, 5);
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
            using var archive = new MaterialGraphArchive(MEGame.LE3);
            CompareOfflineCompilerWithShippingShaderMaps(gameRoot, archive);
        });
    }

    private static void CompareOfflineCompilerWithShippingShaderMaps(string gameRoot, MaterialGraphArchive archive)
    {
        int maxPackages = EnvInt("LE3_PARITY_MAX_PACKAGES", int.MaxValue);
        int maxMaterials = EnvInt("LE3_PARITY_MAX_MATERIALS", int.MaxValue);
        int skipPackages = EnvInt("LE3_PARITY_SKIP_PACKAGES", 0);
        int threads = EnvInt("LE3_PARITY_THREADS", 4); // parallel shader compiles within one material
        int packageThreads = EnvInt("LE3_PARITY_PACKAGE_THREADS", Math.Max(1, Environment.ProcessorCount / 2)); // packages processed concurrently
        double maxMinutes = EnvInt("LE3_PARITY_MAX_MINUTES", 20);
        string reportPath = Environment.GetEnvironmentVariable("LE3_PARITY_REPORT");
        if (string.IsNullOrWhiteSpace(reportPath)) reportPath = Path.Combine(Path.GetTempPath(), "le3_parity_report.txt");
        string dumpDir = Environment.GetEnvironmentVariable("LE3_PARITY_DUMP_DIR");

        string cachePath = RefShaderCacheReader.ShaderFilePath(MEGame.LE3);
        Assert.IsTrue(cachePath != null && File.Exists(cachePath), "Shipping shader cache not found: " + cachePath);
        string shaderDir = Path.Combine(gameRoot, "Engine", "Shaders");
        Assert.IsTrue(Directory.Exists(shaderDir), "Shader sources not found: " + shaderDir);

        var total = Stopwatch.StartNew();
        var snapshot = LE3ShaderSourceSnapshot.FromDirectory(shaderDir, 1252);

        // One pass over the shipping cache to learn which material shader maps exist.
        var sw = Stopwatch.StartNew();
        RefShaderCacheReader.PopulateOffsets(MEGame.LE3);
        var index = ShippingIndex.Build();
        long setupMs = sw.ElapsedMilliseconds;

        bool instanceMode = Environment.GetEnvironmentVariable("LE3_PARITY_INSTANCES") == "1";
        using var cooked = new CookedResolver(gameRoot, archive);
        var graphBlocks = archive.Blocks.ToDictionary(block => $"{block.Number}/{block.SourcePackage}.pcc",
            StringComparer.OrdinalIgnoreCase);
        IMEPackage OpenGraphs(string path) => archive.OpenGraphPackage(graphBlocks[path]);
        IEnumerable<string> allPackagePaths = (instanceMode ? cooked.InstalledPackages : graphBlocks.Keys)
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).ThenBy(path => path, StringComparer.OrdinalIgnoreCase);
        sw.Restart();
        var census = instanceMode ? null : GraphCensus.Build(graphBlocks.Keys, OpenGraphs);
        if (census != null)
            Assert.AreEqual(archive.MaterialCount, census.TotalMaterials, "The graph blocks do not match the archive index.");
        long censusMs = sw.ElapsedMilliseconds;

        bool includeEffects = Environment.GetEnvironmentVariable("LE3_PARITY_INCLUDE_EFFECTS") == "1";
        bool onlyEffects = Environment.GetEnvironmentVariable("LE3_PARITY_ONLY_EFFECTS") == "1";
        static bool IsEffects(string path) => Path.GetFileName(path).StartsWith("EffectsMaterials", StringComparison.OrdinalIgnoreCase);
        var skipped = new List<(string Name, int Materials)>();
        IEnumerable<string> selected = allPackagePaths;
        if (onlyEffects) selected = selected.Where(IsEffects);
        else if (!includeEffects)
        {
            skipped = allPackagePaths.Where(IsEffects).Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(name => (name, census?.MaterialsPerPackage.GetValueOrDefault(name) ?? 0)).ToList();
            selected = selected.Where(x => !IsEffects(x));
        }
        // LE3_PARITY_PACKAGES: optional ';'-separated package file names (without folder) to run exclusively.
        var onlyPackages = Environment.GetEnvironmentVariable("LE3_PARITY_PACKAGES")?
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var onlyMaterials = Environment.GetEnvironmentVariable("LE3_PARITY_MATERIALS")?
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string instanceList = Environment.GetEnvironmentVariable("LE3_PARITY_INSTANCE_LIST");
        Dictionary<string, HashSet<string>> instancesByPackage = null;
        if (!string.IsNullOrWhiteSpace(instanceList))
        {
            Assert.IsTrue(instanceMode, "LE3_PARITY_INSTANCE_LIST requires instance mode.");
            instancesByPackage = File.ReadLines(instanceList).Where(line => !string.IsNullOrWhiteSpace(line))
                .Select(line => line.Split(" @ ", 2, StringSplitOptions.TrimEntries))
                .GroupBy(parts => parts.Length == 2 && parts.All(part => part.Length != 0)
                    ? parts[1] : throw new InvalidDataException("Expected an object path and package filename separated by ' @ '."),
                    StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Select(parts => parts[0]).ToHashSet(StringComparer.OrdinalIgnoreCase),
                    StringComparer.OrdinalIgnoreCase);
            Assert.IsTrue(instancesByPackage.Count > 0, "The instance list is empty.");
            selected = selected.Where(path => instancesByPackage.ContainsKey(Path.GetFileName(path)));
        }
        if (ShippingPair != null)
            Assert.IsTrue(instanceMode && ShippingPair.Length == 2 && ShippingPair.All(part => part.Length != 0),
                "LE3_PARITY_SHIPPING_PAIR requires instance mode and a vertex factory and shader type separated by '|'.");
        if (onlyPackages is { Length: > 0 })
            selected = selected.Where(x => onlyPackages.Contains(Path.GetFileName(x), StringComparer.OrdinalIgnoreCase));
        var packagePaths = selected.GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .Skip(skipPackages).Take(maxPackages).SelectMany(group => group).ToList();
        string mode = (onlyEffects ? "ONLY EffectsMaterials*" : includeEffects ? "all packages (EffectsMaterials* included)" : "EffectsMaterials* skipped") +
            (instanceMode ? "; INSTANCE PERMUTATIONS (exact cooked static key)" : "") +
            (MembershipOnly ? "; MEMBERSHIP ONLY" : "") +
            (ShippingPair == null ? "" : $"; shipping pair {ShippingPair[1]}/{ShippingPair[0]}") +
            (instancesByPackage == null ? "" : $"; {instancesByPackage.Values.Sum(names => names.Count)} listed instance exports");

        var firstShippingInfo = new FirstShaderInfo();
        var compileCache = instanceMode ? new InstanceCompileCache() : null;
        using var resolver = new TextureResolver(gameRoot, cooked.FindTextureDonorFiles, findPrimaryFile: cooked.FindInstalledFile);
        string progressPath = reportPath + ".progress";
        bool budgetHit = false;
        int materialsStarted = 0, packagesDone = 0;
        var dump = new DumpCounter();
        var gate = new object();
        var lastReport = Stopwatch.StartNew();
        var look = new Stats(); var compared = new Stats();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
        string Report(bool budget, bool partial) => BuildReport(look, compared, firstShippingInfo, resolver, cooked, census, skipped, mode, packagePaths.Count,
            total.Elapsed, setupMs + censusMs, index, budget, threads, gameRoot, partial, instanceMode, archive.MaterialCount);

        // Packages are independent (separate IMEPackage instances), so process several at once. Each worker keeps
        // local stats that are merged under a lock; a fresh compiler is created per material.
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
                if (package.Game != MEGame.LE3)
                {
                    l.SkippedReasons.Add("not LE3: " + Path.GetFileName(packagePath));
                }
                else
                {
                    AddMs(l, "open", psw);
                    l.Packages++;
                    var listed = instancesByPackage?.GetValueOrDefault(Path.GetFileName(packagePath));
                    var materials = package.Exports
                        .Where(e => !e.IsDefaultObject && (instanceMode
                                ? e.IsA("MaterialInstance") && e.GetProperties().GetProp<BoolProperty>("bHasStaticPermutationResource")?.Value == true
                                : e.ClassName == "Material" || e.ClassName == "DecalMaterial") &&
                            (onlyMaterials is not { Length: > 0 } || onlyMaterials.Contains(e.InstancedFullPath, StringComparer.OrdinalIgnoreCase)) &&
                            (listed == null || listed.Contains(e.InstancedFullPath))).ToList();
                    foreach (var material in materials)
                    {
                        if (Interlocked.Increment(ref materialsStarted) > maxMaterials) break;
                        if (total.Elapsed.TotalMinutes >= maxMinutes) { budgetHit = true; break; }
                        if (instanceMode)
                        {
                            ProcessInstance(material, imports, localCache, archive, index, cooked, snapshot, resolver, l, a,
                                firstShippingInfo, threads, dumpDir, dump, compileCache);
                            continue;
                        }
                        try
                        {
                            var (map, resource) = ResolveMaterial(material, index, cooked, l);
                            if (map == null) continue;
                            a.Materials++;
                            try
                            {
                                ProcessMaterial(material, snapshot, map, resource, resolver, a, firstShippingInfo, threads, dumpDir, dump);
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
                    if (lastReport.Elapsed.TotalSeconds > 90)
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
        CookedResolver cooked, LE3ShaderSourceSnapshot snapshot, TextureResolver resolver, Stats look, Stats target, FirstShaderInfo first,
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

            if (ShippingPair != null && !map.MeshShaderMaps.Any(mesh =>
                    mesh?.VertexFactoryType.Instanced == ShippingPair[0] &&
                    mesh.Shaders.Any(shader => shader.Key.Instanced == ShippingPair[1])))
                return;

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
                look.Sample("base graph absent from archive", $"{where} → {cookedBase.MemoryFullPath}");
                return;
            }
            cooked.PrepareGraph(cookedBase, graph, ObjectBinary.From<Material>(cookedBase).SM3MaterialResource);
            RecordShippingTexturePaths(resource, instance.FileRef);
            LE3ParityInspection.Write(InspectionDirectory, "cooked", instance, resource);
            look.ExactHit++;
            if (local != null) look.InstanceLocalMaps++;
            look.Sample("exact", $"{where} → {cookedBase.MemoryFullPath} [{(local != null ? "seek-free" : "reference")}]");
            target.Materials++;
            failures = target;
            sw.Stop();
            ProcessMaterial(instance, snapshot, map, resource, resolver, target, first, threads, dumpDir, dump,
                new InstanceTarget(graph, key, chain, local, cookedBase.FileRef.FilePath), compileCache);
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

    private static (MaterialShaderMap Map, MaterialResource Resource) ResolveMaterial(ExportEntry export, ShippingIndex index,
        CookedResolver cooked, Stats look)
    {
        string where = export.InstancedFullPath + " @ " + Path.GetFileName(export.FileRef.FilePath);
        look.Materials++;
        var sw = Stopwatch.StartNew();
        var (outcome, map, resource, note) = cooked.Resolve(export, index);
        AddMs(look, "lookup", sw);
        switch (outcome)
        {
            case CookedOutcome.Hit:
                look.ExactHit++; look.Sample("exact", where + note);
                return (map, resource);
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
        return (null, null);
    }

    // LE3_PARITY_MEMBERSHIP_LOG: one line per membership mismatch with the material's selection-relevant properties.
    private static readonly string MembershipLog = Environment.GetEnvironmentVariable("LE3_PARITY_MEMBERSHIP_LOG");
    private static readonly object MembershipLogLock = new();
    private static void LogMembership(ExportEntry export, string where, LE3MaterialShaderCompiler.ShaderPermutationComparison membership)
    {
        if (string.IsNullOrEmpty(MembershipLog)) return;
        var props = export.GetPropertiesIncludingInherited();
        string flags = string.Join(",", props.OfType<BoolProperty>().Where(b => b.Value).Select(b => b.Name.Name));
        string enums = string.Join(",", props.OfType<EnumProperty>().Select(e => $"{e.Name.Name}={e.Value.Name}"));
        static string Group(IEnumerable<LE3MaterialShaderCompiler.ShaderPermutationIdentity> ids) => string.Join("; ", ids
            .GroupBy(i => i.VertexFactoryTypeName ?? "non-mesh").Select(g => $"{g.Key}: {string.Join(" ", g.Select(i => i.ShaderTypeName))}"));
        string line = $"{where}" + Environment.NewLine + $"  flags: {flags}" + Environment.NewLine + $"  enums: {enums}" + Environment.NewLine +
            $"  parent: {export.Parent?.ClassName}" + Environment.NewLine + $"  missing: {Group(membership.MissingPermutations)}" + Environment.NewLine +
            $"  planOnly: {Group(membership.UnexpectedPermutations)}" + Environment.NewLine;
        lock (MembershipLogLock) File.AppendAllText(MembershipLog, line);
    }

    private static void ProcessMaterial(ExportEntry export, LE3ShaderSourceSnapshot snapshot, MaterialShaderMap map,
        MaterialResource resource, TextureResolver resolver, Stats stats, FirstShaderInfo first, int threads,
        string dumpDir, DumpCounter dump, InstanceTarget instance = null, InstanceCompileCache compileCache = null)
    {
        string where = export.InstancedFullPath + " @ " + Path.GetFileName(export.FileRef.FilePath);
        // ---- translate -------------------------------------------------------------------------
        var sw = Stopwatch.StartNew();
        var graphPackage = (instance?.BaseMaterial ?? export).FileRef;
        var compiler = new LE3MaterialShaderCompiler(instance == null ? new ResolvedMaterialCompilationInput(export)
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

        LE3ParityInspection.Write(InspectionDirectory, "graph", export, resource, translation, map);
        CompareResourceFields(stats, where, resource, translation, instance?.Chain, map, instance != null);
        if (ResourceOnly) { stats.FullyCompiled++; return; }

        // ---- uniform arrays (independent of the plan) ------------------------------------------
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
                if (stats.UniformExamples.Count < 3)
                    stats.UniformExamples.Add($"{where}: expected {uniform.ExpectedExpressionCount} translated {uniform.TranslatedExpressionCount}; {Trunc(firstDiff, 220)}");
            }
        }
        catch (Exception e)
        {
            stats.UniformNotComparable++;
            AddGroup(stats.Failures, "uniform-compare(exception): " + Normalize(e.GetType().Name + " " + FirstLine(e.Message)), where);
        }
        AddMs(stats, "uniform-compare", sw);

        // ---- plan ------------------------------------------------------------------------------
        sw.Restart();
        ShaderCompilePlan plan;
        try
        {
            plan = compiler.BuildKnownSubsetCompilePlan(translation, resource);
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

        // ---- membership ------------------------------------------------------------------------
        var membership = ComparePlannedPermutationsWithShaderMap(plan, map);
        // Native IsComplete requires only the required set; shader maps keep stale extras across recompiles.
        if (membership.PlanSucceeded && membership.Errors.Count == 0 && membership.UnexpectedPermutations.Count == 0) stats.PlanSubsetOfShipping++;
        if (membership.MatchesExpectedPermutations) stats.MembershipMatch++;
        else
        {
            stats.MembershipMismatch++;
            LogMembership(export, where, membership);
            stats.MissingPermutations += membership.MissingPermutations.Count;
            stats.UnexpectedPermutations += membership.UnexpectedPermutations.Count;
            foreach (var p in membership.MissingPermutations) Bump(stats.MissingByType, p.ShaderTypeName + (p.VertexFactoryTypeName == null ? "" : "/" + p.VertexFactoryTypeName));
            foreach (var p in membership.UnexpectedPermutations) Bump(stats.UnexpectedByType, p.ShaderTypeName + (p.VertexFactoryTypeName == null ? "" : "/" + p.VertexFactoryTypeName));
            if (stats.MembershipExamples.Count < 3)
                stats.MembershipExamples.Add($"{where}: planned {membership.PlannedPermutationCount} vs shipping {membership.ExpectedPermutationCount}; missing(from plan) {membership.MissingPermutations.Count} e.g. [{string.Join(", ", membership.MissingPermutations.Take(3).Select(Describe))}]; unexpected(plan-only) {membership.UnexpectedPermutations.Count} e.g. [{string.Join(", ", membership.UnexpectedPermutations.Take(3).Select(Describe))}]{(membership.Errors.Count > 0 ? "; errors: " + Trunc(membership.Errors[0], 160) : "")}");
        }

        if (MembershipOnly) return;

        // ---- compile + per-job compare ---------------------------------------------------------
        sw.Restart();
        var lookup = BuildShippingLookup(map);
        var outcomes = new JobOutcome[plan.Jobs.Count];
        var cachedJobs = compileCache?.ForMaterial(translation.MaterialHlsl);
        Parallel.For(0, plan.Jobs.Count, new ParallelOptions { MaxDegreeOfParallelism = threads }, i =>
        {
            outcomes[i] = ProcessJob(compiler, plan.Jobs[i], snapshot, lookup, first, instance?.LocalShaders, cachedJobs);
        });
        AddMs(stats, "compile+compare", sw);

        stats.JobsTotal += outcomes.Length;
        int compileFailures = 0, matchBytes = 0, matchDisasm = 0;
        foreach (var o in outcomes)
        {
            stats.JobKinds[o.Kind] = stats.JobKinds.GetValueOrDefault(o.Kind) + 1;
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

    private readonly record struct CompiledShader(byte[] Bytecode, int InstructionCount, string Failure)
    {
        public static CompiledShader Compile(LE3MaterialShaderCompiler compiler, ShaderCompileJob job, LE3ShaderSourceSnapshot snapshot)
        {
            var result = compiler.CompileShader(job, snapshot);
            return new CompiledShader(result.Bytecode, result.InstructionCount,
                result.Success ? null : Normalize(FirstErrorLine(result.Diagnostics)));
        }
    }

    // Cooked copies often compile identical inputs. Reuse only the D3D result, then compare each copy
    // to its own shipping map. This cache belongs to one run and one immutable source snapshot.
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

        public CompiledShader GetOrCompile(LE3MaterialShaderCompiler compiler, ShaderCompileJob job, LE3ShaderSourceSnapshot snapshot)
        {
            // Preserve macro order and distinguish null values, following the exact D3D input.
            var macros = new StringBuilder();
            foreach (var (name, value) in job.Macros)
                macros.Append(name.Length).Append(':').Append(name).Append(value?.Length ?? -1).Append(':').Append(value);
            return jobs.GetOrAdd((job.Target, macros.ToString()), _ => CompiledShader.Compile(compiler, job, snapshot));
        }
    }

    private static JobOutcome ProcessJob(LE3MaterialShaderCompiler compiler, ShaderCompileJob job, LE3ShaderSourceSnapshot snapshot,
        Dictionary<string, ShippingShaderEntry> lookup, FirstShaderInfo first, ShaderCache localShaders, ShaderJobCache cachedJobs)
    {
        string type = job.Target.ShaderTypeName, vf = job.Target.VertexFactoryTypeName;
        var outcome = new JobOutcome { ShaderType = type, VertexFactory = vf };
        CompiledShader result;
        try
        {
            result = cachedJobs?.GetOrCompile(compiler, job, snapshot) ?? CompiledShader.Compile(compiler, job, snapshot);
        }
        catch (Exception e)
        {
            outcome.Kind = JobKind.CompileFailed;
            outcome.Detail = "exception " + Normalize(e.GetType().Name + " " + FirstLine(e.Message));
            return outcome;
        }
        if (result.Failure != null)
        {
            outcome.Kind = JobKind.CompileFailed;
            outcome.Detail = result.Failure;
            return outcome;
        }
        outcome.OursInstr = result.InstructionCount;

        string lookupKey = vf == null ? type : vf + "|" + type;
        if (!lookup.TryGetValue(lookupKey, out var shipping))
        {
            outcome.Kind = JobKind.NotInShippingMap;
            return outcome;
        }
        byte[] theirs = localShaders?.Shaders.TryGetValue(shipping.Guid, out var localShader) == true
            ? localShader.ShaderByteCode : RefShaderCacheReader.GetShaderBytecode(MEGame.LE3, shipping.Guid);
        if (theirs == null || theirs.Length == 0)
        {
            outcome.Kind = JobKind.ShippingBytecodeMissing;
            return outcome;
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

    // ---- shipping map index ----------------------------------------------------------------------

    private sealed class ShippingIndex
    {
        public int TotalMaps, BaseMaps, DuplicateIds;
        public readonly Dictionary<Guid, MaterialShaderMap> ById = new();
        public readonly Dictionary<StaticParameterSet, MaterialShaderMap> ByStaticKey = new();
        public readonly List<string> SampleNames = new();

        public static ShippingIndex Build()
        {
            var index = new ShippingIndex();
            string path = RefShaderCacheReader.ShaderFilePath(MEGame.LE3);
            var readerType = typeof(RefShaderCacheReader);
            const System.Reflection.BindingFlags priv = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            int mapsOffset = (int)readerType.GetField("LE3MaterialShaderMapsOffset", priv).GetValue(null);
            using var fs = File.OpenRead(path);
            using var package = MEPackageHandler.OpenMEPackageFromStream(fs, quickLoad: true);
            readerType.GetMethod("ReadNames", priv).Invoke(null, [fs, package]);
            var sc = new SerializingContainer(fs, package, true);
            sc.ms.JumpTo(mapsOffset);
            int count = fs.ReadInt32();
            for (int i = 0; i < count; i++)
            {
                StaticParameterSet sps = null;
                sc.Serialize(ref sps);
                long start = sc.ms.Position;
                sc.ms.Skip(8);
                int end = sc.ms.ReadInt32();
                sc.ms.JumpTo(start);
                MaterialShaderMap map = null;
                sc.Serialize(ref map);
                sc.ms.JumpTo(end);
                index.TotalMaps++;
                bool isBase = (sps.StaticSwitchParameters?.Length ?? 0) == 0 && (sps.StaticComponentMaskParameters?.Length ?? 0) == 0 &&
                              (sps.NormalParameters?.Length ?? 0) == 0 && (sps.TerrainWeightParameters?.Length ?? 0) == 0;
                string name = map.FriendlyName ?? "";
                if (index.SampleNames.Count < 6) index.SampleNames.Add($"{name} (base={isBase})");
                // Some instances own a map with all parameter lists empty. Index every exact key.
                if (!index.ByStaticKey.TryAdd(sps, map) && !isBase) index.DuplicateIds++;
                if (!isBase) continue;
                index.BaseMaps++;
                // Exact key: StaticParameterSet with BaseMaterialId = id and empty parameter lists, same equality as the reader's lookup.
                if (!index.ById.TryAdd(sps.BaseMaterialId, map)) index.DuplicateIds++;
            }
            return index;
        }
    }

    /// <summary>Counts archived material graphs by package.</summary>
    private sealed class GraphCensus
    {
        public int TotalMaterials;
        public readonly Dictionary<string, int> Names = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, int> MaterialsPerPackage = new(StringComparer.OrdinalIgnoreCase);
        public int UniqueNames => Names.Count(p => p.Value == 1);

        public static GraphCensus Build(IEnumerable<string> paths, Func<string, IMEPackage> openPackage)
        {
            var census = new GraphCensus();
            Parallel.ForEach(paths, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, path =>
            {
                try
                {
                    using var package = openPackage(path);
                    if (package.Game != MEGame.LE3) return;
                    var names = package.Exports
                        .Where(e => !e.IsDefaultObject && (e.ClassName == "Material" || e.ClassName == "DecalMaterial"))
                        .Select(e => e.ObjectName.Instanced).ToList();
                    lock (census)
                    {
                        string fileName = Path.GetFileName(path);
                        census.MaterialsPerPackage[fileName] = census.MaterialsPerPackage.GetValueOrDefault(fileName) + names.Count;
                        census.TotalMaterials += names.Count;
                        foreach (var n in names) census.Names[n] = census.Names.GetValueOrDefault(n) + 1;
                    }
                }
                catch { }
            });
            return census;
        }
    }

    private enum CookedOutcome { NotInDb = 0, ExportMissing = 1, OpenError = 2, IdEmpty = 3, NoMap = 4, Hit = 5 }

    /// <summary>
    /// Finds the shipping copy of an archived base material through the LE3 object DB and reads its
    /// MaterialResource.ID. Opened cooked packages are cached (small LRU) and disposed with the resolver.
    /// </summary>
    private sealed class CookedResolver : IDisposable
    {
        private readonly ObjectInstanceDB db;
        private readonly string gameRoot;
        private readonly MaterialGraphArchive archive;
        private readonly Dictionary<string, string> installedFiles;
        private readonly HashSet<string> installedPaths;
        private readonly Dictionary<string, IMEPackage> cache = new(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<string> order = new();
        public string SampleRelativePath;
        public int CandidateFilesTotal, MaterialsWithMultipleFiles, DistinctOpened;
        // Usage flags overlaid from the cooked copy onto the in-memory graph.
        public int FlagOverlayMaterials, FlagOverlayCount;
        public readonly ConcurrentDictionary<string, int> FlagOverlayNames = new();
        private static readonly bool OverlayCookedFlags = Environment.GetEnvironmentVariable("LE3_PARITY_COOKED_FLAGS") != "0";

        public CookedResolver(string gameRoot, MaterialGraphArchive archive)
        {
            this.gameRoot = gameRoot;
            this.archive = archive;
            string dbPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LegendaryExplorer", "ObjectDatabases", "LE3.bin");
            installedFiles = MELoadedFiles.GetFilesLoadedInGame(MEGame.LE3, gameRootOverride: gameRoot, includeModDLC: false)
                .Where(pair => pair.Key.EndsWith(".pcc", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(pair => pair.Key, pair => Path.GetFullPath(pair.Value), StringComparer.OrdinalIgnoreCase);
            installedPaths = installedFiles.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(dbPath))
            {
                // Deserialize's bulk reads require a stream that can return every requested byte.
                using var stream = new MemoryStream(File.ReadAllBytes(dbPath));
                db = ObjectInstanceDB.Deserialize(MEGame.LE3, stream);
            }
            else
            {
                db = ObjectInstanceDB.CreateEmpty(MEGame.LE3);
                foreach (string path in installedPaths.OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
                {
                    using IMEPackage package = MEPackageHandler.UnsafePartialLoad(path, _ => false);
                    db.AddFileToDB(package, path, insertAtStart: false, objectsToAddPredicate: e =>
                        e.ClassName is "Material" or "DecalMaterial" || e.IsA("Texture2D") || e.IsA("TextureCube"),
                        gamePathOverride: gameRoot);
                }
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
            (db.GetFilesContainingObject(objectPath) ?? [])
            .Select(path => Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(gameRoot, path)))
            .Where(installedPaths.Contains);

        public IEnumerable<string> FindTextureDonorFiles(string objectPath)
        {
            lock (this)
                return FindIndexedFiles(objectPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        public (CookedOutcome Outcome, MaterialShaderMap Map, MaterialResource Resource, string Note) Resolve(ExportEntry export, ShippingIndex index)
        {
            lock (this)
            {
                string ifp = export.InstancedFullPath;
                string sourceFile = Path.GetFileName(export.FileRef.FilePath ?? "");
                string qualifiedPath = $"{export.FileRef.FileNameNoExtension}.{ifp}";
                var files = new[] { FindInstalledFile(sourceFile) }.Where(path => path != null).Concat(FindIndexedFiles(qualifiedPath))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (files.Count == 0) return (CookedOutcome.NotInDb, null, null, "");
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
                        LE3ParityInspection.Write(InspectionDirectory, "cooked", cookedExport, resource);
                        return (CookedOutcome.Hit, map, resource, $" [cooked {Path.GetFileName(full)}, id {id}]");
                    }
                    best = (CookedOutcome)Math.Max((int)best, (int)CookedOutcome.NoMap);
                    note = $" [cooked {Path.GetFileName(full)}, id {id}]";
                }
                return (best, null, null, note);
            }
        }

        public void PrepareGraph(ExportEntry cookedBase, ExportEntry graph, MaterialResource baseResource)
        {
            if (baseResource != null) archive.ResolveLocalTextureGroups(graph, cookedBase, baseResource);
            if (OverlayCookedFlags) OverlayUsageFlags(cookedBase, graph);
        }

        // The editor sets bUsedWith* automatically when a material is used, so archived graphs can lag the
        // shipped state. Shader selection must use the shipped flags to compare like with like.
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
            p = MEPackageHandler.UnsafePartialLoad(path, e => e.ClassName is "Material" or "DecalMaterial");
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

    // ---- shipping map lookup ---------------------------------------------------------------------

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

    // ---- DXBC helpers ---------------------------------------------------------------------------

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

    private static void DescribeChunks(StringBuilder sb, string label, byte[] dxbc)
    {
        var chunks = ReadChunks(dxbc);
        sb.AppendLine($"{label}: {dxbc.Length} bytes, chunks: " + string.Join(", ", chunks.Select(c => $"{c.Tag}({c.Size})")));
        var debug = chunks.Where(c => c.Tag is "SDBG" or "SPDB" or "ILDB" or "ILDN" or "PDBG" or "SRCS" or "SRCI").ToList();
        if (debug.Count == 0)
        {
            sb.AppendLine($"  {label}: NO debug/source chunks (no SDBG/SPDB/ILDB/ILDN/SRCS): original source text is NOT recoverable from this bytecode.");
            return;
        }
        foreach (var (tag, off, size) in debug)
        {
            int end = Math.Min(dxbc.Length, off + size);
            // longest printable-ASCII run and count of runs >= 20 chars: crude detector for embedded source text
            int best = 0, bestStart = off, run = 0, runStart = off, runs20 = 0;
            for (int i = off; i < end; i++)
            {
                byte c = dxbc[i];
                bool printable = c is >= 0x20 and < 0x7f || c is 9 or 10 or 13;
                if (printable) { if (run == 0) runStart = i; run++; }
                else
                {
                    if (run >= 20) runs20++;
                    if (run > best) { best = run; bestStart = runStart; }
                    run = 0;
                }
            }
            if (run >= 20) runs20++;
            if (run > best) { best = run; bestStart = runStart; }
            string snippet = best > 0 ? Encoding.ASCII.GetString(dxbc, bestStart, Math.Min(best, 160)).Replace("\r", " ").Replace("\n", " | ") : "";
            string text = Encoding.ASCII.GetString(dxbc, off, Math.Max(0, end - off));
            bool hasMaterialText = text.Contains("MaterialTemplate", StringComparison.Ordinal) || text.Contains("CalcMaterialParameters", StringComparison.Ordinal)
                || text.Contains("GetMaterialEmissive", StringComparison.Ordinal) || text.Contains("#include", StringComparison.Ordinal);
            sb.AppendLine($"  {label} {tag} chunk {size} bytes: longest printable run {best} chars, {runs20} runs >= 20 chars, contains Material/#include text: {hasMaterialText}");
            sb.AppendLine($"    longest run starts: \"{snippet}\"");
            sb.AppendLine(hasMaterialText && best >= 200
                ? "    => embedded source text appears RECOVERABLE (printable runs of source size present)."
                : "    => no evidence of embedded source text (only short strings such as names/paths).");
        }
    }

    // ---- texture resolution ---------------------------------------------------------------------

    internal sealed class TextureResolver : IDisposable
    {
        private readonly string folder;
        private readonly Func<string, IEnumerable<string>> findDonorFiles;
        private readonly Func<string, string> findPrimaryFile;
        private readonly Func<string, bool> fileExists;
        private readonly Func<string, LE3TextureMetadataReader> openReader;
        private readonly Dictionary<string, LE3TextureMetadataReader> readers = new(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<string> order = new();
        private readonly HashSet<string> missingPackages = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, int> Outcomes = new();
        public readonly List<string> MetadataErrors = new();
        public readonly SortedSet<string> MissingMetadataRequests = new(StringComparer.OrdinalIgnoreCase);

        public TextureResolver(string folder, Func<string, IEnumerable<string>> findDonorFiles = null,
            Func<string, bool> fileExists = null, Func<string, LE3TextureMetadataReader> openReader = null,
            Func<string, string> findPrimaryFile = null)
        {
            this.folder = Path.GetFullPath(folder);
            this.findDonorFiles = findDonorFiles;
            this.findPrimaryFile = findPrimaryFile ?? (name => Path.Combine(this.folder, name));
            this.fileExists = fileExists ?? File.Exists;
            this.openReader = openReader ?? LE3TextureMetadataReader.Open;
        }

        private void Count(string what) => Outcomes[what] = Outcomes.GetValueOrDefault(what) + 1;

        // Guess-and-verify experiments only: LE3_PARITY_TEXTURE_OVERRIDES="Full.Texture.Path=TC_Compression;..."
        // replaces the resolved CompressionSettings. A candidate is accepted only if shipping bytecode then matches.
        private static readonly Dictionary<string, string> CompressionOverrides =
            (Environment.GetEnvironmentVariable("LE3_PARITY_TEXTURE_OVERRIDES") ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(pair => pair.Split('=', 2, StringSplitOptions.TrimEntries)).Where(kv => kv.Length == 2)
            .ToDictionary(kv => kv[0], kv => kv[1], StringComparer.OrdinalIgnoreCase);

        public TextureCompilationMetadata Get(IEntry texture) => Get(texture, null, null);

        public TextureCompilationMetadata Get(IEntry texture, string cookedBaseFile, string cookedInstanceFile)
        {
            TextureCompilationMetadata meta;
            lock (this) meta = GetCore(texture, cookedBaseFile, cookedInstanceFile);
            if (meta == null || !CompressionOverrides.TryGetValue(texture.InstancedFullPath, out string compression)) return meta;
            lock (this) Count("compression override (guess) applied");
            return new TextureCompilationMetadata(meta.Dimension, compression, meta.UnpackMin, meta.UnpackMax, meta.FlipBookScale);
        }

        private TextureCompilationMetadata GetCore(IEntry texture, string cookedBaseFile, string cookedInstanceFile)
        {
            try
            {
                bool cube = LE3MaterialShaderCompiler.GetMaterialTextureDimension(texture) == TextureDimension.TextureCube;
                var defaultMeta = new TextureCompilationMetadata(cube ? TextureDimension.TextureCube : TextureDimension.Texture2D);
                if (texture is ExportEntry local)
                {
                    if (LE3MaterialShaderCompiler.GetMaterialTextureDimension(local) != null)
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
                string inner = full.StartsWith(package + ".", StringComparison.OrdinalIgnoreCase) ? full[(package.Length + 1)..] : full;
                string primaryPath = findPrimaryFile(package + ".pcc");
                var primary = primaryPath == null ? null : ReadImportCandidate(primaryPath, full, inner, cube, primary: true);
                if (primary != null) { Count("import read ok"); return primary; }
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
                foreach (string donorPath in findDonorFiles?.Invoke(full) ?? Array.Empty<string>())
                {
                    string candidatePath = Path.GetFullPath(donorPath);
                    if (!seen.Add(candidatePath)) continue;
                    var metadata = ReadImportCandidate(candidatePath, full, inner, cube, primary: false);
                    if (metadata == null) continue;
                    Count("import read ok (object DB donor)");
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
                if (MetadataErrors.Count < 3) MetadataErrors.Add(texture?.InstancedFullPath + ": " + e);
                return null;
            }
        }

        private TextureCompilationMetadata ReadImportCandidate(string path, string full, string inner, bool cube, bool primary)
        {
            var reader = GetReader(path);
            if (reader == null) { Count(primary ? "import: source package unavailable" : "donor: unavailable package"); return null; }
            // Forced exports in cooked containers keep the original package-qualified path.
            // A texture in its own source file may instead have a package-relative export path.
            var export = reader.Package.FindExport(full) ?? (primary ? reader.Package.FindExport(inner) : null);
            if (export == null) { Count("import: export not found in package"); return null; }
            if (LE3MaterialShaderCompiler.GetMaterialTextureDimension(export) != (cube ? TextureDimension.TextureCube : TextureDimension.Texture2D))
            { Count("import: incompatible texture class " + export.ClassName); return null; }
            try
            {
                return WithFlipBookScale(reader.Read(export), export, reader);
            }
            catch (Exception exception)
            {
                Count("donor metadata error " + exception.GetType().Name);
                if (MetadataErrors.Count < 3) MetadataErrors.Add(full + " @ " + path + ": " + exception);
                return null;
            }
        }

        // Effective flipbook scale is transient (PostLoad: 1/HorizontalImages, 1/VerticalImages, no clamping).
        // The compiler requires the caller to supply it, so the harness derives it from the stored counts.
        private TextureCompilationMetadata WithFlipBookScale(TextureCompilationMetadata meta, ExportEntry texture,
            LE3TextureMetadataReader reader = null)
        {
            if (meta == null || meta.FlipBookScale != null || !texture.IsA("TextureFlipBook")) return meta;
            PropertyCollection props;
            if (reader == null) props = texture.GetProperties();
            else
            {
                // Header-only donors have no export.Data buffer. Read the stored image counts
                // from a property stream, without loading the flipbook's texture payload.
                using var data = reader.Package.OpenExportDataStream(texture);
                data.Position = texture.GetPropertyStart();
                props = PropertyCollection.ReadProps(texture, data, texture.ClassName, includeNoneProperty: true,
                    entry: texture.IsDefaultObject ? texture.Class : texture);
            }
            static float ImageCount(Property p) => p switch { IntProperty i => i.Value, ByteProperty b => b.Value, FloatProperty f => f.Value, _ => 1 };
            float h = ImageCount(props.GetProp<Property>("HorizontalImages")), v = ImageCount(props.GetProp<Property>("VerticalImages"));
            Count("flipbook scale derived");
            return new TextureCompilationMetadata(meta.Dimension, meta.CompressionSettings, meta.UnpackMin, meta.UnpackMax,
                new System.Numerics.Vector2(1f / h, 1f / v));
        }

        private LE3TextureMetadataReader GetReader(string path)
        {
            if (readers.TryGetValue(path, out var r)) return r;
            if (missingPackages.Contains(path)) return null;
            if (!fileExists(path)) { missingPackages.Add(path); return null; }
            try
            {
                r = openReader(path);
            }
            catch
            {
                missingPackages.Add(path);
                return null;
            }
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

    // ---- reporting ------------------------------------------------------------------------------

    private static string BuildReport(Stats look, Stats compared, FirstShaderInfo first, TextureResolver resolver, CookedResolver cooked,
        GraphCensus census, List<(string Name, int Materials)> skipped, string mode, int packagesPlanned, TimeSpan elapsed, long setupMs,
        ShippingIndex index, bool budgetHit, int threads, string gameRoot, bool partial, bool instanceMode, int archiveMaterialCount)
    {
        var sb = new StringBuilder();
        sb.AppendLine("LE3 OFFLINE COMPILER vs SHIPPING SHADER MAPS - PARITY REPORT" + (partial ? "  [PARTIAL SNAPSHOT - run still in progress]" : ""));
        sb.AppendLine($"Game: {gameRoot}  compile threads/material: {threads}  scope: {mode}");
        sb.AppendLine($"Elapsed {elapsed.TotalMinutes:F1} min (setup+census {setupMs} ms){(budgetHit ? "  [STOPPED: time budget reached before all packages]" : "")}");
        sb.AppendLine($"Reference shader maps: {index.TotalMaps} ({index.BaseMaps} with empty static parameter lists; duplicate keys {index.DuplicateIds}). Embedded base graphs: {archiveMaterialCount}." +
            (census == null ? "" : $" Unique object names: {census.UniqueNames}."));
        if (skipped.Count > 0)
            sb.AppendLine("SKIPPED packages (opt in with LE3_PARITY_INCLUDE_EFFECTS=1 or LE3_PARITY_ONLY_EFFECTS=1): " +
                          string.Join(", ", skipped.Select(x => instanceMode ? x.Name : $"{x.Name} ({x.Materials})")));
        var phases = new Dictionary<string, long>();
        foreach (var st in new[] { look, compared }) foreach (var p in st.PhaseMs) phases[p.Key] = phases.GetValueOrDefault(p.Key) + p.Value;
        sb.AppendLine($"{(instanceMode ? "Cooked packages" : "Graph blocks")} processed {look.Packages}/{packagesPlanned} (open failures {look.PackagesFailedToOpen}); phase ms (summed over threads): " +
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
            sb.AppendLine($"  object DB: sample relative path \"{cooked.SampleRelativePath}\"; materials in >1 cooked file {cooked.MaterialsWithMultipleFiles}; distinct cooked packages opened {cooked.DistinctOpened}");
        }
        sb.AppendLine($"  cooked usage-flag overlay: {cooked.FlagOverlayMaterials} materials, {cooked.FlagOverlayCount} flags; top: " +
            string.Join(", ", cooked.FlagOverlayNames.OrderByDescending(x => x.Value).Take(8).Select(x => $"{x.Key} x{x.Value}")));
        foreach (var kv in look.Samples.OrderBy(k => k.Key)) foreach (var t in kv.Value.Take(1)) sb.AppendLine($"    sample [{kv.Key}]: {Trunc(t, 170)}");
        foreach (var g in look.Failures) sb.AppendLine($"  lookup/harness failure x{g.Value.Count}: {g.Key} e.g. {Trunc(g.Value.Example, 120)}");
        sb.AppendLine("  Texture metadata resolution: " + string.Join("; ", resolver.Outcomes.OrderByDescending(p => p.Value).Select(p => $"{p.Key} {p.Value}")));
        foreach (string error in resolver.MetadataErrors) sb.AppendLine("    metadata error: " + error);
        foreach (string request in resolver.MissingMetadataRequests) sb.AppendLine("    unresolved texture: " + request);
        sb.AppendLine();

        AppendGroup(sb, "EXACT COOKED KEY", compared, 10, 5);

        sb.AppendLine("== COMPLETE DIFFERING-MATERIAL INVENTORY (not truncated examples) ==");
        foreach (var row in compared.DifferentMaterialInventory.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) sb.AppendLine("  exact: " + row);
        sb.AppendLine("== COMPLETE ORDERED-UNIFORM DIFFERENCE INVENTORY (one reason per mismatching root) ==");
        foreach (var row in compared.UniformDifferenceInventory.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) sb.AppendLine("  exact: " + row);

        sb.AppendLine("== SHIPPING SHADER DXBC CHUNKS (first shipping shader compared) ==");
        if (first.Shipping != null)
        {
            sb.AppendLine("Shader: " + first.ShippingName);
            DescribeChunks(sb, "shipping", first.Shipping);
        }
        else sb.AppendLine("No shipping shader was fetched in this run.");
        if (first.Ours != null) DescribeChunks(sb, "ours", first.Ours);
        return sb.ToString();
    }

    private static void AppendGroup(StringBuilder sb, string title, Stats s, int topFailures, int topDiffs)
    {
        sb.AppendLine($"=========== {title} ===========");
        sb.AppendLine($"Materials: {s.Materials}; harness exceptions {s.Exceptions}");
        sb.AppendLine($"  translate failed: {s.TranslateFailed}; plan failed: {s.PlanFailed}; planned & compiled: {s.FullyCompiled + s.CompilePartial} (all jobs compiled {s.FullyCompiled}, some job failed {s.CompilePartial})");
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
        sb.AppendLine("    top shipping-only: " + string.Join("; ", s.MissingByType.OrderByDescending(p => p.Value).Take(4).Select(p => $"{p.Key} x{p.Value}")));
        sb.AppendLine("    top plan-only: " + string.Join("; ", s.UnexpectedByType.OrderByDescending(p => p.Value).Take(4).Select(p => $"{p.Key} x{p.Value}")));
        sb.AppendLine("  Uniform mismatch patterns:");
        foreach (var e in s.UniformExamples.Take(2)) sb.AppendLine("    " + Trunc(e, 260));
        WriteGroups(sb, s.UniformDiffPatterns, 5);
        sb.AppendLine("  'Different' bytecode - most common first-differing-line patterns:");
        WriteGroups(sb, s.DiffPatterns, topDiffs, 3);
        sb.AppendLine();
    }

    private static void WriteGroups(StringBuilder sb, Dictionary<string, Group> groups, int top, int maxExampleLen = 1)
    {
        if (groups.Count == 0) { sb.AppendLine("  (none)"); return; }
        foreach (var g in groups.OrderByDescending(p => p.Value.Count).Take(top))
        {
            sb.AppendLine($"  {g.Value.Count,6}x {Trunc(g.Key, 230)}");
            sb.AppendLine($"          e.g. {Trunc(g.Value.Example, 260)}");
        }
        if (groups.Count > top) sb.AppendLine($"  ... and {groups.Count - top} more groups");
    }

    // ---- misc helpers -----------------------------------------------------------------------------

    /// <summary>Plan errors look like "ShaderType / VertexFactory: reason"; group by reason only.</summary>
    private static string StripIdentity(string message)
    {
        int i = message.IndexOf(": ", StringComparison.Ordinal);
        return i > 0 && message[..i].Contains(" / ", StringComparison.Ordinal) ? message[(i + 2)..] : message;
    }

    private static string Describe(ShaderPermutationIdentity p) => p.ShaderTypeName + (p.VertexFactoryTypeName == null ? "" : "/" + p.VertexFactoryTypeName);

    private static void AddMs(Stats s, string phase, Stopwatch sw) => s.PhaseMs[phase] = s.PhaseMs.GetValueOrDefault(phase) + sw.ElapsedMilliseconds;
    /// <summary>Compares the shipping SM3 resource with what an installer would write from this translation.
    /// Disk slots 2..5 of the serialized bitfield are Time, DynamicParameter, LightmapUVs and WPO-connected
    /// (FMaterialResource::Serialize 0x7ff74ab556a0), whatever MaterialResource names them.</summary>
    private static void CompareResourceFields(Stats stats, string where, MaterialResource shipping, TranslationResult t,
        IReadOnlyList<ExportEntry> instanceChain, MaterialShaderMap map, bool isInstance)
    {
        void Check(string field, object ours, object ship)
        {
            bool same = Equals(ours, ship);
            Bump(stats.ResourceFields, field + (same ? ": match" : ": mismatch"));
            if (!same) AddGroup(stats.ResourceFieldExamples, $"{field}: ours {ours} shipping {ship}", where);
        }
        // What an installer writes (LE3MaterialResourceBuilder), field by field against the cooked resource.
        var built = LE3MaterialResourceBuilder.Build(t, shipping.ID);
        Check("bit0 SceneColor", built.bUsesSceneColor, shipping.bUsesSceneColor);
        Check("bit1 SceneDepth", built.bUsesSceneDepth, shipping.bUsesSceneDepth);
        Check("bit2 Time", built.bUsesDynamicParameter, shipping.bUsesDynamicParameter);
        Check("bit3 DynamicParameter", built.bUsesLightmapUVs, shipping.bUsesLightmapUVs);
        Check("bit4 LightmapUVs", built.bUsesMaterialVertexPositionOffset, shipping.bUsesMaterialVertexPositionOffset);
        Check("bit5 WPO connected", built.bUsesVertexColor, shipping.bUsesVertexColor);
        Check("NumUserTexCoords", built.NumUserTexCoords, shipping.NumUserTexCoords);
        Check("UsingTransforms", built.UsingTransforms, shipping.UsingTransforms);
        Check(isInstance ? "instance ID is map BaseMaterialId" : "ID is map BaseMaterialId", true, map.StaticParameters?.BaseMaterialId == shipping.ID);
        Check("MaxTextureDependencyLength", built.MaxTextureDependencyLength, shipping.MaxTextureDependencyLength);
        if (built.MaxTextureDependencyLength != shipping.MaxTextureDependencyLength)
            AddGroup(stats.ResourceFieldExamples, "MaxTextureDependencyLength node classes: " + string.Join(",", t.Graph.ReachableExpressions
                .Select(e => e.ClassName.Replace("MaterialExpression", "")).Distinct().Order()), where);
        static string Lookups(MaterialResource r) => string.Join(" ", (r.TextureLookups ?? [])
            .Select(l => $"({l.TexCoordIndex},{l.TextureIndex},{l.UScale:R},{l.VScale:R},{l.Unk})"));
        Check("TextureLookups", Lookups(built), Lookups(shipping));
        Check("CompileErrors empty", true, (shipping.CompileErrors?.Length ?? 0) == 0);
        Check("TextureDependencyLengthMap empty", true, (shipping.TextureDependencyLengthMap?.Count ?? 0) == 0);
        Check("DroppedFallbackComponents", built.DummyDroppedFallbackComponents, shipping.DummyDroppedFallbackComponents);

        // Compare texture identities across the archived graph and the cooked resource.
        var ours = LE3MaterialResourceBuilder.GetUniformExpressionTexturePaths(t).Select(p => p.ToLowerInvariant()).ToArray();
        if (!ShippingTexturePaths.TryGetValue(shipping, out var shippingPaths)) { Bump(stats.ResourceFields, "UniformExpressionTextures: shipping paths unknown"); return; }
        // A cooked forced export drops its package root, so a shipping path may be a suffix of ours.
        var ship = shippingPaths.Select((p, i) => p.ToLowerInvariant()).ToArray();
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
        if (instanceChain != null)
        {
            // Instance resources append each compiled texture parameter's effective value (LE3MaterialResourceBuilder).
            string Effective(string name)
            {
                foreach (var e in instanceChain)
                    foreach (var v in (IEnumerable<StructProperty>)e.GetProperty<ArrayProperty<StructProperty>>("TextureParameterValues") ?? [])
                        if (string.Equals(v.GetProp<NameProperty>("ParameterName")?.Value.Instanced, name, StringComparison.OrdinalIgnoreCase) &&
                            v.GetProp<ObjectProperty>("ParameterValue")?.ResolveToEntry(e.FileRef) is { } tex)
                            return tex.InstancedFullPath.ToLowerInvariant();
                return null;
            }
            static bool SamePath(string a, string b) => a == b || a.EndsWith("." + b, StringComparison.Ordinal) || b.EndsWith("." + a, StringComparison.Ordinal);
            var predicted = ours.ToList();
            foreach (string value in LE3MaterialResourceBuilder.GetInstanceTextureParameterOrder(t).Select(Effective))
                if (value != null && !predicted.Any(o => SamePath(o, value))) predicted.Add(value);
            bool same = predicted.Count == shippingPaths.Length && predicted.Zip(shippingPaths.Select(p => p.ToLowerInvariant())).All(x => SamePath(x.First, x.Second));
            Bump(stats.ResourceFields, "UniformExpressionTextures with instance parameters: " + (same ? "match" : "mismatch"));
            if (!same)
            {
                AddGroup(stats.ResourceFieldExamples, "UniformExpressionTextures with instance parameters: mismatch", where);
                string log = Environment.GetEnvironmentVariable("LE3_PARITY_TEXLOG");
                if (!string.IsNullOrEmpty(log)) lock (MembershipLogLock) File.AppendAllText(log,
                    $"{where}\n  predicted [{string.Join(", ", predicted)}]\n  shipping  [{string.Join(", ", shippingPaths)}]\n");
            }
            return;
        }
        if (relation != "identical")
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

    /// <summary>Strips paths, numbers and names so equivalent causes group together.</summary>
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
