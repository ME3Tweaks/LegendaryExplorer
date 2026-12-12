using LegendaryExplorerCore.Gammtek;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Packages.CloningImportingAndRelinking;
using LegendaryExplorerCore.Unreal;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Unreal.BinaryConverters.Shaders;
using LegendaryExplorerCore.Unreal.Classes;
using SharpDX.Direct3D11;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

// MODEL RENDERING OVERVIEW:
// Construct a ModelPreview instance with an existing SkeletalMesh or StaticMesh.
// Call ModelPreview.Render(...) every frame. Boom.
namespace LegendaryExplorer.Tools.LevelEditor.Scene3D;

file class LEShaderPreviewMaterial : ModelPreviewMaterial<LEVertex>
{
    private readonly RenderTargetBlendDescription BlendDescription;

    public readonly Dictionary<string, PreviewTextureCache.TextureEntry> TextureMap = [];

    //used when the material can't be rendered with the game's shaders
    private readonly PreviewTextureCache.TextureEntry FallbackDiffTexture;

    /// <param name="lightMapType">The type of static light-map the mesh has. Determines which of the material's shaders are used</param>
    /// <param name="level">The level it's drawn in, whose uncommitted materials are drawn in their originals' places; null for none</param>
    public LEShaderPreviewMaterial(MeshRenderContext renderContext, ExportEntry export, ELightMapType lightMapType, bool decal = false, IMEPackage level = null)
        : base(renderContext, export, level)
    {
        foreach (IEntry textureEntry in Material.Textures)
        {
            if (!TextureMap.ContainsKey(textureEntry.InstancedFullPath))
            {
                PreviewTextureCache.TextureEntry texture = renderContext.TextureCache.LoadTexture(textureEntry, renderContext.PackageCache);
                if (texture is not null)
                {
                    TextureMap.Add(textureEntry.InstancedFullPath, texture);
                }
            }
        }
        var mat = (MaterialRenderProxy)Material;
        if (decal) mat.VertexFactoryType = MaterialRenderProxy.DecalVertexFactoryTypeName;
        mat.TextureMap = TextureMap;
        mat.QueueGameShaderLoad(lightMapType);
        if (TexturedPreviewMaterial.FindDiffuse(export, Material) is IEntry diffEntry)
        {
            TextureMap.TryGetValue(diffEntry.InstancedFullPath, out FallbackDiffTexture);
        }
        Pass = mat.UseHairPass ? RenderPass.Hair
            : DrawsInTranslucentPass ? RenderPass.Translucent
            : RenderPass.Base;
        BlendDescription = mat.BlendMode switch
        {
            EBlendMode.BLEND_Opaque => new RenderTargetBlendDescription
            {
                RenderTargetWriteMask = ColorWriteMaskFlags.All,
                BlendOperation = BlendOperation.Add,
                AlphaBlendOperation = BlendOperation.Add,
                SourceBlend = BlendOption.One,
                DestinationBlend = BlendOption.Zero,
                SourceAlphaBlend = BlendOption.One,
                DestinationAlphaBlend = BlendOption.Zero,
                IsBlendEnabled = false
            },
            EBlendMode.BLEND_Masked => new RenderTargetBlendDescription
            {
                RenderTargetWriteMask = ColorWriteMaskFlags.All,
                BlendOperation = BlendOperation.Add,
                AlphaBlendOperation = BlendOperation.Add,
                SourceBlend = BlendOption.One,
                DestinationBlend = BlendOption.Zero,
                SourceAlphaBlend = BlendOption.One,
                DestinationAlphaBlend = BlendOption.Zero,
                IsBlendEnabled = false
            },
            EBlendMode.BLEND_Translucent => new RenderTargetBlendDescription
            {
                RenderTargetWriteMask = ColorWriteMaskFlags.All,
                BlendOperation = BlendOperation.Add,
                AlphaBlendOperation = BlendOperation.Add,
                SourceBlend = BlendOption.SourceAlpha,
                DestinationBlend = BlendOption.InverseSourceAlpha,
                SourceAlphaBlend = BlendOption.SourceAlphaSaturate,
                DestinationAlphaBlend = BlendOption.InverseSourceAlpha,
                IsBlendEnabled = true
            },
            //TODO: the ones above this comment seem to work properly, but the rest need verifying
            EBlendMode.BLEND_Additive => new RenderTargetBlendDescription
            {
                RenderTargetWriteMask = ColorWriteMaskFlags.All,
                BlendOperation = BlendOperation.Add,
                AlphaBlendOperation = BlendOperation.Add,
                SourceBlend = BlendOption.One,
                DestinationBlend = BlendOption.One,
                SourceAlphaBlend = BlendOption.Zero,
                DestinationAlphaBlend = BlendOption.One,
                IsBlendEnabled = true
            },
            EBlendMode.BLEND_Modulate => new RenderTargetBlendDescription
            {
                RenderTargetWriteMask = ColorWriteMaskFlags.All,
                BlendOperation = BlendOperation.Add,
                AlphaBlendOperation = BlendOperation.Add,
                SourceBlend = BlendOption.DestinationColor,
                DestinationBlend = BlendOption.Zero,
                SourceAlphaBlend = BlendOption.Zero,
                DestinationAlphaBlend = BlendOption.One,
                IsBlendEnabled = true
            },
            EBlendMode.BLEND_SoftMasked => new RenderTargetBlendDescription
            {
                RenderTargetWriteMask = ColorWriteMaskFlags.All,
                BlendOperation = BlendOperation.Add,
                AlphaBlendOperation = BlendOperation.Add,
                SourceBlend = BlendOption.SourceAlpha,
                DestinationBlend = BlendOption.InverseSourceAlpha,
                SourceAlphaBlend = BlendOption.Zero,
                DestinationAlphaBlend = BlendOption.InverseSourceAlpha,
                IsBlendEnabled = true
            },
            EBlendMode.BLEND_AlphaComposite => new RenderTargetBlendDescription
            {
                RenderTargetWriteMask = ColorWriteMaskFlags.All,
                BlendOperation = BlendOperation.Add,
                AlphaBlendOperation = BlendOperation.Add,
                SourceBlend = BlendOption.One,
                DestinationBlend = BlendOption.InverseSourceAlpha,
                SourceAlphaBlend = BlendOption.One,
                DestinationAlphaBlend = BlendOption.InverseSourceAlpha,
                IsBlendEnabled = false
            },
            _ => throw new ArgumentOutOfRangeException(),
        };
        //The game's base pass shaders write 0 to the alpha channel of the color target.
        //Don't let that through to the backbuffer, or the scene will be transparent when composited.
        BlendDescription.RenderTargetWriteMask = ColorWriteMaskFlags.Red | ColorWriteMaskFlags.Green | ColorWriteMaskFlags.Blue;
        if (decal && mat.BlendMode == EBlendMode.BLEND_AlphaComposite) BlendDescription.IsBlendEnabled = true;
    }

    private bool LoggedFallback;

    public MaterialRenderProxy RenderProxy => (MaterialRenderProxy)Material;

    public override bool CanCullByBounds(MeshRenderContext context) =>
        !context.UseGameShaders || RenderProxy.HasUndisplacedVertices;

    //translucent blend modes (UE3's IsTranslucentBlendMode), and soft masked, which UE3 also draws in the translucency pass (TranslucentRendering.cpp) and
    //without light passes (LightRendering.cpp), though it isn't translucent: it casts shadows like a masked material. UE3 also writes soft masked depth
    //before the base pass (RenderSoftMaskedDepth), which the preview doesn't, so translucency behind a soft masked surface can draw over it here
    private bool DrawsInTranslucentPass => ((MaterialRenderProxy)Material).BlendMode is not (EBlendMode.BLEND_Opaque or EBlendMode.BLEND_Masked);

    /// <summary>
    /// Renders the given <see cref="ModelPreviewSection"/> of a <see cref="ModelPreviewLOD"/> using the game's shader, if <see cref="MeshRenderContext.UseGameShaders"/> is set.
    /// Otherwise, or if that isn't possible, renders with LEX's shader.
    /// </summary>
    /// <param name="lod">The LOD to render.</param>
    /// <param name="s">Which faces to render.</param>
    /// <param name="context"></param>
    public override void RenderSection(ModelPreviewLOD<LEVertex> lod, ModelPreviewSection s, MeshRenderContext context)
    {
        if (context.UseGameShaders)
        {
            var material = (MaterialRenderProxy)Material;
            if (material.CanRenderWithGameShaders)
            {
                try
                {
                    if (RenderSectionWithGameShaders(lod, s, context))
                    {
                        // Finish this decal before compositing the next one in SortOrder.
                        if (lod.Mesh.Decal is not null) RenderLighting(lod, s, context);
                        return;
                    }
                }
                catch (Exception e)
                {
                    material.MarkGameShadersFailed(e);
                }
            }
            if (context.RequireGameShaders)
            {
                if (!material.AwaitsGameShaderLoad)
                    context.ErrorText = material.GameShaderError ?? "Game shaders cannot draw this material on the selected shape.";
                return;
            }

            //(not while it waits for its shaders to be loaded in the background, which this mustn't do in its place)
            if (!LoggedFallback && !material.AwaitsGameShaderLoad && !material.CanRenderWithGameShaders)
            {
                LoggedFallback = true;
                Debug.WriteLine($"{InstancedFullPath} will be rendered with the LEX shader: {material.GameShaderError}");
            }
        }
        // A diffuse-only rectangle is not a valid fallback for a decal's opacity/projection.
        if (!context.RequireGameShaders && lod.Mesh.Decal is null)
            context.RenderMeshWithDefaultEffect(lod.Mesh, s, FallbackDiffTexture?.GetView(context.TexturePixels(lod.Mesh.TransformedBounds)));
    }

    /// <summary>
    /// Whether the mesh is lit by the level's lights in separate passes (see <see cref="RenderLighting"/>), as the game does for static meshes without a light-map.
    /// If not (and it has no light-map), it's lit by <see cref="MeshRenderContext.Lighting"/>
    /// </summary>
    private static bool UsesLevelLighting(ModelPreviewLOD<LEVertex> lod, MaterialRenderProxy material, MeshRenderContext context) =>
        context.UsesLevelLighting && !material.IsUnlit && lod.StaticLighting is { UsesLightEnvironment: false };

    private bool RenderSectionWithGameShaders(ModelPreviewLOD<LEVertex> lod, ModelPreviewSection s, MeshRenderContext context)
    {
        Mesh<LEVertex> mesh = lod.Mesh;
        var material = (MaterialRenderProxy)Material;
        LEEffect effect = context.LEEffect;
        bool usesLevelLighting = UsesLevelLighting(lod, material, context);
        //sky lights that aren't baked into the light-map are added in the base pass
        SkyLighting skyLighting = usesLevelLighting && context.IsLevelLightingActive ? lod.StaticLighting.GetSkyLighting(mesh.TransformedBounds) : default;
        //a mesh lit by a light environment gets its directional light and SH (or sky) light in the base pass
        LightEnvironmentLighting lightEnvironment = !usesLevelLighting && lod.LightEnvironment is not null && context.IsLevelLightingActive && !material.IsUnlit
            ? lod.LightEnvironment.GetLighting() : null;
        if (lightEnvironment is not null && lod.LightEnvironmentPrimitive is { } primitive && lod.LightEnvironment.LevelPackage is { } level)
            skyLighting = LightEnvironmentDirectLighting.GetSkyLighting(lightEnvironment, primitive, mesh.TransformedBounds, level);
        //UE3 renders a shadow-casting light environment's SH light in its own pass after the modulated shadows, so that they don't darken it,
        //and the base pass has just the directional light. (Translucency isn't darkened by them, so it keeps the SH light in the base pass)
        (Shader vertexShader, Shader pixelShader) shLightPassShaders = default;
        SHVectorRGB shIncidentLighting = default;
        if (lightEnvironment is { UsesSHLight: true, RendersSHLightAfterModulatedShadows: true } && !DrawsInTranslucentPass && mesh.Decal is null && context.AreModulatedShadowsActive
            && material.GetSHLightPassShaders() is ({ } shVertexShader, { } shPixelShader))
        {
            shLightPassShaders = (shVertexShader, shPixelShader);
            shIncidentLighting = lightEnvironment.SHIncidentLighting;
            lightEnvironment = lightEnvironment.DirectionalOnly;
        }
        bool usePreviewLighting = false;
        (Shader vertexShader, Shader pixelShader) = lightEnvironment is not null ? material.GetLightEnvironmentShaders(context, lightEnvironment)
            : material.GetBasePassShaders(context, usesLevelLighting, out usePreviewLighting, !skyLighting.IsBlack);
        if (vertexShader is null || pixelShader is null)
            return false;
        PixelShader ps = context.GetCachedPixelShader(pixelShader.Guid, pixelShader.ShaderByteCode);
        (VertexShader vs, InputLayout inputLayout) = context.GetCachedVertexShader(vertexShader.Guid, vertexShader.ShaderByteCode, material.VertexInputElements);
        effect.PrepDraw(context.ImmediateContext, vs, ps, inputLayout, context.GetCachedBlendState(BlendDescription));
        //light-map UVs and samples. Unbound if there aren't any, since the shaders won't read them
        context.ImmediateContext.InputAssembler.SetVertexBuffers(MeshStaticLighting.VertexStreamSlot,
            new VertexBufferBinding(lod.StaticLighting?.VertexStream, MeshStaticLighting.VertexStreamStride, 0));
        //translucency is depth tested against the opaque geometry, but doesn't occlude anything itself
        context.ImmediateContext.OutputMerger.SetDepthStencilState(mesh.Decal is not null ? context.LightPassDepthState
            : DrawsInTranslucentPass ? context.TranslucentDepthState : context.DefaultDepthState);
        //meshes whose transform mirrors them have reversed winding
        bool reverseCulling = mesh.LocalToWorld.GetDeterminant() < 0;
        context.SetMeshRasterizerState(material.IsTwoSided, reverseCulling);
        if (mesh.Decal is { } decal) context.SetDecalRasterizerState(decal, material.IsTwoSided, reverseCulling);

        try
        {
            material.UpdateShaderParams(effect.VertexShaderConstantBuffer, effect.PixelShaderConstantBuffer, context, mesh, vertexShader, pixelShader,
                lod.StaticLighting, usePreviewLighting, skyLighting, lightEnvironment);

            effect.RenderObject(context.ImmediateContext, mesh, (int)s.StartIndex, (int)s.TriangleCount * 3);

            var hitProxyConstants = new LEHitProxyConstants
            {
                HitProxyID = context.CurrentHitTestId,
                Flags = context.RenderFlags
            };
            effect.RenderHitProxy(context.ImmediateContext, hitProxyConstants, (int)s.StartIndex, (int)s.TriangleCount * 3);
        }
        finally
        {
            context.ImmediateContext.OutputMerger.SetDepthStencilState(context.DefaultDepthState);
            context.RestoreRasterizerState();
            //the material's textures may have changed some samplers' address modes, which LEX's shaders don't expect
            context.RestoreDefaultSamplers();
        }
        if (shLightPassShaders.vertexShader is not null)
        {
            context.QueuePostModulatedShadowPass(() => DrawSHLightPass(lod, s, context, material, shLightPassShaders.vertexShader, shLightPassShaders.pixelShader,
                shIncidentLighting));
        }
        return true;
    }

    /// <summary>
    /// Adds a light environment's SH light to a section, in its own pass
    /// </summary>
    private static void DrawSHLightPass(ModelPreviewLOD<LEVertex> lod, ModelPreviewSection s, MeshRenderContext context, MaterialRenderProxy material,
        Shader vertexShader, Shader pixelShader, SHVectorRGB incidentLighting)
    {
        if (!material.CanRenderWithGameShaders)
        {
            return;
        }
        Mesh<LEVertex> mesh = lod.Mesh;
        LEEffect effect = context.LEEffect;
        try
        {
            context.ImmediateContext.InputAssembler.SetVertexBuffers(MeshStaticLighting.VertexStreamSlot,
                new VertexBufferBinding(lod.StaticLighting?.VertexStream, MeshStaticLighting.VertexStreamStride, 0));
            context.ImmediateContext.OutputMerger.SetDepthStencilState(context.LightPassDepthState);
            context.SetMeshRasterizerState(material.IsTwoSided, mesh.LocalToWorld.GetDeterminant() < 0);
            PixelShader ps = context.GetCachedPixelShader(pixelShader.Guid, pixelShader.ShaderByteCode);
            (VertexShader vs, InputLayout inputLayout) = context.GetCachedVertexShader(vertexShader.Guid, vertexShader.ShaderByteCode, material.VertexInputElements);
            effect.PrepDraw(context.ImmediateContext, vs, ps, inputLayout, context.GetCachedBlendState(AdditiveBlendDescription));
            material.UpdateSHLightPassShaderParams(effect.VertexShaderConstantBuffer, effect.PixelShaderConstantBuffer, context, mesh, vertexShader, pixelShader,
                incidentLighting);
            effect.RenderObject(context.ImmediateContext, mesh, (int)s.StartIndex, (int)s.TriangleCount * 3);
        }
        catch (Exception e)
        {
            MarkLightPassFailed(material, e);
        }
        finally
        {
            context.ImmediateContext.OutputMerger.SetDepthStencilState(context.DefaultDepthState);
            context.RestoreRasterizerState();
            context.RestoreDefaultSamplers();
        }
    }

    //lights add to what's already been rendered
    private static readonly RenderTargetBlendDescription AdditiveBlendDescription = new()
    {
        RenderTargetWriteMask = ColorWriteMaskFlags.Red | ColorWriteMaskFlags.Green | ColorWriteMaskFlags.Blue,
        BlendOperation = BlendOperation.Add,
        AlphaBlendOperation = BlendOperation.Add,
        SourceBlend = BlendOption.One,
        DestinationBlend = BlendOption.One,
        SourceAlphaBlend = BlendOption.Zero,
        DestinationAlphaBlend = BlendOption.One,
        IsBlendEnabled = true
    };

    /// <summary>
    /// Adds this environment's synthesized points, or the level's lights that this section isn't light-mapped for,
    /// as UE3's TMeshLightingDrawingPolicy does.
    /// The passes are queued, and drawn by <see cref="MeshRenderContext.EndLightingPass"/> grouped by light
    /// </summary>
    public override void RenderLighting(ModelPreviewLOD<LEVertex> lod, ModelPreviewSection s, MeshRenderContext context)
    {
        var material = (MaterialRenderProxy)Material;
        //UE3 renders lit translucency differently, and unlit materials have no light shaders
        if (!context.UseGameShaders || !context.IsLevelLightingActive || context.Wireframe || DrawsInTranslucentPass && lod.Mesh.Decal is null
            || material.IsUnlit || !material.CanRenderWithGameShaders)
        {
            return;
        }
        if (lod.LightEnvironment?.GetLighting() is { } environment && !UsesLevelLighting(lod, material, context))
        {
            if (material.GetLightEnvironmentShaders(context, environment) is not ({ }, { }))
                return;
            foreach (SceneLight light in environment.PointLights)
                Queue(new LightInteraction(light, StaticShadowingType.None, null, null));
            if (environment.RimLight?.GetLight(context.Camera.EyePosition) is { } rim)
                Queue(new LightInteraction(rim, StaticShadowingType.None, null, null));
            //Sky contributions are in the base pass; separate dynamic shadows come with attenuation.
            if (environment.DirectLights.Count > 0 && lod.LightEnvironmentPrimitive is { } primitive
                && lod.LightEnvironment.LevelPackage is { } level)
            {
                foreach (SceneLight light in environment.DirectLights)
                {
                    if (light.Type is not SceneLightType.Sky && LightEnvironmentDirectLighting.Affects(light, primitive, lod.Mesh.TransformedBounds, level))
                        Queue(new LightInteraction(light, StaticShadowingType.None, null, null));
                }
            }
            return;
        }
        if (!UsesLevelLighting(lod, material, context)
            || material.GetBasePassShaders(context, usesLevelLights: true, out _).vertexShader is null)
            return;
        foreach (LightInteraction interaction in lod.StaticLighting.GetLightInteractions(lod.Mesh.TransformedBounds))
            Queue(interaction);

        void Queue(LightInteraction interaction)
        {
            (Shader vertexShader, Shader pixelShader) = material.GetLightShaders(interaction.Light.Type, interaction.Shadowing);
            if (vertexShader is not null && pixelShader is not null)
            {
                if (lod.Mesh.Decal is not null)
                    context.DrawDecalLightPass(interaction.Light, lightAttenuation => DrawLightPass(lod, s, context, material, interaction, vertexShader, pixelShader, lightAttenuation));
                else
                    context.QueueLightPass(interaction.Light, lightAttenuation => DrawLightPass(lod, s, context, material, interaction, vertexShader, pixelShader, lightAttenuation));
            }
        }
    }

    private static void DrawLightPass(ModelPreviewLOD<LEVertex> lod, ModelPreviewSection s, MeshRenderContext context, MaterialRenderProxy material, LightInteraction interaction,
        Shader vertexShader, Shader pixelShader, ShaderResourceView lightAttenuation)
    {
        if (!material.CanRenderWithGameShaders)
        {
            return;
        }
        Mesh<LEVertex> mesh = lod.Mesh;
        LEEffect effect = context.LEEffect;
        try
        {
            context.ImmediateContext.InputAssembler.SetVertexBuffers(MeshStaticLighting.VertexStreamSlot,
                new VertexBufferBinding(lod.StaticLighting?.VertexStream, MeshStaticLighting.VertexStreamStride, 0));
            context.ImmediateContext.OutputMerger.SetDepthStencilState(context.LightPassDepthState);
            context.SetMeshRasterizerState(material.IsTwoSided, mesh.LocalToWorld.GetDeterminant() < 0);
            PixelShader ps = context.GetCachedPixelShader(pixelShader.Guid, pixelShader.ShaderByteCode);
            (VertexShader vs, InputLayout inputLayout) = context.GetCachedVertexShader(vertexShader.Guid, vertexShader.ShaderByteCode, material.VertexInputElements);
            if (mesh.Decal is { } decal) context.SetDecalRasterizerState(decal, material.IsTwoSided, mesh.LocalToWorld.GetDeterminant() < 0);
            // The base pass already applied (1 - opacity) to the receiver. Extra translucent decal passes
            // multiply only the light contribution by opacity, preserving destination color and alpha.
            var blend = AdditiveBlendDescription;
            if (mesh.Decal is not null && material.BlendMode is EBlendMode.BLEND_Translucent or EBlendMode.BLEND_AlphaComposite)
                blend.SourceBlend = BlendOption.SourceAlpha;
            effect.PrepDraw(context.ImmediateContext, vs, ps, inputLayout, context.GetCachedBlendState(blend));
            context.ImmediateContext.InputAssembler.SetVertexBuffers(MeshStaticLighting.ShadowVertexStreamSlot,
                new VertexBufferBinding(interaction.ShadowVertexBuffer, MeshStaticLighting.ShadowVertexStreamStride, 0));
            material.UpdateLightPassShaderParams(effect.VertexShaderConstantBuffer, effect.PixelShaderConstantBuffer, context, mesh, vertexShader, pixelShader, interaction,
                lightAttenuation);
            effect.RenderObject(context.ImmediateContext, mesh, (int)s.StartIndex, (int)s.TriangleCount * 3);
        }
        catch (Exception e)
        {
            MarkLightPassFailed(material, e);
        }
        finally
        {
            context.ImmediateContext.InputAssembler.SetVertexBuffers(MeshStaticLighting.ShadowVertexStreamSlot, new VertexBufferBinding(null, 0, 0));
            context.ImmediateContext.OutputMerger.SetDepthStencilState(context.DefaultDepthState);
            context.RestoreRasterizerState();
            context.RestoreDefaultSamplers();
        }
    }

    /// <summary>
    /// Like a failed base pass, a failed light pass makes the material fall back to LEX's shader, rather than the error stopping the whole scene from rendering.
    /// (Its passes already queued this frame are skipped)
    /// </summary>
    private static void MarkLightPassFailed(MaterialRenderProxy material, Exception e)
    {
        Debug.WriteLine($"A light pass of {material.InstancedFullPath} failed, so it will be rendered with the LEX shader: {e.Message}");
        material.MarkGameShadersFailed(e);
    }

    protected override MaterialInstanceConstantLevelEditor CreateMaterial(MeshRenderContext renderContext, ExportEntry export, IMEPackage level)
    {
        return new MaterialRenderProxy(renderContext, export, level);
    }
}

