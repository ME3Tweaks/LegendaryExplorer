using System;
using System.Numerics;
using System.Windows.Input;
using LegendaryExplorer.Tools.LevelEditor.Scene3D;
using SharpDX.Direct3D11;

namespace LegendaryExplorer.UserControls.ExportLoaderControls.TextureViewer
{
    internal enum CubemapView
    {
        Cross,
        Sphere,
        Face
    }

    public class TextureRenderContext : RenderContext
    {
        [Flags]
        public enum TextureViewFlags : int
        {
            None = 0,
            /// <summary>
            /// If normals should have the third color channel populated
            /// </summary>
            ReconstructNormalZ = 1 << 0,
            /// <summary>
            /// If alpha channel should be set to black, so textures can properly be viewed
            /// </summary>
            AlphaAsBlack = 1 << 1,
            EnableRedChannel = 1 << 2,
            EnableGreenChannel = 1 << 3,
            EnableBlueChannel = 1 << 4,
            EnableAlphaChannel = 1 << 5,
        }

        // WARNING: Constant buffers must be a multiple of 16 bytes long
        public struct TextureViewConstants
        {
            public Matrix4x4 Projection;
            public Matrix4x4 View;
            public int Mip;
            public TextureViewFlags Flags;
            public int TextureWidth;
            public int TextureHeight;
            public Vector2 SphereScale;
            internal CubemapView CubemapView;
            public int Padding;
        }

        private RenderTargetView BackbufferRTV = null;
        private SamplerState TextureSampler = null;
        private SamplerState CubemapSampler = null;
        private VertexShader TextureVertexShader = null;
        private PixelShader TexturePixelShader = null;
        private ShaderResourceView TextureRTV = null;
        public TextureViewConstants Constants = new()
        {
            Flags = TextureViewFlags.EnableRedChannel | TextureViewFlags.EnableGreenChannel | TextureViewFlags.EnableBlueChannel | TextureViewFlags.EnableAlphaChannel,
            CubemapView = CubemapView.Face
        };
        private SharpDX.Direct3D11.Buffer ConstantBuffer = null;
        private Vector2? lookDrag;
        private float yaw;
        private float pitch;

        internal event Action ViewChanged;

        internal CubemapView ViewMode
        {
            get => Constants.CubemapView;
            set
            {
                Constants.CubemapView = value;
                lookDrag = null;
            }
        }

        public override bool HoldsMouseCapture => lookDrag.HasValue;
        public override Cursor ViewportCursor => ViewMode == CubemapView.Sphere && Texture != null ? Cursors.Hand : null;

        private SharpDX.Direct3D11.Texture2D _texture = null;
        public SharpDX.Direct3D11.Texture2D Texture
        {
            get => this._texture;
            set
            {
                if (ReferenceEquals(this._texture, value))
                    return;
                if (this.TextureRTV != null)
                {
                    this.TextureRTV.Dispose();
                    this.TextureRTV = null;
                }
                this._texture?.Dispose();
                this._texture = value;
                if (this.Texture != null && this.Device != null)
                {
                    this.TextureRTV = new ShaderResourceView(this.Device, this.Texture);
                }
            }
        }
        public float ScaleFactor { get; set; } = -1.0f; // -1 means scale to fit
        public Vector2 CameraCenter { get; set; } = Vector2.Zero;
        public int CurrentMip // NOTE: The texture export loader passes each mip as its own texture, meaning that we always want mip 0 of the given texture.
        {
            get => this.Constants.Mip;
            set => this.Constants.Mip = value;
        }
        public Vector4 BackgroundColor { get; set; } = new Vector4(0.0f, 0.0f, 0.0f, 1.0f);

