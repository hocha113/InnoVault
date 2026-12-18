using InnoVault.GameSystem;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using System;
using System.Collections.Generic;
using System.Reflection;
using Terraria;
using Terraria.Graphics;
using Terraria.Graphics.Effects;
using Terraria.Graphics.Renderers;

namespace InnoVault.RenderHandles
{
    /// <summary>
    /// 所有关于渲染实例的钩子均挂载于此处，并提供拷屏、回写、RT 作用域等公共 helper
    /// </summary>
    public sealed class RenderHandleLoader : IVaultLoader
    {
        #region 状态
        /// <summary>
        /// 一个主动给予和自动维护的中间屏幕对象，作用类似于 <see cref="Main.screenTargetSwap"/> ，
        /// 如果需要实际修改画面，请使用 <see cref="Main.screenTarget"/>
        /// </summary>
        public static RenderTarget2D ScreenSwap { get; set; }

        /// <summary>
        /// 本帧主画面是否已被捕获进 <see cref="Main.screenTarget"/><br/>
        /// 原版只在任一场景滤镜激活（或 <see cref="FilterManager.OnPostDraw"/> 有订阅者）时才捕获，
        /// 未捕获的帧里世界直接画在后备缓冲上，拷屏与回写都拿不到画面。
        /// 每帧 <see cref="Main.OnPreDraw"/> 复位，<c>FilterManager.BeginCapture</c> 之后按实际绑定置位；
        /// 相机模式截图等非主帧捕获不会置位
        /// </summary>
        public static bool IsScreenCaptured { get; private set; }

        /// <summary>
        /// 当前正处于哪一轮玩家绘制，仅在 <see cref="RenderHandle.DrawBeforePlayers"/> /
        /// <see cref="RenderHandle.DrawAfterPlayers"/> 调用期间有意义，其余时刻为 <see cref="PlayerDrawPass.None"/>
        /// </summary>
        public static PlayerDrawPass CurrentPlayerDrawPass { get; private set; }

        /// <summary>
        /// <see cref="Main.screenTarget"/> 管线在技术上是否可用：复古 / 迷幻光照下原版直绘屏幕并释放 RT，此时为 <see langword="false"/><br/>
        /// 这只说明 RT 存在，本帧是否真的捕获了画面看 <see cref="IsScreenCaptured"/>
        /// </summary>
        public static bool ScreenTargetAvailable => !Main.drawToScreen && Main.screenTarget != null && !Main.screenTarget.IsDisposed;

        private static bool forceScreenCapture;
        /// <summary>
        /// 手动强制主画面每帧捕获，不依赖任何实例的 <see cref="RenderHandle.RequireScreenCapture"/> 声明
        /// </summary>
        public static bool ForceScreenCapture {
            get => forceScreenCapture;
            set {
                forceScreenCapture = value;
                RefreshCaptureKeepAlive();
            }
        }

        private static bool autoScreenCapture = true;
        /// <summary>
        /// 是否依据实例的 <see cref="RenderHandle.RequireScreenCapture"/> 自动让捕获常驻，默认开启。
        /// 关闭后仅 <see cref="ForceScreenCapture"/> 能强制捕获
        /// </summary>
        public static bool AutoScreenCapture {
            get => autoScreenCapture;
            set {
                autoScreenCapture = value;
                RefreshCaptureKeepAlive();
            }
        }

        //PostSetupContent 时汇总的自动捕获需求
        private static bool anyInstanceRequiresCapture;
        private static bool captureKeepAliveSubscribed;
        //空委托：只要挂在 Filters.Scene.OnPostDraw 上，FilterManager.CanCapture 就恒为真，这是原版为 Chroma 调试留下的口子
        private static readonly Action KeepCaptureAlive = static () => { };

        //阶段名常量，日志用，避免每帧拼字符串
        private const string StageEndCaptureDraw = "EndCaptureDraw";
        private const string StagePostEndCaptureDraw = "PostEndCaptureDraw";
        private const string StageDrawBeforeWalls = "DrawBeforeWalls";
        private const string StageDrawBeforeTiles = "DrawBeforeTiles";
        private const string StageDrawNPCsOverTiles = "DrawNPCsOverTiles";
        private const string StageDrawAfterTiles = "DrawAfterTiles";
        private const string StageDrawBeforePlayers = "DrawBeforePlayers";
        private const string StageDrawAfterPlayers = "DrawAfterPlayers";
        private const string StageDrawBeforeInfernoRings = "DrawBeforeInfernoRings";
        private const string StageOldEndEntityDraw = "OldEndEntityDraw";
        private const string StageEndEntityDraw = "EndEntityDraw";
        private const string StageDrawAfterEntities = "DrawAfterEntities";
        private const string StageDrawSky = "DrawSky";

