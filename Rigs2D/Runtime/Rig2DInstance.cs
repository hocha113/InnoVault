using InnoVault.Rigs2D.Animation;
using InnoVault.Rigs2D.Data;
using InnoVault.Rigs2D.Solvers;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;

namespace InnoVault.Rigs2D.Runtime
{
    /// <summary>
    /// 2D 骨架的运行时实例：每个实体（NPC、弹幕、舞台预览等）各持一份
    /// <br/>每帧流程：<see cref="SetRoot"/>（传入已同步的根位姿）→ 调用方写入求解器目标 → <see cref="Step"/>
    /// （关键帧层 → 静息传播 → 各求解器按序求解并重传播子树）→ 读取骨骼位姿做判定或交 <see cref="Rig2DRenderer"/> 绘制
    /// <br/>联机说明：实例属于纯本地表现状态，不发送网络包；只读取已同步输入，相同输入在各端产出相同结果
    /// </summary>
    public sealed class Rig2DInstance
    {
        /// <summary>
        /// 来源资产（代码直建的实例也会有一个包装资产）
        /// </summary>
        public Vault2DRig Asset { get; }
        /// <summary>
        /// 当前绑定的定义（热重载后会换成新对象）
        /// </summary>
        public Rig2DDefinition Definition { get; private set; }
        /// <summary>
        /// 骨架名
        /// </summary>
        public string Name => Definition?.Name ?? string.Empty;
        /// <summary>
        /// 全部骨骼的世界位姿，下标同 <see cref="Rig2DDefinition.Bones"/>
        /// </summary>
        public Bone2D[] Bones { get; private set; } = [];
        /// <summary>
        /// 全部贴图件的运行时状态，下标同 <see cref="Rig2DDefinition.Pieces"/>
        /// </summary>
        public Piece2DState[] Pieces { get; private set; } = [];
        /// <summary>
        /// 全部带状件的运行时状态，下标同 <see cref="Rig2DDefinition.Ribbons"/>
        /// </summary>
        public Ribbon2DState[] Ribbons { get; private set; } = [];
        /// <summary>
        /// 全部网格件的运行时状态，下标同 <see cref="Rig2DDefinition.Meshes"/>
        /// </summary>
        public Mesh2DState[] Meshes { get; private set; } = [];
        /// <summary>
        /// 求解器实例，下标同 <see cref="Rig2DDefinition.Solvers"/>；创建失败的槽位为 <see langword="null"/>
        /// </summary>
        public Rig2DSolver[] Solvers { get; private set; } = [];
        /// <summary>
        /// 关键帧播放头（姿态层，在求解之前写入局部覆盖）
        /// </summary>
        public Rig2DClipPlayer Animation { get; }
        /// <summary>
        /// 通道值（定义包含 <c>channels</c> 时非空）：调用方与动画层写入这里，<see cref="Step"/> 按绑定同步到骨骼、求解器、贴图件、带状件、网格件或根变换
        /// </summary>
        public Rig2DChannels Channels { get; }
        /// <summary>
        /// 分层动画机（底姿 → 招式 / 姿态层 → 交叉淡化 → 通道）；创建第一层时自动启用
        /// </summary>
        public Rig2DAnimator Animator { get; }
        /// <summary>
        /// 通道空间 <see cref="Channel2DSpace.Anchor"/> 的世界原点（例如脚下地面参考点）。
        /// 未设置时回落为 <see cref="RootPosition"/>；若根位置本身绑定在锚点空间上须先显式设置，否则按世界原点计算以防根位置自引用漂移
        /// </summary>
        public Vector2 Anchor {
            get => hasAnchor ? anchor : RootPosition;
            set {
                anchor = value;
                hasAnchor = true;
            }
        }
        /// <summary>
        /// 是否设置过 <see cref="Anchor"/>
        /// </summary>
        public bool HasAnchor => hasAnchor;

        /// <summary>
        /// 角色系转角（弧度，屏幕顺时针为正，默认 0）：整副姿态绕锚点的刚性转角。
        /// 锚点 / 根 / 骨骼空间中不随骨转的通道偏移及通道驱动的根朝向都会叠加此角度，朝向系角量（持械角、趾角、体态前倾、按角换帧）也会据此换算，
        /// 使角色在击飞、翻滚或平躺旋转时脚目标与握点随之转动，而世界空间量（重力方向的柔性链、世界参考方向）不受影响。
        /// 若调用方直接写入根朝向需自行叠加该角；整身刚体（<see cref="Physics.Rig2DBody"/>）会每帧更新此属性
        /// </summary>
        public float FrameRotation { get; set; }

        /// <summary>
        /// 骨架级受击反应层：按衰减推力场将冲量分配到骨链与肢体末端（阻尼弹簧叠加），顿帧期间仅累积速度、恢复推进后释放
        /// </summary>
        public Physics.Rig2DReactions Reactions { get; }

        /// <summary>
        /// 挂载在这副骨架上的整身刚体（<see cref="Physics.Rig2DBody"/> 构造时自动登记，调试叠层据此绘制刚体）
        /// </summary>
        public Physics.Rig2DBody Body { get; internal set; }

        /// <summary>
        /// 调试叠层用的显示变换（骨架空间 → 世界）：骨架在画布空间求解、合成阶段才映射到世界的调用方可设置此委托，
        /// 使 <c>/vaultdebug</c> 叠层将骨线绘制在合成后的屏幕位置；<see langword="null"/> 表示骨架空间即世界空间
        /// </summary>
        public Func<Vector2, Vector2> DebugTransform { get; set; }

        /// <summary>
        /// 次级运动（<see cref="Rig2DSolver.IsSecondary"/> 的柔性链）的时间倍率：正常帧步长为 dt × 倍率
        /// </summary>
        public float SecondaryTimeScale { get; set; } = 1f;
        /// <summary>
        /// 顿帧时（<c>Step(0)</c>，本体定格）柔性链继续推进的速率（帧 / 帧，再乘 <see cref="SecondaryTimeScale"/>）：
        /// 0 表示同步静止；小于 1 的正值（如 0.2）可在本体定格期间让尾羽或衣带等柔性链继续缓慢摆动
        /// </summary>
        public float HoldSecondaryRate { get; set; }

