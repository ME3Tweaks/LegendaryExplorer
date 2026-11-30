using System.Collections.Generic;
using System;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows.Media;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal;

namespace LegendaryExplorer.Tools.MaterialEditor.Expressions;

internal sealed class MaterialTexturePreview(MaterialGraphNodeContext context) : INotifyPropertyChanged, IDisposable
{
    internal IEntry Texture { get; private set; }
    internal Task PendingLoad { get; private set; } = Task.CompletedTask;
    public string TextureName => Texture?.InstancedFullPath;
    public ImageSource Image { get; private set; }
    private int version;
    private bool disposed;

    /// <summary>Reads the thumbnail of the texture it shows again</summary>
    internal void Reload()
    {
        var texture = Texture;
        Texture = null;
        Refresh(texture);
    }

    internal void Refresh(IEntry texture)
    {
        if (disposed || ReferenceEquals(Texture, texture)) return;
        Texture = texture;
        Image = null;
        int request = ++version;
        PropertyChanged?.Invoke(this, new(nameof(TextureName)));
        PropertyChanged?.Invoke(this, new(nameof(Image)));
        PendingLoad = texture == null ? Task.CompletedTask : LoadAsync(texture, request);
    }

    private async Task LoadAsync(IEntry texture, int request)
    {
        var bitmap = await context.LoadTexturePreview(texture).ConfigureAwait(false);
        if (context.Dispatcher.HasShutdownStarted) return;
        if (context.Dispatcher.CheckAccess()) Apply();
        else
        {
            try { await context.Dispatcher.InvokeAsync(Apply).Task.ConfigureAwait(false); }
            catch (TaskCanceledException) { } // The editor dispatcher is shutting down.
        }

        void Apply()
        {
            if (disposed || request != version) return;
            Image = bitmap;
            PropertyChanged?.Invoke(this, new(nameof(Image)));
        }
    }

    public event PropertyChangedEventHandler PropertyChanged;
    public void Dispose()
    {
        disposed = true;
        version++;
    }
}