/// <summary>
/// Contains all the necessary resources (minus textures, which are cached in a <see cref="PreviewTextureCache"/>) needed to render a static preview of <see cref="SkeletalMesh"/> or <see cref="StaticMesh"/> instances.  
/// </summary>
public class ModelPreview<TVertex> : IDisposable where TVertex : IVertexBase
{
    /// <param name="level">The decal's level, whose uncommitted materials are drawn in their originals' places</param>
    internal static ModelPreview<LEVertex> CreateDecal(MeshRenderContext context, Mesh<LEVertex> mesh, ExportEntry material, MeshStaticLighting lighting, IMEPackage level)
    {
        var result = new ModelPreview<LEVertex>(context, mesh);
        result.Materials.Add(material.InstancedFullPath, new LEShaderPreviewMaterial(context, material, lighting?.LightMapType ?? ELightMapType.LMT_None, decal: true, level)
            { Pass = RenderPass.Decals });
        result.LODs[0].StaticLighting = lighting;
        result.LODs[0].Sections.Add(new(material.InstancedFullPath, 0, (uint)mesh.Triangles.Count, castsShadow: false));
        return result;
    }
    /// <summary>
    /// A single-material world surface (a BSP element) with its precomputed lighting, set up as a static mesh section is.
    /// A null material leaves the section unmaterialed, which only wireframe views draw.
    /// </summary>
    /// <param name="lighting">The surface's lighting. The preview takes ownership of it</param>
    /// <param name="level">The level it's in, whose uncommitted materials are drawn in their originals' places; null for none</param>
    internal static ModelPreview<LEVertex> CreateSurface(MeshRenderContext context, Mesh<LEVertex> mesh, IEntry material, MeshStaticLighting lighting, IMEPackage level = null)
    {
        var result = new ModelPreview<LEVertex>(context, mesh);
        string materialName = null;
        if (material is not null)
        {
            result.AddMaterial(context, material, lighting?.LightMapType ?? ELightMapType.LMT_None, level);
            if (result.Materials.ContainsKey(material.InstancedFullPath)) materialName = material.InstancedFullPath;
        }
        var sections = result.LODs[0].Sections;
        sections.Add(new ModelPreviewSection(materialName, 0, (uint)mesh.Triangles.Count));
        result.LODs[0].StaticLighting = lighting;
        if (lighting is not null)
        {
            lighting.GetBounds = () => mesh.TransformedBounds;
            lighting.GetLocalToWorld = () => mesh.LocalToWorld;
            lighting.Materials = result.GetRenderProxies().ToArray();
            lighting.ShadowCastingMaterials = result.ShadowCastingMaterials(sections);
            lighting.DrawShadowCaster = (ctx, pass) => result.DrawShadowCasterSections(ctx, pass, mesh, sections);
            lighting.DrawModShadowReceiver = (ctx, pass) => result.DrawModShadowReceiverSections(ctx, pass, mesh, sections);
        }
        return result;
    }