        /// <summary>
        /// 天空阶段（<see cref="RenderHandle.DrawSky"/>）此刻是否可用：钩子安装成功，并且没有被 <see cref="DisableSkyStage"/> 关掉<br/>
        /// 为 <see langword="false"/> 时该阶段不会触发，依赖它的效果应改走自己的退路（例如注册一个 <c>CustomSky</c>，在它的 Draw 里用
        /// <see cref="SkySlice"/> 的构造函数得到同一套量再转发）
        /// </summary>
        public static bool SkyStageAvailable => skyStageHook != null && !DisableSkyStage;

        /// <summary>
        /// 手动关闭天空阶段，默认 <see langword="false"/>。排查问题或对照退路的画面时使用，卸载时复位
        /// </summary>
        public static bool DisableSkyStage { get; set; }

        /// <summary>
        /// 当前是否正处于原版地狱背景的绘制过程中（<c>Main.DrawUnderworldBackground</c> 之内）<br/>
        /// 天空阶段据此给 <see cref="SkySlice.Underworld"/> 赋值；标记钩子安装失败时恒为 <see langword="false"/>
        /// </summary>
        public static bool InUnderworldBackground { get; private set; }

        //天空阶段的两处钩子。按反射取目标方法安装，目标不存在或挂载失败时只关掉这一项
        private static Hook skyStageHook;
        private static Hook underworldMarkHook;
        //重写了 DrawSky 的实例，次序与 Instances 一致；Instances 的数量变化时重建
        private static readonly List<RenderHandle> skyStageInstances = [];
        private static int skyStageSourceCount = -1;
        //重写了 DrawBeforeWalls 的实例，次序与 Instances 一致；Instances 的数量变化时重建
        private static readonly List<RenderHandle> beforeWallsInstances = [];
        private static int beforeWallsSourceCount = -1;
        #endregion

        #region 加载与卸载
        void IVaultLoader.LoadData() {
            On_FilterManager.BeginCapture += FilterManager_BeginCapture;
            On_FilterManager.EndCapture += FilterManager_EndCapture;
            Main.OnResolutionChanged += Main_OnResolutionChanged;
            Main.OnPreDraw += Main_OnPreDraw;
            On_Main.DrawDust += DrawDustHook;
            On_Main.DoDraw_WallsAndBlacks += DrawBeforeTilesHook;
            On_Main.DoDraw_DrawNPCsOverTiles += DrawNPCsOverTilesHook;
            On_Main.DrawPlayers_BehindNPCs += DrawPlayersBehindNPCsHook;
            On_Main.DrawPlayers_AfterProjectiles += DrawPlayersAfterProjectilesHook;
            On_LegacyPlayerRenderer.DrawPlayers += DrawPlayersHook;
            On_Main.DrawInfernoRings += DrawInfernoRingsHook;
            InstallSkyStage();
        }

        void IVaultLoader.SetupData() {
            if (VaultUtils.isServer) {
                return;
            }

            //PostSetupContent：所有实例已注册完毕，在这里汇总谁需要常驻捕获
            anyInstanceRequiresCapture = false;
            foreach (var render in RenderHandle.Instances) {
                try {
                    if (render.RequireScreenCapture) {
                        anyInstanceRequiresCapture = true;
                        break;
                    }
                } catch (Exception ex) {
                    VaultMod.LoggerError($"[RenderHandleLoader:{render}]", $"RequireScreenCapture threw: {ex.Message}");
                }
            }
            RefreshCaptureKeepAlive();
        }

        void IVaultLoader.UnLoadData() {
            On_FilterManager.BeginCapture -= FilterManager_BeginCapture;
            On_FilterManager.EndCapture -= FilterManager_EndCapture;
            Main.OnResolutionChanged -= Main_OnResolutionChanged;
            Main.OnPreDraw -= Main_OnPreDraw;
            On_Main.DrawDust -= DrawDustHook;
            On_Main.DoDraw_WallsAndBlacks -= DrawBeforeTilesHook;
            On_Main.DoDraw_DrawNPCsOverTiles -= DrawNPCsOverTilesHook;
            On_Main.DrawPlayers_BehindNPCs -= DrawPlayersBehindNPCsHook;
            On_Main.DrawPlayers_AfterProjectiles -= DrawPlayersAfterProjectilesHook;
            On_LegacyPlayerRenderer.DrawPlayers -= DrawPlayersHook;
            On_Main.DrawInfernoRings -= DrawInfernoRingsHook;
            UninstallSkyStage();
            beforeWallsInstances.Clear();
            beforeWallsSourceCount = -1;

            //Filters.Scene 跨模组重载存活，订阅必须成对撤销，否则会留下指向已卸载程序集的委托
            anyInstanceRequiresCapture = false;
            forceScreenCapture = false;
            autoScreenCapture = true;
            if (captureKeepAliveSubscribed) {
                Filters.Scene.OnPostDraw -= KeepCaptureAlive;
                captureKeepAliveSubscribed = false;
            }
            IsScreenCaptured = false;
            CurrentPlayerDrawPass = PlayerDrawPass.None;

            if (VaultUtils.isServer) {
                return;
            }

            Main.QueueMainThreadAction(() => {
                DisposeScreen();
                foreach (var render in RenderHandle.Instances) {
                    render.DisposeScreenTargets();
                }

                RenderHandle.Instances?.Clear();
                beforeWallsInstances.Clear();
                beforeWallsSourceCount = -1;
            });
        }

