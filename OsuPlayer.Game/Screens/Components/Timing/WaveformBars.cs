using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Colour;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Rendering.Vertices;
using osu.Framework.Graphics.Shaders;
using osu.Framework.Graphics.Textures;
using OsuPlayer.Game.Music.BeatSync;
using osuTK;
using osuTK.Graphics;

namespace OsuPlayer.Game.Screens.Components.Timing
{
    /// <summary>
    /// 把 <see cref="WaveformPeaks"/> 的一段窗口（<see cref="StartMs"/> + <see cref="DurationMs"/>）
    /// 拉伸绘制成居中的波形条，等价于 osu! 编辑器 timeline / WaveformComparisonDisplay 里的
    /// <c>WaveformGraph</c> 缩放定位，但不需要 1ms 精度的原始点与后台重采样：
    /// 逐像素列取窗口内的峰值，一次算好缓存在 <see cref="columns"/> 里，绘制只做四边形批次。
    /// </summary>
    public partial class WaveformBars : Drawable
    {
        private IShader shader = null!;
        private Texture texture = null!;

        private WaveformPeaks? peaks;

        public WaveformPeaks? Peaks
        {
            get => peaks;
            set
            {
                if (peaks == value)
                    return;

                peaks = value;
                invalidateColumns();
            }
        }

        private double startMs;

        /// <summary>窗口起点（毫秒）。</summary>
        public double StartMs
        {
            get => startMs;
            set
            {
                if (startMs == value)
                    return;

                startMs = value;
                invalidateColumns();
            }
        }

        private double durationMs = 1;

        /// <summary>窗口长度（毫秒）。</summary>
        public double DurationMs
        {
            get => durationMs;
            set
            {
                if (durationMs == value)
                    return;

                durationMs = value;
                invalidateColumns();
            }
        }

        private Color4 barColour = Color4.White;

        public Color4 BarColour
        {
            get => barColour;
            set
            {
                if (barColour == value)
                    return;

                barColour = value;
                Invalidate(Invalidation.DrawNode);
            }
        }

        private float[]? columns;
        private bool columnsDirty = true;
        private long version;
        private Vector2 generatedSize;

        [BackgroundDependencyLoader]
        private void load(ShaderManager shaders, IRenderer renderer)
        {
            shader = shaders.Load(VertexShaderDescriptor.TEXTURE_2, FragmentShaderDescriptor.TEXTURE);
            texture = renderer.WhitePixel;
        }

        private void invalidateColumns()
        {
            columnsDirty = true;
            Invalidate(Invalidation.DrawNode);
        }

        protected override void Update()
        {
            base.Update();

            if (DrawWidth <= 0 || DrawHeight <= 0)
                return;

            if (!columnsDirty && generatedSize == DrawSize)
                return;

            columnsDirty = false;
            generatedSize = DrawSize;

            int count = Math.Clamp((int)Math.Ceiling(DrawWidth), 1, 4096);

            if (peaks is null)
            {
                columns = null;
                version++;
                Invalidate(Invalidation.DrawNode);
                return;
            }

            var generated = new float[count];
            double msPerColumn = durationMs / count;

            for (int i = 0; i < count; i++)
                generated[i] = peaks.PeakBetween(startMs + i * msPerColumn, startMs + (i + 1) * msPerColumn);

            columns = generated;
            version++;

            // 列数据换了一批，DrawNode 必须重新取一次（否则要等下一次别的原因触发重绘）。
            Invalidate(Invalidation.DrawNode);
        }

        protected override DrawNode CreateDrawNode() => new WaveformBarsDrawNode(this);

        private class WaveformBarsDrawNode : DrawNode
        {
            private IShader shader = null!;
            private Texture? texture;

            private float[]? columns;
            private Vector2 drawSize;
            private long version;
            private Color4 barColour;
            private ColourInfo drawColour;

            protected new WaveformBars Source => (WaveformBars)base.Source;

            public WaveformBarsDrawNode(WaveformBars source)
                : base(source)
            {
            }

            public override void ApplyState()
            {
                base.ApplyState();

                shader = Source.shader;
                texture = Source.texture;
                drawSize = Source.DrawSize;
                drawColour = DrawColourInfo.Colour;
                barColour = Source.barColour;

                if (version != Source.version)
                {
                    columns = Source.columns;
                    version = Source.version;
                }
            }

            private IVertexBatch<TexturedVertex2D>? vertexBatch;

            protected override void Draw(IRenderer renderer)
            {
                base.Draw(renderer);

                if (texture?.Available != true || columns is not { Length: > 0 })
                    return;

                vertexBatch ??= renderer.CreateQuadBatch<TexturedVertex2D>(1000, 10);

                shader.Bind();
                texture.Bind();

                Vector2 localInflationAmount = new Vector2(0, 1) * DrawInfo.MatrixInverse.ExtractScale().Xy;

                float separation = drawSize.X / columns.Length;
                float middle = drawSize.Y / 2;

                ColourInfo colour = drawColour;
                colour.ApplyChild(barColour);

                for (int i = 0; i < columns.Length; i++)
                {
                    float amplitude = columns[i];

                    if (amplitude <= 0.002f)
                        continue;

                    float half = Math.Min(1f, amplitude) * drawSize.Y / 2;
                    float leftX = i * separation;
                    float rightX = (i + 1) * separation;

                    Quad quad = new Quad(
                        new Vector2(leftX, middle - half),
                        new Vector2(rightX, middle - half),
                        new Vector2(leftX, middle + half),
                        new Vector2(rightX, middle + half));

                    quad *= DrawInfo.Matrix;

                    if (quad.Size.X != 0 && quad.Size.Y != 0)
                        renderer.DrawQuad(texture, quad, colour, null, vertexBatch.AddAction, Vector2.Divide(localInflationAmount, quad.Size));
                }

                shader.Unbind();
            }

            protected override void Dispose(bool isDisposing)
            {
                base.Dispose(isDisposing);

                vertexBatch?.Dispose();
            }
        }
    }
}
