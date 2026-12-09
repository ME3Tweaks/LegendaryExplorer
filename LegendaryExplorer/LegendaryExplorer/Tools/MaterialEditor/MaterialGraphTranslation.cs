using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using LegendaryExplorerCore.Packages;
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
        var source = document.Game;
        var translated = new Translation(state.Copy(), source);
        if (source == target || source.IsLEGame3() && target.IsLEGame3()) return new(translated.State, []);

        if (source.IsLEGame3()) translated.ReplaceWounds();
        if (source.IsLEGame3() != target.IsLEGame3()) translated.RewriteSingleChannelSamples(document, target, getTextureMetadata);
        if (target.IsLEGame3()) translated.AddLightMapUsages();

        foreach (string className in translated.State.Nodes.Select(node => node.ClassName).Distinct())
            if (GlobalUnrealObjectInfo.GetClassOrStructInfo(target, className) == null)
                translated.Refusals.Add(new(RefusalKind.MissingClass, $"It uses {className}, which {target} hasn't got."));
        return new(translated.State with { NextId = translated.NextId }, translated.Refusals);
    }

    private sealed class Translation(State state, MEGame game)
    {
        public State State { get; } = state;
        public List<Refusal> Refusals { get; } = [];
        public int NextId { get; private set; } = state.NextId;

        /// <summary>
        /// LE3's wounds (BioMaterialExpressionWound) are of LE3's skinned meshes, which other games haven't got: each is the value LE3 gives a mesh
        /// without them, (1,0,0,1) (LocalVertexFactory.usf). What's wired to one of its outputs is wired to the constant, through the same channels
        /// </summary>
        public void ReplaceWounds()
        {
            for (int i = 0; i < State.Nodes.Count; i++)
            {
                var wound = State.Nodes[i];
                if (wound.ClassName != WoundClass) continue;
                State.Nodes[i] = Placed(new Node(wound.Id, 0, "MaterialExpressionConstant4Vector", new PropertyCollection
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
        public void RewriteSingleChannelSamples(MaterialGraphDocument document, MEGame target, Func<IEntry, Compiler.TextureCompilationMetadata> getTextureMetadata)
        {
            // (what the material's inputs don't reach draws nothing, whatever it samples)
            var reachable = Reachable();
            foreach (var sample in State.Nodes.Where(IsUnpackedSample).ToArray())
            {
                if (sample.Properties.GetProp<ObjectProperty>("Texture") is not { Value: not 0 } reference) continue;
                var consumers = Consumers(sample.Id).Where(input => reachable.Contains(input.Node.Id) && Channels(input) != MaskR).ToList();
                if (consumers.Count == 0) continue;
                var texture = document.SourceEntry(sample, reference.Value);
                if (texture == null) continue;
                var metadata = getTextureMetadata(texture);
                if (metadata == null)
                {
                    Refusals.Add(new(RefusalKind.UnreadableTexture, $"The texture {MaterialGraphDocument.MemoryPathOf(texture)} couldn't be read."));
                    continue;
                }
                if (metadata.Format != "PF_G8") continue;
                // (a normal map's compression is never single-channel, so its unpacking is the affine one)
                float[] min = [metadata.UnpackMin.X, metadata.UnpackMin.Y, metadata.UnpackMin.Z, metadata.UnpackMin.W];
                float[] max = [metadata.UnpackMax.X, metadata.UnpackMax.Y, metadata.UnpackMax.Z, metadata.UnpackMax.W];
                bool toLE3 = target.IsLEGame3();
                if (toLE3 && (min.Distinct().Count() > 1 || max.Distinct().Count() > 1))
                {
                    // (LE3's value has only R's unpacking of r, from which no other channel's follows)
                    Refusals.Add(new(RefusalKind.UnevenSingleChannelUnpack,
                        $"It samples {MaterialGraphDocument.MemoryPathOf(texture)}, a single-channel texture unpacked differently in each channel."));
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
        public void AddLightMapUsages()
        {
            var root = State.Root.Properties;
            if (root.GetProp<BoolProperty>("bUsedWithStaticLighting")?.Value == false) return;
            root.AddOrReplaceProp(new BoolProperty(true, "bUsedWithStaticLighting"));
            root.AddOrReplaceProp(new BoolProperty(true, "bUsedWithVectorLightMaps"));
            root.AddOrReplaceProp(new BoolProperty(true, "bUsedWithSimpleLightMaps"));
        }

        //a sample whose value is unpacked from its texture's channels, as its pixel format gives them: a texture sample, but for an antialiased mask
        private bool IsUnpackedSample(Node node) => node.ClassName != "MaterialExpressionAntialiasedTextureMask" &&
            GlobalUnrealObjectInfo.IsA(node.ClassName, "MaterialExpressionTextureSample", game);

        //the ids of the root and the nodes its inputs reach, through any of their own
        private HashSet<int> Reachable()
        {
            var byId = State.Nodes.ToDictionary(node => node.Id);
            var reached = new HashSet<int> { State.Root.Id };
            var pending = new Stack<Node>([State.Root]);
            while (pending.TryPop(out var node))
                foreach (var input in MaterialGraphDocument.ExistingInputs(node, node.Properties, ""))
                    if (byId.TryGetValue(input.Source, out var source) && reached.Add(source.Id)) pending.Push(source);
            return reached;
        }

        //the inputs wired to the node
        private IEnumerable<MaterialGraphDocument.Input> Consumers(int id) => State.AllNodes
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
            State.Nodes.Add(node);
            return node.Id;
        }
    }
}
