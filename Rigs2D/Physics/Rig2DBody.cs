using InnoVault.Rigs2D.Runtime;
using InnoVault.Rigs2D.Solvers;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System;
using System.Collections.Generic;

namespace InnoVault.Rigs2D.Physics
{
    /// <summary>
    /// 整身刚体的阶段
    /// </summary>
    public enum Rig2DBodyState
    {
        /// <summary>未接管：骨架由动画 / 步态照常驱动</summary>
        Inactive,
        /// <summary>模拟中：被击飞、翻滚、落地、滑行</summary>
        Simulating,
        /// <summary>已静止：速度归零、位姿固定，等待调用方决定起身时机</summary>
        Settled,
        /// <summary>交还中：根变换从静止姿态插值回站立锚点（<see cref="Rig2DBody.Recover"/>）</summary>
        Recovering,
    }

    /// <summary>
    /// 静止时的躺姿
    /// </summary>
    public enum Rig2DRestPose
    {
        /// <summary>站着落地（头朝上）</summary>
        Upright,
        /// <summary>仰躺（正面朝上）</summary>
        Supine,
        /// <summary>俯卧（正面朝下）</summary>
        Prone,
        /// <summary>倒立（头朝下，卡在坑里一类）</summary>
        Inverted,
    }

    /// <summary>
    /// 刚体读取骨架角色系原点的来源
    /// </summary>
    public enum Rig2DBodyFrameSource
    {
        /// <summary>取 <see cref="Rig2DInstance.Anchor"/>（通道驱动根骨、以锚点定位的骨架）</summary>
        Anchor,
        /// <summary>取 <see cref="Rig2DInstance.RootPosition"/>（由调用方直接写入根位置的骨架）</summary>
        Root,
    }

    /// <summary>
    /// 躺姿分类结果
    /// </summary>
    public struct Rig2DRestInfo
    {
        /// <summary>躺姿</summary>
        public Rig2DRestPose Pose;
        /// <summary>头朝哪边（世界，+1 右 / −1 左）</summary>
        public int HeadSide;
        /// <summary>头是否朝着角色自己的面向一侧</summary>
        public bool HeadTowardFacing;
        /// <summary>角色系转角（世界，回绕到 [−π, π]）</summary>
        public float Rotation;
        /// <summary>质心（世界）</summary>
        public Vector2 CenterOfMass;
    }

    /// <summary>
    /// 整身刚体：将骨架的一组胶囊（默认 <c>body</c>）视作单个刚体，按作用点接收冲量（线速度与角速度），
    /// 在可替换的接触场上进行积分、反弹、摩擦与接触力矩求解，直到静止后再将根变换交还给动画。
    /// 不做全身布娃娃：四肢由动画姿态与 <see cref="Rig2DReactions"/> 受击弹簧驱动，刚体只负责整体的位置与转角
    /// <br/>坐标约定：刚体位于世界空间，骨架位于自身空间（世界或画布）。骨架的角色系由原点（<see cref="FrameSource"/>）
    /// 与 <see cref="Rig2DInstance.FrameRotation"/> 决定，每帧从当前姿态反变换读取形状（姿态变化时质心随之更新，并按角动量守恒调整角速度），
    /// 再按 <see cref="ShapeScale"/> 与 <see cref="ShapeMirror"/> 换算到世界尺度
    /// <br/>每帧流程：<see cref="Step"/>（读取上一帧姿态、积分与接触求解）→ 将 <see cref="Origin"/> 与 <see cref="RigRotation"/> 写回骨架
    /// （世界骨架调用 <see cref="ApplyFrame"/>；画布骨架写入 <c>FrameRotation</c> 并将 <see cref="Origin"/> 作为合成落位锚点）→ 推进动画与 <c>rig.Step()</c>
    /// <br/>联机说明：纯本地确定性模拟（无随机与全局时钟依赖），相同输入产生相同轨迹；触发时机与参数由调用方已同步的状态控制
    /// </summary>
    public sealed class Rig2DBody
    {
        private struct LocalCapsule
        {
            public Vector2 A;
            public Vector2 B;
            public float Radius;
        }

        private struct Contact
        {
            public Vector2 Point;
            public Vector2 Normal;
            public float Depth;
            public float Bounce;
            public float AccN;
            public float AccT;
            public float AccB;
        }

        private readonly List<Rig2DCapsule> gathered = new(16);
        private LocalCapsule[] shape = [];
        private int shapeCount;
        private Contact[] contacts = new Contact[64];
        private int contactCount;
        private readonly List<Rig2DContact> contactView = new(64);
        private Vector2 com;
        private float inertia;
        private float boundRadius;
        private float minRadius = 1f;
        private float baseRootRotation;
        private int sleepCounter;
        private Data.Rig2DDefinition appliedDefinition;
        private int airCounter;
        private Vector2 recoverFromOrigin;
        private Vector2 recoverToOrigin;
        private float recoverFromRotation;
        private float recoverDelta;
        private float recoverFrames;
        private float recoverTime;
        private bool loggedEmpty;

        /// <summary>
        /// 为一副骨架建刚体
        /// </summary>
        /// <param name="rig">骨架实例</param>
        /// <param name="hitboxGroup">组成刚体的胶囊组名</param>
        public Rig2DBody(Rig2DInstance rig, string hitboxGroup = "body") {
            Rig = rig ?? throw new ArgumentNullException(nameof(rig));
            Group = hitboxGroup;
            rig.Body = this;
            ApplyDefinition();
        }

