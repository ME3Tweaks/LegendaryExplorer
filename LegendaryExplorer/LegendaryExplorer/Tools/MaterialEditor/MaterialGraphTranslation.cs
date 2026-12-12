using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.ObjectInfo;
using Compiler = LegendaryExplorerCore.Shaders.MaterialShaderCompiler;
using Node = LegendaryExplorer.Tools.MaterialEditor.MaterialGraphDocument.Node;
using State = LegendaryExplorer.Tools.MaterialEditor.MaterialGraphDocument.State;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>
/// A material's graph, opened in its own game, rewritten for another LE game, so that it draws there as it did in its own: where the two games compile
/// the same graph differently, the graph is changed to what compiles in the other to the first's result. What can't be is refused. What only a game's
/// rules for compiling to nothing differ in isn't rewritten: the material is compiled by its own game's (<see cref="Compiler.IndexNoneGame"/>)
/// </summary>
internal static class MaterialGraphTranslation
{
    internal enum RefusalKind
    {
        /// <summary>It uses an expression class the other game hasn't got</summary>
        MissingClass,
        /// <summary>A texture it samples couldn't be read</summary>
        UnreadableTexture,
        /// <summary>It samples a single-channel texture unpacked differently in each channel, which LE3 can't give LE1's or LE2's value of</summary>
        UnevenSingleChannelUnpack
    }

    internal sealed record Refusal(RefusalKind Kind, string Message);

    /// <param name="Refusals">Why the graph can't be drawn in the other game as it was, one reason each; none if it can</param>
    internal sealed record Result(State State, IReadOnlyList<Refusal> Refusals)
    {
        public bool Success => Refusals.Count == 0;
    }

    /// <param name="Nodes">The expressions, rewritten, with any they're now wired to</param>
    /// <param name="Refusals">Why they can't be drawn in the other game as they were, one reason each; none if they can</param>
    /// <param name="Notes">What to mind when wiring them: the textures they sample that have a single channel, or may have. Only the wires among them are
    /// rewritten for it</param>
    internal sealed record ExpressionsResult(List<Node> Nodes, IReadOnlyList<Refusal> Refusals, IReadOnlyList<string> Notes);

    private const string WoundClass = "BioMaterialExpressionWound";
    private const int MaskR = 1, MaskG = 2, MaskB = 4, MaskA = 8, AllChannels = 15;

    /// <summary>
    /// <paramref name="state"/>, a draft of <paramref name="document"/>, rewritten for <paramref name="target"/>: a copy, as it is for a game of its own's
    /// family. Its references stay its own game's, for <see cref="MaterialGraphDocument.WriteGraphOver"/> to place
    /// </summary>
    /// <param name="getTextureMetadata">
    /// The compilation metadata of a texture the graph samples, an entry of the graph's game (<see cref="MaterialGraphDocument.SourceEntry"/>), or null
    /// if it can't be read
    /// </param>
    public static Result Translate(MaterialGraphDocument document, State state, MEGame target, Func<IEntry, Compiler.TextureCompilationMetadata> getTextureMetadata)
    {
        var copy = state.Copy();
        if (!Applies(document.Game, target)) return new(copy, []);
        var translated = new Translation(copy.Root, copy.Nodes, copy.NextId, document.Game, "It");
        translated.Run(target, document.SourceEntry, getTextureMetadata);
        return new(copy with { NextId = translated.NextId }, translated.Refusals);
    }

    /// <summary>
    /// <paramref name="nodes"/>, expressions of a <paramref name="source"/> material wired only to each other (copied ones: <see cref="MaterialGraphClipboard"/>),
    /// rewritten for a material of <paramref name="target"/>, a game of another family (<see cref="Applies"/>), as <see cref="Translate"/> rewrites a
    /// graph: copies. What's wired to them in the material is the target's to wire, so all of them are rewritten, as if the material's inputs reached
    /// them. A node added for them has an id after theirs
    /// </summary>
    /// <param name="getReference">What a value of one of them refers to, an entry of <paramref name="target"/>, or null if it's missing</param>
    /// <param name="getTextureMetadata">The compilation metadata of such a texture, or null if it can't be read</param>
    public static ExpressionsResult TranslateExpressions(IEnumerable<Node> nodes, MEGame source, MEGame target, Func<Node, int, IEntry> getReference,
        Func<IEntry, Compiler.TextureCompilationMetadata> getTextureMetadata)
    {
        var copies = nodes.Select(node => node.Copy()).ToList();
        var translated = new Translation(null, copies, copies.Count == 0 ? 1 : copies.Max(node => node.Id) + 1, source, "One");
        translated.Run(target, getReference, getTextureMetadata);
        return new(copies, translated.Refusals, translated.Notes.Distinct().ToList());
    }