        /// <summary>
        /// 整体倍率：骨长、偏移、贴图尺寸同乘（战斗端每帧取宿主 <c>NPC.scale</c>，图鉴端保持 1）
        /// </summary>
        public float Scale { get; set; } = 1f;
        /// <summary>
        /// 确定性种子：装饰性相位偏移的唯一来源，各端一致
        /// </summary>
        public float Seed { get; set; }
        /// <summary>
        /// 累计帧时间（由 <see cref="Step"/> 推进）
        /// </summary>
        public float Time { get; set; }
        /// <summary>
        /// 骨架级镜像（朝向翻转）：沿根朝向轴反射整副骨架，每根继承旋转的骨骼其局部偏移的侧向分量与局部旋转取反，
        /// 全部贴图件沿骨轴镜像，求解器的局部极性参数（肘向 / 卷向 / 弓向）跟着翻；
        /// <c>InheritRotation = false</c> 的世界绝对角骨骼不受影响（重力向的骨骼翻身后仍朝下）
        /// <br/>侧视生物的惯例：<c>SetRoot(pos, dir &gt; 0 ? rot : rot + π)</c> 再 <c>Mirrored = dir &lt; 0</c>。
        /// 值变化时下一次 <see cref="Step"/> 默认整副 <see cref="Snap"/>（见 <see cref="SnapOnMirrorChange"/>）
        /// </summary>
        public bool Mirrored {
            get => mirrored;
            set {
                if (mirrored != value) {
                    mirrored = value;
                    mirrorDirty = true;
                }
            }
        }
        /// <summary>
        /// 镜像符号：<see cref="Mirrored"/> 为 +1 / −1，求解器把局部极性乘上它
        /// </summary>
        public float MirrorSign => mirrored ? -1f : 1f;
        /// <summary>
        /// <see cref="Mirrored"/> 变化时是否在下一次 <see cref="Step"/> 硬重建（默认开；关掉则各求解器从翻转后的静息姿态自行收敛）
        /// </summary>
        public bool SnapOnMirrorChange { get; set; } = true;
        /// <summary>
        /// 根位置（世界）
        /// </summary>
        public Vector2 RootPosition { get; set; }
        /// <summary>
        /// 根朝向（弧度）
        /// </summary>
        public float RootRotation { get; set; }
        /// <summary>
        /// 根位姿单帧位移超过此值（乘 Scale）即整副硬重建；初值取定义
        /// </summary>
        public float SnapDistance { get; set; }
        /// <summary>
        /// 是否已完成首次求解
        /// </summary>
        public bool Built { get; private set; }
        /// <summary>
        /// 是否参与调试叠层（舞台坐标下的图鉴实例应关掉）
        /// </summary>
        public bool DebugVisible { get; set; } = true;
        /// <summary>
        /// 最近一次 <see cref="Step"/> 的游戏帧号
        /// </summary>
        public uint LastStepTick { get; private set; }

        /// <summary>
        /// 声明式句柄是否全部就位：<see cref="Bind"/> 过且定义有效、每个标记成员都命中；未 <see cref="Bind"/> 时为假
        /// </summary>
        public bool Bound { get; private set; }
        /// <summary>
        /// 最近一次绑定的问题清单（成功为空）
        /// </summary>
        public IReadOnlyList<string> BindErrors => bindErrors;

        private int boundVersion;
        private object bindTarget;
        private Action<Rig2DInstance> bindCallback;
        private readonly List<string> bindErrors = [];
        private bool[] externalDriven = [];
        private bool[] solverDriven = [];
        private bool[] solverRan = [];
        private float[] localRotation = [];
        private Vector2[] localOffset = [];
        private bool[] hasLocalOffset = [];
        private float[] localLength = [];
        //受击反应层写的逐骨附加世界角（缺省全零，传播时加在局部角之后）与根的附加位移
        internal float[] reactionRotation = [];
        internal Vector2 reactionRootOffset;
        private int[] pieceOrder = [];
        private int[] ribbonOrder = [];
        private int[] meshOrder = [];
        private int[] walkStack = [];
        private Vector2 lastRootPos;
        private bool hasLastRoot;
        private bool mirrored;
        private bool mirrorDirty;
        private Vector2 anchor;
        private bool hasAnchor;
        //通道 → 求解器的推送表：每个求解器一张 (通道, 属性号, 是否空间量)；推送序号保证一帧只推一次
        private SolverChannelLink[][] solverLinks = [];
        private uint[] solverPushSerial = [];
        private uint stepSerial;
        //每骨最近一次被求解器解出时的求解轮次：同一轮里排在后面的求解器据此从前者的解续写
        private uint[] solvedSerial = [];

        private struct SolverChannelLink
        {
            public int Channel;
            public int Property;
            public bool Spatial;
        }

        internal Rig2DInstance(Vault2DRig asset, float seed) {
            Asset = asset;
            Seed = seed;
            Animation = new Rig2DClipPlayer(this);
            Channels = new Rig2DChannels(this);
            Reactions = new Physics.Rig2DReactions(this);
            BindDefinition(asset.Definition, asset.Version);
            Animator = new Rig2DAnimator(this);
        }

        //==================== 绑定 ====================

        private void BindDefinition(Rig2DDefinition def, int version) {
            Definition = def;
            boundVersion = version;
            int n = def?.BoneCount ?? 0;
            Bones = new Bone2D[n];
            externalDriven = new bool[n];
            solverDriven = new bool[n];
            solvedSerial = new uint[n];
            localRotation = new float[n];
            localOffset = new Vector2[n];
            hasLocalOffset = new bool[n];
            localLength = new float[n];
            reactionRotation = new float[n];
            walkStack = new int[Math.Max(n, 1)];
            Array.Fill(localRotation, float.NaN);
            Array.Fill(localLength, float.NaN);

            int pc = def?.Pieces.Count ?? 0;
            Pieces = new Piece2DState[pc];
            pieceOrder = new int[pc];
            for (int i = 0; i < pc; i++) {
                Pieces[i] = Piece2DState.FromDef(def.Pieces[i]);
                pieceOrder[i] = i;
            }

            int rc = def?.Ribbons.Count ?? 0;
            Ribbons = new Ribbon2DState[rc];
            ribbonOrder = new int[rc];
            for (int i = 0; i < rc; i++) {
                Ribbons[i] = Ribbon2DState.FromDef(def.Ribbons[i]);
                ribbonOrder[i] = i;
            }

            int mc = def?.Meshes.Count ?? 0;
            Meshes = new Mesh2DState[mc];
            meshOrder = new int[mc];
            for (int i = 0; i < mc; i++) {
                Meshes[i] = Mesh2DState.FromDef(def.Meshes[i]);
                meshOrder[i] = i;
            }

            int sc = def?.Solvers.Count ?? 0;
            Solvers = new Rig2DSolver[sc];
            solverRan = new bool[sc];
            for (int i = 0; i < sc; i++) {
                Solvers[i] = CreateSolver(def.Solvers[i], i);
            }
            for (int i = 0; i < sc; i++) {
                Solvers[i]?.PostBind();
            }
            SnapDistance = def?.SnapDistance ?? 340f;
            Built = false;
            hasLastRoot = false;
            Channels.Rebuild(def);
            BuildChannelLinks();
            Animator?.Rebuild(def);
            Reactions?.Rebuild();
        }