        /// <summary>
        /// 从定义的 <c>body</c> 配置块读取参数（缺失该块或未写入的键保持当前值）。构造时调用一次，
        /// 骨架热重载更换定义后会在下一次 <see cref="Step"/> 自动重新读取，JSON 中的数值优先于构造后代码写入的值
        /// </summary>
        public void ApplyDefinition() {
            appliedDefinition = Rig.Definition;
            Data.Solver2DDef p = appliedDefinition?.BodyParams;
            if (p?.Params == null) {
                return;
            }
            Group = p.GetString("group", Group);
            string frame = p.GetString("frameSource", null);
            if (frame != null) {
                FrameSource = string.Equals(frame, "root", StringComparison.OrdinalIgnoreCase) ? Rig2DBodyFrameSource.Root : Rig2DBodyFrameSource.Anchor;
            }
            Mass = p.GetFloat("mass", Mass);
            InertiaScale = p.GetFloat("inertiaScale", InertiaScale);
            SpinScale = p.GetFloat("spinScale", SpinScale);
            Gravity = p.GetVector2("gravity", Gravity);
            AirDrag = p.GetFloat("airDrag", AirDrag);
            AngularDrag = p.GetFloat("angularDrag", AngularDrag);
            ContactAngularDamping = p.GetFloat("contactAngularDamping", ContactAngularDamping);
            Restitution = p.GetFloat("restitution", Restitution);
            RestitutionThreshold = p.GetFloat("restitutionThreshold", RestitutionThreshold);
            Friction = p.GetFloat("friction", Friction);
            MaxSpeed = p.GetFloat("maxSpeed", MaxSpeed);
            MaxAngularVelocity = p.GetFloat("maxAngularVelocity", MaxAngularVelocity);
            PositionCorrection = p.GetFloat("positionCorrection", PositionCorrection);
            Slop = p.GetFloat("slop", Slop);
            MaxCorrection = p.GetFloat("maxCorrection", MaxCorrection);
            SolverIterations = p.GetInt("solverIterations", SolverIterations);
            MaxSubsteps = p.GetInt("maxSubsteps", MaxSubsteps);
            SubstepTravel = p.GetFloat("substepTravel", SubstepTravel);
            CircleSpacing = p.GetFloat("circleSpacing", CircleSpacing);
            ConserveAngularMomentum = p.GetBool("conserveAngularMomentum", ConserveAngularMomentum);
            SleepSpeed = p.GetFloat("sleepSpeed", SleepSpeed);
            SleepAngularSpeed = p.GetFloat("sleepAngularSpeed", SleepAngularSpeed);
            SleepFrames = p.GetInt("sleepFrames", SleepFrames);
            SettleTimeout = p.GetInt("settleTimeout", SettleTimeout);
        }

        //==================== 配置 ====================

        /// <summary>所属骨架</summary>
        public Rig2DInstance Rig { get; }
        /// <summary>组成刚体的胶囊组名</summary>
        public string Group { get; set; }
        /// <summary>角色系原点的来源（默认取锚点）</summary>
        public Rig2DBodyFrameSource FrameSource { get; set; } = Rig2DBodyFrameSource.Anchor;
        /// <summary>骨架像素到世界像素的缩放倍率（画布骨架为合成倍率，世界骨架为 1）</summary>
        public float ShapeScale { get; set; } = 1f;
        /// <summary>合成时是否水平翻转（用于画布骨架固定朝右、合成阶段镜像的用法）</summary>
        public bool ShapeMirror { get; set; }
        /// <summary>质量：冲量 / 质量 = 质心速度变化（默认 1，冲量等价于速度增量）</summary>
        public float Mass { get; set; } = 1f;
        /// <summary>转动惯量倍率：大于 1 时更难被冲量撞转</summary>
        public float InertiaScale { get; set; } = 1f;
        /// <summary>重力（像素 / 帧²）</summary>
        public Vector2 Gravity { get; set; } = new(0f, 0.4f);
        /// <summary>空气阻尼（每帧损失的速度比例）</summary>
        public float AirDrag { get; set; } = 0.004f;
        /// <summary>角速度阻尼（每帧损失比例）</summary>
        public float AngularDrag { get; set; } = 0.01f;
        /// <summary>
        /// 平稳着地后的滚动阻尼（每帧）：仅在质心落入接触支撑范围内时生效，用于抑制落地后的来回晃动；
        /// 单点支撑或倒立时不生效，使重力力矩能正常使刚体倾倒
        /// </summary>
        public float ContactAngularDamping { get; set; } = 0.08f;
        /// <summary>
        /// 冲量产生的角速度倍率：小于 1 时旋转更克制（多以背或肩先着地），大于 1 时更容易翻转。
        /// 仅影响 <see cref="ApplyImpulse"/>，不影响接触力矩。默认 0.6，避免完全刚体（1）受偏心冲击时在空中过度翻滚导致头先着地
        /// </summary>
        public float SpinScale { get; set; } = 0.6f;
        /// <summary>弹性系数（0 = 不弹）</summary>
        public float Restitution { get; set; } = 0.18f;
        /// <summary>法向接近速度低于此值（像素 / 帧）不反弹</summary>
        public float RestitutionThreshold { get; set; } = 2.5f;
        /// <summary>库仑摩擦系数：决定落地后滑多远（滑行距离 ≈ 速度² / (2 × 摩擦 × 重力)）</summary>
        public float Friction { get; set; } = 0.5f;
        /// <summary>质心速度上限（像素 / 帧）</summary>
        public float MaxSpeed { get; set; } = 64f;
        /// <summary>角速度上限（弧度 / 帧）</summary>
        public float MaxAngularVelocity { get; set; } = 0.4f;
        /// <summary>穿深修正比例（每子步）</summary>
        public float PositionCorrection { get; set; } = 0.5f;
        /// <summary>允许的残余穿深（像素），小于它不修正，防躺地抖动</summary>
        public float Slop { get; set; } = 1f;
        /// <summary>每子步最多修正的穿深（像素）：姿态突变导致肢体嵌入地形时分多帧推出，避免瞬间弹飞</summary>
        public float MaxCorrection { get; set; } = 10f;
        /// <summary>速度迭代次数</summary>
        public int SolverIterations { get; set; } = 6;
        /// <summary>子步上限：按最快表面点的单帧位移自动分子步，防止高速翻滚穿透地形</summary>
        public int MaxSubsteps { get; set; } = 8;
        /// <summary>每子步允许的表面位移（占最细胶囊半径的比例）</summary>
        public float SubstepTravel { get; set; } = 0.5f;
        /// <summary>胶囊拆成圆的间距（占半径比例）：越小接触越密</summary>
        public float CircleSpacing { get; set; } = 0.9f;
        /// <summary>姿态变化引起转动惯量变化时守恒角动量（收身转得快、舒展转得慢）</summary>
        public bool ConserveAngularMomentum { get; set; } = true;
        /// <summary>判定静止的质心速度阈值（像素 / 帧）</summary>
        public float SleepSpeed { get; set; } = 0.25f;
        /// <summary>判定静止的角速度阈值（弧度 / 帧）</summary>
        public float SleepAngularSpeed { get; set; } = 0.006f;
        /// <summary>连续满足静止条件多少帧后进入静止状态</summary>
        public int SleepFrames { get; set; } = 16;
        /// <summary>模拟超过此帧数：着地则强制静止，悬空则置 <see cref="TimedOut"/>（0 表示不限）</summary>
        public int SettleTimeout { get; set; } = 600;

