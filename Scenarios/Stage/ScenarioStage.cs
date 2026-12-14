using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using Terraria.Localization;
using Terraria.WorldBuilding;

namespace InnoVault.Scenarios
{
    /// <summary>
    /// 舞台的保存方式
    /// </summary>
    public enum StagePersistence
    {
        /// <summary>按根世界长期保存，再次进入时读回上次离开时的状态；<see cref="ScenarioStage.Version"/> 变化后重新生成</summary>
        Persistent,
        /// <summary>每次进入都重新生成，仅保存在内存中：生成完直接进入，离开时不存盘（途中自动存档写下的文件在离开时删除）</summary>
        Transient,
    }

    /// <summary>
    /// 舞台组件：挂上它的场景拥有一整块独立的物块空间（舞台），只能经 <see cref="ScenarioDirector.Travel(VaultScenario, string, Action{VaultScenario})"/> 进入。
    /// 这里只做声明，生成与切换由平台后端执行<br/>
    /// 一个场景最多挂一个舞台组件，而且必须直接挂在场景上。入口位置由 <see cref="ScenarioAnchors"/> 的 <see cref="ScenarioAnchors.Entry"/> 决定，
    /// 没有时落在舞台出生点（生成步骤写的 <c>Main.spawnTileX/Y</c>）<br/>
    /// 生成出来的舞台直接从内存进入：生成步骤摆好的物块、液体与写进各处的状态原样保留，不经过存盘再读盘（<see cref="LoadAfterGeneration"/>）
    /// </summary>
    public class ScenarioStage : ScenarioComponent
    {
        /// <summary>原版启动时固定分配的物块空间能装下的宽度（物块）。不超过它与 <see cref="NativeHeight"/> 的舞台不需要重塑物块空间</summary>
        public const int NativeWidth = 8400;
        /// <summary>原版启动时固定分配的物块空间能装下的高度（物块）</summary>
        public const int NativeHeight = 2400;
        /// <summary>舞台宽度上限（物块）</summary>
        public const int MaxWidth = 16000;
        /// <summary>舞台高度上限（物块），含 <see cref="NoUnderworld"/> 垫在下方的行</summary>
        public const int MaxHeight = 16000;
        /// <summary>
        /// 舞台总格数上限（宽乘高），等于原版大世界的格数：超出原版尺寸的舞台只改变宽高比，不比原版多占内存
        /// </summary>
        public const int MaxArea = NativeWidth * NativeHeight;
        /// <summary>
        /// <see cref="NoUnderworld"/> 的舞台在声明的高度下方垫出的行数。原版所有按距物块空间底部行数硬编码的地狱规则（最深的一处是 360 行）都落在这段里
        /// </summary>
        public const int UnderlayRows = 400;

        /// <summary>
        /// 声明一块指定尺寸的舞台。宽或高超过 <see cref="NativeWidth"/> × <see cref="NativeHeight"/> 时，进入这块舞台的每一端都会按它的尺寸重新分配物块空间，
        /// 离开后换回原版的分配；重新分配会造成一次明显的卡顿，由加载画面盖住
        /// </summary>
        /// <param name="width">宽度（物块），不超过 <see cref="MaxWidth"/></param>
        /// <param name="height">高度（物块），不超过 <see cref="MaxHeight"/>；宽乘高不超过 <see cref="MaxArea"/></param>
        public ScenarioStage(int width, int height) {
            Width = width;
            Height = height;
        }

        /// <summary>宽度（物块）</summary>
        public int Width { get; }

        /// <summary>声明的高度（物块），即舞台内容占用的行数。物块空间实际分配的行数见 <see cref="PhysicalHeight"/></summary>
        public int Height { get; }

        /// <summary>
        /// 这块舞台实际占用的行数，也就是身在其中时的 <c>Main.maxTilesY</c>：平时等于 <see cref="Height"/>，
        /// <see cref="NoUnderworld"/> 时多出 <see cref="UnderlayRows"/> 行
        /// </summary>
        public int PhysicalHeight => Height + (NoUnderworld ? UnderlayRows : 0);

        /// <summary>舞台内容的范围（物块坐标）：左上角在原点，宽高是声明的尺寸，不含垫在下方的行</summary>
        public Rectangle Bounds => new(0, 0, Width, Height);