        public override void CreateResources()
        {
            base.CreateResources();
            this.TextureSampler = new SamplerState(this.Device, new SamplerStateDescription() { AddressU = TextureAddressMode.Wrap, AddressV = TextureAddressMode.Wrap, AddressW = TextureAddressMode.Wrap, Filter = Filter.MinLinearMagMipPoint, MaximumLod = Single.MaxValue, MinimumLod = 0, MipLodBias = 0 });
            CubemapSampler = new SamplerState(Device, new SamplerStateDescription
            {
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                Filter = Filter.MinMagLinearMipPoint,
                MaximumLod = float.MaxValue
            });
            this.ConstantBuffer = new SharpDX.Direct3D11.Buffer(this.Device, SharpDX.Utilities.SizeOf<TextureViewConstants>(), ResourceUsage.Dynamic, BindFlags.ConstantBuffer, CpuAccessFlags.Write, ResourceOptionFlags.None, 0);

            // Load shaders
            string textureShader = LegendaryExplorer.Resources.EmbeddedResources.TextureShader;
            SharpDX.D3DCompiler.CompilationResult result = SharpDX.D3DCompiler.ShaderBytecode.Compile(textureShader, "VSMain", "vs_5_0");
            SharpDX.D3DCompiler.ShaderBytecode vsbytecode = result.Bytecode;
            this.TextureVertexShader = new VertexShader(Device, vsbytecode);
            vsbytecode.Dispose();

            // Load pixel shader
            result = SharpDX.D3DCompiler.ShaderBytecode.Compile(textureShader, "PSMain", "ps_5_0");
            SharpDX.D3DCompiler.ShaderBytecode psbytecode = result.Bytecode;
            this.TexturePixelShader = new PixelShader(Device, psbytecode);
            psbytecode.Dispose();

            // Set render state (this is a pretty simple D3D component so we can set it once and forget it)
            this.ImmediateContext.PixelShader.SetSampler(0, this.TextureSampler);
            this.ImmediateContext.PixelShader.SetSampler(1, CubemapSampler);
            this.ImmediateContext.PixelShader.SetShader(this.TexturePixelShader, null, 0);
            this.ImmediateContext.VertexShader.SetShader(this.TextureVertexShader, null, 0);
            this.ImmediateContext.InputAssembler.PrimitiveTopology = SharpDX.Direct3D.PrimitiveTopology.TriangleStrip;
            this.ImmediateContext.OutputMerger.SetBlendState(this.AlphaBlendState);
        }

        public override void CreateSizeDependentResources(int width, int height, SharpDX.Direct3D11.Texture2D newBackbuffer)
        {
            base.CreateSizeDependentResources(width, height, newBackbuffer);
            this.BackbufferRTV = new RenderTargetView(this.Device, this.Backbuffer);
            this.ImmediateContext.Rasterizer.SetViewport(new SharpDX.Mathematics.Interop.RawViewportF() { X = 0, Y = 0, Width = width, Height = height, MinDepth = 0.0f, MaxDepth = 1.0f });
        }