        //==================== 状态 ====================

        /// <summary>当前阶段</summary>
        public Rig2DBodyState State { get; private set; }
        /// <summary>是否处于接管状态（模拟、静止或交还）</summary>
        public bool Active => State != Rig2DBodyState.Inactive;
        /// <summary>是否已静止</summary>
        public bool Settled => State == Rig2DBodyState.Settled;
        /// <summary>质心（世界）</summary>
        public Vector2 Position { get; set; }
        /// <summary>角色系转角（世界，弧度，不回绕；0 = 直立的作者姿态）</summary>
        public float Rotation { get; set; }
        /// <summary>质心速度（像素 / 帧）</summary>
        public Vector2 Velocity { get; set; }
        /// <summary>角速度（弧度 / 帧，屏幕顺时针为正）</summary>
        public float AngularVelocity { get; set; }
        /// <summary>写给骨架 <see cref="Rig2DInstance.FrameRotation"/> 的转角（合成翻转时取反）</summary>
        public float RigRotation => ShapeMirror ? -Rotation : Rotation;
        /// <summary>角色系原点（世界）：世界骨架的锚点 / 根，画布骨架的合成落位锚点</summary>
        public Vector2 Origin => Position - Rotate(com, Rotation);
        /// <summary>质心在角色系里的位置（世界尺度、未转）</summary>
        public Vector2 CenterOfMassLocal => com;
        /// <summary>转动惯量（质量 × 像素²）</summary>
        public float Inertia => inertia;
        /// <summary>包围半径（质心到最远表面，世界像素）</summary>
        public float BoundingRadius => boundRadius;
        /// <summary>角色在世界里的面向（+1 右 / −1 左）</summary>
        public int Facing => (Rig.Mirrored ? -1 : 1) * (ShapeMirror ? -1 : 1);
        /// <summary>接管以来的帧数</summary>
        public int ActiveFrames { get; private set; }
        /// <summary>本帧是否有接触</summary>
        public bool Grounded { get; private set; }
        /// <summary>本帧是否为悬空若干帧后的首次着地（常用于触发顿帧、震屏或镜头弹簧）</summary>
        public bool JustLanded { get; private set; }
        /// <summary>本帧接触中的最大法向接近速度（像素 / 帧），可用于反弹扬尘与撞击音量</summary>
        public float ImpactSpeed { get; private set; }
        /// <summary>本帧接触的平均点（世界坐标，按穿深加权）</summary>
        public Vector2 ContactPoint { get; private set; }
        /// <summary>本帧接触的平均法线</summary>
        public Vector2 ContactNormal { get; private set; } = -Vector2.UnitY;
        /// <summary>着地时质心的切向速度（像素 / 帧），可用于滑行特效与刹停判定</summary>
        public float SlideSpeed { get; private set; }
        /// <summary>是否贴地滑行（切向速度大于 1）</summary>
        public bool Sliding => Grounded && SlideSpeed > 1f;
        /// <summary>超时仍悬空（如掉入深坑），由调用方决定后续处理</summary>
        public bool TimedOut { get; private set; }
        /// <summary>交还进度（0 → 1）</summary>
        public float RecoverProgress => recoverFrames <= 0f ? 1f : MathHelper.Clamp(recoverTime / recoverFrames, 0f, 1f);
        /// <summary>本帧最后一个子步的接触（世界；法线从地面指向刚体）</summary>
        public IReadOnlyList<Rig2DContact> Contacts => contactView;
        /// <summary>刚体形状（世界胶囊，当前位姿）</summary>
        public int CapsuleCount => shapeCount;

