using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System;
using System.Collections.Generic;

namespace InnoVault.Rigs2D.Runtime
{
    /// <summary>
    /// 画布合成落位：指定锚点位置（屏幕或世界坐标，由调用方决定）、缩放倍率、是否水平翻转以及绕锚点旋转角
    /// </summary>
    public readonly struct Rig2DPlacement
    {
        /// <summary>
        /// 锚点在目标空间的位置
        /// </summary>
        public readonly Vector2 Anchor;
        /// <summary>
        /// 骨架像素 → 目标像素的倍率
        /// </summary>
        public readonly float UnitScale;
        /// <summary>
        /// 水平翻转（面向左）
        /// </summary>
        public readonly bool Flip;
        /// <summary>
        /// 合成时绕锚点的转角（弧度，翻转之后再转）：整身刚体的转角放在合成时做的写法，骨架本身保持直立
        /// </summary>
        public readonly float Rotation;

        /// <summary>
        /// 建一个落位
        /// </summary>
        public Rig2DPlacement(Vector2 anchor, float unitScale, bool flip) {
            Anchor = anchor;
            UnitScale = unitScale;
            Flip = flip;
            Rotation = 0f;
        }

        /// <summary>
        /// 建一个带转角的落位
        /// </summary>
        public Rig2DPlacement(Vector2 anchor, float unitScale, bool flip, float rotation) {
            Anchor = anchor;
            UnitScale = unitScale;
            Flip = flip;
            Rotation = rotation;
        }
    }

    /// <summary>
    /// 画布的一个拍摄层带：只绘制层序落在 [<see cref="Min"/>, <see cref="Max"/>] 内的件与带；
    /// <see cref="Before"/> 在本带开始绘制前调用（批次未开），调用方可在此切换着色器并绘制自定义底层
    /// </summary>
    public sealed class Rig2DCanvasBand
    {
        /// <summary>
        /// 带名（调试用）
        /// </summary>
        public string Name { get; set; }
        /// <summary>
        /// 层序下界
        /// </summary>
        public float Min { get; set; } = float.NegativeInfinity;
        /// <summary>
        /// 层序上界
        /// </summary>
        public float Max { get; set; } = float.PositiveInfinity;
        /// <summary>
        /// 是否拍这一带
        /// </summary>
        public bool Enabled { get; set; } = true;
        /// <summary>
        /// 画这一带之前的回调：(画布, 批次, 画布矩阵, 本带)
        /// </summary>
        public Action<Rig2DCanvas, SpriteBatch, Matrix, Rig2DCanvasBand> Before { get; set; }
    }

    /// <summary>
    /// 骨架画布：将骨架按锚点定位渲染到固定尺寸的 RT（锚点落在 <see cref="RootPixel"/>），再由调用方按 <see cref="Rig2DPlacement"/> 合成。
    /// 骨架在自身空间内求解（锚点通常为脚下地面点），无论缩放或水平翻转均可复用同一套画布绘制，后处理着色器（如描边、剪影）由调用方在合成阶段控制。
    /// <br/>用法：姿态推进后调用 <see cref="Submit"/>，宿主在当帧绘制前统一调用 <see cref="CaptureAll"/>（游戏中已挂接 <c>Main.OnPreDraw</c>）；
    /// 世界侧使用 <see cref="Draw"/> 或按 <see cref="SourceRect"/> / <see cref="Origin"/> 自定义绘制。<see cref="SourceRect"/> 按实际外接框（含 <see cref="Margin"/>）裁剪，
    /// 仅合成有效内容区域。卸载世界时由宿主调用 <see cref="ReleaseAll"/> 释放全部 RT
    /// <br/>调试叠层：设置 <c>rig.DebugTransform = p =&gt; canvas.Map(p, 世界落位)</c> 后，<c>/vaultdebug</c> 可将骨线绘制在合成后的位置
    /// </summary>
    public sealed class Rig2DCanvas : IDisposable
    {
        private static readonly List<Rig2DCanvas> live = [];
        private bool pending;

        /// <summary>
        /// 建一张画布
        /// </summary>
        public Rig2DCanvas(Rig2DInstance rig, int width, int height, Vector2 rootPixel) {
            Rig = rig;
            Width = Math.Max(width, 1);
            Height = Math.Max(height, 1);
            RootPixel = rootPixel;
            AnchorPixel = rootPixel;
        }