    private readonly MeshRenderContext RenderContext;
    /// <summary>
    /// Contains the geometry and section information for each level-of-detail in the model.
    /// </summary>
    public List<ModelPreviewLOD<TVertex>> LODs { get; } = [];

    /// <summary>
    /// Stores materials for this preview, stored by material name.
    /// </summary>
    public Dictionary<string, ModelPreviewMaterial<TVertex>> Materials { get; } = [];

    /// <summary>
    /// The materials that can be rendered with the game's shaders
    /// </summary>
    internal IEnumerable<MaterialRenderProxy> GetRenderProxies() => Materials.Values.Cast<object>().OfType<LEShaderPreviewMaterial>().Select(mat => mat.RenderProxy);

    /// <summary>
    /// Creates a preview of a generic untextured mesh
    /// </summary>
    public ModelPreview(MeshRenderContext renderContext, Mesh<TVertex> mesh, PreloadedModelData preloadedData = null)
    {
        RenderContext = renderContext;
        //Preloaded
        var sections = new List<ModelPreviewSection>();
        if (preloadedData != null)
        {
            sections = preloadedData.sections;
            foreach (ExportEntry mat in preloadedData.Materials.Distinct())
            {
                AddMaterial(renderContext, mat);
            }
        }
        LODs.Add(new ModelPreviewLOD<TVertex>(mesh, sections));
    }

