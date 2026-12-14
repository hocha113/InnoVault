using InnoVault.Models3D.Animation;
using InnoVault.Models3D.Skinning;
using InnoVault.RenderHandles;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System;
using System.Collections.Generic;
using Terraria;

namespace InnoVault.Models3D.Runtime
{
    /// <summary>
    /// 3D 模型渲染器
    /// <br/>该API的使用介绍:<see href="https://innovault.wiki/cn/advanced/models3d/"/>
    /// <br/>挂载在 <see cref="RenderHandle"/> 的多个分层钩子上，按 <see cref="Model3DLayer"/> 绘制 3D 模型
    /// <br/>对外暴露三层 API：
    /// <list type="bullet">
    /// <item>便捷 API：<see cref="Submit"/> / <see cref="RegisterPersistent"/>
    /// / <see cref="Draw(Vault3DModel, Vector2, Vector3, Vector3, Model3DLayer, Color?)"/>，覆盖大多数常见场景</item>
    /// <item>扩展 API：实例 / 材质上的 <c>Effect</c> / <c>EffectProvider</c> / <c>ConfigureEffect</c> / <c>RenderStateOverride</c>
    /// / <c>Pre/Post DrawInstance/Group</c> 字段，配合 <see cref="ResolveLighting"/> / <see cref="PreDrawInstance"/>
    /// / <see cref="PostDrawInstance"/> / <see cref="PreDrawGroup"/> / <see cref="PostDrawGroup"/> 全局静态事件，
    /// 以及 <see cref="OnLayerRendered"/> / <see cref="CompositeOverride"/> RT 后处理钩子</item>
    /// <item>原子 API：<see cref="DrawInstance"/> / <see cref="DrawMeshGroup"/> / <see cref="DrawMeshPrimitives"/>
    /// / <see cref="BuildWorldMatrix"/> / <see cref="BuildScreenViewMatrix"/> / <see cref="BuildScreenProjection"/>
    /// / <see cref="ApplyLighting"/> / <see cref="DefaultEffect"/>。也可使用 <see cref="DrawInScene"/>
    /// 在自定义 RenderHandle 或独立相机中复用模型动画与材质管线</item>
    /// </list>
    /// <br/>Effect 解析优先级链：显式 effectOverride &gt; <see cref="Model3DInstance.Effect"/>
    /// &gt; <see cref="Model3DInstance.EffectProvider"/>.Resolve &gt; <see cref="Model3DMaterial.Effect"/>
    /// &gt; <see cref="Model3DMaterial.EffectProvider"/>.Resolve &gt; 默认 <see cref="BasicEffect"/>
    /// <br/>RenderState 解析顺序：<see cref="Model3DInstance.RenderStateOverride"/>
    /// &gt; <see cref="Model3DMaterial.RenderStateOverride"/> &gt; 分组默认（不透明 Opaque，透明 BasicEffect 使用 AlphaBlend）
    /// <br/>注意：当使用非 <see cref="BasicEffect"/> 的自定义 Effect 时，渲染器不会自动写入光照 / Tint / Texture 等参数，
    /// 调用方需自行在 <see cref="IModel3DEffectProvider.Configure"/> 或 <c>ConfigureEffect</c> 委托中处理，
    /// 避免框架对自定义 shader 参数名做出错误假设
    /// <br/>World / View / Projection 矩阵会被自动写入（仅当 Effect 实现 <see cref="IEffectMatrices"/>），减少样板代码
    /// </summary>
    public sealed class Model3DRenderer : RenderHandle
    {
        /// <inheritdoc/>
        public override float Weight => 5f; //在 PRT 之后，避免覆盖粒子的画布状态

        /// <inheritdoc/>
        public override PlayerDrawPass PlayerDrawPasses => PlayerDrawPass.AfterProjectiles;

        /// <summary>
        /// 当前活跃的渲染器单例（由 <see cref="VaultRegister"/> 设置）
        /// </summary>
        public static Model3DRenderer Instance { get; private set; }

        /// <summary>
        /// 全局默认光照配置，所有未指定 <see cref="Model3DInstance.LightingOverride"/> 的实例都会使用它
        /// <br/>默认值与 <see cref="BasicEffect.EnableDefaultLighting"/> 一致
        /// <br/>开发者可以在 mod 加载阶段或运行时整体替换/修改，实现昼夜变化等全局效果
        /// </summary>
        public static Model3DLightingConfig GlobalLighting { get; set; } = Model3DLightingConfig.CreateDefault();

        /// <summary>
        /// 每实例光照解析事件，在每个可见实例绘制前触发
        /// <br/>订阅者拿到的 config 是 <see cref="GlobalLighting"/> 或 <see cref="Model3DInstance.LightingOverride"/> 的拷贝，
        /// 可以安全修改；未来扩展点光、阴影等新能力时会在此处加更多解析事件
        /// <br/>典型用法：让 Boss 的主光朝向玩家光标、按物块光照调整环境光等
        /// </summary>
        public static event Model3DLightingResolver ResolveLighting;

        /// <summary>
        /// 全局静态事件：每个实例绘制开始前触发；调用顺序在 <see cref="Model3DInstance.PreDrawInstance"/> 之后
        /// <br/>在当前层的实例收集阶段触发，可能早于其他实例的 PostDrawInstance；设备状态请在分组回调中设置
        /// </summary>
        public static event Model3DDrawCallback PreDrawInstance;

        /// <summary>
        /// 全局静态事件：每个实例的所有 group 绘制完成后触发；调用顺序在 <see cref="Model3DInstance.PostDrawInstance"/> 之前
        /// </summary>
        public static event Model3DDrawCallback PostDrawInstance;

        /// <summary>
        /// 全局静态事件：每个 mesh group 绘制前触发，链路位于实例 / 材质回调之后
        /// </summary>
        public static event Model3DDrawCallback PreDrawGroup;

        /// <summary>
        /// 全局静态事件：每个 mesh group 绘制后触发
        /// </summary>
        public static event Model3DDrawCallback PostDrawGroup;

        /// <summary>
        /// 一层 3D 模型绘制结果已经写入 RT（但尚未合成回屏幕）时触发
        /// <br/>订阅者可在此读取该 RT 的渲染结果，做模型描边、外发光、扭曲遮罩等后处理
        /// <br/>注意：触发时 GraphicsDevice 已经从 RT 切回上一级，但 SpriteBatch 处于非 Active 状态
        /// </summary>
        public static event Action<Model3DLayer, RenderTarget2D> OnLayerRendered;