        //==================== 坐标 ====================

        private static Vector2 Rotate(Vector2 v, float angle) {
            if (angle == 0f) {
                return v;
            }
            float c = MathF.Cos(angle), s = MathF.Sin(angle);
            return new Vector2(c * v.X - s * v.Y, s * v.X + c * v.Y);
        }

        private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

        //ω × r（二维）
        private static Vector2 CrossW(float w, Vector2 r) => new(-w * r.Y, w * r.X);

        /// <summary>
        /// 角色系点（世界尺度、未转，原点 = 角色系原点）→ 世界
        /// </summary>
        public Vector2 LocalToWorld(Vector2 local) => Position + Rotate(local - com, Rotation);

        /// <summary>
        /// 世界 → 角色系点
        /// </summary>
        public Vector2 WorldToLocal(Vector2 world) => Rotate(world - Position, -Rotation) + com;

        /// <summary>
        /// 第 i 个胶囊的世界形状
        /// </summary>
        public Rig2DCapsule WorldCapsule(int i) {
            LocalCapsule c = shape[i];
            return new Rig2DCapsule(LocalToWorld(c.A), LocalToWorld(c.B), c.Radius, i);
        }

        /// <summary>
        /// 世界点上的速度（线速度 + 角速度 × 力臂）
        /// </summary>
        public Vector2 PointVelocity(Vector2 world) => Velocity + CrossW(AngularVelocity, world - Position);

        private Vector2 FrameOriginRig => FrameSource == Rig2DBodyFrameSource.Root ? Rig.RootPosition : Rig.Anchor;

        private bool WorldSpaceRig => ShapeScale == 1f && !ShapeMirror;

        //==================== 形状 ====================

        //从骨架当前姿态读形状：骨架空间 → 角色系（反转 FrameRotation）→ 镜像 / 倍率 → 世界尺度；并算质心、转动惯量
        private bool RefreshShape() {
            gathered.Clear();
            Rig2DHit.GatherGroup(Rig, Group, gathered);
            int n = gathered.Count;
            if (n == 0) {
                if (!loggedEmpty) {
                    loggedEmpty = true;
                    Rig2DPlatform.LogError($"[Rig2DBody:{Rig.Name}]", $"hitbox group '{Group}' is empty or missing; the body cannot simulate");
                }
                shapeCount = 0;
                return false;
            }
            if (shape.Length < n) {
                shape = new LocalCapsule[n];
            }
            Vector2 o = FrameOriginRig;
            float back = -Rig.FrameRotation;
            float s = MathF.Max(ShapeScale, 0.0001f);
            float mirror = ShapeMirror ? -1f : 1f;
            float area = 0f;
            Vector2 moment = Vector2.Zero;
            minRadius = float.MaxValue;
            for (int i = 0; i < n; i++) {
                Rig2DCapsule c = gathered[i];
                Vector2 a = Rotate(c.A - o, back) * s;
                Vector2 b = Rotate(c.B - o, back) * s;
                a.X *= mirror;
                b.X *= mirror;
                float r = MathF.Max(c.Radius * s, 0.5f);
                shape[i] = new LocalCapsule { A = a, B = b, Radius = r };
                float len = Vector2.Distance(a, b);
                float ai = 2f * r * len + MathHelper.Pi * r * r;
                area += ai;
                moment += (a + b) * 0.5f * ai;
                minRadius = MathF.Min(minRadius, r);
            }
            shapeCount = n;
            Vector2 newCom = moment / MathF.Max(area, 1e-4f);
            float iSum = 0f;
            float bound = 0f;
            for (int i = 0; i < n; i++) {
                LocalCapsule c = shape[i];
                float len = Vector2.Distance(c.A, c.B);
                float r = c.Radius;
                float rect = 2f * r * len;
                float circ = MathHelper.Pi * r * r;
                float own = rect * (len * len + 4f * r * r) / 12f + circ * (r * r * 0.5f + len * len * 0.25f);
                Vector2 mid = (c.A + c.B) * 0.5f;
                iSum += own + (rect + circ) * Vector2.DistanceSquared(mid, newCom);
                bound = MathF.Max(bound, MathF.Max(Vector2.Distance(c.A, newCom), Vector2.Distance(c.B, newCom)) + r);
            }
            float density = MathF.Max(Mass, 1e-4f) / MathF.Max(area, 1e-4f);
            float newInertia = MathF.Max(iSum * density * MathF.Max(InertiaScale, 1e-4f), 1e-3f);
            if (State == Rig2DBodyState.Simulating) {
                //角色系质心偏移时保持世界质心不变，转动惯量变化时按角动量守恒修正角速度
                if (ConserveAngularMomentum && inertia > 0f) {
                    AngularVelocity *= MathHelper.Clamp(inertia / newInertia, 0.5f, 2f);
                }
            }
            com = newCom;
            inertia = newInertia;
            boundRadius = bound;
            return true;
        }