    /// <summary>For a spline mesh, the static mesh LOD its vertices are deformed from</summary>
    private StaticMeshRenderData DeformedSource;

    private static void AddVertices(StaticMeshRenderData lodModel, SplineMeshDeformation deformation, List<TVertex> vertices)
    {
        StaticMeshVertexBuffer vertexBuffer = lodModel.VertexBuffer;
        for (int i = 0; i < lodModel.NumVertices; i++)
        {
            var position = lodModel.PositionVertexBuffer.VertexData[i];
            var vertex = vertexBuffer.VertexData[i];
            Fixed4<Vector4> uvs = default;
            if (vertexBuffer.bUseFullPrecisionUVs)
            {
                for (int j = 0; j < uvs.Length && j < vertex.FullPrecisionUVs.Length; j++)
                {
                    uvs[j] = new Vector4(vertex.FullPrecisionUVs[j], 0, 0);
                }
            }
            else
            {
                for (int j = 0; j < uvs.Length && j < vertex.HalfPrecisionUVs.Length; j++)
                {
                    uvs[j] = new Vector4(vertex.HalfPrecisionUVs[j], 0, 0);
                }
            }
            (Vector3 p, Vector3 tangentX, Vector4 tangentZ) = (new Vector3(position.X, position.Y, position.Z), (Vector3)vertex.TangentX, (Vector4)vertex.TangentZ);
            if (deformation is not null) (p, tangentX, tangentZ) = deformation.Deform(p, tangentX, tangentZ);
            vertices.Add((TVertex)TVertex.Create(p, tangentX, tangentZ, uvs));
        }
    }