        /// <summary>这块舞台是否超出了原版固定分配的物块空间（需要重塑物块空间才能装下）</summary>
        public bool ExceedsNativeSpace => Width > NativeWidth || PhysicalHeight > NativeHeight;

        /// <summary>保存方式，默认长期保存</summary>
        public StagePersistence Persistence { get; init; } = StagePersistence.Persistent;

        /// <summary>生成版本号。长期保存的舞台在版本号与上次生成时不同时会重新生成，内容更新后递增它</summary>
        public int Version { get; init; }

        /// <summary>
        /// 这块舞台的显示名，生成时写进世界名（大地图标题等显示世界名的地方看到的就是它）；为空时用场景的类型名。
        /// 长期保存的舞台沿用生成那一次的语言
        /// </summary>
        public LocalizedText DisplayName { get; init; }

        /// <summary>
        /// 生成前写入 <c>Main.worldSurface</c> 的行号，决定地表与地下背景、天光、天空区域、雨区与低重力范围；
        /// 为空时取高度的 30%。生成步骤里可以再改
        /// </summary>
        public int? SurfaceLevel { get; init; }

        /// <summary>生成前写入 <c>Main.rockLayer</c> 的行号；为空时取高度的 45%（且不高于地表层）。生成步骤里可以再改</summary>
        public int? RockLevel { get; init; }

        /// <summary>
        /// 禁用地狱层。原版将物块空间底部约 200~360 行固定视为地狱（含区域、刷怪、背景、环境光、水蒸发与地图配色等），
        /// 矮舞台容易整体落入其中。设为 <see langword="true"/> 时框架在声明高度下方多分配 <see cref="UnderlayRows"/> 行空物块，
        /// 在声明底边下方铺一层石块防止液体渗漏，并将 <c>Main.bottomWorld</c> 保持在声明高度处，使原版地狱逻辑全部落在不可达区域内<br/>
        /// 生成步骤执行时 <c>Main.maxTilesY</c> 仍为声明高度；进入舞台后 <c>Main.maxTilesY</c> 为 <see cref="PhysicalHeight"/>，
        /// 运行期查询舞台范围应读取 <see cref="Bounds"/> 或 <c>Main.bottomWorld</c>
        /// </summary>
        public bool NoUnderworld { get; init; }

        /// <summary>生成种子；为空时由根世界标识与场景 Key 确定性派生，同一根世界内每次生成结果一致</summary>
        public int? Seed { get; init; }

        /// <summary>
        /// 舞台实际使用的随机种子（各端一致）：权威端在生成前或读档时确定，客户端随场景网络状态接收（早于激活）。
        /// 生成步骤与各端表现应读取此值，不要依赖客户端为空壳的 <c>Main.ActiveWorldFileData</c>
        /// </summary>
        public int ResolvedSeed { get; internal set; }

        /// <summary>生成步骤。不重写 <see cref="BuildPasses"/> 时由它提供；两者都没有时生成一块空舞台</summary>
        public Action<List<GenPass>> Passes { get; init; }

        /// <summary>
        /// 生成后是否先存盘再从文件读回（原版新建世界流程）。默认为 <see langword="false"/>：生成后直接从内存进入，
        /// 仅在生成前清空一次世界，保留生成步骤写入的物块、液体与各模组静态状态；各模组的 <c>SaveWorldData</c> / <c>OnWorldLoad</c> / <c>LoadWorldData</c> 在内存中完成。
        /// 一次性舞台因此全程不写盘，持久化舞台生成后正常存盘但不再读回。<br/>
        /// 若有模组在生成步骤中向列表追加条目、且在 <c>LoadWorldData</c> 中再次追加而只在 <c>ClearWorld</c> 清空，应改为赋值或在 <c>OnWorldLoad</c> 清空。<br/>
        /// 设为 <see langword="true"/> 则恢复存盘后重读：多一次世界清空，并经过原版读档整理（清除临时物块与非常驻 NPC）
        /// </summary>
        public bool LoadAfterGeneration { get; init; }

        /// <summary>
        /// 进入舞台时是否执行全图液体沉降。为空时自动判断：若整块舞台的规则设置了 <see cref="ScenarioRules.FreezeLiquids"/> 则跳过沉降，否则执行
        /// </summary>
        public bool? SettleLiquids { get; init; }