        /// <summary>
        /// 自定义合成回调；返回 <see langword="true"/> 表示已自行完成 RT 合成，渲染器跳过默认合成路径
        /// <br/>典型用法：用自定义 shader 把 3D 层叠加回画面（色调映射、扭曲、辉光等）
        /// </summary>
        /// <param name="layer">当前正在合成的层</param>
        /// <param name="rt">本层 3D 渲染结果（PreMultiplied alpha 风格）</param>
        /// <param name="spriteBatch">主 <see cref="SpriteBatch"/>，调用时处于非 Active 状态；如自行 Begin 必须 End</param>
        /// <returns>是否已自行完成合成；返回 false 则继续走默认合成（AlphaBlend + sprite quad）</returns>
        public delegate bool Model3DCompositeOverride(Model3DLayer layer, RenderTarget2D rt, SpriteBatch spriteBatch);

        /// <summary>
        /// 整体替换默认合成行为的覆盖函数；为 <see langword="null"/> 时走默认合成
        /// </summary>
        public static Model3DCompositeOverride CompositeOverride;

        /// <summary>
        /// 当前正在被渲染器使用的层级 RT；仅在管线运行中（<see cref="OnLayerRendered"/> / <see cref="CompositeOverride"/> 期间）非空
        /// <br/>外部不应缓存此 RT，因为分辨率变化时它会被释放重建
        /// </summary>
        public static RenderTarget2D CurrentLayerRT { get; private set; }

        /// <summary>
        /// 渲染器持有的默认 <see cref="BasicEffect"/>；首次访问时会按需在主线程构造
        /// <br/>外部 RenderHandle 在原子 API 路径上需要复用 BasicEffect 时可直接取此实例，避免重复创建
        /// </summary>
        public static BasicEffect DefaultEffect {
            get {
                Model3DRenderer self = Instance;
                if (self == null) {
                    return null;
                }
                GraphicsDevice gd = Main.instance?.GraphicsDevice;
                if (gd == null) {
                    return self._effect;
                }
                self.EnsureEffect(gd);
                return self._effect;
            }
        }

        //按层处理临时队列。常驻实例只注册一次，收集时按最新 Layer 筛选。
        private readonly List<Model3DInstance>[] _transientByLayer;
        private readonly List<Model3DInstance> _persistent = new();
        private readonly HashSet<Model3DInstance> _drawnPersistent = new();
        private readonly object _persistentLock = new object();

        private BasicEffect _effect;
        private bool _effectInitFailed;
        private static BlendState _straightAlpha;

        //颜色按源 Alpha 预乘，Alpha 通道本身不能再乘一次源 Alpha。
        private static BlendState StraightAlpha => _straightAlpha ??= new BlendState {
            ColorSourceBlend = Blend.SourceAlpha,
            ColorDestinationBlend = Blend.InverseSourceAlpha,
            AlphaSourceBlend = Blend.One,
            AlphaDestinationBlend = Blend.InverseSourceAlpha,
        };

        //Models3D 自己的渲染目标，必须带 Depth24 才能真正使用深度测试
        private RenderTarget2D _model3DRT;
        private bool _rtInitFailed;

        private readonly List<Model3DInstance> _queue = new();
        private readonly List<PreparedInstance> _opaqueScratch = new(32);
        private readonly List<PreparedInstance> _transparentScratch = new(8);
        private static readonly Stack<PreparedInstance> _pool = new();

        //混合材质实例跨两个 pass 共用同一个上下文，确保只推进一次动画、调用一次实例级回调。
        private sealed class PreparedInstance
        {
            public readonly Model3DLightingConfig Lighting = new();
            public readonly List<(Model3DMeshGroup Group, Model3DMaterial Material, bool Transparent)> Groups = new();
            public Model3DDrawContext Context;
            public int Order;
            public bool HasOpaque;
            public bool HasTransparent;
            public bool Failed;

            public static PreparedInstance Rent() => _pool.TryPop(out var item) ? item : new PreparedInstance();

            public void Release() {
                Context = default;
                Groups.Clear();
                HasOpaque = HasTransparent = Failed = false;
                _pool.Push(this);
            }
        }

        //保存绘制前的 GraphicsDevice 状态，绘制后恢复
        private struct SavedState
        {
            public BlendState Blend;
            public DepthStencilState Depth;
            public RasterizerState Rasterizer;
            public SamplerState Sampler0;
            public Viewport Viewport;
            public Rectangle Scissor;
        }

        /// <summary>
        /// 构造渲染器，初始化各层的桶
        /// </summary>
        public Model3DRenderer() {
            int layerCount = Enum.GetValues(typeof(Model3DLayer)).Length;
            _transientByLayer = new List<Model3DInstance>[layerCount];
            for (int i = 0; i < layerCount; i++) {
                _transientByLayer[i] = new List<Model3DInstance>();
            }
        }

        /// <inheritdoc/>
        protected override void VaultRegister() {
            base.VaultRegister();
            Instance = this;
        }

        /// <inheritdoc/>
        public override void OnResolutionChanged(Vector2 screenSize) {
            //屏幕尺寸变化时丢弃旧 RT，下一帧 EnsureRenderTarget 会重建
            DisposeRenderTarget();
            _rtInitFailed = false;
        }

        /// <summary>
        /// 提交一个 3D 实例到当前帧绘制队列，按提交时的层渲染。需在目标层之前提交，帧末丢弃未处理项
        /// </summary>
        /// <param name="instance">要绘制的实例</param>
        public static void Submit(Model3DInstance instance) {
            if (instance == null || instance.Model == null || !instance.Visible) {
                return;
            }
            Model3DRenderer self = Instance;
            if (self == null) {
                return;
            }
            int layerIdx = (int)instance.Layer;
            if ((uint)layerIdx >= (uint)self._transientByLayer.Length) {
                layerIdx = (int)Model3DLayer.AfterTiles;
            }
            self._transientByLayer[layerIdx].Add(instance);
        }

        /// <summary>
        /// 便捷绘制：构造一次性实例并提交
        /// </summary>
        public static void Draw(Vault3DModel model, Vector2 position, Vector3 rotation, Vector3 scale
            , Model3DLayer layer = Model3DLayer.AfterTiles, Color? tint = null) {
            if (model == null) {
                return;
            }
            Submit(new Model3DInstance(model) {
                Position = position,
                Rotation = rotation,
                Scale = scale,
                Layer = layer,
                Tint = tint ?? Color.White,
            });
        }