        private Rig2DSolver CreateSolver(Solver2DDef sd, int slot) {
            Rig2DSolver s = Rig2DSolverRegistry.Create(sd.Type);
            if (s == null) {
                Rig2DPlatform.LogError($"[Rig2D:{Name}]", $"unknown solver type '{sd.Type}' for '{sd.Name}'");
                return null;
            }
            s.Slot = slot;
            try {
                s.Bind(this, sd);
            } catch (Exception ex) {
                Rig2DPlatform.LogError($"[Rig2D:{Name}/{sd.Name}]", $"solver configure failed: {ex.Message}");
                return null;
            }
            return s;
        }

        /// <summary>
        /// 热重载入口：拓扑一致就原地换参（骨骼位姿与求解器状态保留），否则整副重建
        /// </summary>
        internal void Rebind(Rig2DDefinition def, int version) {
            if (def == null) {
                return;
            }
            if (Definition != null && Definition.SameTopology(def)) {
                Definition = def;
                boundVersion = version;
                SnapDistance = def.SnapDistance;
                for (int i = 0; i < Solvers.Length; i++) {
                    if (Solvers[i] == null) {
                        Solvers[i] = CreateSolver(def.Solvers[i], i);
                        continue;
                    }
                    try {
                        Solvers[i].Bind(this, def.Solvers[i]);
                    } catch (Exception ex) {
                        Rig2DPlatform.LogError($"[Rig2D:{Name}/{def.Solvers[i].Name}]", $"solver reconfigure failed: {ex.Message}");
                    }
                }
                for (int i = 0; i < Solvers.Length; i++) {
                    Solvers[i]?.PostBind();
                }
                for (int i = 0; i < Pieces.Length; i++) {
                    //层序键随新定义更新，其余运行时状态由调用方逐帧写入并予以保留
                    Pieces[i].SortKey = def.Pieces[i].Layer;
                }
                for (int i = 0; i < Ribbons.Length; i++) {
                    Ribbons[i].SortKey = def.Ribbons[i].Layer;
                }
                for (int i = 0; i < Meshes.Length; i++) {
                    Meshes[i].SortKey = def.Meshes[i].Layer;
                }
                Channels.Rebuild(def);
                BuildChannelLinks();
                Animator?.Rebuild(def);
                Reactions?.ApplyDefinition();
                ApplyBinding();
                return;
            }
            BindDefinition(def, version);
            ApplyBinding();
        }

        /// <summary>
        /// 声明式句柄绑定：把 <paramref name="target"/> 上标了 <see cref="Rig2DBoneAttribute"/> /
        /// <see cref="Rig2DPieceAttribute"/> / <see cref="Rig2DSolverAttribute"/> 的实例成员按名填好，
        /// 之后每次热重载重绑（<see cref="Step"/> 内发现定义版本变化）自动重填
        /// <br/>全部命中且定义有效时 <see cref="Bound"/> 为真并回调 <paramref name="onBound"/>；一次性配置
        /// （求解器开关、事件回调、贴图覆写）放在回调中，重绑后会自动重跑
        /// <br/>缺名或类型不符不抛异常：下标写 <c>-1</c>、引用写 <see langword="null"/>，<see cref="Bound"/> 为假，
        /// 问题汇总进 <see cref="BindErrors"/> 并合并记一条日志；定义为空（资产未加载）时静默为假
        /// </summary>
        /// <param name="target">持有标记成员的对象（通常为调用方自身）</param>
        /// <param name="onBound">每次成功绑定后的回调</param>
        /// <returns>本次是否全部就位</returns>
        public bool Bind(object target, Action<Rig2DInstance> onBound = null) {
            bindTarget = target;
            bindCallback = onBound;
            ApplyBinding();
            return Bound;
        }

        private void ApplyBinding() {
            if (bindTarget == null) {
                return;
            }
            bindErrors.Clear();
            if (Definition == null || Bones.Length == 0) {
                Bound = false;
                bindErrors.Add("definition is empty");
                return;
            }
            Bound = Rig2DBinder.Apply(this, bindTarget, bindErrors);
            if (!Bound) {
                Rig2DPlatform.LogError($"[Rig2D:{Name}:bind:{bindTarget.GetType().Name}]",
                    $"binding {bindTarget.GetType().Name} to rig '{Name}' has {bindErrors.Count} problem(s): {string.Join("; ", bindErrors)}");
                return;
            }
            try {
                bindCallback?.Invoke(this);
            } catch (Exception ex) {
                Rig2DPlatform.LogError($"[Rig2D:{Name}:bind:{bindTarget.GetType().Name}]", $"onBound callback threw: {ex}");
            }
        }

        //==================== 查询 ====================

        /// <summary>
        /// 按名查骨骼索引，缺失 <c>-1</c>
        /// </summary>
        public int Bone(string name) => Definition?.BoneIndex(name) ?? -1;

        /// <summary>
        /// 取骨骼引用
        /// </summary>
        public ref Bone2D BoneRef(int index) => ref Bones[index];

        /// <summary>
        /// 按名取骨骼（缺失返回默认值）
        /// </summary>
        public Bone2D GetBone(string name) {
            int i = Bone(name);
            return i >= 0 ? Bones[i] : default;
        }

        /// <summary>
        /// 某骨骼的静息长度（含 Scale 与长度覆写）
        /// </summary>
        public float RestLength(int bone) {
            float len = float.IsNaN(localLength[bone]) ? Definition.Bones[bone].Length : localLength[bone];
            return len * Scale;
        }

        /// <summary>
        /// 按父骨骼当前位姿算出的静息近端位置（不写入）。求解器用它取锚点：
        /// 被求解器接管的骨骼不参与静息传播，其 <c>Pos</c> 字段保存的是上一帧解，锚点必须从父骨骼现算
        /// </summary>
        public Vector2 RestPosition(int bone) {
            Bone2DDef d = Definition.Bones[bone];
            Vector2 anchor;
            float parDir;
            if (d.ParentIndex < 0) {
                anchor = RootPosition + reactionRootOffset;
                parDir = RootRotation;
            }
            else {
                ref Bone2D p = ref Bones[d.ParentIndex];
                anchor = d.AtParentTip ? p.Tip : p.Pos;
                parDir = p.Dir;
            }
            Vector2 off = hasLocalOffset[bone] ? localOffset[bone] : d.Offset;
            //镜像：侧向分量取反（局部系 y 沿父骨骼 Side）
            float offY = off.Y * MirrorSign;
            float cos = (float)Math.Cos(parDir);
            float sin = (float)Math.Sin(parDir);
            return new Vector2(
                anchor.X + (cos * off.X - sin * offY) * Scale,
                anchor.Y + (sin * off.X + cos * offY) * Scale);
        }