        /// <summary>
        /// 被拍的骨架实例
        /// </summary>
        public Rig2DInstance Rig { get; set; }
        /// <summary>
        /// 画布宽
        /// </summary>
        public int Width { get; }
        /// <summary>
        /// 画布高
        /// </summary>
        public int Height { get; }
        /// <summary>
        /// 锚点在画布里的固定像素位
        /// </summary>
        public Vector2 RootPixel { get; }
        /// <summary>
        /// 内容框外扩（骨架单位，乘 Scale），为描边等外扩合成效果预留边距
        /// </summary>
        public float Margin { get; set; } = 4f;
        /// <summary>
        /// 跟随外接框拍摄：不再将锚点固定在 <see cref="RootPixel"/>，而是每次按件的实际外接框将内容居中放进画布
        /// （适用于整身翻滚或平躺等头部超出锚点下方边界的情况）。合成映射（<see cref="Map"/> / <see cref="Origin"/>）会自动按本次实际偏移计算，
        /// 调用方的落位方式不变
        /// </summary>
        public bool FollowBounds { get; set; }
        /// <summary>
        /// 本次拍摄的平移（骨架空间到画布像素）：固定锚点时为 <see cref="RootPixel"/> − 锚点；跟随外接框时使内容居中
        /// </summary>
        public Vector2 CaptureShift { get; private set; }
        /// <summary>
        /// 本次拍摄中锚点在画布内的像素坐标（固定锚点时即 <see cref="RootPixel"/>）
        /// </summary>
        public Vector2 AnchorPixel { get; private set; }
        /// <summary>
        /// 拍摄环境色（舞台光；缺省白 = 贴图本色）
        /// </summary>
        public Color Environment { get; set; } = Color.White;
        /// <summary>
        /// 拍摄采样器
        /// </summary>
        public SamplerState Sampler { get; set; } = SamplerState.LinearClamp;
        /// <summary>
        /// 拍摄层带（空 = 一次画完全部层）
        /// </summary>
        public List<Rig2DCanvasBand> Bands { get; } = [];
        /// <summary>
        /// 拍摄前回调（RT 已清空、批次未开），可用于绘制最底层背景
        /// </summary>
        public Action<Rig2DCanvas, SpriteBatch, Matrix> BeforeCapture { get; set; }
        /// <summary>
        /// 拍摄后回调（批次未开）
        /// </summary>
        public Action<Rig2DCanvas, SpriteBatch, Matrix> AfterCapture { get; set; }
        /// <summary>
        /// 画布 RT（首次拍摄时建）
        /// </summary>
        public RenderTarget2D Target { get; private set; }
        /// <summary>
        /// 最近一次拍摄是否成功
        /// </summary>
        public bool HasImage { get; private set; }
        /// <summary>
        /// 拍摄那一刻的锚点（骨架空间）：合成映射的基准
        /// </summary>
        public Vector2 AnchorAtCapture { get; private set; }
        /// <summary>
        /// 本次拍摄有内容的画布区域
        /// </summary>
        public Rectangle SourceRect { get; private set; }
        /// <summary>
        /// 本次拍摄件与带的外接框（骨架空间，未外扩）
        /// </summary>
        public Vector2 BoundsMin { get; private set; }
        /// <summary>
        /// 见 <see cref="BoundsMin"/>
        /// </summary>
        public Vector2 BoundsMax { get; private set; }
        /// <summary>
        /// 本次拍摄用的画布矩阵（骨架空间 → 画布像素）
        /// </summary>
        public Matrix CaptureMatrix { get; private set; } = Matrix.Identity;
        /// <summary>
        /// 当前登记（提交过、未释放）的画布数
        /// </summary>
        public static int LiveCount => live.Count;

        //==================== 生命周期 ====================

        /// <summary>
        /// 本帧要拍：姿态推进后调用。未登记的画布自动登记
        /// </summary>
        public void Submit() {
            if (Rig2DPlatform.IsServer) {
                return;
            }
            pending = true;
            if (!live.Contains(this)) {
                live.Add(this);
            }
        }