    /// <summary>
    /// The refusals for the classes of <paramref name="nodes"/>, of a <paramref name="source"/> material, that <paramref name="target"/> hasn't got and
    /// aren't rewritten as others: what can be told before their references are placed
    /// </summary>
    /// <param name="subject">What they say uses the class: "It", a material, or "One", one of some expressions</param>
    public static IEnumerable<Refusal> MissingClasses(IEnumerable<Node> nodes, MEGame source, MEGame target, string subject) =>
        nodes.Select(node => node.ClassName).Distinct()
            .Where(className => !(source.IsLEGame3() && className == WoundClass) && GlobalUnrealObjectInfo.GetClassOrStructInfo(target, className) == null)
            .Select(className => new Refusal(RefusalKind.MissingClass, $"{subject} uses {className}, which {target} hasn't got."));

    /// <summary>Whether a graph of <paramref name="source"/> is rewritten for <paramref name="target"/>: they're games of different families</summary>
    public static bool Applies(MEGame source, MEGame target) => source != target && !(source.IsLEGame3() && target.IsLEGame3());

    /// <summary>A texture's compilation metadata, as a build reads it</summary>
    public static Compiler.TextureCompilationMetadata MetadataOf(ExportEntry texture) =>
        CompilationAssets.WithFlipBook(Compiler.TextureCompilationMetadata.FromExport(texture), texture.GetProperties(), texture);