        /// <summary>
        /// 注册常驻实例，直到调用 <see cref="UnregisterPersistent"/>。更改 Layer 不需重新注册，每帧最多绘制一次
        /// </summary>
        public static bool RegisterPersistent(Model3DInstance instance) {
            if (instance == null || instance.Model == null) {
                return false;
            }
            Model3DRenderer self = Instance;
            if (self == null) {
                return false;
            }
            int layerIdx = (int)instance.Layer;
            if ((uint)layerIdx >= (uint)self._transientByLayer.Length) {
                return false;
            }
            lock (self._persistentLock) {
                if (self._persistent.Contains(instance)) {
                    return false;
                }
                self._persistent.Add(instance);
            }
            return true;
        }

        /// <summary>
        /// 注销常驻实例
        /// </summary>
        public static bool UnregisterPersistent(Model3DInstance instance) {
            if (instance == null) {
                return false;
            }
            Model3DRenderer self = Instance;
            if (self == null) {
                return false;
            }
            lock (self._persistentLock) {
                return self._persistent.Remove(instance);
            }
        }

        /// <summary>
        /// 清空所有常驻实例
        /// </summary>
        public static void ClearPersistent() {
            Model3DRenderer self = Instance;
            if (self == null) {
                return;
            }
            lock (self._persistentLock) {
                self._persistent.Clear();
            }
        }

        //========================================================================
        //各层钩子
        //========================================================================

        /// <inheritdoc/>
        public override void DrawBeforeTiles(SpriteBatch spriteBatch, GraphicsDevice graphicsDevice, RenderTarget2D screenSwap) {
            DrawInsideBatch(spriteBatch, graphicsDevice, Model3DLayer.BeforeTiles);
        }

        /// <inheritdoc/>
        public override void DrawAfterTiles(SpriteBatch spriteBatch, GraphicsDevice graphicsDevice, RenderTarget2D screenSwap) {
            //进入/退出都要求 SpriteBatch 非 Active；可以直接画 3D
            DrawLayerInternal(graphicsDevice, Model3DLayer.AfterTiles);
        }

        /// <inheritdoc/>
        public override void DrawBeforePlayers(SpriteBatch spriteBatch, GraphicsDevice graphicsDevice, RenderTarget2D screenSwap) {
            DrawLayerInternal(graphicsDevice, Model3DLayer.BeforePlayers);
        }

        /// <inheritdoc/>
        public override void DrawAfterPlayers(SpriteBatch spriteBatch, GraphicsDevice graphicsDevice, RenderTarget2D screenSwap) {
            DrawLayerInternal(graphicsDevice, Model3DLayer.AfterPlayers);
        }

        /// <inheritdoc/>
        public override void DrawBeforeInfernoRings(SpriteBatch spriteBatch, GraphicsDevice graphicsDevice, RenderTarget2D screenSwap) {
            DrawInsideBatch(spriteBatch, graphicsDevice, Model3DLayer.BeforeInfernoRings);
        }

        private void DrawInsideBatch(SpriteBatch spriteBatch, GraphicsDevice graphicsDevice, Model3DLayer layer) {
            if (IsLayerEmpty(layer)) {
                return;
            }
            var state = spriteBatch.Capture();
            spriteBatch.End();
            try {
                DrawLayerInternal(graphicsDevice, layer);
            } finally {
                if (state.IsValid) {
                    spriteBatch.Restart(in state);
                }
                else {
                    spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, Main.DefaultSamplerState
                        , DepthStencilState.None, Main.Rasterizer, null, BuildScreenViewMatrix());
                }
            }
        }

        /// <inheritdoc/>
        public override void OnWorldUnload() => FinishFrame();

        //EndEntityDraw 早于 BeforeInfernoRings，只有 Main.OnPostDraw 才能安全清空未处理的提交。
        internal void FinishFrame() {
            for (int i = 0; i < _transientByLayer.Length; i++) {
                _transientByLayer[i].Clear();
            }
            lock (_persistentLock) {
                _drawnPersistent.Clear();
            }
        }

        //========================================================================
        //内部
        //========================================================================

        private bool IsLayerEmpty(Model3DLayer layer) {
            int idx = (int)layer;
            if (_transientByLayer[idx].Count > 0) {
                return false;
            }
            lock (_persistentLock) {
                foreach (var instance in _persistent) {
                    if (instance.Layer == layer && instance.Visible && !_drawnPersistent.Contains(instance)) {
                        return false;
                    }
                }
                return true;
            }
        }

        private void DrawLayerInternal(GraphicsDevice graphicsDevice, Model3DLayer layer) {
            if (Main.gameMenu) {
                return;
            }
            lock (_persistentLock) {
                foreach (var instance in _persistent) {
                    if (instance.Layer == layer && instance.Visible && _drawnPersistent.Add(instance)) {
                        _queue.Add(instance);
                    }
                }
            }
            var pending = _transientByLayer[(int)layer];
            _queue.AddRange(pending);
            pending.Clear();
            if (_queue.Count == 0) {
                return;
            }
            try {
                Matrix view = BuildScreenViewMatrix();
                for (int i = 0; i < _queue.Count; i++) {
                    var instance = _queue[i];
                    try {
                        if (!Prepare(instance) || (instance.CullOffscreen && instance.PreDrawInstance == null
                            && PreDrawInstance == null && !IsOnScreen(instance, view))) {
                            _queue[i] = null;
                        }
                    } catch (Exception ex) {
                        _queue[i] = null;
                        LogDrawError(layer, instance, ex);
                    }
                }
                _queue.RemoveAll(static instance => instance == null);
                if (_queue.Count > 0 && EnsureRenderTarget(graphicsDevice)) {
                    RenderLayer(graphicsDevice, layer, view);
                }
            } finally {
                _queue.Clear();
                foreach (var item in _transparentScratch) {
                    if (!item.HasOpaque) item.Release();
                }
                foreach (var item in _opaqueScratch) {
                    item.Release();
                }
                _opaqueScratch.Clear();
                _transparentScratch.Clear();
            }
        }