        /// <summary>
        /// 宿主在当帧任何绘制之前调用：把提交过的画布逐张拍好（拍失败的记日志、本帧无图）
        /// </summary>
        public static void CaptureAll(GraphicsDevice gd, SpriteBatch sb) {
            if (gd == null || sb == null) {
                return;
            }
            for (int i = live.Count - 1; i >= 0; i--) {
                Rig2DCanvas c = live[i];
                if (!c.pending) {
                    continue;
                }
                c.pending = false;
                try {
                    c.Capture(gd, sb);
                } catch (Exception e) {
                    c.HasImage = false;
                    Rig2DPlatform.LogError($"[Rig2DCanvas:{c.Rig?.Name}]", $"capture failed: {e.Message}");
                }
            }
        }

        /// <summary>
        /// 释放 RT 并退出登记
        /// </summary>
        public void Release() {
            live.Remove(this);
            RenderTarget2D t = Target;
            Target = null;
            HasImage = false;
            pending = false;
            if (t != null && !t.IsDisposed) {
                Rig2DPlatform.QueueMainThread(t.Dispose);
            }
        }

        /// <summary>
        /// 释放全部登记的画布（卸世界 / 卸载）
        /// </summary>
        public static void ReleaseAll() {
            for (int i = live.Count - 1; i >= 0; i--) {
                live[i].Release();
            }
            live.Clear();
        }

        /// <inheritdoc/>
        public void Dispose() => Release();

        //==================== 拍摄 ====================

        /// <summary>
        /// 立刻拍进自己的 RT（首次调用时按画布尺寸建）
        /// </summary>
        public bool Capture(GraphicsDevice gd, SpriteBatch sb) {
            if (gd == null) {
                return false;
            }
            if (Target == null || Target.IsDisposed) {
                Target = new RenderTarget2D(gd, Width, Height, false, SurfaceFormat.Color, DepthFormat.None, 0, RenderTargetUsage.PreserveContents);
            }
            return Capture(gd, sb, Target);
        }

        /// <summary>
        /// 立刻渲染到指定的 RT；调用前后 SpriteBatch 均须未开批，渲染目标会在结束后还原
        /// </summary>
        public bool Capture(GraphicsDevice gd, SpriteBatch sb, RenderTarget2D into) {
            Rig2DInstance r = Rig;
            if (r?.Definition == null || gd == null || sb == null || into == null) {
                HasImage = false;
                return false;
            }
            RenderTargetBinding[] prev = gd.GetRenderTargets();
            gd.SetRenderTarget(into);
            gd.Clear(Color.Transparent);

            Vector2 anchor = r.Anchor;
            Vector2 shift = RootPixel - anchor;
            bool measured = false;
            Vector2 min = anchor, max = anchor;
            if (FollowBounds) {
                measured = Rig2DRenderer.MeasureBounds(r, out min, out max);
                if (measured) {
                    shift = new Vector2(MathF.Round(Width * 0.5f - (min.X + max.X) * 0.5f), MathF.Round(Height * 0.5f - (min.Y + max.Y) * 0.5f));
                }
            }
            CaptureShift = shift;
            AnchorPixel = measured ? anchor + shift : RootPixel;
            Matrix m = Matrix.CreateTranslation(shift.X, shift.Y, 0f);
            CaptureMatrix = m;
            Rig2DDrawContext ctx = Rig2DDrawContext.Stage(m, Environment);
            BeforeCapture?.Invoke(this, sb, m);
            if (Bands.Count == 0) {
                sb.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, Sampler, DepthStencilState.None, RasterizerState.CullNone, null, m);
                Rig2DRenderer.DrawAll(sb, r, in ctx);
                sb.End();
            }
            else {
                for (int i = 0; i < Bands.Count; i++) {
                    Rig2DCanvasBand band = Bands[i];
                    if (!band.Enabled) {
                        continue;
                    }
                    band.Before?.Invoke(this, sb, m, band);
                    sb.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, Sampler, DepthStencilState.None, RasterizerState.CullNone, null, m);
                    Rig2DRenderer.DrawAll(sb, r, ctx.Layers(band.Min, band.Max));
                    sb.End();
                }
            }
            AfterCapture?.Invoke(this, sb, m);

            if (prev == null || prev.Length == 0) {
                gd.SetRenderTarget(null);
            }
            else {
                gd.SetRenderTargets(prev);
            }