        //==================== 接管 / 冲量 ====================

        /// <summary>
        /// 从骨架当前姿态开始接管（世界骨架：角色系原点就在骨架空间里）
        /// </summary>
        public bool Activate(Vector2 velocity = default, float angularVelocity = 0f) {
            if (!WorldSpaceRig) {
                Rig2DPlatform.LogError($"[Rig2DBody:{Rig.Name}:origin]", "Activate without an origin needs a world-space rig (ShapeScale 1, no ShapeMirror); pass the composited world origin");
            }
            return Activate(FrameOriginRig, velocity, angularVelocity);
        }

        /// <summary>
        /// 从骨架当前姿态开始接管
        /// </summary>
        /// <param name="originWorld">角色系原点此刻在世界里的位置（世界骨架 = 锚点 / 根；画布骨架 = 合成落位锚点）</param>
        /// <param name="velocity">初始质心速度（角色原本在走 / 跑）</param>
        /// <param name="angularVelocity">初始角速度</param>
        public bool Activate(Vector2 originWorld, Vector2 velocity, float angularVelocity = 0f) {
            float theta = Rig.FrameRotation;
            float phi = ShapeMirror ? -theta : theta;
            State = Rig2DBodyState.Inactive;
            if (!RefreshShape()) {
                return false;
            }
            baseRootRotation = Rig.RootRotation - Rig.FrameRotation;
            Rotation = phi;
            Position = originWorld + Rotate(com, phi);
            Velocity = velocity;
            AngularVelocity = angularVelocity;
            State = Rig2DBodyState.Simulating;
            ActiveFrames = 0;
            sleepCounter = 0;
            airCounter = 0;
            TimedOut = false;
            Grounded = false;
            JustLanded = false;
            contactCount = 0;
            contactView.Clear();
            return true;
        }

        /// <summary>
        /// 在世界点 <paramref name="pointWorld"/> 施加冲量（质量 × 像素 / 帧）：质心速度 += 冲量 / 质量，角速度 += 力臂 × 冲量 / 惯量 × <see cref="SpinScale"/>。
        /// 作用点偏离质心时会同时产生翻转角速度；静止状态下再次受到冲量会重新进入模拟
        /// </summary>
        public void ApplyImpulse(Vector2 pointWorld, Vector2 impulse) {
            if (State == Rig2DBodyState.Inactive || State == Rig2DBodyState.Recovering) {
                return;
            }
            if (State == Rig2DBodyState.Settled) {
                State = Rig2DBodyState.Simulating;
                sleepCounter = 0;
            }
            float invM = 1f / MathF.Max(Mass, 1e-4f);
            Velocity += impulse * invM;
            AngularVelocity += Cross(pointWorld - Position, impulse) / inertia * SpinScale;
            ClampVelocity();
        }

        /// <summary>
        /// 施加纯角冲量（质量 × 像素² / 帧），用于额外微调旋转量
        /// </summary>
        public void ApplyAngularImpulse(float angularImpulse) {
            if (State == Rig2DBodyState.Simulating || State == Rig2DBodyState.Settled) {
                State = Rig2DBodyState.Simulating;
                AngularVelocity += angularImpulse / inertia;
                ClampVelocity();
            }
        }

        /// <summary>
        /// 对世界骨架施加击飞：若尚未接管则先从当前姿态接管，再在作用点施加冲量
        /// </summary>
        public bool Launch(Vector2 pointWorld, Vector2 impulse) {
            if (State == Rig2DBodyState.Inactive || State == Rig2DBodyState.Recovering) {
                if (!Activate()) {
                    return false;
                }
            }
            ApplyImpulse(pointWorld, impulse);
            return true;
        }

        /// <summary>
        /// 对任意骨架施加击飞：若尚未接管则以 <paramref name="originWorld"/> 为角色系原点接管，再施加冲量
        /// </summary>
        public bool Launch(Vector2 originWorld, Vector2 pointWorld, Vector2 impulse) {
            if (State == Rig2DBodyState.Inactive || State == Rig2DBodyState.Recovering) {
                if (!Activate(originWorld, Vector2.Zero)) {
                    return false;
                }
            }
            ApplyImpulse(pointWorld, impulse);
            return true;
        }

        /// <summary>
        /// 立刻交还控制权（不插值）：状态归零为 <see cref="Rig2DBodyState.Inactive"/>，调用方需自行将 <c>FrameRotation</c> 清零
        /// </summary>
        public void Deactivate() {
            State = Rig2DBodyState.Inactive;
            Velocity = Vector2.Zero;
            AngularVelocity = 0f;
            contactCount = 0;
            contactView.Clear();
            Grounded = false;
            JustLanded = false;
        }