        private static void RefreshCaptureKeepAlive() {
            if (VaultUtils.isServer) {
                return;
            }

            bool want = forceScreenCapture || (autoScreenCapture && anyInstanceRequiresCapture);
            if (want == captureKeepAliveSubscribed) {
                return;
            }

            if (want) {
                Filters.Scene.OnPostDraw += KeepCaptureAlive;
            }
            else {
                Filters.Scene.OnPostDraw -= KeepCaptureAlive;
            }
            captureKeepAliveSubscribed = want;
        }

        private void Main_OnResolutionChanged(Vector2 screenSize) {
            DisposeScreen();
            ScreenSwap = new RenderTarget2D(Main.instance.GraphicsDevice, Main.screenWidth, Main.screenHeight);
            foreach (var render in RenderHandle.Instances) {
                render.CreateScreenTargets();
                render.OnResolutionChanged(screenSize);
            }
        }

        private static void Main_OnPreDraw(GameTime gameTime) {
            //每帧开头复位，未走到 BeginCapture 的帧（无滤镜、复古光照、全屏地图）就保持未捕获
            IsScreenCaptured = false;
            CurrentPlayerDrawPass = PlayerDrawPass.None;
        }

        //确保旧的RenderTarget2D对象被正确释放
        private static void DisposeScreen() {
            ScreenSwap?.SafeDispose();
            ScreenSwap = null;
        }

        /// <summary>
        /// 确保 <see cref="ScreenSwap"/> 及各实例的 <see cref="RenderHandle.ScreenTargets"/> 已初始化，
        /// 任何绘制阶段均可安全调用
        /// </summary>
        internal static void EnsureScreenSwap() {
            if (ScreenSwap != null && !ScreenSwap.IsDisposed) {
                return;
            }

            ScreenSwap?.Dispose();
            ScreenSwap = new RenderTarget2D(Main.instance.GraphicsDevice, Main.screenWidth, Main.screenHeight);
            foreach (var render in RenderHandle.Instances) {
                render.CreateScreenTargets();
            }
        }
        #endregion

        #region EndCapture 阶段
        private static void FilterManager_BeginCapture(On_FilterManager.orig_BeginCapture orig
            , FilterManager filterManager, RenderTarget2D screenTarget1, Color clearColor) {
            orig.Invoke(filterManager, screenTarget1, clearColor);

            //只认主帧：相机模式截图把自己的缓冲传进来，不算
            if (screenTarget1 != Main.screenTarget) {
                return;
            }
            IsScreenCaptured = IsBound(Main.instance.GraphicsDevice, screenTarget1);
        }

        private static void FilterManager_EndCapture(On_FilterManager.orig_EndCapture orig
            , FilterManager filterManager
            , RenderTarget2D finalTexture
            , RenderTarget2D screenTarget1
            , RenderTarget2D screenTarget2
            , Color clearColor) {

            //相机模式截图与他模组的手工捕获也会走到这里，只在主帧、且本帧确实捕获了画面时分发
            //BeginCapture 已置位的帧即便被前置钩子更换了绑定也照常分发，绘制逻辑会自行重绑 screenTarget
            bool mainFrame = RenderHandle.Instances.Count > 0 && screenTarget1 == Main.screenTarget
                && (IsScreenCaptured || IsBound(Main.instance.GraphicsDevice, screenTarget1));
            if (!mainFrame) {
                orig.Invoke(filterManager, finalTexture, screenTarget1, screenTarget2, clearColor);
                return;
            }

            IsScreenCaptured = true;
            EnsureScreenSwap();

            foreach (var render in RenderHandle.Instances) {
                render.filterManager = filterManager;
                render.finalTexture = finalTexture;
                render.screenTarget1 = screenTarget1;
                render.screenTarget2 = screenTarget2;
            }

            if (!Main.gameMenu) {
                DrawBatch(StageEndCaptureDraw, false
                    , static render => render.EndCaptureDraw(Main.spriteBatch, Main.instance.GraphicsDevice, ScreenSwap));
            }

            DrawBatch(StagePostEndCaptureDraw, false
                , static render => render.PostEndCaptureDraw(Main.spriteBatch, Main.instance.GraphicsDevice, ScreenSwap));

            orig.Invoke(filterManager, finalTexture, screenTarget1, screenTarget2, clearColor);
        }
        #endregion

