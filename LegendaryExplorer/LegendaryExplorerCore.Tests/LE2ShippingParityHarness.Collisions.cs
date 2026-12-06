using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using LegendaryExplorerCore.Packages;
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
    private readonly record struct RawGuid(int A, int B, int C, int D)
    {
        public bool IsZero => A == 0 && B == 0 && C == 0 && D == 0;
        public override string ToString() => $"({A},{B},{C},{D})";
    }

    private sealed record CookedCandidate(
        string SourcePackage,
        string ObjectPath,
        string MemoryFullPath,
        string ClassName,
        string SampleFile,
        RawGuid? MGuid,
        RawGuid? LightingGuid,
        Guid ResourceId,
        int ExpressionsCount,
        HashSet<RawGuid> ParamGuids,
        string[] UniformTexturePaths,
        MaterialResource Resource,
        bool? EffectsOwnerSupportsStaticMeshes,
        Dictionary<string, bool> UsageFlags);

    private sealed record CollidingGroup(
        string PackageLower,
        string NameLower,
        string SourcePackage,
        string MaterialName,
        List<CookedCandidate> Candidates);

    private static RawGuid? ReadRawGuid(PropertyCollection props, string name)
    {
        var s = props.GetProp<StructProperty>(name);
        if (s == null) return null;
        int a = s.GetProp<IntProperty>("A")?.Value ?? 0;
        int b = s.GetProp<IntProperty>("B")?.Value ?? 0;
        int c = s.GetProp<IntProperty>("C")?.Value ?? 0;
        int d = s.GetProp<IntProperty>("D")?.Value ?? 0;
        var g = new RawGuid(a, b, c, d);
        return g.IsZero ? null : g;
    }

    private static HashSet<RawGuid> ReadExpressionParamGuids(ExportEntry material)
    {
        var set = new HashSet<RawGuid>();
        var pkg = material.FileRef;
        var exprs = material.GetProperties().GetProp<ArrayProperty<ObjectProperty>>("Expressions");
        if (exprs == null) return set;
        foreach (var op in exprs)
        {
            if (op.Value <= 0 || pkg.GetEntry(op.Value) is not ExportEntry exp) continue;
            var g = ReadRawGuid(exp.GetProperties(), "ExpressionGUID");
            if (g != null) set.Add(g.Value);
        }
        return set;
    }

    private static Dictionary<string, bool> ReadUsageFlags(PropertyCollection props)
    {
        var d = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var bp in props.OfType<BoolProperty>())
        {
            string n = bp.Name.Name;
            if (n.StartsWith("bUsedWith", StringComparison.Ordinal) || n == "bUsedAsSpecialEngineMaterial")
                d[n] = bp.Value;
        }
        return d;
    }

    private static List<CollidingGroup> FindCollidingCookedGroups(string gameRoot)
    {
        var files = OfficialCookedPackages(gameRoot).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
        // Map MemoryFullPath -> (ClassName, first file containing it)
        var cooked = new ConcurrentDictionary<string, (string ClassName, string File)>(StringComparer.OrdinalIgnoreCase);

        Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, file =>
        {
            using IMEPackage pkg = MEPackageHandler.UnsafePartialLoad(file, _ => false);
            foreach (var exp in pkg.Exports)
            {
                if (!exp.IsDefaultObject && exp.ClassName is "Material" or "DecalMaterial")
                    cooked.TryAdd(exp.MemoryFullPath, (exp.ClassName, file));
            }
        });

        // Group by (SourcePackage, MaterialName) and keep only colliding groups (count > 1)
        var collidingPathsByFile = new Dictionary<string, List<(string MemPath, string SourcePkg, string ObjPath, string ClassName)>>(StringComparer.OrdinalIgnoreCase);
        var collidingKeys = new HashSet<(string Pkg, string Name)>();
        foreach (var group in cooked.GroupBy(kv =>
        {
            int firstDot = kv.Key.IndexOf('.');
            int lastDot = kv.Key.LastIndexOf('.');
            return (kv.Key[..firstDot].ToLowerInvariant(), kv.Key[(lastDot + 1)..].ToLowerInvariant());
        }))
        {
            if (group.Count() <= 1) continue;
            collidingKeys.Add(group.Key);
            foreach (var (memPath, info) in group)
            {
                int firstDot = memPath.IndexOf('.');
                string srcPkg = memPath[..firstDot];
                string objPath = memPath[(firstDot + 1)..];
                if (!collidingPathsByFile.TryGetValue(info.File, out var list))
                    collidingPathsByFile[info.File] = list = [];
                list.Add((memPath, srcPkg, objPath, info.ClassName));
            }
        }

        // Load only the needed files to inspect candidate cooked materials
        var candidates = new ConcurrentBag<CookedCandidate>();
        Parallel.ForEach(collidingPathsByFile, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, kv =>
        {
            string file = kv.Key;
            var wanted = kv.Value.ToDictionary(x => x.MemPath, StringComparer.OrdinalIgnoreCase);
            using IMEPackage pkg = MEPackageHandler.UnsafePartialLoad(file, e =>
                e.ClassName is "Material" or "DecalMaterial" or "RvrEffectsMaterialUser" || e.IsA("MaterialExpression"));
            foreach (var exp in pkg.Exports)
            {
                if (exp.IsDefaultObject || exp.ClassName is not ("Material" or "DecalMaterial")) continue;
                if (!wanted.Remove(exp.MemoryFullPath, out var meta)) continue;
                var props = exp.GetProperties();
                var res = ObjectBinary.From<Material>(exp).SM3MaterialResource;
                var texPaths = (res?.UniformExpressionTextures ?? [])
                    .Select(u => pkg.GetEntry(u) is ExportEntry te ? te.MemoryFullPath : pkg.GetEntry(u)?.InstancedFullPath ?? $"<missing {u}>")
                    .ToArray();
                bool? effStatic = exp.Parent is ExportEntry effOwner && effOwner.IsA("RvrEffectsMaterialUser")
                    ? effOwner.GetProperties().GetProp<BoolProperty>("m_bSupportsStaticMeshes")?.Value == true
                    : null;
                candidates.Add(new CookedCandidate(
                    meta.SourcePkg,
                    meta.ObjPath,
                    meta.MemPath,
                    meta.ClassName,
                    file,
                    ReadRawGuid(props, "m_Guid"),
                    ReadRawGuid(props, "LightingGuid"),
                    res?.ID ?? Guid.Empty,
                    props.GetProp<ArrayProperty<ObjectProperty>>("Expressions")?.Count ?? 0,
                    ReadExpressionParamGuids(exp),
                    texPaths,
                    res,
                    effStatic,
                    ReadUsageFlags(props)));
            }
        });

        return candidates
            .GroupBy(c =>
            {
                int lastDot = c.ObjectPath.LastIndexOf('.');
                string matName = lastDot >= 0 ? c.ObjectPath[(lastDot + 1)..] : c.ObjectPath;
                return (c.SourcePackage.ToLowerInvariant(), matName.ToLowerInvariant());
            })
            .Select(g =>
            {
                var list = g.OrderBy(c => c.MemoryFullPath, StringComparer.OrdinalIgnoreCase).ToList();
                int lastDot = list[0].ObjectPath.LastIndexOf('.');
                string matName = lastDot >= 0 ? list[0].ObjectPath[(lastDot + 1)..] : list[0].ObjectPath;
                return new CollidingGroup(g.Key.Item1, g.Key.Item2, list[0].SourcePackage, matName, list);
            })
            .OrderBy(g => g.SourcePackage, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.MaterialName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static readonly Regex T3DMGuidRegex = new(
        @"^\s*m_Guid=\(A=(-?\d+),B=(-?\d+),C=(-?\d+),D=(-?\d+)\)\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Matches colliding (SourcePackage, MaterialName) T3Ds to their exact cooked LE2 material by
    /// requiring a unique (ClassName, m_Guid) match among the cooked candidates in that package.
    /// </summary>
    private static Dictionary<(string Package, string Name), UniqueCookedMaterial> ResolveCollidingCookedMaterialsByGuid(
        string gameRoot, string t3dSourceDir)
    {
        var groups = FindCollidingCookedGroups(gameRoot);
        var t3dByKey = new Dictionary<(string Package, string Name), string>();
        foreach (string file in Directory.EnumerateFiles(t3dSourceDir, "*.t3d", SearchOption.AllDirectories))
        {
            string pkgDir = Path.GetRelativePath(t3dSourceDir, Path.GetDirectoryName(file)!);
            if (pkgDir == "." || pkgDir.Contains(Path.DirectorySeparatorChar)) continue;
            string stem = Path.GetFileNameWithoutExtension(file);
            t3dByKey[(pkgDir.ToLowerInvariant(), stem.ToLowerInvariant())] = file;
        }

        var resolved = new Dictionary<(string Package, string Name), UniqueCookedMaterial>();
        foreach (var group in groups)
        {
            var key = (group.PackageLower, group.NameLower);
            if (!t3dByKey.TryGetValue(key, out string t3dPath)) continue;

            string rootClass = null;
            RawGuid? rootMGuid = null;
            int depth = 0;
            foreach (string line in File.ReadLines(t3dPath))
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("Begin Object ", StringComparison.OrdinalIgnoreCase))
                {
                    if (depth == 0)
                    {
                        var header = T3DRootHeader.Match(trimmed);
                        if (header.Success) rootClass = header.Groups[1].Value;
                    }
                    depth++;
                    continue;
                }
                if (trimmed.Equals("End Object", StringComparison.OrdinalIgnoreCase))
                {
                    depth--;
                    continue;
                }
                if (depth == 1 && rootMGuid == null)
                {
                    var m = T3DMGuidRegex.Match(line);
                    if (m.Success)
                    {
                        var g = new RawGuid(
                            int.Parse(m.Groups[1].Value),
                            int.Parse(m.Groups[2].Value),
                            int.Parse(m.Groups[3].Value),
                            int.Parse(m.Groups[4].Value));
                        if (!g.IsZero) rootMGuid = g;
                    }
                }
            }
            if (rootClass == null || rootMGuid == null) continue;

            var matches = group.Candidates
                .Where(c => string.Equals(c.ClassName, rootClass, StringComparison.OrdinalIgnoreCase) &&
                            c.MGuid != null && c.MGuid.Value == rootMGuid.Value)
                .ToList();
            if (matches.Count == 1)
            {
                var c = matches[0];
                resolved[key] = new UniqueCookedMaterial(c.SourcePackage, c.ObjectPath, c.MemoryFullPath, c.ClassName);
            }
        }
        return resolved;
    }

    private sealed record CandidateEval(
        CookedCandidate Candidate,
        bool ClassMatch,
        bool MGuidMatch,
        bool ParamGuidExact,
        int ParamGuidOverlap,
        bool Translated,
        bool UniformsMatch,
        bool TexturesMatch,
        bool LookupsMatch,
        bool ResourceMatch,
        bool MembershipMatch,
        int ByteIdenticalJobs,
        int TotalJobs,
        string Note);

    private static bool HasBareLocalTexture(ExportEntry graph, string sourcePackage)
    {
        var package = graph.FileRef;
        foreach (ExportEntry entry in graph.GetAllDescendants().OfType<ExportEntry>().Prepend(graph))
        {
            foreach (var reference in ObjectPropertiesIn(entry.GetProperties()))
            {
                if (package.GetEntry(reference.Value) is not ImportEntry tex || !tex.IsA("Texture")) continue;
                if (tex.Parent != null && tex.Parent.idxLink == 0 &&
                    string.Equals(tex.Parent.ObjectName.Instanced, sourcePackage, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    private static void ResolveLocalTexturesForCandidate(ExportEntry graph, CookedCandidate candidate)
    {
        var package = graph.FileRef;
        string prefix = candidate.SourcePackage + ".";
        var lookup = candidate.UniformTexturePaths
            .Where(p => p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(p =>
            {
                int lastDot = p.LastIndexOf('.');
                return (Name: lastDot >= 0 ? p[(lastDot + 1)..] : p, Path: p);
            })
            .Distinct()
            .ToLookup(x => x.Name, x => x.Path, StringComparer.OrdinalIgnoreCase);
        if (lookup.Count == 0) return;

        foreach (ExportEntry entry in graph.GetAllDescendants().OfType<ExportEntry>().Prepend(graph))
        {
            var props = entry.GetProperties();
            bool changed = false;
            foreach (var reference in ObjectPropertiesIn(props))
            {
                if (package.GetEntry(reference.Value) is not ImportEntry tex || !tex.IsA("Texture")) continue;
                // Only rewrite bare source-package-level imports (e.g. SourcePkg.TexName)
                if (tex.Parent == null || tex.Parent.idxLink != 0 ||
                    !string.Equals(tex.Parent.ObjectName.Instanced, candidate.SourcePackage, StringComparison.OrdinalIgnoreCase))
                    continue;
                var matches = lookup[tex.ObjectName.Instanced].ToArray();
                if (matches.Length != 1) continue;
                if (string.Equals(matches[0], tex.InstancedFullPath, StringComparison.OrdinalIgnoreCase)) continue;
                reference.Value = package.GetEntryOrAddImport(matches[0], tex.ClassName, tex.PackageFile).UIndex;
                changed = true;
            }
            if (changed) entry.WriteProperties(props);
        }
    }

    private static void ApplyUsageFlags(ExportEntry graph, Dictionary<string, bool> cookedFlags)
    {
        static bool IsUsageFlag(string name) => name.StartsWith("bUsedWith", StringComparison.Ordinal) || name == "bUsedAsSpecialEngineMaterial";
        var props = graph.GetProperties();
        var names = cookedFlags.Keys.Concat(props.OfType<BoolProperty>().Select(p => p.Name.Name).Where(IsUsageFlag)).Distinct().ToList();
        bool changed = false;
        foreach (string name in names)
        {
            bool cookedVal = cookedFlags.GetValueOrDefault(name, false);
            bool graphVal = props.GetProp<BoolProperty>(name)?.Value == true;
            if (cookedVal == graphVal) continue;
            props.AddOrReplaceProp(new BoolProperty(cookedVal, name));
            changed = true;
        }
        if (changed) graph.WriteProperties(props);
    }

    private static bool TexturePathsMatch(string[] ours, string[] ship)
    {
        if (ours.Length != ship.Length) return false;
        var o = ours.Select(x => x.ToLowerInvariant()).ToArray();
        var s = ship.Select(x => x.ToLowerInvariant()).ToArray();
        for (int i = 0; i < s.Length; i++)
        {
            if (o[i] == s[i]) continue;
            if (o[i].EndsWith("." + s[i], StringComparison.Ordinal) || s[i].EndsWith("." + o[i], StringComparison.Ordinal)) continue;
            return false;
        }
        return true;
    }

    [TestMethod]
    [TestCategory("ShippingParity")]
    public void MatchCollidingMaterials()
    {
        string source = Environment.GetEnvironmentVariable("LE2_PARITY_GRAPH_SOURCE");
        if (string.IsNullOrWhiteSpace(source))
            Assert.Inconclusive("Set LE2_PARITY_GRAPH_SOURCE to the T3D export directory.");
        string reportPath = Environment.GetEnvironmentVariable("LE2_COLLISION_REPORT")
            ?? Path.Combine(Path.GetTempPath(), "le2_collision_match.txt");

        WithInstalledGame(gameRoot =>
        {
            var sw = Stopwatch.StartNew();
            var groups = FindCollidingCookedGroups(gameRoot);
            var groupByKey = groups.ToDictionary(g => (g.PackageLower, g.NameLower));
            Console.WriteLine($"Loaded {groups.Count} colliding groups ({groups.Sum(g => g.Candidates.Count)} candidates) in {sw.Elapsed.TotalSeconds:F1}s.");

            // Pack the 148 colliding T3Ds into a temporary archive using MaterialGraphArchive's exact pipeline
            string tempZip = Path.Combine(Path.GetTempPath(), $"le2_colliding_tmp_{Guid.NewGuid():N}.zip");
            try
            {
                var packRes = MaterialGraphArchive.CreateFromT3DDirectory(
                    source,
                    tempZip,
                    gameRoot,
                    game: MEGame.LE2,
                    resolveSourceGraph: (pkgDir, stem) =>
                        groupByKey.TryGetValue((pkgDir.ToLowerInvariant(), stem.ToLowerInvariant()), out var grp)
                            ? (grp.SourcePackage, grp.MaterialName)
                            : null);
                Console.WriteLine($"Packed {packRes.MaterialCount} colliding T3Ds (errors: {packRes.ImportErrors.Count}).");

                // Clean the temp archive's unshipped textures + unambiguous local texture paths
                var shipped = Shipped(gameRoot);
                using var rawArchive = new MaterialGraphArchive(MEGame.LE2, new MemoryStream(File.ReadAllBytes(tempZip)));
                using MemoryStream cleanedStream = rawArchive.Repack((block, package) =>
                {
                    var removed = new HashSet<int>();
                    foreach (var material in package.Exports.Where(IsGraph))
                        removed.UnionWith(Reach(material).Removable.Select(e => e.UIndex));
                    CorrectReferences(block, package, removed, shipped);
                    return Without(package, removed);
                });
                using var archive = new MaterialGraphArchive(MEGame.LE2, cleanedStream);

                RefShaderCacheReader.PopulateOffsets(MEGame.LE2);
                var index = ShippingIndex.Build();
                string shaderDir = Path.Combine(gameRoot, "Engine", "Shaders");
                var snapshot = LE3ShaderSourceSnapshot.FromDirectory(shaderDir, 1252);
                using var cooked = new CookedResolver(gameRoot, archive);
                using var texResolver = new TextureResolver(gameRoot, cooked.FindTextureDonorFiles, findPrimaryFile: cooked.FindInstalledFile);

                var compileCache = new InstanceCompileCache();
                var progressPath = reportPath + ".progress";
                int doneGroups = 0;

                var sb = new StringBuilder();
                sb.AppendLine("LE2 COLLIDING (SourcePackage, MaterialName) T3D MATCHING REPORT");
                sb.AppendLine($"Colliding groups: {groups.Count} ({groups.Sum(g => g.Candidates.Count)} cooked candidates); T3Ds packed: {packRes.MaterialCount}");
                sb.AppendLine();

                int exactSingle = 0, exactMultiIdentical = 0, exactMultiDistinct = 0, mGuidOnly = 0, noMatch = 0;
                int mGuidMatchedTotal = 0, mGuidMissingInT3D = 0, mGuidUnmatched = 0;
                var matchedMappings = new List<string>();

                foreach (var block in archive.Blocks)
                {
                    using IMEPackage blockPkg = archive.OpenGraphPackage(block);
                    var graphNames = blockPkg.Exports.Where(IsGraph).Select(e => e.InstancedFullPath).ToList();
                    foreach (string graphPath in graphNames)
                    {
                        var key = (block.SourcePackage.ToLowerInvariant(), graphPath.ToLowerInvariant());
                        if (!groupByKey.TryGetValue(key, out var group)) continue;

                        var baseExport = blockPkg.FindExport(graphPath);
                        var baseProps = baseExport.GetProperties();
                        var t3dMGuid = ReadRawGuid(baseProps, "m_Guid");
                        var t3dParamGuids = ReadExpressionParamGuids(baseExport);
                        if (t3dMGuid == null) mGuidMissingInT3D++;

                        bool hasBareLocal = HasBareLocalTexture(baseExport, group.SourcePackage);
                        MaterialShaderCompiler sharedCompiler = null;
                        TranslationResult sharedTranslation = null;
                        string sharedTranslateError = null;
                        if (!hasBareLocal)
                        {
                            sharedCompiler = new MaterialShaderCompiler(
                                new ResolvedMaterialCompilationInput(baseExport),
                                null,
                                texResolver.Get,
                                null,
                                (path, cls) => blockPkg.GetEntryOrAddImport(path, cls, "Engine"));
                            try
                            {
                                sharedTranslation = sharedCompiler.TranslateMaterialResourceHlsl(snapshot);
                                if (!sharedTranslation.Success)
                                    sharedTranslateError = $"translate err: {string.Join("; ", sharedTranslation.Errors.Take(2))}";
                            }
                            catch (Exception ex)
                            {
                                sharedTranslateError = $"translate ex: {ex.Message}";
                            }
                        }

                        var evals = new List<CandidateEval>();
                        foreach (var cand in group.Candidates)
                        {
                            bool classMatch = string.Equals(baseExport.ClassName, cand.ClassName, StringComparison.OrdinalIgnoreCase);
                            bool mGuidMatch = t3dMGuid != null && cand.MGuid != null && t3dMGuid.Value == cand.MGuid.Value;
                            int paramOverlap = t3dParamGuids.Count == 0 ? 0 : t3dParamGuids.Count(cand.ParamGuids.Contains);
                            bool paramExact = t3dParamGuids.Count > 0 && cand.ParamGuids.SetEquals(t3dParamGuids);

                            if (!classMatch)
                            {
                                evals.Add(new CandidateEval(cand, false, mGuidMatch, paramExact, paramOverlap, false, false, false, false, false, false, 0, 0, "class mismatch"));
                                continue;
                            }

                            IMEPackage trialPkg = null;
                            ExportEntry trialGraph = baseExport;
                            MaterialShaderCompiler compiler = sharedCompiler;
                            TranslationResult translation = sharedTranslation;
                            try
                            {
                                if (hasBareLocal)
                                {
                                    trialPkg = archive.OpenGraphPackage(block);
                                    trialGraph = trialPkg.FindExport(graphPath);
                                    ResolveLocalTexturesForCandidate(trialGraph, cand);
                                    compiler = new MaterialShaderCompiler(
                                        new ResolvedMaterialCompilationInput(trialGraph),
                                        null,
                                        texResolver.Get,
                                        null,
                                        (path, cls) => trialPkg.GetEntryOrAddImport(path, cls, "Engine"));
                                    try { translation = compiler.TranslateMaterialResourceHlsl(snapshot); }
                                    catch (Exception ex)
                                    {
                                        evals.Add(new CandidateEval(cand, true, mGuidMatch, paramExact, paramOverlap, false, false, false, false, false, false, 0, 0, $"translate ex: {ex.Message}"));
                                        continue;
                                    }
                                    if (!translation.Success)
                                    {
                                        evals.Add(new CandidateEval(cand, true, mGuidMatch, paramExact, paramOverlap, false, false, false, false, false, false, 0, 0, $"translate err: {string.Join("; ", translation.Errors.Take(2))}"));
                                        continue;
                                    }
                                }
                                else if (sharedTranslateError != null)
                                {
                                    evals.Add(new CandidateEval(cand, true, mGuidMatch, paramExact, paramOverlap, false, false, false, false, false, false, 0, 0, sharedTranslateError));
                                    continue;
                                }

                                bool hasMap = index.ById.TryGetValue(cand.ResourceId, out var map);
                                bool uniformsMatch = hasMap && CompareUniformExpressionsWithShaderMap(translation, map).MatchesExpectedUniformExpressions;
                                var built = MaterialResourceBuilder.Build(translation, cand.ResourceId);
                                var ourTex = MaterialResourceBuilder.GetUniformExpressionTexturePaths(translation).ToArray();
                                bool texMatch = TexturePathsMatch(ourTex, cand.UniformTexturePaths);
                                static string LookupsStr(MaterialResource r) => string.Join(" ", (r?.TextureLookups ?? [])
                                    .Select(l => $"({l.TexCoordIndex},{l.TextureIndex},{l.UScale:R},{l.VScale:R},{l.MaterialPropertyMask})"));
                                bool lookupsMatch = LookupsStr(built) == LookupsStr(cand.Resource);
                                bool resMatch = cand.Resource != null &&
                                    built.bUsesSceneColor == cand.Resource.bUsesSceneColor &&
                                    built.bUsesSceneDepth == cand.Resource.bUsesSceneDepth &&
                                    built.bUsesDynamicParameter == cand.Resource.bUsesDynamicParameter &&
                                    built.bUsesLightmapUVs == cand.Resource.bUsesLightmapUVs &&
                                    built.bUsesMaterialVertexPositionOffset == cand.Resource.bUsesMaterialVertexPositionOffset &&
                                    built.bUsesVertexColor == cand.Resource.bUsesVertexColor &&
                                    built.NumUserTexCoords == cand.Resource.NumUserTexCoords &&
                                    built.UsingTransforms == cand.Resource.UsingTransforms &&
                                    built.MaxTextureDependencyLength == cand.Resource.MaxTextureDependencyLength;

                                bool membershipMatch = false;
                                int byteIdentical = 0, totalJobs = 0;
                                string note = "";

                                // Compile and verify bytecode whenever m_Guid matches OR uniforms+textures match!
                                if (hasMap && (mGuidMatch || (uniformsMatch && texMatch)))
                                {
                                    // Apply candidate usage flags on an isolated graph copy for planning
                                    using IMEPackage planPkg = archive.OpenGraphPackage(block);
                                    var planGraph = planPkg.FindExport(graphPath);
                                    if (hasBareLocal) ResolveLocalTexturesForCandidate(planGraph, cand);
                                    ApplyUsageFlags(planGraph, cand.UsageFlags);
                                    var planCompiler = new MaterialShaderCompiler(
                                        new ResolvedMaterialCompilationInput(planGraph),
                                        null,
                                        texResolver.Get,
                                        null,
                                        (path, cls) => planPkg.GetEntryOrAddImport(path, cls, "Engine"));
                                    var planTranslation = planCompiler.TranslateMaterialResourceHlsl(snapshot);
                                    Func<ResolvedMaterialCompilationInput, ShaderCompileTarget, bool?> resShouldCache =
                                        cand.EffectsOwnerSupportsStaticMeshes is bool supportsStatic
                                            ? (_, target) => target.VertexFactoryTypeName != "FLocalVertexFactory" || supportsStatic
                                            : null;
                                    var plan = planCompiler.BuildKnownSubsetCompilePlan(planTranslation, cand.Resource, materialResourceShouldCache: resShouldCache);
                                    if (plan.Success)
                                    {
                                        var mem = ComparePlannedPermutationsWithShaderMap(plan, map);
                                        membershipMatch = mem.MatchesExpectedPermutations;
                                        var lookup = BuildShippingLookup(map);
                                        var cachedJobs = compileCache.ForMaterial(planTranslation.MaterialHlsl);
                                        totalJobs = plan.Jobs.Count;
                                        int matchedCount = 0;
                                        Parallel.ForEach(plan.Jobs, new ParallelOptions { MaxDegreeOfParallelism = 4 }, job =>
                                        {
                                            var compiled = cachedJobs.GetOrCompile(planCompiler, planTranslation, job, snapshot);
                                            if (compiled.Failure != null) return;
                                            string lk = job.Target.VertexFactoryTypeName == null
                                                ? job.Target.ShaderTypeName
                                                : job.Target.VertexFactoryTypeName + "|" + job.Target.ShaderTypeName;
                                            if (!lookup.TryGetValue(lk, out var sh)) return;
                                            byte[] shipBc = RefShaderCacheReader.GetShaderBytecode(MEGame.LE2, sh.Guid);
                                            if (shipBc != null && compiled.Result.Bytecode.AsSpan().SequenceEqual(shipBc))
                                                System.Threading.Interlocked.Increment(ref matchedCount);
                                        });
                                        byteIdentical = matchedCount;
                                    }
                                    else note = "plan failed";
                                }

                                evals.Add(new CandidateEval(cand, true, mGuidMatch, paramExact, paramOverlap, true,
                                    uniformsMatch, texMatch, lookupsMatch, resMatch, membershipMatch, byteIdentical, totalJobs, note));
                            }
                            finally
                            {
                                trialPkg?.Dispose();
                            }
                        }
                        doneGroups++;
                        File.WriteAllText(progressPath, $"{doneGroups}/{groups.Count} elapsed={sw.Elapsed.TotalSeconds:F1}s latest={group.SourcePackage}\\{group.MaterialName}");

                        var mGuidHits = evals.Where(e => e.MGuidMatch).ToList();
                        if (mGuidHits.Count > 0) mGuidMatchedTotal++;
                        else if (t3dMGuid != null) mGuidUnmatched++;

                        var fullByteHits = evals.Where(e => e.TotalJobs > 0 && e.ByteIdenticalJobs == e.TotalJobs && e.UniformsMatch && e.TexturesMatch && e.LookupsMatch && e.ResourceMatch).ToList();

                        string status;
                        if (fullByteHits.Count == 1)
                        {
                            exactSingle++;
                            var h = fullByteHits[0];
                            status = $"EXACT_SINGLE [mGuid={h.MGuidMatch}, paramExact={h.ParamGuidExact}, jobs={h.ByteIdenticalJobs}/{h.TotalJobs}, mem={h.MembershipMatch}] -> {h.Candidate.MemoryFullPath}";
                            matchedMappings.Add($"{group.SourcePackage}\\{group.MaterialName}\t{h.Candidate.MemoryFullPath}\t{h.Candidate.ClassName}\tmGuid={h.MGuidMatch}\tjobs={h.ByteIdenticalJobs}/{h.TotalJobs}");
                        }
                        else if (fullByteHits.Count > 1)
                        {
                            // Check if m_Guid uniquely picks one among fullByteHits
                            var mGuidAmongFull = fullByteHits.Where(e => e.MGuidMatch).ToList();
                            if (mGuidAmongFull.Count == 1)
                            {
                                exactSingle++;
                                var h = mGuidAmongFull[0];
                                status = $"EXACT_SINGLE_BY_MGUID (of {fullByteHits.Count} byte-identical candidates) [jobs={h.ByteIdenticalJobs}/{h.TotalJobs}] -> {h.Candidate.MemoryFullPath}";
                                matchedMappings.Add($"{group.SourcePackage}\\{group.MaterialName}\t{h.Candidate.MemoryFullPath}\t{h.Candidate.ClassName}\tmGuid=True\tjobs={h.ByteIdenticalJobs}/{h.TotalJobs}");
                            }
                            else
                            {
                                bool allSameId = fullByteHits.Select(e => e.Candidate.ResourceId).Distinct().Count() == 1;
                                if (allSameId) exactMultiIdentical++; else exactMultiDistinct++;
                                status = $"MULTI_FULL_MATCH (count={fullByteHits.Count}, sameResId={allSameId}, mGuidHits={mGuidAmongFull.Count}): " +
                                         string.Join(", ", fullByteHits.Select(e => $"{e.Candidate.MemoryFullPath}[mGuid={e.MGuidMatch},paramExact={e.ParamGuidExact}]"));
                            }
                        }
                        else if (mGuidHits.Count == 1)
                        {
                            mGuidOnly++;
                            var h = mGuidHits[0];
                            status = $"MGUID_ONLY [tr={h.Translated}, uni={h.UniformsMatch}, tex={h.TexturesMatch}, lkp={h.LookupsMatch}, res={h.ResourceMatch}, jobs={h.ByteIdenticalJobs}/{h.TotalJobs}, note={h.Note}] -> {h.Candidate.MemoryFullPath}";
                        }
                        else
                        {
                            noMatch++;
                            var best = evals.OrderByDescending(e => (e.UniformsMatch ? 4 : 0) + (e.TexturesMatch ? 2 : 0) + (e.ParamGuidExact ? 2 : 0))
                                .ThenByDescending(e => e.ParamGuidOverlap).FirstOrDefault();
                            status = $"NO_MATCH (cands={group.Candidates.Count}, mGuidHits={mGuidHits.Count}, t3dMGuid={t3dMGuid}) best: " +
                                     (best == null ? "none" : $"{best.Candidate.MemoryFullPath} [tr={best.Translated},uni={best.UniformsMatch},tex={best.TexturesMatch},lkp={best.LookupsMatch},pOvl={best.ParamGuidOverlap}/{t3dParamGuids.Count},note={best.Note}]");
                        }

                        sb.AppendLine($"  {group.SourcePackage}\\{group.MaterialName} ({group.Candidates.Count} cands): {status}");
                    }
                }

                sb.AppendLine();
                sb.AppendLine("== SUMMARY ==");
                sb.AppendLine($"  EXACT_SINGLE (100% bytecode + uniform + texture + lookup + resource): {exactSingle}");
                sb.AppendLine($"  MULTI_FULL_MATCH (identical ResourceId): {exactMultiIdentical}");
                sb.AppendLine($"  MULTI_FULL_MATCH (distinct ResourceId): {exactMultiDistinct}");
                sb.AppendLine($"  MGUID_ONLY (m_Guid matched, did not pass full bytecode): {mGuidOnly}");
                sb.AppendLine($"  NO_MATCH (likely unshipped T3D or missing texture): {noMatch}");
                sb.AppendLine($"  m_Guid stats: matched={mGuidMatchedTotal}, unmatched={mGuidUnmatched}, missingInT3D={mGuidMissingInT3D}");

                File.WriteAllText(reportPath, sb.ToString());
                Console.WriteLine(sb.ToString());
                Console.WriteLine("Report: " + reportPath);
            }
            finally
            {
                try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
            }
        });
    }
}