        private void RenderLayer(GraphicsDevice graphicsDevice, Model3DLayer layer, Matrix view) {
            SavedState saved = SaveState(graphicsDevice);

            //Main.screenTarget 这类 DiscardContents 用法的 RT 在解绑后重新绑定时内容会被丢弃
            //（D3D11 后端上表现为整帧已绘制内容变黑，只剩本层 3D 与其后阶段的内容）；
            //RenderTargetScope 负责切走前备份到 ScreenSwap、切回后铺回，这里只管把自己的 RT 用完归还
            RenderTargetScope scope;
            try {
                scope = RenderHandleLoader.PushRenderTarget(graphicsDevice, _model3DRT);
            } catch (Exception ex) {
                VaultMod.LoggerError($"[Model3DRenderer:{layer}]"
                    , $"Failed to bind 3D render target on layer {layer}: {ex.Message}");
                RestoreState(graphicsDevice, saved);
                return;
            }

            try {
                //关键：必须同时清颜色和深度。颜色清成透明，合成时不影响下层；深度清为最远值 1
                graphicsDevice.Clear(ClearOptions.Target | ClearOptions.DepthBuffer, Color.Transparent, 1f, 0);

                CollectPasses(graphicsDevice, layer, view, BuildScreenProjection());
                DrawPass(_opaqueScratch, false);
                DrawPass(_transparentScratch, true);
            } catch (Exception ex) {
                VaultMod.LoggerError($"[Model3DRenderer:{layer}]"
                    , $"Failed to draw 3D models on layer {layer}: {ex.Message}");
            } finally {
                //还原原绑定并铺回备份，保证即使 3D 绘制抛出异常屏幕内容也不丢失
                try {
                    scope.Dispose();
                } finally {
                    RestoreState(graphicsDevice, saved);
                }
            }

            CurrentLayerRT = _model3DRT;
            try {
                CompositeLayer(layer);
            } finally {
                CurrentLayerRT = null;
                RestoreState(graphicsDevice, saved);
            }
        }