        #region 分层绘制阶段
        private static List<RenderHandle> GetBeforeWallsInstances() {
            List<RenderHandle> all = RenderHandle.Instances;
            if (beforeWallsSourceCount == all.Count) {
                return beforeWallsInstances;
            }

            beforeWallsSourceCount = all.Count;
            beforeWallsInstances.Clear();
            foreach (RenderHandle render in all) {
                try {
                    if (render.OverridesBeforeWallsStage()) {
                        beforeWallsInstances.Add(render);
                    }
                } catch (Exception ex) {
                    VaultMod.LoggerError($"[RenderHandleLoader:{render}BeforeWallsProbe]", $"BeforeWalls stage override check threw: {ex.Message}");
                }
            }
            return beforeWallsInstances;
        }

        private static void DrawBeforeTilesHook(On_Main.orig_DoDraw_WallsAndBlacks orig, Main self) {
            if (Main.gameMenu) {
                orig(self);
                return;
            }

            List<RenderHandle> beforeWalls = GetBeforeWallsInstances();
            if (beforeWalls.Count > 0) {
                EnsureScreenSwap();
                DrawBatch(StageDrawBeforeWalls, true, PlayerDrawPass.None, beforeWalls, verifySpriteBatch: true
                    , static render => render.DrawBeforeWalls(Main.spriteBatch, Main.instance.GraphicsDevice, ScreenSwap));
            }

            orig(self);

            EnsureScreenSwap();
            DrawBatch(StageDrawBeforeTiles, true
                , static render => render.DrawBeforeTiles(Main.spriteBatch, Main.instance.GraphicsDevice, ScreenSwap));
        }

        private static void DrawNPCsOverTilesHook(On_Main.orig_DoDraw_DrawNPCsOverTiles orig, Main self) {
            if (Main.gameMenu) {
                orig(self);
                return;
            }

            EnsureScreenSwap();
            DrawBatch(StageDrawNPCsOverTiles, false
                , static render => render.DrawNPCsOverTiles(Main.spriteBatch, Main.instance.GraphicsDevice, ScreenSwap));

            orig(self);
        }

        //两轮玩家绘制各自标记轮次，DrawPlayersHook 据此让实例只响应自己声明的那一轮
        private static void DrawPlayersBehindNPCsHook(On_Main.orig_DrawPlayers_BehindNPCs orig, Main self) {
            CurrentPlayerDrawPass = PlayerDrawPass.BehindNPCs;
            try {
                orig(self);
            } finally {
                CurrentPlayerDrawPass = PlayerDrawPass.None;
            }
        }

        private static void DrawPlayersAfterProjectilesHook(On_Main.orig_DrawPlayers_AfterProjectiles orig, Main self) {
            CurrentPlayerDrawPass = PlayerDrawPass.AfterProjectiles;
            try {
                orig(self);
            } finally {
                CurrentPlayerDrawPass = PlayerDrawPass.None;
            }
        }

        private static void DrawPlayersHook(On_LegacyPlayerRenderer.orig_DrawPlayers orig, LegacyPlayerRenderer self, Camera camera, IEnumerable<Player> players) {
            if (Main.gameMenu) {
                orig(self, camera, players);
                return;
            }

            //在交还给原版绘制前剔除半构造的玩家实例，防止 tML 的 ModPlayer 钩子枚举越界
            //两处 DrawPlayers 钩子的挂载顺序不受保证，故各自过滤一次，保证无论链序如何原版拿到的都是安全集合
            players = PlayerRebuildLoader.FilterReadyPlayers(players);

            EnsureScreenSwap();
            //轮次为 None 说明是外部直接调用了 DrawPlayers，此时不过滤，全部响应
            PlayerDrawPass pass = CurrentPlayerDrawPass;
            DrawBatch(StageDrawBeforePlayers, false, pass
                , static render => render.DrawBeforePlayers(Main.spriteBatch, Main.instance.GraphicsDevice, ScreenSwap));

            orig(self, camera, players);

            DrawBatch(StageDrawAfterPlayers, false, pass
                , static render => render.DrawAfterPlayers(Main.spriteBatch, Main.instance.GraphicsDevice, ScreenSwap));
        }

        private static void DrawInfernoRingsHook(On_Main.orig_DrawInfernoRings orig, Main self) {
            if (Main.gameMenu) {
                orig(self);
                return;
            }

            EnsureScreenSwap();
            DrawBatch(StageDrawBeforeInfernoRings, true
                , static render => render.DrawBeforeInfernoRings(Main.spriteBatch, Main.instance.GraphicsDevice, ScreenSwap));

            orig(self);
        }