        /// <summary>
        /// 静止后（或任意时刻）开始交还控制权：在 <paramref name="frames"/> 帧内将角色系原点平滑插值到 <paramref name="targetOriginWorld"/>（站立锚点），
        /// 转角走最短弧插值到 <paramref name="targetRotation"/>（默认 0 即直立）。可与动画机同帧数的 <c>CrossFade</c> 配合，
        /// 使根变换与起身姿态同步从物理静止姿态过渡回站立态
        /// </summary>
        public void Recover(Vector2 targetOriginWorld, int frames, float targetRotation = 0f) {
            if (State == Rig2DBodyState.Inactive) {
                return;
            }
            recoverFromOrigin = Origin;
            recoverToOrigin = targetOriginWorld;
            recoverFromRotation = Rotation;
            recoverDelta = MathHelper.WrapAngle(targetRotation - Rotation);
            recoverFrames = Math.Max(frames, 0);
            recoverTime = 0f;
            Velocity = Vector2.Zero;
            AngularVelocity = 0f;
            State = Rig2DBodyState.Recovering;
            if (recoverFrames <= 0f) {
                FinishRecover();
            }
        }

        private void FinishRecover() {
            Rotation = recoverFromRotation + recoverDelta;
            Position = recoverToOrigin + Rotate(com, Rotation);
            State = Rig2DBodyState.Inactive;
            contactCount = 0;
            contactView.Clear();
        }

        /// <summary>
        /// 将本帧模拟结果写回骨架：总会写入 <see cref="Rig2DInstance.FrameRotation"/>；
        /// 世界骨架（<see cref="ShapeScale"/> 为 1 且不翻转）同时写入原点：锚点模式写入 <see cref="Rig2DInstance.Anchor"/>，
        /// 根模式写入根位置并将根朝向设为接管时的初始根朝向加转角。画布骨架仅写入转角，原点由调用方传给合成落位
        /// </summary>
        public void ApplyFrame() {
            Rig.FrameRotation = RigRotation;
            if (!WorldSpaceRig) {
                return;
            }
            if (FrameSource == Rig2DBodyFrameSource.Root) {
                Rig.SetRoot(Origin, baseRootRotation + RigRotation);
            }
            else {
                Rig.Anchor = Origin;
            }
        }

        //==================== 推进 ====================

        /// <summary>
        /// 推进一帧：读取骨架上一帧姿态作为刚体形状，依次执行重力、接触检测、速度求解（反弹、摩擦与接触力矩）与位置积分，按表面速度自动分子步，
        /// 并更新着地、滑行与静止状态。<paramref name="dt"/> 为 0 表示顿帧（暂停推进，期间施加的冲量仍会累积）
        /// </summary>
        /// <param name="field">接触场（<see cref="Rig2DContactFields"/>）；空 = 无地</param>
        /// <param name="dt">帧步长（1 = 一帧）</param>
        public void Step(Rig2DContactField field, float dt = 1f) {
            if (!ReferenceEquals(appliedDefinition, Rig.Definition)) {
                ApplyDefinition();
            }
            JustLanded = false;
            ImpactSpeed = 0f;
            if (State == Rig2DBodyState.Recovering) {
                if (dt > 0f) {
                    recoverTime += dt;
                }
                float e = Spring2D.SmoothStep01(RecoverProgress);
                RefreshShape();
                Rotation = recoverFromRotation + recoverDelta * e;
                Position = Vector2.Lerp(recoverFromOrigin, recoverToOrigin, e) + Rotate(com, Rotation);
                if (recoverTime >= recoverFrames) {
                    FinishRecover();
                }
                return;
            }
            if (State != Rig2DBodyState.Simulating || dt <= 0f) {
                return;
            }
            //形状跟着上一帧的姿态走（动画在空中换关键姿态）；质心世界位置不动
            if (!RefreshShape()) {
                return;
            }
            field ??= Rig2DContactFields.None;
            ActiveFrames++;

            float surfaceSpeed = Velocity.Length() + MathF.Abs(AngularVelocity) * boundRadius;
            int sub = (int)MathF.Ceiling(surfaceSpeed * dt / MathF.Max(SubstepTravel * minRadius, 0.5f));
            sub = Math.Clamp(sub, 1, Math.Max(MaxSubsteps, 1));
            float h = dt / sub;
            bool touched = false;
            float impact = 0f;
            for (int s = 0; s < sub; s++) {
                Velocity += Gravity * h;
                Velocity *= MathF.Pow(1f - MathHelper.Clamp(AirDrag, 0f, 0.99f), h);
                AngularVelocity *= MathF.Pow(1f - MathHelper.Clamp(AngularDrag, 0f, 0.99f), h);
                BuildContacts(field);
                if (contactCount > 0) {
                    touched = true;
                    for (int c = 0; c < contactCount; c++) {
                        impact = MathF.Max(impact, -ApproachSpeed(c));
                    }
                    if (SupportedOverContacts()) {
                        AngularVelocity *= MathF.Pow(1f - MathHelper.Clamp(ContactAngularDamping, 0f, 0.99f), h);
                    }
                }
                Solve(h, out Vector2 vBias, out float wBias);
                ClampVelocity();
                Position += (Velocity + vBias) * h;
                Rotation += (AngularVelocity + wBias) * h;
            }
            PublishContacts();
            Grounded = touched;
            if (touched) {
                if (airCounter >= 3) {
                    JustLanded = true;
                }
                airCounter = 0;
                ImpactSpeed = MathF.Max(impact, 0f);
                Vector2 n = ContactNormal;
                Vector2 t = new(-n.Y, n.X);
                SlideSpeed = MathF.Abs(Vector2.Dot(Velocity, t));
            }
            else {
                airCounter++;
                SlideSpeed = 0f;
            }

            //静止判定：着地且线速度与角速度均低于阈值并持续指定帧数
            if (touched && Velocity.Length() < SleepSpeed && MathF.Abs(AngularVelocity) < SleepAngularSpeed) {
                sleepCounter++;
            }
            else {
                sleepCounter = 0;
            }
            if (sleepCounter >= SleepFrames) {
                Settle();
            }
            else if (SettleTimeout > 0 && ActiveFrames >= SettleTimeout) {
                if (touched) {
                    Settle();
                }
                else {
                    TimedOut = true;
                }
            }
        }