        /// <summary>
        /// 玩家死亡期间被带入舞台时，是否在抵达时直接于落点复活，默认为 <see langword="true"/>。为 <see langword="false"/> 时继续走复活倒计时并遵循目标舞台的复活规则
        /// </summary>
        public bool ReviveOnArrival { get; init; } = true;

        /// <summary>
        /// 从这块舞台回主世界、又没有指定落点时用的主世界锚点名；为空时回到离开主世界之前的位置。
        /// 要落在出生点（床位或世界出生点）填 <see cref="ScenarioAnchors.Spawn"/>
        /// </summary>
        public string ExitAnchor { get; init; }

        internal bool BindsRootWorld { get; private init; }

        /// <summary>收集生成步骤，默认调用 <see cref="Passes"/>。只在需要生成时由平台后端调用</summary>
        /// <param name="passes">按执行顺序填入的生成步骤</param>
        protected virtual void BuildPasses(List<GenPass> passes) => Passes?.Invoke(passes);

        internal void CollectPasses(List<GenPass> passes) => BuildPasses(passes);

        //种子仅权威端可确定（客户端无世界文件），随实例状态同步给客户端
        /// <inheritdoc/>
        protected override void NetSend(BinaryWriter writer) => writer.Write(ResolvedSeed);

        /// <inheritdoc/>
        protected override void NetReceive(BinaryReader reader) => ResolvedSeed = reader.ReadInt32();

        //根场景绑定菜单选中的世界文件，尺寸由文件决定
        internal static ScenarioStage ForRoot() => new(0, 0) { BindsRootWorld = true };

        internal string ValidateStage() {
            if (BindsRootWorld) {
                return null;
            }
            int physical = PhysicalHeight;
            if (Width <= 0 || Height <= 0 || Width > MaxWidth || physical > MaxHeight) {
                return NoUnderworld
                    ? $"stage size {Width}x{Height} (+{UnderlayRows} underlay rows) is outside 1..{MaxWidth} x 1..{MaxHeight}"
                    : $"stage size {Width}x{Height} is outside 1..{MaxWidth} x 1..{MaxHeight}";
            }
            if ((long)Width * physical > MaxArea) {
                return $"stage size {Width}x{physical} has more than {MaxArea} tiles";
            }
            if (ExceedsNativeSpace && !ScenarioPlatform.CanResizeTileSpace) {
                return $"stage size {Width}x{physical} needs a resized tile space (more than {NativeWidth}x{NativeHeight}), which is unavailable on this endpoint";
            }
            if (SurfaceLevel is int surface && (surface <= 0 || surface >= Height)) {
                return $"SurfaceLevel {surface} is outside 1..{Height - 1}";
            }
            if (RockLevel is int rock && (rock <= 0 || rock >= Height)) {
                return $"RockLevel {rock} is outside 1..{Height - 1}";
            }
            if (Scenario?.GetComponent<ScenarioAnchors>() is ScenarioAnchors anchors) {
                foreach (var pair in anchors.Points) {
                    if (pair.Value.X < 0 || pair.Value.Y < 0 || pair.Value.X >= Width || pair.Value.Y >= Height) {
                        return $"anchor '{pair.Key}' {pair.Value} is outside the stage";
                    }
                }
            }
            return null;
        }

        internal int ResolveSurfaceLevel() => SurfaceLevel ?? (int)(Height * 0.3);

        internal int ResolveRockLevel() => Math.Max(RockLevel ?? (int)(Height * 0.45), ResolveSurfaceLevel());

        //进入时是否沉降液体：优先采用显式配置，否则取作用于整块舞台的最后一个启用规则节点上的 FreezeLiquids 取反
        internal bool ResolveSettleLiquids() {
            if (SettleLiquids is bool declared) {
                return declared;
            }
            bool frozen = false;
            if (Scenario != null) {
                foreach (ScenarioNode node in Scenario.AllNodes) {
                    if (node is ScenarioRules { FreezeLiquids: bool value } rules && rules.ScopeArea == null && rules.EnabledInTree) {
                        frozen = value;
                    }
                }
            }
            return !frozen;
        }
    }
}