        private void DrawDustHook(On_Main.orig_DrawDust orig, Main main) {
            orig(main);
            if (Main.gameMenu) {
                return;
            }

            EnsureScreenSwap();
            DrawBatch(StageOldEndEntityDraw, false
                , static render => render.EndEntityDraw(Main.spriteBatch, Main.instance));
            DrawBatch(StageEndEntityDraw, false
                , static render => render.EndEntityDraw(Main.spriteBatch, Main.instance, Main.instance.GraphicsDevice, ScreenSwap));
            DrawBatch(StageDrawAfterEntities, false
                , static render => render.DrawAfterEntities(Main.spriteBatch, Main.instance.GraphicsDevice, ScreenSwap));
        }
        #endregion

        #region 天空阶段
        //对照的 tML 源码位置，升级 tML 后核对：
        //Terraria.Graphics.Effects/SkyManager.cs DrawDepthRange(SpriteBatch, float, float)，DrawToDepth / DrawRemainingDepth / Draw 都经过它；
        //Terraria/Main.cs DrawUnderworldBackground(bool flat)，地狱背景的五层远景与它自己的一套深度切片都在这个方法里
        //用反射取目标而不用 On_ 事件：目标方法在某个 tML 版本里改名或换签名时，只有天空阶段失效并记一条警告，其余钩子与模组加载不受影响
        private static void InstallSkyStage() {
            if (Main.dedServ) {
                return;
            }

            try {
                MethodInfo drawDepthRange = typeof(SkyManager).GetMethod("DrawDepthRange", BindingFlags.Public | BindingFlags.Instance
                    , null, [typeof(SpriteBatch), typeof(float), typeof(float)], null);
                if (drawDepthRange == null) {
                    VaultMod.Instance?.Logger.Warn("[RenderHandleLoader] Sky stage is disabled: SkyManager.DrawDepthRange(SpriteBatch, float, float) not found");
                }
                else {
                    skyStageHook = VaultHook.Add(drawDepthRange, SkyDepthRangeHook);
                }
            } catch (Exception ex) {
                skyStageHook = null;
                VaultMod.Instance?.Logger.Warn($"[RenderHandleLoader] Sky stage is disabled: {ex.GetType().Name}: {ex.Message}");
            }

            try {
                MethodInfo drawUnderworld = typeof(Main).GetMethod("DrawUnderworldBackground", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                    , null, [typeof(bool)], null);
                if (drawUnderworld == null) {
                    VaultMod.Instance?.Logger.Warn("[RenderHandleLoader] Sky stage underworld mark is disabled: Main.DrawUnderworldBackground(bool) not found");
                }
                else {
                    underworldMarkHook = VaultHook.Add(drawUnderworld, UnderworldBackgroundHook);
                }
            } catch (Exception ex) {
                underworldMarkHook = null;
                VaultMod.Instance?.Logger.Warn($"[RenderHandleLoader] Sky stage underworld mark is disabled: {ex.GetType().Name}: {ex.Message}");
            }
        }

        private static void UninstallSkyStage() {
            UndoHook(ref skyStageHook);
            UndoHook(ref underworldMarkHook);
            DisableSkyStage = false;
            InUnderworldBackground = false;
            skyStageInstances.Clear();
            skyStageSourceCount = -1;
        }

        //VaultHook 卸载时也会统一撤钩，两边的卸载顺序不定，这里容忍已经被释放的钩子
        private static void UndoHook(ref Hook hook) {
            try {
                if (hook != null && hook.IsApplied) {
                    hook.Undo();
                }
            } catch (ObjectDisposedException) {
                //已经被 VaultHook 释放，无事可做
            } catch (Exception ex) {
                VaultMod.Instance?.Logger.Warn($"[RenderHandleLoader] Sky stage hook failed to uninstall: {ex.Message}");
            }
            hook = null;
        }

        private static void UnderworldBackgroundHook(Action<Main, bool> orig, Main self, bool flat) {
            bool previous = InUnderworldBackground;
            InUnderworldBackground = true;
            try {
                orig(self, flat);
            } finally {
                InUnderworldBackground = previous;
            }
        }

        private static void SkyDepthRangeHook(Action<SkyManager, SpriteBatch, float, float> orig, SkyManager self
            , SpriteBatch spriteBatch, float minDepth, float maxDepth) {
            //先让原版画完这一片里所有活动的 CustomSky，天空阶段排在它们之后
            orig(self, spriteBatch, minDepth, maxDepth);

            //主菜单的背景不分发，与其余阶段一致；只认原版那一个 SkyManager
            if (DisableSkyStage || Main.gameMenu || !ReferenceEquals(self, SkyManager.Instance)) {
                return;
            }

            DispatchSky(spriteBatch, minDepth, maxDepth);
        }