    /// <summary>Re-deforms a spline mesh preview's vertices in place, keeping its materials and lighting</summary>
    public void Redeform(SplineMeshDeformation deformation)
    {
        if (DeformedSource is null || LODs.Count == 0) throw new InvalidOperationException("Only spline mesh previews can be re-deformed.");
        Mesh<TVertex> mesh = LODs[0].Mesh;
        mesh.Vertices.Clear();
        AddVertices(DeformedSource, deformation, mesh.Vertices);
        mesh.RebuildBuffer(RenderContext.Device);
        //the bounds are rebuilt untransformed
        mesh.LocalToWorld = mesh.LocalToWorld;
    }

    /// <summary>
    /// Creates a preview of the given <see cref="StaticMesh"/>.
    /// </summary>
    /// <param name="staticLighting">A component's precomputed lighting for this LOD. The preview takes ownership of it</param>
    /// <param name="deformation">For a spline mesh: its deformation, applied to the vertices (in component space)</param>
    public ModelPreview(MeshRenderContext renderContext, StaticMesh m, int selectedLOD, MeshStaticLighting staticLighting = null,
        IReadOnlyList<IEntry> materialOverrides = null, SplineMeshDeformation deformation = null, Func<IEntry, IEntry> remapMaterial = null, IMEPackage level = null)
    {
        RenderContext = renderContext;
        if (selectedLOD < 0)  //PREVIEW BUG WORKAROUND
            return;

        // STEP 1: MESH
        var lodModel = m.LODModels[selectedLOD];
        if (deformation is not null) DeformedSource = lodModel;

        Mesh<TVertex> CreateGeometry()
        {
            var triangles = new List<Triangle>(lodModel.IndexBuffer.Length / 3);
            var vertices = new List<TVertex>((int)lodModel.NumVertices);
            AddVertices(lodModel, deformation, vertices);

            // Fall back to the collision tree when a cooked mesh has no render indices.
            if (lodModel.IndexBuffer.Length > 0)
            {
                for (int i = 0; i < lodModel.IndexBuffer.Length; i += 3)
                {
                    triangles.Add(new Triangle(lodModel.IndexBuffer[i], lodModel.IndexBuffer[i + 1], lodModel.IndexBuffer[i + 2]));
                }
            }
            else if (m.Export.Game <= MEGame.ME2)
            {
                var kdop = m.kDOPTreeME1ME2;
                for (int i = 0; i < kdop.Triangles.Length; i++)
                {
                    triangles.Add(new Triangle(kdop.Triangles[i].Vertex1, kdop.Triangles[i].Vertex2, kdop.Triangles[i].Vertex3));
                }
            }
            else
            {
                var kdop = m.kDOPTreeME3UDKLE;
                for (int i = 0; i < kdop.Triangles.Length; i++)
                {
                    triangles.Add(new Triangle(kdop.Triangles[i].Vertex1, kdop.Triangles[i].Vertex2, kdop.Triangles[i].Vertex3));
                }
            }
            return new Mesh<TVertex>(renderContext.Device, triangles, vertices);
        }

        // STEP 3: SECTIONS

        var sections = new List<ModelPreviewSection>();
        foreach (var element in lodModel.Elements)
        {
            // Overrides belong to the component's package, which may differ from the mesh's package.
            // MaterialIndex identifies the override slot; section order does not.
            IEntry matEntry = materialOverrides is not null && element.MaterialIndex >= 0 && element.MaterialIndex < materialOverrides.Count
                ? materialOverrides[element.MaterialIndex]
                : null;
            matEntry ??= m.Export.FileRef.GetEntry(element.Material);
            if (remapMaterial is not null) matEntry = remapMaterial(matEntry);
            if (matEntry is null)
            {
                sections.Add(new ModelPreviewSection(null, element.FirstIndex, element.NumTriangles, element.bEnableShadowCasting));
            }
            else
            {
                AddMaterial(renderContext, matEntry, staticLighting?.LightMapType ?? ELightMapType.LMT_None, level);
                sections.Add(new ModelPreviewSection(matEntry.InstancedFullPath, element.FirstIndex, element.NumTriangles, element.bEnableShadowCasting));
            }
        }
        // Deformation edits vertices in place. Ordinary instances share geometry, but own their
        // transforms, sections, material overrides and static lighting independently.
        var mesh = deformation is null
            ? renderContext.StaticMeshes.GetGeometry(m, selectedLOD, CreateGeometry)
            : CreateGeometry();
        LODs.Add(new ModelPreviewLOD<TVertex>(mesh, sections) { StaticLighting = staticLighting });
        if (staticLighting is not null) ConnectStaticLighting(staticLighting, mesh, sections);
    }