        private void CompositeLayer(Model3DLayer layer) {
            SpriteBatch sb = Main.spriteBatch;
            try {
                OnLayerRendered?.Invoke(layer, _model3DRT);
            } catch (Exception ex) {
                VaultMod.LoggerError($"[Model3DRenderer:OnLayerRendered]"
                    , $"OnLayerRendered subscriber threw on layer {layer}: {ex.Message}");
            } finally {
                if (sb.IsBegun()) sb.End();
            }

            //---- 合成阶段：先尝试 CompositeOverride 整体替换，否则走默认 AlphaBlend quad ----
            try {
                bool consumed = false;
                Model3DCompositeOverride overrideFn = CompositeOverride;
                if (overrideFn != null) {
                    try {
                        consumed = overrideFn(layer, _model3DRT, sb);
                    } catch (Exception ex) {
                        VaultMod.LoggerError($"[Model3DRenderer:CompositeOverride]"
                            , $"CompositeOverride threw on layer {layer}: {ex.Message}");
                        consumed = false;
                    } finally {
                        if (sb.IsBegun()) sb.End();
                    }
                }
                if (!consumed) {
                    sb.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp
                        , DepthStencilState.None, RasterizerState.CullCounterClockwise);
                    sb.Draw(_model3DRT, Vector2.Zero, Color.White);
                    sb.End();
                }
            } catch (Exception ex) {
                VaultMod.LoggerError($"[Model3DRenderer:Composite]"
                    , $"Failed to composite 3D render target on layer {layer}: {ex.Message}");
            }
        }

        private static bool Prepare(Model3DInstance instance) {
            if (instance == null || !instance.Visible || instance.Model?.IsValid != true) {
                return false;
            }
            instance.PrepareDraw?.Invoke(instance);
            if (!instance.Visible || instance.Model?.IsValid != true) {
                return false;
            }
            AnimationPlayer player = instance.Animation;
            if (player?.Model == instance.Model && instance.Model.IsSkinned) {
                if (player.UpdateMode == AnimationUpdateMode.Automatic) {
                    player.Update(ResolveDeltaSeconds(player));
                }
                //Completed 回调可能已换播放头；新播放头本帧仅采样。
                if (instance.Animation is { } active && active.Model == instance.Model) {
                    active.EnsurePose();
                }
            }
            return instance.Visible && instance.Model?.IsValid == true;
        }

        private static bool IsOnScreen(Model3DInstance instance, Matrix view) {
            if (instance.Model.IsSkinned) {
                return true;
            }
            BoundingBox bounds = instance.Model.Bounds;
            Matrix matrix = BuildWorldMatrix(instance) * view;
            Vector3 center = Vector3.Transform((bounds.Min + bounds.Max) * 0.5f, matrix);
            Vector3 half = (bounds.Max - bounds.Min) * 0.5f;
            float rx = MathF.Abs(matrix.M11) * half.X + MathF.Abs(matrix.M21) * half.Y + MathF.Abs(matrix.M31) * half.Z;
            float ry = MathF.Abs(matrix.M12) * half.X + MathF.Abs(matrix.M22) * half.Y + MathF.Abs(matrix.M32) * half.Z;
            return center.X + rx >= 0f && center.X - rx <= Main.screenWidth
                && center.Y + ry >= 0f && center.Y - ry <= Main.screenHeight;
        }

        private static bool IsTransparent(Model3DInstance instance, Model3DMaterial material) {
            BlendState blend = instance.RenderStateOverride?.Blend ?? material?.RenderStateOverride?.Blend;
            return instance.ForceTransparent || material?.ForceTransparent == true || instance.Opacity < 1f || instance.Tint.A < 255
                || material?.Opacity < 1f || (blend != null && blend != BlendState.Opaque);
        }

        private void CollectPasses(GraphicsDevice gd, Model3DLayer layer, Matrix view, Matrix projection) {
            for (int i = 0; i < _queue.Count; i++) {
                Model3DInstance instance = _queue[i];
                var item = PreparedInstance.Rent();
                try {
                    BeginInstance(item, gd, instance, view, projection, layer, false);
                    item.Order = i;
                    if (item.HasOpaque) _opaqueScratch.Add(item);
                    if (item.HasTransparent) _transparentScratch.Add(item);
                    if (item.Groups.Count == 0) {
                        EndInstance(item);
                        item.Release();
                    }
                } catch (Exception ex) {
                    item.Release();
                    LogDrawError(layer, instance, ex);
                }
            }
            _opaqueScratch.Sort(static (a, b) => CompareDrawOrder(a, b, false));
            _transparentScratch.Sort(static (a, b) => CompareDrawOrder(a, b, true));
        }

        private static int CompareDrawOrder(PreparedInstance a, PreparedInstance b, bool transparent) {
            int cmp = a.Context.Instance.SortKey.CompareTo(b.Context.Instance.SortKey);
            if (cmp == 0 && transparent) {
                //标准正交投影下正 Z 更近，透明对象从小 Z 到大 Z 绘制。
                cmp = a.Context.Instance.Depth.CompareTo(b.Context.Instance.Depth);
            }
            return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
        }

        private static void DrawPass(List<PreparedInstance> items, bool transparent) {
            foreach (var item in items) {
                if (item.Failed) continue;
                try {
                    DrawGroups(item, transparent, null);
                } catch (Exception ex) {
                    item.Failed = true;
                    LogDrawError(item.Context.Layer, item.Context.Instance, ex);
                }
                if (item.Failed || transparent || !item.HasTransparent) {
                    try {
                        EndInstance(item);
                    } catch (Exception ex) {
                        LogDrawError(item.Context.Layer, item.Context.Instance, ex);
                    }
                }
            }
        }

        private static void LogDrawError(Model3DLayer layer, Model3DInstance instance, Exception ex) =>
            VaultMod.LoggerError($"[Model3DRenderer:{layer}:{instance.Model?.Name}]", ex.ToString());

        //========================================================================
        // 公开原子 API：可以从任意 RenderHandle / 自定义渲染路径上直接调用
        // 调用约定：SpriteBatch 必须处于非 Active 状态；调用方负责 RT 绑定与状态保存
        //========================================================================

        /// <summary>
        /// 把当前实例完整画到 <see cref="GraphicsDevice"/> 上，使用三层优先级链解析的 Effect 与 RenderState
        /// <br/>默认扣除 Terraria 的屏幕偏移。使用独立相机或 UI 坐标时请调用 <see cref="DrawInScene"/>
        /// <br/>调用约定：<see cref="SpriteBatch"/> 必须处于非 Active 状态；调用方需自行绑定 RT / 保存恢复 GraphicsDevice 状态
        /// </summary>
        /// <param name="graphicsDevice">绘制使用的设备</param>
        /// <param name="instance">要绘制的实例</param>
        /// <param name="view">视图矩阵；可通过 <see cref="BuildScreenViewMatrix"/> 获取标准屏幕视图</param>
        /// <param name="projection">投影矩阵；可通过 <see cref="BuildScreenProjection"/> 获取标准屏幕正交投影</param>
        /// <param name="layer">该实例归属的层（用于上下文，不影响绘制路径）</param>
        /// <param name="isTransparent">是否强制所有分组走透明路径；否则按分组自动判断</param>
        /// <param name="effectOverride">显式 Effect 覆盖；非空时绕过实例与材质的 Effect、Provider 和 ConfigureEffect</param>
        public static void DrawInstance(GraphicsDevice graphicsDevice, Model3DInstance instance
            , Matrix view, Matrix projection, Model3DLayer layer = Model3DLayer.AfterTiles
            , bool isTransparent = false, Effect effectOverride = null) {
            DrawImmediate(graphicsDevice, instance, view, projection, layer, isTransparent, effectOverride, true);
        }

        /// <summary>
        /// 在独立相机中即时绘制模型，不减去 Terraria 屏幕偏移。实例的 Position.XY 和 Depth 组成场景 XYZ 坐标。
        /// <br/>可传正交或透视投影。调用方负责绑定带深度的目标、清屏和恢复设备状态，SpriteBatch 必须已结束。
        /// <br/>与 DrawInstance 一样保留动画、实例材质和分组回调；传入 Effect 覆盖时自行配置其参数。
        /// </summary>
        public static void DrawInScene(GraphicsDevice graphicsDevice, Model3DInstance instance,
            Matrix view, Matrix projection, Effect effectOverride = null) {
            DrawImmediate(graphicsDevice, instance, view, projection, instance?.Layer ?? Model3DLayer.AfterTiles,
                false, effectOverride, false);
        }

        private static void DrawImmediate(GraphicsDevice graphicsDevice, Model3DInstance instance, Matrix view, Matrix projection,
            Model3DLayer layer, bool isTransparent, Effect effectOverride, bool useScreenPosition) {
            if (graphicsDevice == null || !Prepare(instance)) {
                return;
            }
            var item = PreparedInstance.Rent();
            try {
                BeginInstance(item, graphicsDevice, instance, view, projection, layer, isTransparent, useScreenPosition);
                try {
                    if (item.HasOpaque) DrawGroups(item, false, effectOverride);
                    if (item.HasTransparent) DrawGroups(item, true, effectOverride);
                } finally {
                    EndInstance(item);
                }
            } finally {
                item.Release();
            }
        }

        private static void BeginInstance(PreparedInstance item, GraphicsDevice graphicsDevice, Model3DInstance instance,
            Matrix view, Matrix projection, Model3DLayer layer, bool forceTransparent, bool useScreenPosition = true) {
            Vault3DModel model = instance.Model;
            ResolveLightingForInstance(instance, item.Lighting);
            float time = (float)Main.timeForVisualEffects;
            Matrix world = useScreenPosition ? BuildWorldMatrix(instance) : BuildModelMatrix(instance);
            if (instance.PreDrawInstance != null || PreDrawInstance != null) {
                bool anyTransparent = forceTransparent;
                for (int g = 0; !anyTransparent && g < model.Groups.Count; g++) {
                    anyTransparent = IsTransparent(instance, instance.GetMaterial(model.Groups[g]));
                }
                var before = new Model3DDrawContext(graphicsDevice, instance, model, null, null,
                    layer, world, view, projection, item.Lighting, anyTransparent, time);
                instance.PreDrawInstance?.Invoke(in before);
                PreDrawInstance?.Invoke(in before);
                //兼容既有 PreDrawInstance 中写 Position / Rotation 的调用者。
                world = useScreenPosition ? BuildWorldMatrix(instance) : BuildModelMatrix(instance);
            }
            if (instance.Model != model) {
                throw new InvalidOperationException("Change Model in PrepareDraw, before animation and lighting are resolved.");
            }
            for (int g = 0; instance.Visible && g < model.Groups.Count; g++) {
                Model3DMeshGroup group = model.Groups[g];
                if (group == null || group.Vertices.Length == 0 || group.Indices.Length == 0) {
                    continue;
                }
                Model3DMaterial material = instance.GetMaterial(group);
                bool transparent = forceTransparent || IsTransparent(instance, material);
                item.HasTransparent |= transparent;
                item.HasOpaque |= !transparent;
                item.Groups.Add((group, material, transparent));
            }
            item.Context = new Model3DDrawContext(graphicsDevice, instance, model, null, null,
                layer, world, view, projection, item.Lighting, item.HasTransparent, time);
        }

        private static void DrawGroups(PreparedInstance item, bool isTransparent, Effect effectOverride) {
            ref readonly Model3DDrawContext ctx = ref item.Context;
            GraphicsDevice graphicsDevice = ctx.GraphicsDevice;
            Model3DInstance instance = ctx.Instance;
            DepthStencilState defaultDepth = !instance.DepthEnabled ? DepthStencilState.None
                : isTransparent ? DepthStencilState.DepthRead : DepthStencilState.Default;
            RasterizerState defaultRast = instance.CullBackface ? RasterizerState.CullCounterClockwise : RasterizerState.CullNone;

            foreach (var (group, material, transparent) in item.Groups) {
                if (transparent != isTransparent) {
                    continue;
                }
                var groupCtx = new Model3DDrawContext(graphicsDevice, instance, ctx.Model, group, material,
                    ctx.Layer, ctx.World, ctx.View, ctx.Projection, ctx.Lighting, transparent, ctx.Time);
                IModel3DEffectProvider provider = null;
                Effect effect = effectOverride ?? instance.Effect;
                if (effect == null && instance.EffectProvider != null) {
                    provider = instance.EffectProvider;
                    effect = provider.Resolve(in groupCtx);
                    if (effect == null) {
                        provider = null;
                    }
                }
                effect ??= material?.Effect;
                if (effect == null && material?.EffectProvider != null) {
                    provider = material.EffectProvider;
                    effect = provider.Resolve(in groupCtx);
                }

                //BasicEffect 输出预乘颜色。自定义 Effect 保留直通道的默认混合约定，可由状态覆盖。
                BlendState blend = !transparent ? BlendState.Opaque
                    : effect == null || effect is BasicEffect ? BlendState.AlphaBlend : StraightAlpha;
                Model3DRenderState.ApplyResolved(graphicsDevice, instance.RenderStateOverride, material?.RenderStateOverride,
                    blend, defaultDepth, defaultRast, SamplerState.LinearClamp);
                if (effect == null) {
                    //默认 BasicEffect 路径
                    BasicEffect basic = GetOrCreateDefaultEffect(graphicsDevice);
                    if (basic == null) {
                        continue;
                    }
                    effect = basic;
                    ConfigureBasicEffectFor(basic, instance, material, ctx.World, ctx.View, ctx.Projection, ctx.Lighting);
                }
                else {
                    //自定义 Effect 路径：渲染器不写光照/Tint/Texture（不知道 shader 参数名），由 Provider/Configure 负责
                    //但矩阵是 3D 绘制的通用前置条件，如果 Effect 实现了 IEffectMatrices 就帮忙写一遍以减少样板代码
                    //Provider/Configure 之后仍然可以覆盖这些矩阵
                    if (effect is IEffectMatrices m) {
                        m.World = ctx.World;
                        m.View = ctx.View;
                        m.Projection = ctx.Projection;
                    }
                    if (effectOverride == null) {
                        provider?.Configure(in groupCtx, effect);
                        instance.ConfigureEffect?.Invoke(in groupCtx, effect);
                        material?.ConfigureEffect?.Invoke(in groupCtx, effect);
                    }
                }

                instance.PreDrawGroup?.Invoke(in groupCtx);
                material?.PreDrawGroup?.Invoke(in groupCtx);
                PreDrawGroup?.Invoke(in groupCtx);

                VertexPositionNormalTexture[] vertSource = ResolveVertexSource(instance, group);
                DrawMeshPrimitives(graphicsDevice, vertSource, group.Indices, effect);

                material?.PostDrawGroup?.Invoke(in groupCtx);
                instance.PostDrawGroup?.Invoke(in groupCtx);
                PostDrawGroup?.Invoke(in groupCtx);
            }
        }

        private static void EndInstance(PreparedInstance item) {
            PostDrawInstance?.Invoke(in item.Context);
            item.Context.Instance.PostDrawInstance?.Invoke(in item.Context);
        }

        /// <summary>
        /// 用给定 <see cref="Effect"/> 画一个 <see cref="Model3DMeshGroup"/>，自动遍历该 effect 当前 technique 的所有 pass
        /// <br/>如果 <paramref name="effect"/> 实现了 <see cref="IEffectMatrices"/>，矩阵会被自动写入；否则不写
        /// <br/>调用方负责设置 BlendState / DepthStencilState / RasterizerState / Sampler
        /// </summary>
        public static void DrawMeshGroup(GraphicsDevice graphicsDevice, Model3DMeshGroup group
            , Effect effect, Matrix world, Matrix view, Matrix projection) {
            if (graphicsDevice == null || group == null || effect == null) {
                return;
            }
            if (group.Vertices.Length == 0 || group.Indices.Length == 0) {
                return;
            }
            if (effect is IEffectMatrices matrices) {
                matrices.World = world;
                matrices.View = view;
                matrices.Projection = projection;
            }
            DrawMeshPrimitives(graphicsDevice, group.Vertices, group.Indices, effect);
        }

        /// <summary>
        /// 最低层原子：把给定顶点 / 索引 / Effect 直接送入 GPU
        /// <br/>调用方需保证 effect 的 <c>CurrentTechnique</c> 与参数都已就绪
        /// </summary>
        public static void DrawMeshPrimitives(GraphicsDevice graphicsDevice
            , VertexPositionNormalTexture[] vertices, int[] indices, Effect effect) {
            if (graphicsDevice == null || effect == null || vertices == null || indices == null) {
                return;
            }
            if (vertices.Length == 0 || indices.Length == 0) {
                return;
            }
            int triangleCount = indices.Length / 3;
            if (triangleCount <= 0) {
                return;
            }
            EffectPassCollection passes = effect.CurrentTechnique.Passes;
            for (int p = 0; p < passes.Count; p++) {
                passes[p].Apply();
                graphicsDevice.DrawUserIndexedPrimitives(
                    PrimitiveType.TriangleList,
                    vertices,
                    0,
                    vertices.Length,
                    indices,
                    0,
                    triangleCount);
            }
        }

        /// <summary>
        /// 由 <see cref="Model3DInstance.Position"/> / <see cref="Model3DInstance.Rotation"/> / <see cref="Model3DInstance.Scale"/>
        /// / <see cref="Model3DInstance.Depth"/> 构造世界矩阵；自动减去 <see cref="Terraria.Main.screenPosition"/> 以适配 Terraria 屏幕坐标
        /// </summary>
        public static Matrix BuildWorldMatrix(Model3DInstance instance) {
            if (instance == null) {
                return Matrix.Identity;
            }
            return BuildModelMatrix(instance, instance.Position - Main.screenPosition);
        }

        /// <summary>从模型源空间到 Terraria 世界空间的矩阵，不扣除屏幕偏移。可用于挂点及自定义相机。</summary>
        public static Matrix BuildModelMatrix(Model3DInstance instance) =>
            instance == null ? Matrix.Identity : BuildModelMatrix(instance, instance.Position);

        private static Matrix BuildModelMatrix(Model3DInstance instance, Vector2 position) {
            Vector3 worldOffset = new Vector3(position, instance.Depth);
            Vault3DModel model = instance.Model;
            Vector3 pivot = model?.Pivot ?? Vector3.Zero;
            //RootTransform 在最内层左乘进 World：先将模型从源空间（如 glTF 蒙皮空间）转换到已应用轴向与缩放的中间空间，
            //再做 pivot 平移、实例缩放/旋转、最后屏幕偏移（非蒙皮模型 RootTransform 为 Identity）
            Matrix rootTransform = model?.RootTransform ?? Matrix.Identity;
            return rootTransform
                * Matrix.CreateTranslation(-pivot)
                * Matrix.CreateScale(instance.Scale)
                * Matrix.CreateRotationX(instance.Rotation.X)
                * Matrix.CreateRotationY(instance.Rotation.Y)
                * Matrix.CreateRotationZ(instance.Rotation.Z)
                * Matrix.CreateTranslation(worldOffset);
        }

        //蒙皮 group 走实例 scratch（CPU 蒙皮已在 SamplePose 期间填好调色板），其余 group 直接用 group.Vertices
        private static VertexPositionNormalTexture[] ResolveVertexSource(Model3DInstance instance, Model3DMeshGroup group) {
            if (group == null) {
                return null;
            }
            if (!group.IsSkinned) {
                return group.Vertices;
            }
            AnimationPlayer player = instance.Animation;
            if (player == null || player.Model != instance.Model) {
                //实例没有播放头：退回 bind pose（视觉上等同绑定姿态）
                return group.BindVertices;
            }
            SkinningPalette palette = player.GetPalette(group.SkinIndex);
            if (palette == null) {
                return group.BindVertices;
            }
            return instance.SkinScratch.Resolve(group, palette, player.PoseVersion);
        }

        //渲染线程的 delta time：用 Main.gameTimeCache.TotalGameTime 的差值（单调递增、稳定可靠）
        //不用 ElapsedGameTime：在 Draw 阶段它经常是几微秒级别的脏值，会让动画几乎不前进
        //per-player 追踪：同一 player 同帧被 Draw 多次时第二次起返回 0；不同 player 各自独立计算
        //首帧 / 长卡顿 / Main.gameTimeCache 不可用时回退到 1/60 秒固定步长
        private static float ResolveDeltaSeconds(Animation.AnimationPlayer player) {
            const float FixedFallback = 1f / 60f;
            GameTime gt = Main.gameTimeCache;
            if (gt == null || player == null) {
                return FixedFallback;
            }
            double total = gt.TotalGameTime.TotalSeconds;
            double last = player.LastDriverTotalSeconds;
            //首次调用：仅记录时刻，下一帧才开始推进，避免将加载阶段累积的超大时间差传入动画
            if (last < 0.0) {
                player.LastDriverTotalSeconds = total;
                return FixedFallback;
            }
            double delta = total - last;
            //同帧（multi-Draw）或游戏暂停（TotalGameTime 不前进）→ 0，避免重复推进
            if (delta <= 0.0) {
                return 0f;
            }
            player.LastDriverTotalSeconds = total;
            //长时间停留在加载界面 / 切换世界后出现超大时间差时回退固定步长，避免一帧跨过整段动画
            if (delta > 1.0) {
                return FixedFallback;
            }
            return (float)delta;
        }

        /// <summary>
        /// 当前帧的标准屏幕视图矩阵；等价于 <see cref="Terraria.Main.GameViewMatrix"/>.TransformationMatrix
        /// </summary>
        public static Matrix BuildScreenViewMatrix() {
            return Main.GameViewMatrix.TransformationMatrix;
        }

        /// <summary>
        /// 当前屏幕尺寸下使用的标准正交投影；Z 范围 [-10000, 10000]
        /// </summary>
        public static Matrix BuildScreenProjection() {
            return Matrix.CreateOrthographicOffCenter(0f, Main.screenWidth, Main.screenHeight, 0f, -10000f, 10000f);
        }

        /// <summary>
        /// 把 <see cref="Model3DLightingConfig"/> 写入任意实现 <see cref="IEffectLights"/> 的 Effect（含 <see cref="BasicEffect"/>）
        /// <br/>只写 Ambient + 三盏方向光；<see cref="Model3DLightingConfig.EmissiveColor"/> 与 <see cref="Model3DLightingConfig.SpecularPower"/>
        /// 不在 <see cref="IEffectLights"/> 接口上，自定义 shader 若需要请通过自身参数另行设置
        /// </summary>
        public static void ApplyLighting(IEffectLights effect, Model3DLightingConfig cfg) {
            if (effect == null || cfg == null) {
                return;
            }
            effect.AmbientLightColor = cfg.AmbientColor;
            ApplyDirLight(effect.DirectionalLight0, cfg.Light0);
            ApplyDirLight(effect.DirectionalLight1, cfg.Light1);
            ApplyDirLight(effect.DirectionalLight2, cfg.Light2);
        }

        //========================================================================
        // 内部：默认 BasicEffect 路径的参数填写
        //========================================================================

        //内部静态：拿到（必要时构造）默认 BasicEffect
        private static BasicEffect GetOrCreateDefaultEffect(GraphicsDevice graphicsDevice) {
            Model3DRenderer self = Instance;
            if (self == null) {
                return null;
            }
            if (!self.EnsureEffect(graphicsDevice)) {
                return null;
            }
            return self._effect;
        }

        private static void ResolveLightingForInstance(Model3DInstance instance, Model3DLightingConfig lighting) {
            (instance.LightingOverride ?? GlobalLighting ?? Model3DLightingConfig.CreateDefault()).CopyTo(lighting);
            ResolveLighting?.Invoke(instance, lighting);
        }

        //按当前默认 BasicEffect 路径填入材质 / Tint / 光照 / 矩阵参数
        private static void ConfigureBasicEffectFor(BasicEffect effect, Model3DInstance instance, Model3DMaterial material
            , Matrix world, Matrix view, Matrix projection, Model3DLightingConfig lighting) {
            effect.World = world;
            effect.View = view;
            effect.Projection = projection;

            Color materialColor = material != null ? material.DiffuseColor : Color.White;
            float materialOpacity = material != null ? material.Opacity : 1f;
            Color combined = MultiplyColor(materialColor, instance.Tint);
            float finalAlpha = MathHelper.Clamp(materialOpacity * instance.Opacity * (instance.Tint.A / 255f), 0f, 1f);

            effect.DiffuseColor = combined.ToVector3();
            effect.Alpha = finalAlpha;

            if (material != null && material.HasTexture) {
                effect.TextureEnabled = true;
                effect.Texture = material.DiffuseTexture;
            }
            else {
                effect.TextureEnabled = false;
                effect.Texture = null;
            }

            if (instance.LightingEnabled) {
                effect.LightingEnabled = true;
                effect.EmissiveColor = lighting.EmissiveColor;
                effect.SpecularPower = lighting.SpecularPower;
                ApplyLighting(effect, lighting);
            }
            else {
                effect.LightingEnabled = false;
                effect.EmissiveColor = Vector3.Zero;
            }
        }

        /// <summary>
        /// 清空所有静态事件 / 委托订阅，避免下次加载时残留外部 mod 的引用
        /// <br/>仅供 <see cref="Model3DSystem"/> 卸载流程调用
        /// </summary>
        internal static void ClearAllSubscriptions() {
            ResolveLighting = null;
            PreDrawInstance = null;
            PostDrawInstance = null;
            PreDrawGroup = null;
            PostDrawGroup = null;
            OnLayerRendered = null;
            CompositeOverride = null;
        }

        /// <summary>
        /// 释放渲染器持有的 GPU 资源（仅供卸载时调用）
        /// </summary>
        internal void DisposeEffect() {
            if (_effect != null && !_effect.IsDisposed) {
                try {
                    _effect.Dispose();
                } catch {
                    //GPU 卸载阶段忽略异常
                }
            }
            _effect = null;
            _effectInitFailed = false;
            _straightAlpha?.Dispose();
            _straightAlpha = null;
            _pool.Clear();
        }

        /// <summary>
        /// 释放渲染器持有的 3D 渲染目标（仅供卸载/分辨率变化时调用）
        /// </summary>
        internal void DisposeRenderTarget() {
            if (_model3DRT != null && !_model3DRT.IsDisposed) {
                try {
                    _model3DRT.Dispose();
                } catch {
                    //GPU 卸载阶段忽略异常
                }
            }
            _model3DRT = null;
        }

        private bool EnsureRenderTarget(GraphicsDevice graphicsDevice) {
            int w = Main.screenWidth;
            int h = Main.screenHeight;
            if (w <= 0 || h <= 0) {
                return false;
            }
            if (_model3DRT != null && !_model3DRT.IsDisposed
                && _model3DRT.Width == w && _model3DRT.Height == h) {
                return true;
            }
            if (_rtInitFailed) {
                return false;
            }

            try {
                _model3DRT?.Dispose();
                //PreserveContents 让我们清楚地控制每层都从 Clear 开始；用 Depth24 才能真正启用深度测试
                _model3DRT = new RenderTarget2D(graphicsDevice, w, h, false, SurfaceFormat.Color
                    , DepthFormat.Depth24, 0, RenderTargetUsage.PreserveContents);
                return true;
            } catch (Exception ex) {
                _rtInitFailed = true;
                _model3DRT = null;
                VaultMod.LoggerError("[Model3DRenderer:RTInit]"
                    , $"Failed to create 3D render target ({w}x{h}): {ex.Message}");
                return false;
            }
        }

        private bool EnsureEffect(GraphicsDevice graphicsDevice) {
            if (_effect != null && !_effect.IsDisposed) {
                return true;
            }
            if (_effectInitFailed) {
                return false;
            }
            try {
                _effect = new BasicEffect(graphicsDevice) {
                    TextureEnabled = true,
                    VertexColorEnabled = false,
                    LightingEnabled = false,
                };
            } catch (Exception ex) {
                _effectInitFailed = true;
                VaultMod.LoggerError("[Model3DRenderer:EffectInit]"
                    , $"Failed to construct BasicEffect: {ex.Message}");
                return false;
            }
            return true;
        }

        private static SavedState SaveState(GraphicsDevice gd) {
            return new SavedState {
                Blend = gd.BlendState,
                Depth = gd.DepthStencilState,
                Rasterizer = gd.RasterizerState,
                Sampler0 = gd.SamplerStates[0],
                Viewport = gd.Viewport,
                Scissor = gd.ScissorRectangle,
            };
        }

        private static void RestoreState(GraphicsDevice gd, SavedState saved) {
            if (saved.Blend != null) gd.BlendState = saved.Blend;
            if (saved.Depth != null) gd.DepthStencilState = saved.Depth;
            if (saved.Rasterizer != null) gd.RasterizerState = saved.Rasterizer;
            if (saved.Sampler0 != null) gd.SamplerStates[0] = saved.Sampler0;
            gd.Viewport = saved.Viewport;
            gd.ScissorRectangle = saved.Scissor;
        }

        private static void ApplyDirLight(DirectionalLight slot, Model3DDirectionalLight src) {
            slot.Enabled = src.Enabled;
            if (!src.Enabled) {
                return;
            }
            slot.Direction = src.Direction;
            slot.DiffuseColor = src.DiffuseColor;
            slot.SpecularColor = src.SpecularColor;
        }

        private static Color MultiplyColor(Color a, Color b) {
            return new Color(
                (byte)(a.R * b.R / 255),
                (byte)(a.G * b.G / 255),
                (byte)(a.B * b.B / 255),
                (byte)(a.A * b.A / 255));
        }
    }
}