        private static List<RenderHandle> GetSkyStageInstances() {
            List<RenderHandle> all = RenderHandle.Instances;
            if (skyStageSourceCount == all.Count) {
                return skyStageInstances;
            }

            skyStageSourceCount = all.Count;
            skyStageInstances.Clear();
            foreach (RenderHandle render in all) {
                try {
                    if (render.OverridesSkyStage()) {
                        skyStageInstances.Add(render);
                    }
                } catch (Exception ex) {
                    VaultMod.LoggerError($"[RenderHandleLoader:{render}SkyStageProbe]", $"Sky stage override check threw: {ex.Message}");
                }
            }
            return skyStageInstances;
        }

        //按 Weight 顺序将一片深度切片分发给重写了 DrawSky 的实例，错误隔离规则与其他绘制阶段一致
        private static void DispatchSky(SpriteBatch spriteBatch, float minDepth, float maxDepth) {
            List<RenderHandle> instances = GetSkyStageInstances();
            if (instances.Count == 0) {
                return;
            }

            GraphicsDevice graphicsDevice = Main.instance.GraphicsDevice;
            //切片与进入这一片时的 RT 绑定只在真的有实例要画时取一次
            RenderTargetBinding[] bindings = null;
            SkySlice slice = default;

            for (int i = 0; i < instances.Count; i++) {
                RenderHandle render = instances[i];
                if (render.ignoreBug > 0) {
                    continue;
                }

                try {
                    if (!render.Active) {
                        continue;
                    }

                    if (bindings == null) {
                        bindings = graphicsDevice.GetRenderTargets();
                        slice = new SkySlice(spriteBatch, minDepth, maxDepth, InUnderworldBackground);
                    }
                    render.DrawSky(spriteBatch, in slice);

                    //本阶段要求返回时保持进入时的批次状态，未还原时在此拦截并归因到当前实例，避免影响后续原版背景绘制
                    if (SpriteBatchState.Available && slice.EntryBegun && !spriteBatch.IsBegun()) {
                        throw new InvalidOperationException("DrawSky returned with the SpriteBatch ended, call SkySlice.RestoreBatch before returning");
                    }
                } catch (Exception ex) {
                    ReportStageFailure(render, StageDrawSky, ex);
                    RecoverSkyState(graphicsDevice, bindings, spriteBatch, in slice);
                }
            }
        }

        //实例抛出异常后恢复天空阶段的设备状态：RT 绑定还原到进入本片时的状态，批次按进入时的快照重开
        //bindings 为空说明异常出在构造切片之前（Active 本身抛了），设备状态没有被动过
        private static void RecoverSkyState(GraphicsDevice graphicsDevice, RenderTargetBinding[] bindings, SpriteBatch spriteBatch, in SkySlice slice) {
            if (bindings == null) {
                return;
            }

            try {
                RestoreBindings(graphicsDevice, bindings);
                slice.RestoreBatch(spriteBatch);
            } catch (Exception ex) {
                VaultMod.LoggerError("[RenderHandleLoader:RecoverSky]", $"Failed to recover sky stage state: {ex.Message}");
            }
        }
        #endregion

        #region 分发与错误隔离
        /// <summary>
        /// 按 Weight 顺序把一个阶段分发给所有实例，跳过 <see cref="RenderHandle.Active"/> 为假或处于错误冷却中的实例
        /// </summary>
        /// <param name="stage">阶段名，仅用于日志</param>
        /// <param name="activeOnExit">该阶段要求返回时 SpriteBatch 是否处于活跃状态，异常后据此修复</param>
        /// <param name="drawAction">对单个实例的调用</param>
        internal static void DrawBatch(string stage, bool activeOnExit, Action<RenderHandle> drawAction)
            => DrawBatch(stage, activeOnExit, PlayerDrawPass.None, drawAction);

        /// <summary>
        /// 带玩家轮次过滤的分发，<paramref name="pass"/> 为 <see cref="PlayerDrawPass.None"/> 时不过滤
        /// </summary>
        internal static void DrawBatch(string stage, bool activeOnExit, PlayerDrawPass pass, Action<RenderHandle> drawAction)
            => DrawBatch(stage, activeOnExit, pass, RenderHandle.Instances, verifySpriteBatch: false, drawAction);

