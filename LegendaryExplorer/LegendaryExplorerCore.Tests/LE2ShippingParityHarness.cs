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
using LegendaryExplorerCore.Helpers;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Shaders;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.BinaryConverters.Shaders;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LegendaryExplorerCore.Tests;

[TestClass]
[DoNotParallelize]
public partial class LE2ShippingParityHarness
{
    protected virtual MEGame TargetGame => MEGame.LE2;
    protected virtual string EnvPrefix => "LE2";

    private string Env(string suffix) => Environment.GetEnvironmentVariable($"{EnvPrefix}_{suffix}");
    private string LowerPrefix => EnvPrefix.ToLowerInvariant();

    private static readonly Regex T3DRootHeader = new(@"^Begin Object Class=(Material|DecalMaterial) Name=(\S+)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private string InstalledGameRoot()
    {
        string gameRoot = Env("PARITY_GAME");
        if (!string.IsNullOrWhiteSpace(gameRoot)) return Path.GetFullPath(gameRoot);

        if (TargetGame == MEGame.LE1)
        {
            LE1Directory.DefaultGamePath = null;
            LE1Directory.ReloadDefaultGamePath();
            gameRoot = LE1Directory.DefaultGamePath;
        }
        else
        {
            LE2Directory.DefaultGamePath = null;
            LE2Directory.ReloadDefaultGamePath();
            gameRoot = LE2Directory.DefaultGamePath;
        }
        Assert.IsFalse(string.IsNullOrWhiteSpace(gameRoot), $"LEX could not find an installed {TargetGame} game; set {EnvPrefix}_PARITY_GAME.");
        return gameRoot;
    }

    protected void WithInstalledGame(Action<string> run)
    {
        if (Env("PARITY") != "1")
            Assert.Inconclusive($"Set {EnvPrefix}_PARITY=1 to run the {TargetGame} shipping parity harness.");
        string savedGameRoot = TargetGame == MEGame.LE1 ? LE1Directory.DefaultGamePath : LE2Directory.DefaultGamePath;
        SynchronizationContext savedContext = SynchronizationContext.Current;
        try
        {
            string gameRoot = InstalledGameRoot();
            if (TargetGame == MEGame.LE1) LE1Directory.DefaultGamePath = gameRoot;
            else LE2Directory.DefaultGamePath = gameRoot;
            SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
            LegendaryExplorerCoreLib.InitLib(TaskScheduler.FromCurrentSynchronizationContext(), _ => { });
            run(gameRoot);
        }
        finally
        {
            if (TargetGame == MEGame.LE1) LE1Directory.DefaultGamePath = savedGameRoot;
            else LE2Directory.DefaultGamePath = savedGameRoot;
            SynchronizationContext.SetSynchronizationContext(savedContext);
        }
    }

    private static IEnumerable<string> OfficialCookedPackages(string gameRoot)
    {
        var bioGame = Path.Combine(gameRoot, "BioGame");
        var cooked = Directory.EnumerateFiles(Path.Combine(bioGame, "CookedPCConsole"), "*.pcc", SearchOption.AllDirectories);
        var dlcDir = Path.Combine(bioGame, "DLC");
        var dlc = Directory.Exists(dlcDir)
            ? Directory.EnumerateDirectories(dlcDir, "DLC_*")
                .Where(d => !Path.GetFileName(d).StartsWith("DLC_MOD_", StringComparison.OrdinalIgnoreCase))
                .SelectMany(d => Directory.EnumerateFiles(d, "*.pcc", SearchOption.AllDirectories))
            : [];
        return cooked.Concat(dlc);
    }

    [TestMethod]
    [TestCategory("ShippingParity")]
    public void CensusLE2CookedMaterialsAndT3Ds() => CensusCookedMaterialsAndT3DsCore();

    protected void CensusCookedMaterialsAndT3DsCore()
    {
        string t3dSource = Env("PARITY_GRAPH_SOURCE");
        string reportPath = Env("PARITY_CENSUS_REPORT")
            ?? Path.Combine(Path.GetTempPath(), $"{LowerPrefix}_census_report.txt");

        WithInstalledGame(gameRoot =>
        {
            var sw = Stopwatch.StartNew();
            var sb = new StringBuilder();
            sb.AppendLine($"{TargetGame} COOKED MATERIALS, T3Ds & REFSHADERCACHE CENSUS");
            sb.AppendLine($"Game: {gameRoot}");
            sb.AppendLine($"T3D Source: {t3dSource ?? "(none)"}");
            sb.AppendLine();

            // 1. Scan all official LE2 cooked packages for Material / DecalMaterial
            var files = OfficialCookedPackages(gameRoot).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
            var cookedMaterials = new ConcurrentDictionary<string, (string ClassName, string SampleFile, HashSet<Guid> Ids)>(StringComparer.OrdinalIgnoreCase);
            var matInstancesWithStatic = 0;
            var openErrors = new ConcurrentBag<string>();

            Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, file =>
            {
                try
                {
                    using IMEPackage pkg = MEPackageHandler.UnsafePartialLoad(file, e => !e.IsDefaultObject && e.ClassName is "Material" or "DecalMaterial");
                    foreach (var exp in pkg.Exports)
                    {
                        if (exp.IsDefaultObject) continue;
                        if (exp.ClassName is "Material" or "DecalMaterial")
                        {
                            string memPath = exp.MemoryFullPath;
                            Guid id = Guid.Empty;
                            try
                            {
                                var bin = ObjectBinary.From<Material>(exp);
                                if (bin.SM3MaterialResource != null) id = bin.SM3MaterialResource.ID;
                            }
                            catch { }
                            var entry = cookedMaterials.GetOrAdd(memPath, _ => (exp.ClassName, Path.GetFileName(file), new HashSet<Guid>()));
                            lock (entry.Ids)
                            {
                                if (id != Guid.Empty) entry.Ids.Add(id);
                            }
                        }
                        else if (exp.IsA("MaterialInstance"))
                        {
                            Interlocked.Increment(ref matInstancesWithStatic);
                        }
                    }
                }
                catch (Exception e)
                {
                    openErrors.Add($"{Path.GetFileName(file)}: {e.GetType().Name}: {e.Message}");
                }
            });

            sb.AppendLine($"== COOKED PACKAGES ({sw.Elapsed.TotalSeconds:F1}s) ==");
            sb.AppendLine($"Official .pcc files scanned: {files.Length} (open errors: {openErrors.Count})");
            sb.AppendLine($"Distinct cooked Material/DecalMaterial MemoryFullPaths: {cookedMaterials.Count}");
            sb.AppendLine($"  Material: {cookedMaterials.Count(kv => kv.Value.ClassName == "Material")}");
            sb.AppendLine($"  DecalMaterial: {cookedMaterials.Count(kv => kv.Value.ClassName == "DecalMaterial")}");
            sb.AppendLine($"  With >=1 non-empty Resource ID: {cookedMaterials.Count(kv => kv.Value.Ids.Count > 0)}");
            sb.AppendLine($"  With >1 distinct Resource ID across packages: {cookedMaterials.Count(kv => kv.Value.Ids.Count > 1)}");
            sb.AppendLine($"  Total MaterialInstance exports seen: {matInstancesWithStatic}");

            // Break down paths into (SourcePackage, ObjectName) and ObjectName
            static (string Pkg, string Name, bool HasGroup) SplitPath(string memPath)
            {
                int firstDot = memPath.IndexOf('.');
                int lastDot = memPath.LastIndexOf('.');
                if (firstDot < 0) return ("", memPath, false);
                return (memPath[..firstDot], memPath[(lastDot + 1)..], firstDot != lastDot);
            }

            var parsedCooked = cookedMaterials.Select(kv =>
            {
                var (pkg, name, hasGroup) = SplitPath(kv.Key);
                return (MemPath: kv.Key, Pkg: pkg, Name: name, HasGroup: hasGroup, kv.Value.ClassName, kv.Value.SampleFile, Ids: kv.Value.Ids);
            }).ToList();

            sb.AppendLine($"  Cooked materials with group segments (Pkg.Group.Name): {parsedCooked.Count(x => x.HasGroup)}");
            sb.AppendLine($"  Cooked materials at package root (Pkg.Name): {parsedCooked.Count(x => !x.HasGroup)}");

            var byPkgAndName = parsedCooked.GroupBy(x => (x.Pkg.ToLowerInvariant(), x.Name.ToLowerInvariant())).ToList();
            var uniquePkgName = byPkgAndName.Where(g => g.Count() == 1).Select(g => g.First()).ToList();
            var dupPkgName = byPkgAndName.Where(g => g.Count() > 1).ToList();

            var byGlobalName = parsedCooked.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
            var uniqueGlobalName = byGlobalName.Where(g => g.Count() == 1).Select(g => g.First()).ToList();
            var dupGlobalName = byGlobalName.Where(g => g.Count() > 1).ToList();

            sb.AppendLine();
            sb.AppendLine($"== UNIQUENESS ANALYSIS (COOKED LE2) ==");
            sb.AppendLine($"Unique (SourcePackage, MaterialName): {uniquePkgName.Count} materials");
            sb.AppendLine($"Colliding (SourcePackage, MaterialName): {dupPkgName.Count} pairs covering {dupPkgName.Sum(g => g.Count())} materials");
            foreach (var g in dupPkgName.OrderByDescending(g => g.Count()).Take(15))
                sb.AppendLine($"  pkg+name collision x{g.Count()}: {g.Key.Item1} / {g.Key.Item2} => {string.Join(", ", g.Select(x => x.MemPath))}");
            sb.AppendLine($"Globally unique MaterialName: {uniqueGlobalName.Count} materials");
            sb.AppendLine($"Globally colliding MaterialName: {dupGlobalName.Count} names covering {dupGlobalName.Sum(g => g.Count())} materials");
            foreach (var g in dupGlobalName.OrderByDescending(g => g.Count()).Take(10))
                sb.AppendLine($"  global name collision x{g.Count()}: {g.Key} => {string.Join(", ", g.Take(4).Select(x => x.MemPath))}");

            // 2. Cross-reference with T3D directory
            if (!string.IsNullOrWhiteSpace(t3dSource) && Directory.Exists(t3dSource))
            {
                var t3dFiles = Directory.EnumerateFiles(t3dSource, "*.t3d", SearchOption.AllDirectories)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
                var cookedByPkgNameLookup = parsedCooked.ToLookup(x => (x.Pkg.ToLowerInvariant(), x.Name.ToLowerInvariant()));
                var cookedByGlobalNameLookup = parsedCooked.ToLookup(x => x.Name, StringComparer.OrdinalIgnoreCase);

                int t3dUniquePkgName = 0, t3dUniquePkgNameWithGroup = 0, t3dUniquePkgNameClassMismatch = 0;
                int t3dDupPkgName = 0, t3dNoCookedPkgName = 0, t3dNoCookedPkgNameButGlobalUnique = 0, t3dHeaderBad = 0;
                int t3dUniqueGlobalName = 0;
                var unmatchedSamples = new List<string>();
                var classMismatchSamples = new List<string>();
                var matchedUniqueMemPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var file in t3dFiles)
                {
                    string rel = Path.GetRelativePath(t3dSource, file);
                    string pkgDir = Path.GetDirectoryName(rel) ?? "";
                    string stem = Path.GetFileNameWithoutExtension(file);
                    string firstLine = File.ReadLines(file).FirstOrDefault() ?? "";
                    var m = T3DRootHeader.Match(firstLine);
                    if (!m.Success)
                    {
                        t3dHeaderBad++;
                        continue;
                    }
                    string t3dClass = m.Groups[1].Value;

                    var matches = cookedByPkgNameLookup[(pkgDir.ToLowerInvariant(), stem.ToLowerInvariant())].ToList();
                    if (matches.Count == 1)
                    {
                        t3dUniquePkgName++;
                        if (matches[0].HasGroup) t3dUniquePkgNameWithGroup++;
                        if (!string.Equals(matches[0].ClassName, t3dClass, StringComparison.OrdinalIgnoreCase))
                        {
                            t3dUniquePkgNameClassMismatch++;
                            if (classMismatchSamples.Count < 10)
                                classMismatchSamples.Add($"{rel}: T3D={t3dClass} cooked={matches[0].ClassName} ({matches[0].MemPath})");
                        }
                        matchedUniqueMemPaths.Add(matches[0].MemPath);
                        if (cookedByGlobalNameLookup[stem].Count() == 1) t3dUniqueGlobalName++;
                    }
                    else if (matches.Count > 1)
                    {
                        t3dDupPkgName++;
                    }
                    else
                    {
                        t3dNoCookedPkgName++;
                        var globalMatches = cookedByGlobalNameLookup[stem].ToList();
                        if (globalMatches.Count == 1) t3dNoCookedPkgNameButGlobalUnique++;
                        if (unmatchedSamples.Count < 20)
                            unmatchedSamples.Add($"{rel} (global cooked matches: {globalMatches.Count}{(globalMatches.Count > 0 ? " e.g. " + globalMatches[0].MemPath : "")})");
                    }
                }

                var cookedUniqueWithoutT3D = uniquePkgName.Where(x => !matchedUniqueMemPaths.Contains(x.MemPath)).ToList();

                sb.AppendLine();
                sb.AppendLine($"== T3D CROSS-REFERENCE ({t3dFiles.Count} T3D files) ==");
                sb.AppendLine($"Bad/non-Material header: {t3dHeaderBad}");
                sb.AppendLine($"Matches unique cooked (Pkg, Name): {t3dUniquePkgName} (of which {t3dUniquePkgNameWithGroup} have group segments in cooked path; {t3dUniquePkgNameClassMismatch} class mismatch)");
                sb.AppendLine($"  Of those, also globally unique Name: {t3dUniqueGlobalName}");
                sb.AppendLine($"Matches colliding cooked (Pkg, Name): {t3dDupPkgName}");
                sb.AppendLine($"No cooked match for (Pkg, Name): {t3dNoCookedPkgName} (of which {t3dNoCookedPkgNameButGlobalUnique} match a globally unique cooked Name in another pkg)");
                sb.AppendLine($"Unique cooked (Pkg, Name) missing from T3D export: {cookedUniqueWithoutT3D.Count}");
                foreach (var s in classMismatchSamples) sb.AppendLine($"  class mismatch: {s}");
                sb.AppendLine($"  Sample unmatched T3Ds:");
                foreach (var s in unmatchedSamples.Take(15)) sb.AppendLine($"    {s}");
                sb.AppendLine($"  Sample cooked unique (Pkg, Name) with NO T3D:");
                foreach (var x in cookedUniqueWithoutT3D.Take(15)) sb.AppendLine($"    {x.MemPath} ({x.ClassName}, ids={x.Ids.Count}, sample={x.SampleFile})");
            }

            // 3. Scan RefShaderCache
            sw.Restart();
            RefShaderCacheReader.PopulateOffsets(TargetGame);
            int totalMaps = 0, baseMaps = 0, mapErrors = 0;
            var baseIdsInCache = new HashSet<Guid>();
            var shaderTypes = new Dictionary<string, int>(StringComparer.Ordinal);
            var vfTypes = new Dictionary<string, int>(StringComparer.Ordinal);
            var uniformTypes = new Dictionary<string, int>(StringComparer.Ordinal);
            var mapErrorSamples = new List<string>();

            foreach (var (sps, map, err) in RefShaderCacheReader.EnumerateMaterialShaderMaps(TargetGame))
            {
                totalMaps++;
                if (err != null)
                {
                    mapErrors++;
                    if (mapErrorSamples.Count < 10) mapErrorSamples.Add($"{err.GetType().Name}: {err.Message}");
                    continue;
                }
                bool isBase = (sps.StaticSwitchParameters?.Length ?? 0) == 0 &&
                              (sps.StaticComponentMaskParameters?.Length ?? 0) == 0 &&
                              (sps.NormalParameters?.Length ?? 0) == 0 &&
                              (sps.TerrainWeightParameters?.Length ?? 0) == 0;
                if (isBase)
                {
                    baseMaps++;
                    baseIdsInCache.Add(sps.BaseMaterialId);
                }
                foreach (var kv in map.Shaders)
                    shaderTypes[kv.Key.Instanced] = shaderTypes.GetValueOrDefault(kv.Key.Instanced) + 1;
                foreach (var mesh in map.MeshShaderMaps ?? [])
                {
                    string vf = mesh.VertexFactoryType.Instanced;
                    vfTypes[vf] = vfTypes.GetValueOrDefault(vf) + 1;
                    foreach (var kv in mesh.Shaders)
                        shaderTypes[kv.Key.Instanced] = shaderTypes.GetValueOrDefault(kv.Key.Instanced) + 1;
                }
                void CountUniforms(IEnumerable<MaterialUniformExpression> exprs)
                {
                    if (exprs == null) return;
                    foreach (var u in exprs)
                    {
                        if (u == null) continue;
                        string n = u.ExpressionType.Name;
                        uniformTypes[n] = uniformTypes.GetValueOrDefault(n) + 1;
                    }
                }
                CountUniforms(map.UniformPixelVectorExpressions);
                CountUniforms(map.UniformPixelScalarExpressions);
                CountUniforms(map.Uniform2DTextureExpressions);
                CountUniforms(map.UniformCubeTextureExpressions);
                CountUniforms(map.UniformVertexVectorExpressions);
                CountUniforms(map.UniformVertexScalarExpressions);
            }

            int cookedUniquePkgNameWithMap = uniquePkgName.Count(x => x.Ids.Any(baseIdsInCache.Contains));
            int cookedUniqueGlobalWithMap = uniqueGlobalName.Count(x => x.Ids.Any(baseIdsInCache.Contains));
            int cookedAllWithMap = parsedCooked.Count(x => x.Ids.Any(baseIdsInCache.Contains));

            sb.AppendLine();
            sb.AppendLine($"== {TargetGame} REFSHADERCACHE ({sw.Elapsed.TotalSeconds:F1}s) ==");
            sb.AppendLine($"Total MaterialShaderMaps: {totalMaps} (base: {baseMaps}, parse errors: {mapErrors})");
            sb.AppendLine($"Cooked materials with a base map in RefShaderCache: {cookedAllWithMap}/{parsedCooked.Count}");
            sb.AppendLine($"  Unique (Pkg, Name) with base map: {cookedUniquePkgNameWithMap}/{uniquePkgName.Count}");
            sb.AppendLine($"  Globally unique Name with base map: {cookedUniqueGlobalWithMap}/{uniqueGlobalName.Count}");
            foreach (var e in mapErrorSamples) sb.AppendLine($"  map error: {e}");
            sb.AppendLine($"Distinct VertexFactoryTypes ({vfTypes.Count}):");
            foreach (var kv in vfTypes.OrderByDescending(kv => kv.Value))
                sb.AppendLine($"  {kv.Key}: {kv.Value}");
            sb.AppendLine($"Distinct ShaderTypes ({shaderTypes.Count}):");
            foreach (var kv in shaderTypes.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                sb.AppendLine($"  {kv.Key}: {kv.Value}");
            sb.AppendLine($"Distinct top-level MaterialUniformExpression types ({uniformTypes.Count}):");
            foreach (var kv in uniformTypes.OrderByDescending(kv => kv.Value))
                sb.AppendLine($"  {kv.Key}: {kv.Value}");

            File.WriteAllText(reportPath, sb.ToString());
            Console.WriteLine(sb.ToString());
            Console.WriteLine("Report written to: " + reportPath);
        });
    }
}