        /// <summary>
        /// 立刻进入静止状态（速度归零、转角回绕）
        /// </summary>
        public void Settle() {
            if (State != Rig2DBodyState.Simulating) {
                return;
            }
            Velocity = Vector2.Zero;
            AngularVelocity = 0f;
            Rotation = MathHelper.WrapAngle(Rotation);
            State = Rig2DBodyState.Settled;
            sleepCounter = 0;
        }

        //平稳着地判定：质心沿地面切向的投影落在接触支撑段内，且支撑跨度大于质心离地高度（倾覆角 > 45°）
        //倒立或单点支撑时支撑段高而窄，不满足条件，由重力力矩自然使其倾倒
        private bool SupportedOverContacts() {
            Vector2 n = Vector2.Zero;
            Vector2 centroid = Vector2.Zero;
            for (int c = 0; c < contactCount; c++) {
                n += contacts[c].Normal;
                centroid += contacts[c].Point;
            }
            if (n.LengthSquared() < 1e-6f) {
                return false;
            }
            n.Normalize();
            centroid /= contactCount;
            Vector2 t = new(-n.Y, n.X);
            float lo = float.MaxValue, hi = float.MinValue;
            for (int c = 0; c < contactCount; c++) {
                float u = Vector2.Dot(contacts[c].Point, t);
                lo = MathF.Min(lo, u);
                hi = MathF.Max(hi, u);
            }
            float com = Vector2.Dot(Position, t);
            float height = Vector2.Dot(Position - centroid, n);
            float span = hi - lo;
            return span > minRadius && span > height && com > lo && com < hi;
        }

        private float ApproachSpeed(int c) {
            ref Contact k = ref contacts[c];
            Vector2 r = k.Point - Position;
            return Vector2.Dot(Velocity + CrossW(AngularVelocity, r), k.Normal);
        }

        private void ClampVelocity() {
            float max = MathF.Max(MaxSpeed, 0f);
            if (max > 0f && Velocity.LengthSquared() > max * max) {
                Velocity = Vector2.Normalize(Velocity) * max;
            }
            float wMax = MathF.Max(MaxAngularVelocity, 0f);
            if (wMax > 0f) {
                AngularVelocity = MathHelper.Clamp(AngularVelocity, -wMax, wMax);
            }
        }

        //将每个胶囊离散为圆形采样点查询接触场，并按求解前的法向接近速度记录反弹目标
        private void BuildContacts(Rig2DContactField field) {
            contactCount = 0;
            float spacing = MathF.Max(CircleSpacing, 0.2f);
            for (int i = 0; i < shapeCount; i++) {
                LocalCapsule lc = shape[i];
                Vector2 a = LocalToWorld(lc.A);
                Vector2 b = LocalToWorld(lc.B);
                float r = lc.Radius;
                float len = Vector2.Distance(a, b);
                int samples = len < 0.5f ? 1 : (int)MathF.Ceiling(len / (r * spacing)) + 1;
                for (int k = 0; k < samples; k++) {
                    Vector2 p = samples == 1 ? a : Vector2.Lerp(a, b, k / (float)(samples - 1));
                    if (!field(p, r, out Rig2DContact c) || c.Depth <= 0f) {
                        continue;
                    }
                    if (contactCount == contacts.Length) {
                        Array.Resize(ref contacts, contacts.Length * 2);
                    }
                    //作用点：圆面与地面之间的中点
                    Vector2 point = p - c.Normal * (r - c.Depth * 0.5f);
                    Vector2 rr = point - Position;
                    float vn = Vector2.Dot(Velocity + CrossW(AngularVelocity, rr), c.Normal);
                    contacts[contactCount++] = new Contact {
                        Point = point,
                        Normal = c.Normal,
                        Depth = c.Depth,
                        Bounce = vn < -RestitutionThreshold ? -vn * Restitution : 0f,
                    };
                }
            }
        }