        private static void DrawBatch(string stage, bool activeOnExit, PlayerDrawPass pass, List<RenderHandle> instances, bool verifySpriteBatch, Action<RenderHandle> drawAction) {
            if (instances.Count == 0) {
                return;
            }

            GraphicsDevice graphicsDevice = Main.instance.GraphicsDevice;
            //进入本阶段时的 RT 绑定，只在真的有实例要画时取一次，异常后据此还原
            RenderTargetBinding[] bindings = null;

            for (int i = 0; i < instances.Count; i++) {
                RenderHandle render = instances[i];
                if (render.ignoreBug > 0) {
                    continue;
                }

                try {
                    //Active 与 PlayerDrawPasses 属于外部实现代码，放入 try 块中避免单个异常影响其余实例
                    if (!render.Active) {
                        continue;
                    }
                    if (pass != PlayerDrawPass.None && (render.PlayerDrawPasses & pass) == 0) {
                        continue;
                    }

                    bindings ??= graphicsDevice.GetRenderTargets();
                    drawAction(render);
                    if (verifySpriteBatch && SpriteBatchState.Available && Main.spriteBatch.IsBegun() != activeOnExit) {
                        throw new InvalidOperationException(activeOnExit
                            ? $"{stage} returned with the SpriteBatch ended, restore SpriteBatch before returning"
                            : $"{stage} returned with the SpriteBatch still active, call SpriteBatch.End before returning");
                    }
                } catch (Exception ex) {
                    ReportStageFailure(render, stage, ex);
                    RecoverDeviceState(graphicsDevice, bindings, activeOnExit);
                }
            }
        }

        private static void ReportStageFailure(RenderHandle render, string stage, Exception ex) {
            render.ignoreBug = 60;//暂时屏蔽一段时间，避免帧帧报错
            render.errorCount++;
            string name = render.GetType().FullName;
            string message = $"Stage [{stage}] failed in {name}: {ex.Message}. errorCount={render.errorCount}";
            //去重用的键不会写进日志，出错的实例名与堆栈要写进正文，否则日志里只剩一句异常消息
            VaultMod.LoggerError($"[RenderHandleLoader:{name}{stage}]", message + Environment.NewLine + ex);
            VaultUtils.Text(message, Color.Red);
        }

        //实例抛出异常后恢复阶段所需的设备状态：将 RT 绑定还原到进入时的状态，并按要求补做 End 或 Begin
        //否则错绑遗留会让后续所有绘制落进交换缓冲（整屏消失、闪烁），SpriteBatch 状态错乱会让原版下一次 Begin/End 连锁抛出
        private static void RecoverDeviceState(GraphicsDevice graphicsDevice, RenderTargetBinding[] bindings, bool activeOnExit) {
            try {
                if (bindings != null) {
                    RestoreBindings(graphicsDevice, bindings);
                }

                SpriteBatch spriteBatch = Main.spriteBatch;
                bool active = spriteBatch.GetBeginCalledBool();
                if (active && !activeOnExit) {
                    spriteBatch.End();
                }
                else if (!active && activeOnExit) {
                    spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, Main.DefaultSamplerState
                        , DepthStencilState.None, Main.Rasterizer, null, Main.Transform);
                }
            } catch (Exception ex) {
                VaultMod.LoggerError("[RenderHandleLoader:Recover]", $"Failed to recover device state: {ex.Message}");
            }
        }

        private static void RestoreBindings(GraphicsDevice graphicsDevice, RenderTargetBinding[] bindings) {
            if (bindings == null || bindings.Length == 0) {
                graphicsDevice.SetRenderTarget(null);
            }
            else {
                graphicsDevice.SetRenderTargets(bindings);
            }
        }

        private static bool IsBound(GraphicsDevice graphicsDevice, RenderTarget2D target) {
            if (target == null || target.IsDisposed) {
                return false;
            }
            RenderTargetBinding[] bindings = graphicsDevice.GetRenderTargets();
            return bindings != null && bindings.Length > 0 && bindings[0].RenderTarget == target;
        }
        #endregion