    /// <summary><see cref="MetadataOf"/> the texture <paramref name="entry"/> is, or imports. Null if it can't be read</summary>
    public static Compiler.TextureCompilationMetadata ReadMetadata(IEntry entry, PackageCache cache)
    {
        try
        {
            return (entry as ExportEntry ?? EntryImporter.ResolveImport((ImportEntry)entry, cache)) is { } texture ? MetadataOf(texture) : null;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <param name="root">The material, or null for expressions that aren't yet wired to one, all of which are rewritten</param>
    /// <param name="subject">What the refusals say uses or samples what's refused: "It", the material, or "One", one of the expressions</param>
    private sealed class Translation(Node root, List<Node> nodes, int nextId, MEGame game, string subject)
    {
        public List<Node> Nodes { get; } = nodes;
        public List<Refusal> Refusals { get; } = [];
        public List<string> Notes { get; } = [];
        public int NextId { get; private set; } = nextId;

        private IEnumerable<Node> AllNodes => root == null ? Nodes : Nodes.Prepend(root);

        public void Run(MEGame target, Func<Node, int, IEntry> getReference, Func<IEntry, Compiler.TextureCompilationMetadata> getTextureMetadata)
        {
            if (game.IsLEGame3()) ReplaceWounds();
            if (game.IsLEGame3() != target.IsLEGame3()) RewriteSingleChannelSamples(target, getReference, getTextureMetadata);
            if (target.IsLEGame3() && root != null) AddLightMapUsages();
            Refusals.AddRange(MissingClasses(Nodes, game, target, subject));
        }

        /// <summary>
        /// LE3's wounds (BioMaterialExpressionWound) are of LE3's skinned meshes, which other games haven't got: each is the value LE3 gives a mesh
        /// without them, (1,0,0,1) (LocalVertexFactory.usf). What's wired to one of its outputs is wired to the constant, through the same channels
        /// </summary>
        private void ReplaceWounds()
        {
            for (int i = 0; i < Nodes.Count; i++)
            {
                var wound = Nodes[i];
                if (wound.ClassName != WoundClass) continue;
                Nodes[i] = Placed(new Node(wound.Id, 0, "MaterialExpressionConstant4Vector", new PropertyCollection
                {
                    new FloatProperty(1, "R"), new FloatProperty(0, "G"), new FloatProperty(0, "B"), new FloatProperty(1, "A")
                }), PositionOf(wound));
                // (an output of the wound only names the channels its input's mask takes from the vector: the constant has one output)
                foreach (var input in Consumers(wound.Id))
                    if (input.Value?.GetProp<IntProperty>("OutputIndex") is { } outputIndex) outputIndex.Value = 0;
            }
        }

        /// <summary>
        /// LE1 and LE2 sample a single-channel (PF_G8) texture as (r,r,r,r), LE3 as (r,0,0,1), each then unpacked channel by channel
        /// (UnpackMin + (UnpackMax - UnpackMin) * value). What's wired to such a sample is wired instead to what the other game's sample gives the
        /// first's value from: for LE3, its unpacked R in each channel; for LE1 and LE2, its unpacked R, then the unpacked 0, 0 and 1 of G, B and A
        /// </summary>
        private void RewriteSingleChannelSamples(MEGame target, Func<Node, int, IEntry> getReference, Func<IEntry, Compiler.TextureCompilationMetadata> getTextureMetadata)
        {
            // (what the material's inputs don't reach draws nothing, whatever it samples)
            var reachable = Reachable();
            foreach (var sample in Nodes.Where(IsUnpackedSample).ToArray())
            {
                if (sample.Properties.GetProp<ObjectProperty>("Texture") is not { Value: not 0 } reference) continue;
                var consumers = Consumers(sample.Id).Where(input => reachable.Contains(input.Node.Id) && Channels(input) != MaskR).ToList();
                // (expressions without a root are wired to more in the other game's material, whatever reads the sample among them)
                bool toBeWired = root == null;
                if (consumers.Count == 0 && !toBeWired) continue;
                var texture = getReference(sample, reference.Value);
                if (texture == null) continue;
                string path = MaterialGraphDocument.MemoryPathOf(texture);
                string difference = $"{target} samples as {SingleChannelValue(target)}, not {SingleChannelValue(game)} as {game} does. " +
                    "In what you wire to it, only its R is the same in both.";
                var metadata = getTextureMetadata(texture);
                if (metadata == null)
                {
                    if (consumers.Count > 0) Refusals.Add(new(RefusalKind.UnreadableTexture, $"The texture {path} couldn't be read."));
                    else Notes.Add($"{path} couldn't be read. It may have a single channel, which {difference}");
                    continue;
                }
                if (metadata.Format != "PF_G8") continue;
                if (toBeWired) Notes.Add($"{path} has a single channel, which {difference}");
                if (consumers.Count == 0) continue;
                // (a normal map's compression is never single-channel, so its unpacking is the affine one)
                float[] min = [metadata.UnpackMin.X, metadata.UnpackMin.Y, metadata.UnpackMin.Z, metadata.UnpackMin.W];
                float[] max = [metadata.UnpackMax.X, metadata.UnpackMax.Y, metadata.UnpackMax.Z, metadata.UnpackMax.W];
                bool toLE3 = target.IsLEGame3();
                if (toLE3 && (min.Distinct().Count() > 1 || max.Distinct().Count() > 1))
                {
                    // (LE3's value has only R's unpacking of r, from which no other channel's follows)
                    Refusals.Add(new(RefusalKind.UnevenSingleChannelUnpack,
                        $"{subject} samples {path}, a single-channel texture unpacked differently in each channel."));
                    continue;
                }

                var at = PositionOf(sample);
                var built = new Dictionary<int, int>();
                foreach (var input in consumers)
                {
                    int channels = Channels(input);
                    int width = System.Numerics.BitOperations.PopCount((uint)channels);
                    // (LE3's value is the same in each channel, so only how many matters)
                    int key = toLE3 ? width : channels;
                    if (!built.TryGetValue(key, out int value))
                    {
                        value = toLE3 ? Splat(sample, width, at) : Fill(sample, channels, min, max, at);
                        built.Add(key, value);
                        at += new Vector(0, 90);
                    }
                    if (value == sample.Id) MaterialGraphDocument.Connect(input, sample.Id, RChannelOutput(sample), MaskR, game);
                    else MaterialGraphDocument.Connect(input, value, 0, 0, game);
                }
            }
        }

        /// <summary>
        /// LE3 draws a material with static lighting on a lightmapped mesh only if it's used with that mesh's lightmaps, which LE1 and LE2 haven't
        /// a flag for: it falls back to the default material (UMaterial::CheckMaterialUsage). So one used with static lighting is used with both kinds.
        /// LE1's and LE2's Material is used with static lighting by default, LE3's isn't: one that leaves it to its class is written as used with it
        /// </summary>
        private void AddLightMapUsages()
        {
            var material = root.Properties;
            if (material.GetProp<BoolProperty>("bUsedWithStaticLighting")?.Value == false) return;
            material.AddOrReplaceProp(new BoolProperty(true, "bUsedWithStaticLighting"));
            material.AddOrReplaceProp(new BoolProperty(true, "bUsedWithVectorLightMaps"));
            material.AddOrReplaceProp(new BoolProperty(true, "bUsedWithSimpleLightMaps"));
        }

        private static string SingleChannelValue(MEGame game) => game.IsLEGame3() ? "(R, 0, 0, 1)" : "(R, R, R, R)";

        //a sample whose value is unpacked from its texture's channels, as its pixel format gives them: a texture sample, but for an antialiased mask
        private bool IsUnpackedSample(Node node) => node.ClassName != "MaterialExpressionAntialiasedTextureMask" &&
            GlobalUnrealObjectInfo.IsA(node.ClassName, "MaterialExpressionTextureSample", game);

        //the ids of the root and the nodes its inputs reach, through any of their own; all of them, without a root
        private HashSet<int> Reachable()
        {
            if (root == null) return Nodes.Select(node => node.Id).ToHashSet();
            var byId = Nodes.ToDictionary(node => node.Id);
            var reached = new HashSet<int> { root.Id };
            var pending = new Stack<Node>([root]);
            while (pending.TryPop(out var node))
                foreach (var input in MaterialGraphDocument.ExistingInputs(node, node.Properties, ""))
                    if (byId.TryGetValue(input.Source, out var source) && reached.Add(source.Id)) pending.Push(source);
            return reached;
        }

        //the inputs wired to the node
        private List<MaterialGraphDocument.Input> Consumers(int id) => AllNodes
            .SelectMany(node => MaterialGraphDocument.ExistingInputs(node, node.Properties, "")).Where(input => input.Source == id).ToList();

        //the channels an input takes from its source's value: its mask's, or all of them
        private static int Channels(MaterialGraphDocument.Input input) => input.IsMasked ? input.Mask : AllChannels;

        //the output of a texture sample that's its R channel (its outputs are its value, then R, G, B and A); 0, with an R mask, for one without
        private static int RChannelOutput(Node sample) => Compiler.GetOutputCount(sample.ClassName) == 5 ? 1 : 0;

        //a node's saved position, which a node added for it is placed by; null if it has none, as an archived graph's haven't, so that the editor
        //still arranges a graph whose nodes have none (MaterialGraphDocument.Unarranged)
        private static Point? PositionOf(Node node) => node.HasPosition ? node.Position : null;

        private static Node Placed(Node node, Point? at)
        {
            if (at is { } position) node.Position = position;
            return node;
        }

        //the sample's R, in each of width channels: the sample itself, masked, for one
        private int Splat(Node sample, int width, Point? at)
        {
            if (width == 1) return sample.Id;
            int two = Append(sample.Id, true, sample.Id, true, sample, at + new Vector(150, 0));
            return width switch
            {
                2 => two,
                3 => Append(two, false, sample.Id, true, sample, at + new Vector(300, 0)),
                _ => Append(two, false, two, false, sample, at + new Vector(300, 0))
            };
        }

        //the channels of LE3's value of a single-channel sample: the sample's R, then the unpacked 0 of G and B, and 1 of A
        private int Fill(Node sample, int channels, float[] min, float[] max, Point? at)
        {
            int value = 0;
            bool valueIsSample = false;
            var x = at + new Vector(150, 0);
            for (int c = 0; c < 4; c++)
            {
                if ((channels & (1 << c)) == 0) continue;
                int part;
                bool partIsSample = c == 0;
                if (partIsSample) part = sample.Id;
                else
                {
                    part = Add(Placed(new Node(NextId++, 0, "MaterialExpressionConstant", new PropertyCollection { new FloatProperty(c == 3 ? max[3] : min[c], "R") }),
                        x));
                    x += new Vector(0, 60);
                }
                if (value == 0)
                {
                    value = part;
                    valueIsSample = partIsSample;
                }
                else
                {
                    value = Append(value, valueIsSample, part, partIsSample, sample, x + new Vector(150, 0));
                    valueIsSample = false;
                }
            }
            return value;
        }

        //an AppendVector of a and b, each of which is the sample's R where it's the sample
        private int Append(int a, bool aIsSample, int b, bool bIsSample, Node sample, Point? at)
        {
            var node = Placed(new Node(NextId++, 0, "MaterialExpressionAppendVector", []), at);
            Wire(node, "A", a, aIsSample, sample);
            Wire(node, "B", b, bIsSample, sample);
            return Add(node);
        }

        private void Wire(Node node, string inputName, int source, bool isSample, Node sample)
        {
            var input = new MaterialGraphDocument.Input(node, inputName, inputName, "ExpressionInput", null);
            if (isSample) MaterialGraphDocument.Connect(input, source, RChannelOutput(sample), MaskR, game);
            else MaterialGraphDocument.Connect(input, source, 0, 0, game);
        }

        private int Add(Node node)
        {
            Nodes.Add(node);
            return node.Id;
        }
    }
}