        /// <summary>
        /// 按父骨骼当前位姿算出的静息轴向（不写入）
        /// </summary>
        public float RestDirection(int bone) {
            Bone2DDef d = Definition.Bones[bone];
            float parDir = d.ParentIndex < 0 ? RootRotation : Bones[d.ParentIndex].Dir;
            float rot = float.IsNaN(localRotation[bone]) ? d.Rotation : localRotation[bone];
            //镜像只翻继承旋转的骨骼；世界绝对角骨骼保持原角。受击反应是世界角增量，不乘镜像符号
            return (d.InheritRotation ? parDir + rot * MirrorSign : rot) + reactionRotation[bone];
        }

        /// <summary>
        /// 按名取求解器，缺失 <see langword="null"/>
        /// </summary>
        public Rig2DSolver Solver(string name) {
            int i = Definition?.SolverIndex(name) ?? -1;
            return i >= 0 && i < Solvers.Length ? Solvers[i] : null;
        }

        /// <summary>
        /// 按名取指定类型的求解器；缺失或类型不符返回 <see langword="null"/>
        /// </summary>
        public T Solver<T>(string name) where T : Rig2DSolver => Solver(name) as T;

        /// <summary>
        /// 取第一个指定类型的求解器
        /// </summary>
        public T Solver<T>() where T : Rig2DSolver {
            for (int i = 0; i < Solvers.Length; i++) {
                if (Solvers[i] is T t) {
                    return t;
                }
            }
            return null;
        }

        /// <summary>
        /// 按名查贴图件索引（件名或骨骼名），缺失 <c>-1</c>
        /// </summary>
        public int Piece(string name) => Definition?.PieceIndex(name) ?? -1;

        /// <summary>
        /// 取贴图件状态引用
        /// </summary>
        public ref Piece2DState PieceRef(int index) => ref Pieces[index];

        /// <summary>
        /// 按名取贴图件状态引用；缺失时抛出（件名在开发期就该对上）
        /// </summary>
        public ref Piece2DState PieceRef(string name) {
            int i = Piece(name);
            if (i < 0) {
                throw new ArgumentException($"Rig2D '{Name}' has no piece '{name}'");
            }
            return ref Pieces[i];
        }

        /// <summary>
        /// 把全部贴图件状态重置为设计值
        /// </summary>
        public void ResetPieceStates() {
            for (int i = 0; i < Pieces.Length; i++) {
                Pieces[i] = Piece2DState.FromDef(Definition.Pieces[i]);
            }
        }

        /// <summary>
        /// 按名查带状件索引（件名或其首骨名），缺失 <c>-1</c>
        /// </summary>
        public int Ribbon(string name) => Definition?.RibbonIndex(name) ?? -1;

        /// <summary>
        /// 取带状件状态引用
        /// </summary>
        public ref Ribbon2DState RibbonRef(int index) => ref Ribbons[index];

        /// <summary>
        /// 按名取带状件状态引用；缺失时抛出（件名在开发期就该对上）
        /// </summary>
        public ref Ribbon2DState RibbonRef(string name) {
            int i = Ribbon(name);
            if (i < 0) {
                throw new ArgumentException($"Rig2D '{Name}' has no ribbon '{name}'");
            }
            return ref Ribbons[i];
        }

        /// <summary>
        /// 把全部带状件状态重置为设计值
        /// </summary>
        public void ResetRibbonStates() {
            for (int i = 0; i < Ribbons.Length; i++) {
                Ribbons[i] = Ribbon2DState.FromDef(Definition.Ribbons[i]);
            }
        }

        /// <summary>
        /// 按名查网格件索引（件名或其宿主骨名），缺失 <c>-1</c>
        /// </summary>
        public int Mesh(string name) => Definition?.MeshIndex(name) ?? -1;

        /// <summary>
        /// 取网格件状态引用
        /// </summary>
        public ref Mesh2DState MeshRef(int index) => ref Meshes[index];

        /// <summary>
        /// 按名取网格件状态引用；缺失时抛出（件名在开发期就该对上）
        /// </summary>
        public ref Mesh2DState MeshRef(string name) {
            int i = Mesh(name);
            if (i < 0) {
                throw new ArgumentException($"Rig2D '{Name}' has no mesh '{name}'");
            }
            return ref Meshes[i];
        }

        /// <summary>
        /// 把全部网格件状态重置为设计值
        /// </summary>
        public void ResetMeshStates() {
            for (int i = 0; i < Meshes.Length; i++) {
                Meshes[i] = Mesh2DState.FromDef(Definition.Meshes[i]);
            }
        }

        //==================== 写入 ====================

        /// <summary>
        /// 写入根位姿（每帧在 <see cref="Step"/> 之前）
        /// </summary>
        public void SetRoot(Vector2 position, float rotation) {
            RootPosition = position;
            RootRotation = rotation;
        }

        /// <summary>
        /// 直接给某骨骼写世界位姿（本帧不再被静息传播覆盖），并立即重传播其子树
        /// <br/>用于调用方自行计算的世界位姿（例如平滑后的局部部件朝向）；每帧需要覆盖时需每帧调用，标记在 <see cref="Step"/> 末尾清除
        /// </summary>
        public void SetBoneWorld(int bone, Vector2 pos, float dir) {
            ref Bone2D b = ref Bones[bone];
            b.Pos = pos;
            b.Dir = dir;
            externalDriven[bone] = true;
            PropagateDescendants(bone);
        }

        /// <summary>
        /// 直接给某骨骼写世界位姿与长度
        /// </summary>
        public void SetBoneWorld(int bone, Vector2 pos, float dir, float length) {
            ref Bone2D b = ref Bones[bone];
            b.Pos = pos;
            b.Dir = dir;
            b.Length = length;
            externalDriven[bone] = true;
            PropagateDescendants(bone);
        }