            AnchorAtCapture = anchor;
            if (!measured && !Rig2DRenderer.MeasureBounds(r, out min, out max)) {
                min = max = anchor;
            }
            BoundsMin = min;
            BoundsMax = max;
            float margin = Margin * Math.Max(r.Scale, 0.001f);
            int x0 = Math.Clamp((int)MathF.Floor(min.X + shift.X - margin), 0, Width - 1);
            int y0 = Math.Clamp((int)MathF.Floor(min.Y + shift.Y - margin), 0, Height - 1);
            int x1 = Math.Clamp((int)MathF.Ceiling(max.X + shift.X + margin), x0 + 1, Width);
            int y1 = Math.Clamp((int)MathF.Ceiling(max.Y + shift.Y + margin), y0 + 1, Height);
            SourceRect = new Rectangle(x0, y0, x1 - x0, y1 - y0);
            HasImage = true;
            return true;
        }

        /// <summary>
        /// 内容是否被画布边缘裁切（外接框越出画布边界，通常说明画布尺寸偏小或锚点偏移超出范围）
        /// </summary>
        public bool Clipped {
            get {
                Vector2 shift = CaptureShift;
                return BoundsMin.X + shift.X < 0f || BoundsMin.Y + shift.Y < 0f
                    || BoundsMax.X + shift.X > Width || BoundsMax.Y + shift.Y > Height;
            }
        }

        //==================== 合成映射 ====================

        /// <summary>
        /// 骨架空间点 → 目标空间（按拍摄时的锚点）
        /// </summary>
        public Vector2 Map(Vector2 rigPoint, in Rig2DPlacement place) {
            Vector2 rel = (rigPoint - AnchorAtCapture) * place.UnitScale;
            if (place.Flip) {
                rel.X = -rel.X;
            }
            if (place.Rotation != 0f) {
                rel = RotateVector(rel, place.Rotation);
            }
            return place.Anchor + rel;
        }

        /// <summary>
        /// 目标空间点到骨架空间的逆变换（<see cref="Map"/> 的逆），可用于将世界受击点换算到画布骨架空间后传入 <see cref="Rig2DInstance.Reactions"/>
        /// </summary>
        public Vector2 Unmap(Vector2 point, in Rig2DPlacement place) => AnchorAtCapture + UnmapVector(point - place.Anchor, place);

        /// <summary>
        /// 目标空间向量（速度、冲量）→ 骨架空间
        /// </summary>
        public static Vector2 UnmapVector(Vector2 vector, in Rig2DPlacement place) {
            Vector2 rel = place.Rotation != 0f ? RotateVector(vector, -place.Rotation) : vector;
            if (place.Flip) {
                rel.X = -rel.X;
            }
            return rel / MathF.Max(place.UnitScale, 0.0001f);
        }

        /// <summary>
        /// 骨架空间方向（弧度）→ 目标空间方向
        /// </summary>
        public static float MapAngle(float rigAngle, in Rig2DPlacement place) => (place.Flip ? MathHelper.Pi - rigAngle : rigAngle) + place.Rotation;

        private static Vector2 RotateVector(Vector2 v, float angle) {
            float c = MathF.Cos(angle), s = MathF.Sin(angle);
            return new Vector2(c * v.X - s * v.Y, s * v.X + c * v.Y);
        }

        /// <summary>
        /// 合成时 <see cref="SourceRect"/> 的原点（锚点在源矩形里的位置，翻转时取镜像）
        /// </summary>
        public Vector2 Origin(bool flip) {
            Rectangle src = SourceRect;
            Vector2 local = AnchorPixel - new Vector2(src.X, src.Y);
            if (flip) {
                local.X = src.Width - local.X;
            }
            return local;
        }

        /// <summary>
        /// 按落位把画布画出来（调用方须处于已开的批次内；着色器由批次决定）
        /// </summary>
        public void Draw(SpriteBatch sb, in Rig2DPlacement place, Color color) {
            if (!HasImage || Target == null || Target.IsDisposed) {
                return;
            }
            sb.Draw(Target, place.Anchor, SourceRect, color, place.Rotation, Origin(place.Flip), place.UnitScale,
                place.Flip ? SpriteEffects.FlipHorizontally : SpriteEffects.None, 0f);
        }
    }
}