        public override void Render()
        {
            if (this.BackbufferRTV == null)
            {
                return;
            }

            this.ImmediateContext.OutputMerger.SetRenderTargets(this.BackbufferRTV);
            this.ImmediateContext.ClearRenderTargetView(this.BackbufferRTV, new SharpDX.Mathematics.Interop.RawColor4(this.BackgroundColor.X, this.BackgroundColor.Y, this.BackgroundColor.Z, this.BackgroundColor.W));

            bool useCube = ViewMode != CubemapView.Face;
            this.ImmediateContext.PixelShader.SetShaderResource(0, useCube ? null : TextureRTV);
            this.ImmediateContext.PixelShader.SetShaderResource(1, useCube ? TextureRTV : null);
            if (this.TextureRTV != null && Width > 0 && Height > 0)
            {
                float viewportRatio = (float)Width / Height;
                if (ViewMode == CubemapView.Sphere)
                {
                    const float verticalFov = 65f * MathF.PI / 180f;
                    float halfHeight = MathF.Tan(verticalFov / 2);
                    Constants.SphereScale = new Vector2(viewportRatio * halfHeight, halfHeight);
                    Constants.View = Matrix4x4.CreateFromYawPitchRoll(yaw, pitch, 0f);
                }
                else
                {
                    var texture = Texture.Description;
                    Constants.TextureWidth = texture.Width * (useCube ? 4 : 1);
                    Constants.TextureHeight = texture.Height * (useCube ? 3 : 1);
                    float textureRatio = (float)Constants.TextureWidth / Constants.TextureHeight;
                    bool widthLimited = textureRatio > viewportRatio;
                    Constants.Projection = widthLimited
                        ? Matrix4x4.CreateOrthographic(1.0f, 1.0f / viewportRatio, -1.0f, 1.0f)
                        : Matrix4x4.CreateOrthographic(viewportRatio, 1.0f, -1.0f, 1.0f);

                    float projectionPixels = widthLimited ? Width : Height;
                    float scale = ScaleFactor > 0f
                        ? Constants.TextureHeight / projectionPixels * ScaleFactor
                        : widthLimited ? 1.0f / textureRatio : 1.0f;
                    Constants.View = Matrix4x4.CreateTranslation(-CameraCenter.X, -CameraCenter.Y, 0f) * Matrix4x4.CreateScale(scale);
                }

                SharpDX.DataBox constantBox = this.ImmediateContext.MapSubresource(this.ConstantBuffer, 0, MapMode.WriteDiscard, MapFlags.None);
                System.Runtime.InteropServices.Marshal.StructureToPtr(this.Constants, constantBox.DataPointer, false);
                this.ImmediateContext.UnmapSubresource(this.ConstantBuffer, 0);
                this.ImmediateContext.VertexShader.SetConstantBuffer(0, this.ConstantBuffer);
                this.ImmediateContext.PixelShader.SetConstantBuffer(0, this.ConstantBuffer);
                this.ImmediateContext.Draw(4, 0);
            }

            base.Render();
        }

        internal void ResetLookDirection()
        {
            yaw = pitch = 0f;
            lookDrag = null;
        }

        public override bool MouseDown(MouseButtons button, int x, int y)
        {
            if (button != MouseButtons.Left || ViewMode != CubemapView.Sphere || Texture == null)
                return false;

            lookDrag = new Vector2(x, y);
            return true;
        }

        public override bool MouseMove(int x, int y)
        {
            if (lookDrag is not { } previous)
                return false;

            const float radiansPerPixel = 0.006f;
            var position = new Vector2(x, y);
            var delta = (position - previous) * radiansPerPixel;
            yaw = MathF.IEEERemainder(yaw - delta.X, 2f * MathF.PI);
            pitch = Math.Clamp(pitch - delta.Y, -MathF.PI / 2f, MathF.PI / 2f);
            lookDrag = position;
            ViewChanged?.Invoke();
            return true;
        }

        public override bool MouseUp(MouseButtons button, int x, int y) => button == MouseButtons.Left && LostMouseFocus();

        public override bool LostMouseFocus()
        {
            bool wasDragging = lookDrag.HasValue;
            lookDrag = null;
            return wasDragging;
        }

        public override void Update(float timestep)
        {
            // Nothing to do here
        }

        public override void DisposeSizeDependentResources()
        {
            this.BackbufferRTV?.Dispose();
            this.BackbufferRTV = null;
            base.DisposeSizeDependentResources();
        }

        public override void DisposeResources()
        {
            this.Texture = null;
            this.TextureVertexShader?.Dispose();
            this.TextureVertexShader = null;
            this.TexturePixelShader?.Dispose();
            this.TexturePixelShader = null;
            this.ConstantBuffer?.Dispose();
            this.ConstantBuffer = null;
            this.TextureSampler?.Dispose();
            this.TextureSampler = null;
            CubemapSampler?.Dispose();
            CubemapSampler = null;
            base.DisposeResources();
        }
    }
}