        /// <summary>
        /// 用两点直接给骨骼写入世界位姿：近端位于 <paramref name="from"/>、尖端指向 <paramref name="to"/>，长度取两点距离
        /// （常用于调用方在 <see cref="Step"/> 之后摆正脚掌或末端骨骼）
        /// <br/>两点重合时保持当前轴向，长度写 0；<paramref name="keepRestLength"/> 为真时长度改取静息长（只借方向，不拉伸）
        /// <br/><paramref name="syncLocal"/> 为真时把算出的轴向同步进局部静息旋转覆写（世界绝对角骨骼写世界角，继承旋转的骨骼写相对父骨骼的差角），
        /// 这样下一次硬重建 / 传播时该骨不会退回定义角
        /// </summary>
        public void SetBoneWorld(int bone, Vector2 from, Vector2 to, bool keepRestLength = false, bool syncLocal = true) {
            ref Bone2D b = ref Bones[bone];
            Vector2 d = to - from;
            float len = d.Length();
            float dir = len > 0.0001f ? (float)Math.Atan2(d.Y, d.X) : b.Dir;
            if (syncLocal) {
                Bone2DDef def = Definition.Bones[bone];
                if (def.InheritRotation) {
                    float parDir = def.ParentIndex < 0 ? RootRotation : Bones[def.ParentIndex].Dir;
                    localRotation[bone] = MathHelper.WrapAngle(dir - parDir) * MirrorSign;
                }
                else {
                    localRotation[bone] = dir;
                }
            }
            b.Pos = from;
            b.Dir = dir;
            b.Length = keepRestLength ? RestLength(bone) : len;
            externalDriven[bone] = true;
            PropagateDescendants(bone);
        }

        /// <summary>
        /// 覆写某骨骼的局部静息旋转（持久，直到 <see cref="ClearBoneOverrides"/> / <see cref="ClearBoneLocalRotation"/>）
        /// </summary>
        public void SetBoneLocalRotation(int bone, float rotation) => localRotation[bone] = rotation;

        /// <summary>
        /// 覆写某骨骼的局部偏移（持久）
        /// </summary>
        public void SetBoneLocalOffset(int bone, Vector2 offset) {
            localOffset[bone] = offset;
            hasLocalOffset[bone] = true;
        }

        /// <summary>
        /// 覆写某骨骼的静息长度（持久，Scale 为 1 的量）
        /// </summary>
        public void SetBoneLocalLength(int bone, float length) => localLength[bone] = length;

        /// <summary>
        /// 清除某骨骼的全部局部覆写，回到定义值
        /// </summary>
        public void ClearBoneOverrides(int bone) {
            localRotation[bone] = float.NaN;
            hasLocalOffset[bone] = false;
            localLength[bone] = float.NaN;
        }

        /// <summary>
        /// 只清除某骨骼的局部旋转覆写（偏移 / 长度覆写保留）
        /// </summary>
        public void ClearBoneLocalRotation(int bone) => localRotation[bone] = float.NaN;

        /// <summary>
        /// 只清除某骨骼的局部偏移覆写
        /// </summary>
        public void ClearBoneLocalOffset(int bone) => hasLocalOffset[bone] = false;

        /// <summary>
        /// 只清除某骨骼的静息长度覆写
        /// </summary>
        public void ClearBoneLocalLength(int bone) => localLength[bone] = float.NaN;

        /// <summary>
        /// 当前生效的局部旋转（覆写或定义值）
        /// </summary>
        public float LocalRotation(int bone) => float.IsNaN(localRotation[bone]) ? Definition.Bones[bone].Rotation : localRotation[bone];

        /// <summary>
        /// 当前生效的局部偏移（覆写或定义值，Scale 为 1 的量）
        /// </summary>
        public Vector2 LocalOffset(int bone) => hasLocalOffset[bone] ? localOffset[bone] : Definition.Bones[bone].Offset;

        //==================== 求解 ====================

        /// <summary>
        /// 推进一帧
        /// </summary>
        /// <param name="dt">帧步长（60fps 基准，1 = 一帧）</param>
        public void Step(float dt = 1f) {
            //版本检查必须先于空定义判定：资产首次加载失败（JSON 错误或源文件稍后保存）后创建的实例定义为空，
            //热重载修复文件时仍需在此重绑新定义，否则空实例永远无法恢复
            if (Asset != null && Asset.Version != boundVersion) {
                Rebind(Asset.Definition, Asset.Version);
            }
            if (Definition == null || Bones.Length == 0) {
                return;
            }
            Time += dt;
            if (Animator.Enabled && !Animator.EvaluatedSinceStep) {
                Animator.Evaluate(dt);
            }
            Animation.Advance(dt);
            Animation.Apply();
            ApplyChannelBindings();
            RefreshSolverDriven();
            //推进受击弹簧（顿帧 dt = 0 时仅累积冲量而不推进回弹），并写出逐骨附加角与肢体目标偏移
            Reactions.Advance(dt);

            //镜像切换：先让求解器清掉带极性的迟滞量，再按需整副硬重建
            bool mirrorSnap = false;
            if (mirrorDirty) {
                mirrorDirty = false;
                for (int i = 0; i < Solvers.Length; i++) {
                    Solvers[i]?.OnMirrorChanged();
                }
                mirrorSnap = SnapOnMirrorChange;
            }

            float snapDist = SnapDistance * Math.Max(Scale, 0.01f);
            bool teleport = hasLastRoot && Vector2.DistanceSquared(lastRootPos, RootPosition) > snapDist * snapDist;
            bool snapped = !Built || teleport || mirrorSnap;
            if (snapped) {
                SnapCore();
            }
            else {
                PropagateAll(skipSolverDriven: true);
            }
            RunSolvers(dt);
            UpdateFrameBy(snapped);

            Array.Clear(externalDriven);
            lastRootPos = RootPosition;
            hasLastRoot = true;
            Animator.EvaluatedSinceStep = false;
            LastStepTick = Rig2DPlatform.Tick;
            Rig2DPlatform.Stepped?.Invoke(this);
        }

        /// <summary>
        /// 硬重建：静息传播全部骨骼，再让每个求解器从静息姿态直接摆好
        /// </summary>
        public void Snap() {
            if (Asset != null && Asset.Version != boundVersion) {
                Rebind(Asset.Definition, Asset.Version);
            }
            if (Definition == null || Bones.Length == 0) {
                return;
            }
            if (mirrorDirty) {
                mirrorDirty = false;
                for (int i = 0; i < Solvers.Length; i++) {
                    Solvers[i]?.OnMirrorChanged();
                }
            }
            ApplyChannelBindings();
            RefreshSolverDriven();
            SnapCore();
            UpdateFrameBy(true);
            lastRootPos = RootPosition;
            hasLastRoot = true;
        }