        #region 拷屏与回写 helper
        /// <summary>
        /// 把 <see cref="Main.screenTarget"/> 的当前画面原样拷进 <paramref name="dest"/>：绑定、清透明、Opaque 覆盖<br/>
        /// 返回后 <paramref name="dest"/> 保持绑定；进入时 SpriteBatch 须为非活跃状态，返回时同样非活跃<br/>
        /// 前置条件不满足（RT 不可用、目标无效或就是 screenTarget 本身）返回 <see langword="false"/> 且不改变任何状态
        /// </summary>
        public static bool CaptureScreen(SpriteBatch spriteBatch, GraphicsDevice graphicsDevice, RenderTarget2D dest) {
            if (!ScreenTargetAvailable || dest == null || dest.IsDisposed || dest == Main.screenTarget) {
                return false;
            }

            graphicsDevice.SetRenderTarget(dest);
            graphicsDevice.Clear(Color.Transparent);
            spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.Opaque, SamplerState.PointClamp
                , DepthStencilState.None, RasterizerState.CullNone);
            spriteBatch.Draw(Main.screenTarget, Vector2.Zero, Color.White);
            spriteBatch.End();
            return true;
        }

        /// <summary>
        /// 把 <paramref name="source"/> 全屏回写到 <see cref="Main.screenTarget"/>：绑定、清透明、整帧重绘<br/>
        /// 传入 <paramref name="effect"/> 时以 <see cref="SpriteSortMode.Immediate"/> 开批并应用其当前技术的第 0 个 pass，
        /// 着色器参数请在调用前设好；<paramref name="blendState"/> 默认 <see cref="BlendState.Opaque"/>，
        /// <paramref name="samplerState"/> 默认 <see cref="SamplerState.LinearClamp"/><br/>
        /// 返回后 <see cref="Main.screenTarget"/> 保持绑定；进入时 SpriteBatch 须为非活跃状态，返回时同样非活跃
        /// </summary>
        public static bool PresentToScreen(SpriteBatch spriteBatch, GraphicsDevice graphicsDevice, Texture2D source
            , Effect effect = null, BlendState blendState = null, SamplerState samplerState = null) {
            if (!ScreenTargetAvailable || source == null || source.IsDisposed || source == Main.screenTarget) {
                return false;
            }

            graphicsDevice.SetRenderTarget(Main.screenTarget);
            graphicsDevice.Clear(Color.Transparent);
            spriteBatch.Begin(effect != null ? SpriteSortMode.Immediate : SpriteSortMode.Deferred
                , blendState ?? BlendState.Opaque, samplerState ?? SamplerState.LinearClamp
                , DepthStencilState.None, RasterizerState.CullNone);
            effect?.CurrentTechnique.Passes[0].Apply();
            spriteBatch.Draw(source, Vector2.Zero, Color.White);
            spriteBatch.End();
            return true;
        }

        /// <summary>
        /// 一步完成拷屏、设参与着色回写的全屏后处理：<see cref="Main.screenTarget"/> 拷进 <paramref name="scratch"/>，
        /// 调用 <paramref name="configure"/> 给 <paramref name="effect"/> 设参，再把 <paramref name="scratch"/> 经
        /// <paramref name="effect"/> 回写主屏；全程 try/finally 还原进入时的 RT 绑定，中途抛异常也不会把设备留在交换缓冲上<br/>
        /// 要求本帧主画面已捕获（<see cref="IsScreenCaptured"/>），否则返回 <see langword="false"/>，调用方可走低质量回退；
        /// <paramref name="scratch"/> 一般传阶段参数里的 <c>screenSwap</c>，需要多块缓冲时用 <see cref="RenderHandle.ScreenTargets"/><br/>
        /// 进入时 SpriteBatch 须为非活跃状态，返回时同样非活跃
        /// </summary>
        /// <returns>是否实际执行了回写</returns>
        public static bool ApplyScreenEffect(SpriteBatch spriteBatch, GraphicsDevice graphicsDevice, RenderTarget2D scratch, Effect effect
            , Action<Effect> configure = null, BlendState blendState = null, SamplerState samplerState = null) {
            if (!IsScreenCaptured || !ScreenTargetAvailable || effect == null || effect.IsDisposed) {
                return false;
            }
            if (scratch == null || scratch.IsDisposed || scratch == Main.screenTarget) {
                return false;
            }

            RenderTargetBinding[] previous = graphicsDevice.GetRenderTargets();
            try {
                if (!CaptureScreen(spriteBatch, graphicsDevice, scratch)) {
                    return false;
                }
                configure?.Invoke(effect);
                return PresentToScreen(spriteBatch, graphicsDevice, scratch, effect, blendState, samplerState);
            } finally {
                RestoreBindings(graphicsDevice, previous);
            }
        }

        /// <summary>
        /// 进入向自有 RT 绘制的作用域：绑定 <paramref name="target"/>（可选先清成 <paramref name="clearColor"/>），
        /// <c>using</c> 结束时还原原绑定并把主画面铺回，规避 <see cref="Main.screenTarget"/> 重绑即丢内容的黑屏陷阱<br/>
        /// 进入与离开时 SpriteBatch 都须为非活跃状态；不要把 <see cref="ScreenSwap"/> 当作目标传入
        /// </summary>
        public static RenderTargetScope PushRenderTarget(GraphicsDevice graphicsDevice, RenderTarget2D target, Color? clearColor = null) {
            ArgumentNullException.ThrowIfNull(graphicsDevice);
            ArgumentNullException.ThrowIfNull(target);
            return new RenderTargetScope(graphicsDevice, target, clearColor);
        }
        #endregion
    }
}