internal abstract class TextureExpression(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpression(node, context)
{
    private readonly MaterialTexturePreview texturePreview = new(context);
    public override Brush Accent => MaterialGraphBrushes.Texture;
    public override string BodyTemplateKey => "TextureExpressionBody";
    internal override void ReloadTexturePreview() => texturePreview.Reload();
    protected virtual string TextureProperty => "Texture";
    protected override string GetCaption() => texturePreview.Texture?.ObjectName.Instanced;

    internal override void RefreshAppearance()
    {
        // (its class's default, while it sets none)
        var texture = Node.Properties.GetProp<ObjectProperty>(TextureProperty) is { } reference
            ? reference.Value == 0 ? null : Context.ResolveReference(Node, reference.Value)
            : MaterialGraphEditableProperties.DefaultObject(Node, TextureProperty, Context.Package?.Game ?? MEGame.LE3);
        texturePreview.Refresh(texture);
        Preview = texture == null ? null : texturePreview;
        base.RefreshAppearance();
    }

    public override void Dispose()
    {
        texturePreview.Dispose();
        base.Dispose();
    }
}

internal class MaterialExpressionTextureSample(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : TextureExpression(node, context)
{
    internal override bool HasChannelOutputs => true;
    public int Texture
    {
        get => Editor<MaterialTextureEditor>(nameof(Texture)).Reference;
        set => Editor<MaterialTextureEditor>(nameof(Texture)).Reference = value;
    }

    public bool bDecompressNormalMap
    {
        get => Editor<MaterialBoolEditor>(nameof(bDecompressNormalMap)).Value;
        set => Editor<MaterialBoolEditor>(nameof(bDecompressNormalMap)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), TextureField(nameof(Texture), "Texture"), BoolField(nameof(bDecompressNormalMap))];

    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Coordinates");
    }

    protected override void CreateOutputs() => AddChannelOutputs();
}

internal sealed class MaterialExpressionCustomTexture(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : TextureExpression(node, context)
{
    public int Texture
    {
        get => Editor<MaterialTextureEditor>(nameof(Texture)).Reference;
        set => Editor<MaterialTextureEditor>(nameof(Texture)).Reference = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), TextureField(nameof(Texture), "Texture")];
}

internal class MaterialExpressionTextureSampleParameter(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpressionTextureSample(node, context)
{
    public override Brush Accent => MaterialGraphBrushes.Parameter;
    protected override string GetCaption() => ParameterCaption ?? base.GetCaption();
    public string ParameterName
    {
        get => Editor<MaterialTextEditor>(nameof(ParameterName)).Value;
        set => Editor<MaterialTextEditor>(nameof(ParameterName)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), TextField(nameof(ParameterName))];
}

internal class MaterialExpressionTextureSampleParameter2D(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpressionTextureSampleParameter(node, context);
internal sealed class MaterialExpressionAntialiasedTextureMask(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpressionTextureSampleParameter2D(node, context)
{
    internal override bool HasChannelOutputs => false;
    protected override void CreateOutputs() => Outputs.Add(new(this, "Value"));

    public override Brush Accent => MaterialGraphBrushes.Texture;
    public float Threshold
    {
        get => Editor<MaterialFloatEditor>(nameof(Threshold)).Value ?? 0;
        set => Editor<MaterialFloatEditor>(nameof(Threshold)).Value = value;
    }

    public string Channel
    {
        get => Editor<MaterialEnumEditor>(nameof(Channel)).Value;
        set => Editor<MaterialEnumEditor>(nameof(Channel)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), FloatField(nameof(Threshold)), EnumField(nameof(Channel))];
}
internal sealed class MaterialExpressionTextureSampleParameterCube(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpressionTextureSampleParameter(node, context);
internal class MaterialExpressionTextureSampleParameterMeshSubUV(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpressionTextureSampleParameter2D(node, context);
internal sealed class MaterialExpressionTextureSampleParameterMeshSubUVBlend(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpressionTextureSampleParameterMeshSubUV(node, context);
internal sealed class MaterialExpressionTextureSampleParameterMovie(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpressionTextureSampleParameter(node, context);
internal sealed class MaterialExpressionTextureSampleParameterNormal(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpressionTextureSampleParameter(node, context);
internal sealed class MaterialExpressionTextureSampleParameterSubUV(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpressionTextureSampleParameter2D(node, context);
internal sealed class MaterialExpressionDepthBiasBlend(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpressionTextureSample(node, context)
{
    protected override void CreateOutputs() => AddChannelOutputs(alpha: false);

    public override Brush Accent => MaterialGraphBrushes.Default;
    public float BiasScale
    {
        get => Editor<MaterialFloatEditor>(nameof(BiasScale)).Value ?? 0;
        set => Editor<MaterialFloatEditor>(nameof(BiasScale)).Value = value;
    }

    public bool bNormalize
    {
        get => Editor<MaterialBoolEditor>(nameof(bNormalize)).Value;
        set => Editor<MaterialBoolEditor>(nameof(bNormalize)).Value = value;
    }

    internal override IEnumerable<MaterialGraphPropertyEditor> CreateEditors() =>
        [..base.CreateEditors(), FloatField(nameof(BiasScale)), BoolField(nameof(bNormalize))];

    protected override void CreatePins()
    {
        base.CreatePins();
        AddInput("Bias");
    }
}
internal sealed class MaterialExpressionFlipBookSample(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpressionTextureSample(node, context)
{
    public override Brush Accent => MaterialGraphBrushes.Default;
}
internal class MaterialExpressionMeshSubUV(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpressionTextureSample(node, context)
{
    public override Brush Accent => MaterialGraphBrushes.Default;
}
internal sealed class MaterialExpressionMeshSubUVBlend(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpressionMeshSubUV(node, context);
internal sealed class MaterialExpressionParticleSubUV(MaterialGraphDocument.Node node, MaterialGraphNodeContext context) : MaterialExpressionTextureSample(node, context)
{
    public override Brush Accent => MaterialGraphBrushes.Default;
}