        //按角换帧：求解之后按骨角 / 相对角 / 通道值分桶选帧；迟滞防止阈值附近逐帧来回跳（硬重建时直接取当前桶）
        private void UpdateFrameBy(bool snap) {
            Rig2DDefinition def = Definition;
            for (int i = 0; i < Pieces.Length; i++) {
                Piece2DFrameBy fb = def.Pieces[i].FrameBy;
                if (fb == null || fb.Thresholds == null || fb.Thresholds.Length == 0) {
                    continue;
                }
                float v;
                switch (fb.Source) {
                    case Piece2DFrameSource.Channel:
                        if (fb.ChannelIndex < 0) {
                            continue;
                        }
                        v = Channels.Get(fb.ChannelIndex);
                        break;
                    case Piece2DFrameSource.Relative: {
                            if (fb.BoneIndex < 0) {
                                continue;
                            }
                            float refDir = fb.RefIndex >= 0 ? Bones[fb.RefIndex].Dir : RootRotation;
                            v = MathHelper.WrapAngle(Bones[fb.BoneIndex].Dir - refDir) * MirrorSign;
                            break;
                        }
                    default: {
                            if (fb.BoneIndex < 0) {
                                continue;
                            }
                            //朝向系角量按角色系量：整身转过去时换帧不跟着乱跳
                            float d = Bones[fb.BoneIndex].Dir - FrameRotation;
                            v = MathHelper.WrapAngle(mirrored ? MathHelper.Pi - d : d);
                            break;
                        }
                }
                float[] th = fb.Thresholds;
                int bucket = 0;
                while (bucket < th.Length && v >= th[bucket]) {
                    bucket++;
                }
                ref Piece2DState st = ref Pieces[i];
                int cur = st.FrameBucket;
                if (!snap && cur >= 0 && cur <= th.Length && fb.Hysteresis > 0f) {
                    if (bucket > cur && v < th[cur] + fb.Hysteresis) {
                        bucket = cur;
                    }
                    else if (bucket < cur && v >= th[cur - 1] - fb.Hysteresis) {
                        bucket = cur;
                    }
                }
                st.FrameBucket = bucket;
                st.Frame = fb.Map != null && bucket < fb.Map.Length ? fb.Map[bucket] : bucket;
            }
        }

        private void SnapCore() {
            PropagateAll(skipSolverDriven: false);
            stepSerial++;
            for (int i = 0; i < Solvers.Length; i++) {
                Rig2DSolver s = Solvers[i];
                if (s == null || !s.Enabled) {
                    MarkSolverRan(i, false);
                    continue;
                }
                PushSolverChannels(i);
                s.Snap();
                MarkSolverRan(i, true);
                PropagateAfterSolver(s);
            }
            Built = true;
        }

        private void RunSolvers(float dt) {
            stepSerial++;
            float secondaryDt = (dt > 0f ? dt : HoldSecondaryRate) * SecondaryTimeScale;
            for (int i = 0; i < Solvers.Length; i++) {
                Rig2DSolver s = Solvers[i];
                if (s == null || !s.Enabled) {
                    MarkSolverRan(i, false);
                    continue;
                }
                //停用后重新启用：先让它从骨骼当前位姿重新播种，再续算
                if (i < solverRan.Length && !solverRan[i]) {
                    s.OnEnabled();
                }
                PushSolverChannels(i);
                s.Step(s.IsSecondary ? secondaryDt : dt);
                MarkSolverRan(i, true);
                PropagateAfterSolver(s);
            }
        }

        //==================== 通道 ====================

        /// <summary>
        /// 按名取姿态库条目（全体实例共享，只读；要改先复制到自己的缓冲）。缺失 <see langword="null"/>
        /// </summary>
        public Rig2DPose Pose(string name) => Definition?.PoseValue(Definition.PoseIndex(name));

        /// <summary>
        /// 按索引取姿态库条目
        /// </summary>
        public Rig2DPose Pose(int index) => Definition?.PoseValue(index);

        /// <summary>
        /// 新建一副取通道缺省值的姿态缓冲（绑在当前定义上）
        /// </summary>
        public Rig2DPose NewPose() => new(Definition);

        //绑定到求解器的通道：建表时让求解器认领属性名，不认得的记日志
        private void BuildChannelLinks() {
            int sc = Solvers.Length;
            solverLinks = new SolverChannelLink[sc][];
            solverPushSerial = new uint[sc];
            if (Definition == null) {
                return;
            }
            List<SolverChannelLink>[] lists = new List<SolverChannelLink>[sc];
            List<Channel2DDef> channels = Definition.Channels;
            for (int c = 0; c < channels.Count; c++) {
                Channel2DBind b = channels[c].Bind;
                if (b == null || b.Target != Channel2DTarget.Solver) {
                    continue;
                }
                int si = b.TargetIndex;
                if (si < 0 || si >= sc || Solvers[si] == null) {
                    continue;
                }
                int prop = Solvers[si].ChannelProperty(b.Prop, out bool spatial);
                if (prop < 0) {
                    Rig2DPlatform.LogError($"[Rig2D:{Name}/{Solvers[si].Name}]",
                        $"channel '{channels[c].Name}': solver {Solvers[si].TypeName} has no channel property '{b.Prop}'");
                    continue;
                }
                (lists[si] ??= []).Add(new SolverChannelLink {
                    Channel = c,
                    Property = prop,
                    Spatial = spatial || b.HasSpace,
                });
            }
            for (int i = 0; i < sc; i++) {
                solverLinks[i] = lists[i]?.ToArray();
            }
        }

        /// <summary>
        /// 把绑定到该求解器的通道推进去（每轮求解每个求解器只推一次）。实例在求解器解算 / 硬重建前自动调用；
        /// 作为目标源的求解器被上游询问时也应先调它，保证拿到本帧的通道值
        /// </summary>
        public void PushSolverChannels(Rig2DSolver solver) {
            if (solver != null && solver.Rig == this) {
                PushSolverChannels(solver.Slot);
            }
        }

        private void PushSolverChannels(int i) {
            if ((uint)i >= (uint)solverLinks.Length || solverPushSerial[i] == stepSerial) {
                return;
            }
            solverPushSerial[i] = stepSerial;
            SolverChannelLink[] links = solverLinks[i];
            Rig2DSolver s = Solvers[i];
            if (links == null || s == null) {
                return;
            }
            List<Channel2DDef> channels = Definition.Channels;
            for (int k = 0; k < links.Length; k++) {
                SolverChannelLink l = links[k];
                Channel2DBind b = channels[l.Channel].Bind;
                Vector2 v = Channels.GetVector(l.Channel);
                s.SetChannel(l.Property, l.Spatial ? ResolveSpatial(b, v, l.Channel, forRoot: false) : v * b.Scale);
            }
        }