    /// <summary>
    /// A method of its own because the lighting outlives the constructor: lambdas there would share a closure that keeps the parsed mesh alive
    /// </summary>
    private void ConnectStaticLighting(MeshStaticLighting staticLighting, Mesh<TVertex> mesh, List<ModelPreviewSection> sections)
    {
        staticLighting.GetBounds = () => mesh.TransformedBounds;
        staticLighting.GetLocalToWorld = () => mesh.LocalToWorld;
        staticLighting.Materials = Materials.Values.Cast<object>().OfType<LEShaderPreviewMaterial>().Select(mat => mat.RenderProxy).ToArray();
        staticLighting.ShadowCastingMaterials = ShadowCastingMaterials(sections);
        staticLighting.DrawShadowCaster = (ctx, pass) => DrawShadowCasterSections(ctx, pass, mesh, sections);
        staticLighting.DrawModShadowReceiver = (ctx, pass) => DrawModShadowReceiverSections(ctx, pass, mesh, sections);
    }

    /// <summary>
    /// The game materials of the sections that cast shadows
    /// </summary>
    private MaterialRenderProxy[] ShadowCastingMaterials(List<ModelPreviewSection> sections) => sections
        .Where(section => section.CastsShadow && section.MaterialName is not null)
        .Select(section => Materials.TryGetValue(section.MaterialName, out var material) && material is LEShaderPreviewMaterial gameMaterial ? gameMaterial.RenderProxy : null)
        .Where(proxy => proxy is not null).Distinct().ToArray();

    /// <summary>
    /// Draws a LOD's enabled shadow sections with material coverage and sidedness.
    /// </summary>
    internal void DrawShadowCaster(DeviceContext ctx, ShadowDepthPass pass, int lod)
    {
        if (lod < LODs.Count)
        {
            DrawShadowCasterSections(ctx, pass, LODs[lod].Mesh, LODs[lod].Sections);
        }
    }

    /// <summary>
    /// Draws a LOD's sections with their materials' FModShadowMesh shaders, to mask a LightShadow_ModulateBetter shadow off them
    /// </summary>
    internal void DrawModShadowReceiver(DeviceContext ctx, ModShadowReceiverPass pass, int lod)
    {
        if (lod < LODs.Count)
        {
            DrawModShadowReceiverSections(ctx, pass, LODs[lod].Mesh, LODs[lod].Sections);
        }
    }