        //顺序冲量：法向（不穿、反弹）+ 库仑摩擦；穿深走伪速度（只改位置不改动量）
        private void Solve(float h, out Vector2 vBias, out float wBias) {
            vBias = Vector2.Zero;
            wBias = 0f;
            if (contactCount == 0) {
                return;
            }
            float invM = 1f / MathF.Max(Mass, 1e-4f);
            float invI = 1f / inertia;
            float mu = MathF.Max(Friction, 0f);
            float beta = MathHelper.Clamp(PositionCorrection, 0f, 1f);
            float maxFix = MathF.Max(MaxCorrection, 0f);
            int iterations = Math.Max(SolverIterations, 1);
            for (int it = 0; it < iterations; it++) {
                for (int c = 0; c < contactCount; c++) {
                    ref Contact k = ref contacts[c];
                    Vector2 n = k.Normal;
                    Vector2 r = k.Point - Position;
                    float rn = Cross(r, n);
                    float kN = invM + rn * rn * invI;

                    //法向
                    float vn = Vector2.Dot(Velocity + CrossW(AngularVelocity, r), n);
                    float lambda = -(vn - k.Bounce) / kN;
                    float acc = MathF.Max(k.AccN + lambda, 0f);
                    lambda = acc - k.AccN;
                    k.AccN = acc;
                    Velocity += n * (lambda * invM);
                    AngularVelocity += rn * lambda * invI;

                    //摩擦
                    Vector2 t = new(-n.Y, n.X);
                    float rt = Cross(r, t);
                    float kT = invM + rt * rt * invI;
                    float vt = Vector2.Dot(Velocity + CrossW(AngularVelocity, r), t);
                    float lambdaT = -vt / kT;
                    float limit = mu * k.AccN;
                    float accT = MathHelper.Clamp(k.AccT + lambdaT, -limit, limit);
                    lambdaT = accT - k.AccT;
                    k.AccT = accT;
                    Velocity += t * (lambdaT * invM);
                    AngularVelocity += rt * lambdaT * invI;

                    //穿深修正（伪速度）
                    float fix = MathF.Min(MathF.Max(k.Depth - Slop, 0f), maxFix);
                    if (fix > 0f) {
                        float target = beta * fix / h;
                        float vb = Vector2.Dot(vBias + CrossW(wBias, r), n);
                        float lb = (target - vb) / kN;
                        float accB = MathF.Max(k.AccB + lb, 0f);
                        lb = accB - k.AccB;
                        k.AccB = accB;
                        vBias += n * (lb * invM);
                        wBias += rn * lb * invI;
                    }
                }
            }
        }

        private void PublishContacts() {
            contactView.Clear();
            if (contactCount == 0) {
                return;
            }
            Vector2 sumP = Vector2.Zero;
            Vector2 sumN = Vector2.Zero;
            float sumW = 0f;
            for (int c = 0; c < contactCount; c++) {
                ref Contact k = ref contacts[c];
                contactView.Add(new Rig2DContact(k.Point, k.Normal, k.Depth));
                float w = MathF.Max(k.Depth, 0.01f);
                sumP += k.Point * w;
                sumN += k.Normal * w;
                sumW += w;
            }
            ContactPoint = sumP / sumW;
            ContactNormal = sumN.LengthSquared() > 1e-6f ? Vector2.Normalize(sumN) : -Vector2.UnitY;
        }

        //==================== 躺姿 ====================

        /// <summary>
        /// 按当前转角分类静止姿态：头朝上为直立、朝下为倒立，其余为平躺（正面朝上为仰躺、朝下为俯卧），并报告头部朝向。
        /// 可供起身动画分支选择，并以 <see cref="Rig2DRestInfo.Rotation"/> 对齐起身动画首帧的基准躺姿
        /// </summary>
        public Rig2DRestInfo ClassifyRest() {
            float rot = MathHelper.WrapAngle(Rotation);
            Vector2 up = Rotate(-Vector2.UnitY, rot);
            int facing = Facing;
            Vector2 front = Rotate(new Vector2(facing, 0f), rot);
            Rig2DRestInfo info = new() {
                Rotation = rot,
                CenterOfMass = Position,
                HeadSide = up.X >= 0f ? 1 : -1,
            };
            if (up.Y <= -0.7071f) {
                info.Pose = Rig2DRestPose.Upright;
            }
            else if (up.Y >= 0.7071f) {
                info.Pose = Rig2DRestPose.Inverted;
            }
            else {
                info.Pose = front.Y < 0f ? Rig2DRestPose.Supine : Rig2DRestPose.Prone;
            }
            info.HeadTowardFacing = info.HeadSide == facing;
            return info;
        }

        //==================== 调试 ====================

        /// <summary>
        /// 调试叠层：世界胶囊、质心、速度、接触点与法线
        /// </summary>
        public void DebugDraw(SpriteBatch sb, Func<Vector2, Vector2> toScreen) {
            if (State == Rig2DBodyState.Inactive || shapeCount == 0) {
                return;
            }
            Color body = State switch {
                Rig2DBodyState.Settled => Color.LightGreen,
                Rig2DBodyState.Recovering => Color.Plum,
                _ => Color.Orange,
            };
            for (int i = 0; i < shapeCount; i++) {
                Rig2DCapsule c = WorldCapsule(i);
                Rig2DDebugDraw.Capsule(sb, toScreen, c.A, c.B, c.Radius, body * 0.7f);
            }
            Vector2 p = toScreen(Position);
            Rig2DDebugDraw.Dot(sb, p, 7f, Color.White);
            Rig2DDebugDraw.Line(sb, p, toScreen(Position + Velocity * 6f), Color.Yellow, 2f);
            for (int i = 0; i < contactView.Count; i++) {
                Rig2DContact c = contactView[i];
                Vector2 q = toScreen(c.Point);
                Rig2DDebugDraw.Dot(sb, q, 4f, Color.Red);
                Rig2DDebugDraw.Line(sb, q, toScreen(c.Point + c.Normal * 18f), Color.Red, 1f);
            }
            if (State == Rig2DBodyState.Settled) {
                Rig2DRestInfo rest = ClassifyRest();
                Rig2DDebugDraw.Text(sb, $"{rest.Pose} head {(rest.HeadSide > 0 ? "R" : "L")}", p + new Vector2(10f, -10f), Color.White);
            }
        }
    }
}