        /// <summary>
        /// 空间量换算：原点 + (旋转(值 × 倍率 + 偏移) × Scale + 世界偏移)；世界空间不乘 Scale、不镜像
        /// </summary>
        private Vector2 ResolveSpatial(Channel2DBind b, Vector2 value, int channel, bool forRoot) {
            Vector2 local = value * b.Scale + b.Offset;
            Vector2 extra = Channels.WorldOffset(channel);
            if (b.Space == Channel2DSpace.World) {
                return local + extra;
            }
            Vector2 origin;
            float rot;
            switch (b.Space) {
                case Channel2DSpace.Root:
                    origin = RootPosition;
                    rot = RootRotation;
                    break;
                case Channel2DSpace.Bone:
                    if (b.SpaceBoneIndex >= 0 && b.SpaceBoneIndex < Bones.Length) {
                        origin = RestPosition(b.SpaceBoneIndex);
                        rot = RestDirection(b.SpaceBoneIndex);
                    }
                    else {
                        origin = RootPosition;
                        rot = RootRotation;
                    }
                    break;
                default:
                    origin = hasAnchor ? anchor : (forRoot ? Vector2.Zero : RootPosition);
                    rot = RootRotation;
                    break;
            }
            Vector2 d;
            if (b.Rotate) {
                float y = local.Y * MirrorSign;
                float cos = (float)Math.Cos(rot);
                float sin = (float)Math.Sin(rot);
                d = new Vector2(cos * local.X - sin * y, sin * local.X + cos * y);
            }
            else {
                d = new Vector2(local.X * MirrorSign, local.Y);
                //不随骨转的偏移位于角色坐标系，随角色系转角同步旋转
                if (FrameRotation != 0f) {
                    float cos = MathF.Cos(FrameRotation);
                    float sin = MathF.Sin(FrameRotation);
                    d = new Vector2(cos * d.X - sin * d.Y, sin * d.X + cos * d.Y);
                }
            }
            return origin + (d * Scale + extra);
        }

        //骨骼 / 件 / 带 / 根：每帧在静息传播之前写（根旋转先于根位置，旋转系的根位置偏移要用本帧的根朝向）
        private void ApplyChannelBindings() {
            List<Channel2DDef> channels = Definition.Channels;
            if (channels.Count == 0) {
                return;
            }
            for (int pass = 0; pass < 2; pass++) {
                for (int c = 0; c < channels.Count; c++) {
                    Channel2DBind b = channels[c].Bind;
                    if (b == null) {
                        continue;
                    }
                    bool rootRotation = b.Target == Channel2DTarget.Root && b.PropCode == 1;
                    if (rootRotation != (pass == 0)) {
                        continue;
                    }
                    Vector2 v = Channels.GetVector(c);
                    switch (b.Target) {
                        case Channel2DTarget.Bone:
                            ApplyBoneChannel(b, v);
                            break;
                        case Channel2DTarget.Piece:
                            ApplyPieceChannel(b, v, channels[c].IsScalar);
                            break;
                        case Channel2DTarget.Ribbon:
                            ApplyRibbonChannel(b, v);
                            break;
                        case Channel2DTarget.Mesh:
                            ApplyMeshChannel(b, v);
                            break;
                        case Channel2DTarget.Root:
                            if (b.PropCode == 0) {
                                RootPosition = ResolveSpatial(b, v, c, forRoot: true);
                            }
                            else if (b.PropCode == 1) {
                                RootRotation = (b.Mode == Channel2DMode.Add ? b.Offset.X + v.X * b.Scale : v.X * b.Scale) + FrameRotation;
                            }
                            break;
                    }
                }
            }
        }

        private void ApplyBoneChannel(Channel2DBind b, Vector2 v) {
            int bone = b.TargetIndex;
            if ((uint)bone >= (uint)Bones.Length) {
                return;
            }
            Bone2DDef d = Definition.Bones[bone];
            bool add = b.Mode == Channel2DMode.Add;
            switch (b.PropCode) {
                case 0:
                    localRotation[bone] = add ? d.Rotation + v.X * b.Scale : v.X * b.Scale;
                    break;
                case 1:
                    localOffset[bone] = add ? d.Offset + v * b.Scale : v * b.Scale;
                    hasLocalOffset[bone] = true;
                    break;
                case 2:
                    localLength[bone] = add ? d.Length + v.X * b.Scale : v.X * b.Scale;
                    break;
            }
        }

        private void ApplyPieceChannel(Channel2DBind b, Vector2 v, bool scalar) {
            int p = b.TargetIndex;
            if ((uint)p >= (uint)Pieces.Length) {
                return;
            }
            ref Piece2DState st = ref Pieces[p];
            float x = v.X * b.Scale;
            switch (b.PropCode) {
                case 0:
                    st.Frame = (int)MathF.Round(x);
                    break;
                case 1:
                    st.Visible = x >= 0.5f;
                    break;
                case 2:
                    st.SortKey = x;
                    break;
                case 3:
                    st.ExtraRotation = x;
                    break;
                case 4:
                    st.AlphaMul = x;
                    break;
                case 5:
                    st.ScaleMul = scalar ? new Vector2(x) : v * b.Scale;
                    break;
            }
        }

        private void ApplyRibbonChannel(Channel2DBind b, Vector2 v) {
            int r = b.TargetIndex;
            if ((uint)r >= (uint)Ribbons.Length) {
                return;
            }
            ref Ribbon2DState st = ref Ribbons[r];
            float x = v.X * b.Scale;
            switch (b.PropCode) {
                case 0:
                    st.WidthMul = x;
                    break;
                case 1:
                    st.AlphaMul = x;
                    break;
                case 2:
                    st.Visible = x >= 0.5f;
                    break;
                case 3:
                    st.UvOffset = x;
                    break;
                case 4:
                    st.SortKey = x;
                    break;
            }
        }

        private void ApplyMeshChannel(Channel2DBind b, Vector2 v) {
            int m = b.TargetIndex;
            if ((uint)m >= (uint)Meshes.Length) {
                return;
            }
            ref Mesh2DState st = ref Meshes[m];
            float x = v.X * b.Scale;
            switch (b.PropCode) {
                case 0:
                    st.AlphaMul = x;
                    break;
                case 1:
                    st.Visible = x >= 0.5f;
                    break;
                case 2:
                    st.SortKey = x;
                    break;
            }
        }