    private void DrawModShadowReceiverSections(DeviceContext ctx, ModShadowReceiverPass pass, Mesh<TVertex> mesh, List<ModelPreviewSection> sections)
    {
        //only game meshes have the vertices the materials' shaders read
        if (mesh is not Mesh<LEVertex> gameMesh || gameMesh.Vertices.Count is 0)
        {
            return;
        }
        foreach (ModelPreviewSection section in sections)
        {
            if (section.MaterialName is not null && Materials.TryGetValue(section.MaterialName, out var material) && material is LEShaderPreviewMaterial gameMaterial)
            {
                RenderContext.LightAttenuations.DrawModShadowReceiverSection(ctx, gameMesh, section, gameMaterial.RenderProxy, pass);
            }
        }
    }

    /// <summary>
    /// Draws enabled sections through the shadow renderer, which binds each section's coverage shader. A subject mask draws every section
    /// </summary>
    private void DrawShadowCasterSections(DeviceContext ctx, ShadowDepthPass pass, Mesh<TVertex> mesh, List<ModelPreviewSection> sections)
    {
        if (mesh.Vertices.Count is 0)
        {
            return;
        }
        foreach (ModelPreviewSection section in sections)
        {
            if (!section.CastsShadow && !pass.SubjectMask) continue;
            MaterialRenderProxy proxy = section.MaterialName is not null && Materials.TryGetValue(section.MaterialName, out var material)
                && material is LEShaderPreviewMaterial gameMaterial ? gameMaterial.RenderProxy : null;
            RenderContext.LightAttenuations.DrawShadowSection(ctx, mesh, section, proxy, pass);
        }
    }

    /// <summary>
    /// Creates a preview of the given <see cref="SkeletalMesh"/>.
    /// </summary>
    /// <param name="staticLighting">For level meshes lit by level lighting: the lighting of LOD <paramref name="lightingLOD"/>, the one that's rendered</param>
    public ModelPreview(MeshRenderContext renderContext, SkeletalMesh m, MeshStaticLighting staticLighting = null, int lightingLOD = 0, IReadOnlyList<IEntry> materialOverrides = null,
        Func<IEntry, IEntry> remapMaterial = null, IMEPackage level = null)
    {
        RenderContext = renderContext;
        var mats = new string[m.Materials.Length];
        // STEP 1: MATERIALS
        for (int i = 0; i < m.Materials.Length; i++)
        {
            IEntry matEntry = materialOverrides is not null && i < materialOverrides.Count
                ? materialOverrides[i] : null;
            matEntry ??= m.Export.FileRef.GetEntry(m.Materials[i]);
            if (remapMaterial is not null) matEntry = remapMaterial(matEntry);
            if (matEntry is not null)
            {
                mats[i] = matEntry.InstancedFullPath;
                AddMaterial(renderContext, matEntry, level: level);
            }
        }

        // STEP 2: LODS
        //each LOD's sections' shadow casting (SkeletalMeshLODInfo.bEnableShadowCasting, by section). USkeletalMesh::PostLoad replaces LODInfo with all-true
        //flags if it doesn't have an entry per LOD. Otherwise UE3 expects one flag per section; a section a short list doesn't reach casts here
        var allLodInfos = m.Export.GetProperty<ArrayProperty<StructProperty>>("LODInfo");
        var shadowLodInfos = allLodInfos?.Count == m.LODModels.Length ? allLodInfos : null;
        foreach (var lodmodel in m.LODModels)
        {
            var lodInfo = LODs.Count < allLodInfos?.Count ? allLodInfos[LODs.Count] : null;
            var lodMaterialMap = lodInfo?.GetProp<ArrayProperty<IntProperty>>("LODMaterialMap");
            var enableShadowCasting = LODs.Count < shadowLodInfos?.Count ? shadowLodInfos[LODs.Count].GetProp<ArrayProperty<BoolProperty>>("bEnableShadowCasting") : null;
            // Vertices
            var vertices = new List<TVertex>(m.Export.Game == MEGame.ME1 ? lodmodel.ME1VertexBufferGPUSkin.Length : lodmodel.VertexBufferGPUSkin.VertexData.Length);
            Fixed4<Vector4> uvs = default;
            if (m.Export.Game == MEGame.ME1)
            {
                foreach (SoftSkinVertex vertex in lodmodel.ME1VertexBufferGPUSkin)
                {
                    uvs[0] = new Vector4(vertex.UV, 0, 0);
                    vertices.Add((TVertex)TVertex.Create(new Vector3(vertex.Position.X, vertex.Position.Y, vertex.Position.Z), (Vector3)vertex.TangentX, (Vector4)vertex.TangentZ, uvs));
                }
            }
            else
            {
                foreach (GPUSkinVertex vertex in lodmodel.VertexBufferGPUSkin.VertexData)
                {
                    uvs[0] = new Vector4(vertex.UV, 0, 0);
                    vertices.Add((TVertex)TVertex.Create(new Vector3(vertex.Position.X, vertex.Position.Y, vertex.Position.Z), (Vector3)vertex.TangentX, (Vector4)vertex.TangentZ, uvs));
                }
            }
            // Triangles
            var triangles = new List<Triangle>(lodmodel.IndexBuffer.Length / 3);
            for (int i = 0; i < lodmodel.IndexBuffer.Length; i += 3)
            {
                triangles.Add(new Triangle(lodmodel.IndexBuffer[i], lodmodel.IndexBuffer[i + 1], lodmodel.IndexBuffer[i + 2]));
            }
            var mesh = new Mesh<TVertex>(renderContext.Device, triangles, vertices, isDynamic: true);
            // Sections
            var sections = new List<ModelPreviewSection>();
            for (int sectionIndex = 0; sectionIndex < lodmodel.Sections.Length; sectionIndex++)
            {
                var section = lodmodel.Sections[sectionIndex];
                int matIndex = section.MaterialIndex;
                if (lodMaterialMap is not null && matIndex < lodMaterialMap.Count)
                {
                    matIndex = lodMaterialMap[matIndex].Value;
                }
                // Like static meshes' sections, one without a material is kept, so that wireframe views still draw it
                string material = matIndex >= 0 && matIndex < mats.Length ? mats[matIndex] : null;
                bool castsShadow = enableShadowCasting is null || sectionIndex >= enableShadowCasting.Count || enableShadowCasting[sectionIndex].Value;
                sections.Add(new ModelPreviewSection(material, section.BaseIndex, (uint)section.NumTriangles, castsShadow));
            }
            bool isLightingLOD = staticLighting is not null && LODs.Count == lightingLOD;
            LODs.Add(new ModelPreviewLOD<TVertex>(mesh, sections) { StaticLighting = isLightingLOD ? staticLighting : null });
            if (isLightingLOD)
            {
                staticLighting.GetBounds = () => mesh.TransformedBounds;
                staticLighting.GetLocalToWorld = () => mesh.LocalToWorld;
                staticLighting.Materials = Materials.Values.Cast<object>().OfType<LEShaderPreviewMaterial>().Select(mat => mat.RenderProxy).ToArray();
                staticLighting.ShadowCastingMaterials = ShadowCastingMaterials(sections);
                staticLighting.DrawShadowCaster = (ctx, pass) => DrawShadowCasterSections(ctx, pass, mesh, sections);
                staticLighting.DrawModShadowReceiver = (ctx, pass) => DrawModShadowReceiverSections(ctx, pass, mesh, sections);
            }
        }
        if (staticLighting is not null && LODs.Count <= lightingLOD)
        {
            staticLighting.Dispose();
        }
    }