        private void MarkSolverRan(int i, bool ran) {
            if (solverRan.Length != Solvers.Length) {
                solverRan = new bool[Solvers.Length];
            }
            solverRan[i] = ran;
        }

        private void PropagateAfterSolver(Rig2DSolver s) {
            ReadOnlySpan<int> driven = s.DrivenBones;
            for (int k = 0; k < driven.Length; k++) {
                int b = driven[k];
                if (b >= 0 && b < Bones.Length) {
                    solvedSerial[b] = stepSerial;
                    PropagateDescendants(b);
                }
            }
        }

        /// <summary>
        /// 受击反应层给这根骨带来的世界角增量（自身 + 继承旋转的祖先链上的附加角之和）；没有反应时为 0。
        /// 体态一类按世界角钳制的求解器用它把反应量剔出去，只钳作者姿态，反应照样叠在上面
        /// </summary>
        public float ReactionWorldAngle(int bone) {
            if ((uint)bone >= (uint)reactionRotation.Length) {
                return 0f;
            }
            float sum = 0f;
            int b = bone;
            while (b >= 0) {
                sum += reactionRotation[b];
                Bone2DDef d = Definition.Bones[b];
                if (!d.InheritRotation) {
                    break;
                }
                b = d.ParentIndex;
            }
            return sum;
        }

        /// <summary>
        /// 本轮求解里某骨是否已被排在前面的求解器解过。多个求解器串接同一段骨链（瞄准链 → 体态）时，
        /// 后者应从这份解续写，而不是按父骨骼重算静息把前者的结果冲掉
        /// </summary>
        public bool SolvedThisPass(int bone) => (uint)bone < (uint)solvedSerial.Length && stepSerial != 0 && solvedSerial[bone] == stepSerial;

        private void RefreshSolverDriven() {
            Array.Clear(solverDriven);
            for (int i = 0; i < Solvers.Length; i++) {
                Rig2DSolver s = Solvers[i];
                if (s == null || !s.Enabled) {
                    continue;
                }
                ReadOnlySpan<int> driven = s.DrivenBones;
                for (int k = 0; k < driven.Length; k++) {
                    int b = driven[k];
                    if (b >= 0 && b < solverDriven.Length) {
                        solverDriven[b] = true;
                    }
                }
            }
        }

        private void PropagateAll(bool skipSolverDriven) {
            int[] order = Definition.EvaluationOrder;
            for (int i = 0; i < order.Length; i++) {
                int b = order[i];
                if (externalDriven[b] || skipSolverDriven && solverDriven[b]) {
                    continue;
                }
                PropagateBone(b);
            }
        }

        /// <summary>
        /// 重传播某骨骼的全部非驱动后代（被求解器或外部接管的子骨骼及其子树跳过）
        /// </summary>
        public void PropagateDescendants(int bone) {
            int[][] children = Definition.Children;
            int top = 0;
            int[] kids = children[bone];
            for (int k = 0; k < kids.Length; k++) {
                walkStack[top++] = kids[k];
            }
            while (top > 0) {
                int b = walkStack[--top];
                if (externalDriven[b] || solverDriven[b]) {
                    continue;
                }
                PropagateBone(b);
                int[] sub = children[b];
                for (int k = 0; k < sub.Length; k++) {
                    walkStack[top++] = sub[k];
                }
            }
        }

        private void PropagateBone(int b) {
            Bone2DDef d = Definition.Bones[b];
            Vector2 anchor;
            float parDir;
            if (d.ParentIndex < 0) {
                anchor = RootPosition + reactionRootOffset;
                parDir = RootRotation;
            }
            else {
                ref Bone2D p = ref Bones[d.ParentIndex];
                anchor = d.AtParentTip ? p.Tip : p.Pos;
                parDir = p.Dir;
            }
            Vector2 off = hasLocalOffset[b] ? localOffset[b] : d.Offset;
            float rot = float.IsNaN(localRotation[b]) ? d.Rotation : localRotation[b];
            float len = float.IsNaN(localLength[b]) ? d.Length : localLength[b];
            //镜像：侧向偏移与继承旋转取反，世界绝对角骨骼不动（与 RestPosition / RestDirection 同一套规则）
            float sign = MirrorSign;
            float offY = off.Y * sign;
            float cos = (float)Math.Cos(parDir);
            float sin = (float)Math.Sin(parDir);
            ref Bone2D me = ref Bones[b];
            me.Pos = new Vector2(
                anchor.X + (cos * off.X - sin * offY) * Scale,
                anchor.Y + (sin * off.X + cos * offY) * Scale);
            me.Dir = (d.InheritRotation ? parDir + rot * sign : rot) + reactionRotation[b];
            me.Length = len * Scale;
        }

        //==================== 绘制序 ====================

        /// <summary>
        /// 按 <see cref="Piece2DState.SortKey"/> 升序排好的件索引（近乎有序时插入排序为线性）
        /// </summary>
        public ReadOnlySpan<int> SortedPieces() {
            int n = pieceOrder.Length;
            for (int i = 1; i < n; i++) {
                int cur = pieceOrder[i];
                float key = Pieces[cur].SortKey;
                int j = i - 1;
                while (j >= 0 && Pieces[pieceOrder[j]].SortKey > key) {
                    pieceOrder[j + 1] = pieceOrder[j];
                    j--;
                }
                pieceOrder[j + 1] = cur;
            }
            return pieceOrder;
        }

        /// <summary>
        /// 按 <see cref="Mesh2DState.SortKey"/> 升序排好的网格件索引
        /// </summary>
        public ReadOnlySpan<int> SortedMeshes() {
            int n = meshOrder.Length;
            for (int i = 1; i < n; i++) {
                int cur = meshOrder[i];
                float key = Meshes[cur].SortKey;
                int j = i - 1;
                while (j >= 0 && Meshes[meshOrder[j]].SortKey > key) {
                    meshOrder[j + 1] = meshOrder[j];
                    j--;
                }
                meshOrder[j + 1] = cur;
            }
            return meshOrder;
        }

        /// <summary>
        /// 按 <see cref="Ribbon2DState.SortKey"/> 升序排好的带状件索引
        /// </summary>
        public ReadOnlySpan<int> SortedRibbons() {
            int n = ribbonOrder.Length;
            for (int i = 1; i < n; i++) {
                int cur = ribbonOrder[i];
                float key = Ribbons[cur].SortKey;
                int j = i - 1;
                while (j >= 0 && Ribbons[ribbonOrder[j]].SortKey > key) {
                    ribbonOrder[j + 1] = ribbonOrder[j];
                    j--;
                }
                ribbonOrder[j + 1] = cur;
            }
            return ribbonOrder;
        }
    }
}