    /// <summary>
    /// Adds a <see cref="ModelPreviewMaterial"/> to this model, or adds another reference of any conflicting material.
    /// </summary>
    //(level: the one it's drawn in, whose uncommitted materials are drawn in their originals' places; null for none)
    private void AddMaterial(MeshRenderContext renderContext, IEntry matEntry, ELightMapType lightMapType = ELightMapType.LMT_None, IMEPackage level = null)
    {
        string ifp = matEntry.InstancedFullPath;
        if (!Materials.ContainsKey(ifp))
        {
            if (matEntry is not ExportEntry matExport)
            {
                matExport = EntryImporter.ResolveImport((ImportEntry)matEntry, renderContext.PackageCache);
                if (matExport is null)
                {
                    Debug.WriteLine("Could not find import material.");
                    Debug.WriteLine($"Import material: '{ifp}' from '{matEntry.FileRef.FilePath}'");
                    return;
                }
            }
            switch (Materials)
            {
                case Dictionary<string, ModelPreviewMaterial<WorldVertex>> worldVertMats:
                    worldVertMats.Add(ifp, new TexturedPreviewMaterial(renderContext, matExport));
                    break;
                case Dictionary<string, ModelPreviewMaterial<LEVertex>> leVertMats:
                    leVertMats.Add(ifp, new LEShaderPreviewMaterial(renderContext, matExport, lightMapType, level: level));
                    break;
            }
        }
    }
    /// <summary>
    /// Renders the ModelPreview at the specified level of detail
    /// </summary>
    /// <param name="renderPass">Only render materials that use this pass.</param>
    /// <param name="view">The SceneRenderControl to render the preview into.</param>
    /// <param name="lod">Which level of detail to render at. Level 0 is traditionally the most detailed.</param>
    public void Render(RenderPass renderPass, MeshRenderContext view, int lod)
    {
        if (lod >= LODs.Count) return;

        ModelPreviewLOD<TVertex> current = LODs[lod];
        ModelPreviewMaterial<TVertex>[] materials = current.SectionMaterials ?? ResolveSectionMaterials(current);
        //every pass visits every mesh every frame, and most meshes have nothing in most passes
        if ((current.DrawnPasses & 1 << (int)renderPass) == 0) return;

        bool outsideView = view.CullingFrustum is { } frustum && !frustum.Intersects(current.Mesh.TransformedBounds);
        List<ModelPreviewSection> sections = current.Sections;
        for (int i = 0; i < sections.Count; i++)
        {
            ModelPreviewSection section = sections[i];
            if (section.MaterialName is null)
            {
                if (outsideView) continue;
                if (view.Wireframe && renderPass is RenderPass.Base or RenderPass.ANY)
                {
                    switch (current.Mesh)
                    {
                        case Mesh<WorldVertex> mesh:
                            view.RenderMeshAsWireframe(mesh, section);
                            break;
                        case Mesh<LEVertex> mesh:
                            view.RenderMeshWithDefaultEffect(mesh, section, null);
                            break;
                    }
                }
            }
            else if (materials[i] is { } material)
            {
                // Test before shader setup, light interactions, and the base pass's hit-proxy draw.
                if (outsideView && material.CanCullByBounds(view)) continue;
                if (renderPass is RenderPass.Lighting)
                {
                    material.RenderLighting(current, section, view);
                }
                else if (material.Pass == renderPass || renderPass is RenderPass.ANY)
                {
                    material.RenderSection(current, section, view);
                }
            }
        }
    }

    private ModelPreviewMaterial<TVertex>[] ResolveSectionMaterials(ModelPreviewLOD<TVertex> lod)
    {
        var materials = new ModelPreviewMaterial<TVertex>[lod.Sections.Count];
        int passes = 0;
        for (int i = 0; i < materials.Length; i++)
        {
            string name = lod.Sections[i].MaterialName;
            if (name is null)
            {
                //only wireframe views draw it
                passes |= 1 << (int)RenderPass.Base | 1 << (int)RenderPass.ANY;
            }
            else if (Materials.TryGetValue(name, out materials[i]))
            {
                passes |= 1 << (int)materials[i].Pass | 1 << (int)RenderPass.Lighting | 1 << (int)RenderPass.ANY;
            }
        }
        lod.DrawnPasses = passes;
        return lod.SectionMaterials = materials;
    }

    public void UpdateLocalToWorld(Matrix4x4 ltw)
    {
        foreach (var lod in LODs)
        {
            lod.Mesh.LocalToWorld = ltw;
        }
    }

    /// <summary>
    /// Disposes any outstanding resources.
    /// </summary>
    public void Dispose()
    {
        foreach (var material in Materials.Values.OfType<LEShaderPreviewMaterial>())
            material.RenderProxy.CancelPendingShaderLoad();
        Materials.Clear();
        foreach (var lod in LODs)
        {
            lod.Mesh.Dispose();
            lod.StaticLighting?.Dispose();
        }
        LODs.Clear();
    }
}
