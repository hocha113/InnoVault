using InnoVault.Rigs2D.Data;
using InnoVault.Rigs2D.Runtime;
using InnoVault.Rigs2D.Solvers;
using Microsoft.Xna.Framework;
using System;

namespace InnoVault.Rigs2D.Physics
{
    /// <summary>
    /// 骨架级受击反应层（<see cref="Rig2DInstance.Reactions"/>）：在指定作用点施加冲量，按衰减推力场分配到各骨骼与肢体末端，
    /// 通过阻尼弹簧叠加形变并自动回弹归零
    /// <br/>推力场分布为 <c>v(x) = 冲量 × exp(−|x − 作用点|² / 半径²)</c>。按父到子顺序执行线性化正向运动学：
    /// 根骨随 <see cref="RootGain"/> 产生位移，每根子骨的近端跟随父骨实际运动，再附加一个转角使尖端贴合推力场速度
    /// （例如躯干受击时下段后仰、头部与四肢末端滞后产生惯性甩动）。
    /// 骨角弹簧在静息传播前叠加，肢体末端求解器（见 <see cref="IRig2DReactive"/>）另有一组相对肢根滞后的偏移弹簧
    /// <br/>顿帧期间（<c>rig.Step(0)</c>）弹簧不推进，期间施加的冲量仅累积速度，恢复推进时一并释放
    /// <br/>坐标空间：作用点与冲量均位于骨架空间（画布骨架可先经 <see cref="Rig2DCanvas.Unmap"/> 转换），冲量单位为作用点处速度（像素 / 帧）
    /// </summary>
    public sealed class Rig2DReactions
    {
        private float[] angle = [];
        private float[] angularVelocity = [];
        private float[] boneGain = [];
        private float[] kick = [];
        private Vector2[] proxVel = [];
        private Vector2 rootOffset;
        private Vector2 rootVelocity;
        private Vector2[] offset = [];
        private Vector2[] offsetVelocity = [];
        private float[] solverGain = [];
        private bool active;
        private bool wroteNonZero;

        internal Rig2DReactions(Rig2DInstance rig) {
            Rig = rig;
        }

        /// <summary>所属骨架</summary>
        public Rig2DInstance Rig { get; }
        /// <summary>推力场半径（Scale 为 1 的像素）：越大，单次冲击影响的骨骼越多</summary>
        public float Radius { get; set; } = 140f;
        /// <summary>骨角弹簧固有频率（赫兹）：越高回弹越快</summary>
        public float Frequency { get; set; } = 2.4f;
        /// <summary>骨角弹簧阻尼比（小于 1 时有过冲余摆）</summary>
        public float DampingRatio { get; set; } = 0.4f;
        /// <summary>骨角整体增益</summary>
        public float Gain { get; set; } = 1f;
        /// <summary>根骨受推位移比例（0 表示根骨固定、仅骨链旋转；非零时受击会带动根骨偏移）</summary>
        public float RootGain { get; set; } = 0.35f;
        /// <summary>单骨附加角上限（弧度）</summary>
        public float MaxAngle { get; set; } = 0.7f;
        /// <summary>肢体末端偏移弹簧的固有频率（赫兹）</summary>
        public float EffectorFrequency { get; set; } = 3f;
        /// <summary>肢体末端偏移弹簧的阻尼比</summary>
        public float EffectorDampingRatio { get; set; } = 0.45f;
        /// <summary>肢体末端整体增益</summary>
        public float EffectorGain { get; set; } = 0.8f;
        /// <summary>末端偏移上限（Scale 为 1 的像素）</summary>
        public float MaxOffset { get; set; } = 90f;
        /// <summary>是否还有没回零的弹簧</summary>
        public bool Active => active;

        //==================== 配置 ====================

        internal void Rebuild() {
            Rig2DDefinition def = Rig.Definition;
            int n = def?.BoneCount ?? 0;
            int sc = Rig.Solvers.Length;
            if (angle.Length != n) {
                angle = new float[n];
                angularVelocity = new float[n];
                kick = new float[n];
                proxVel = new Vector2[n];
                float[] gains = new float[n];
                Array.Fill(gains, 1f);
                boneGain = gains;
            }
            if (offset.Length != sc) {
                offset = new Vector2[sc];
                offsetVelocity = new Vector2[sc];
                float[] gains = new float[sc];
                Array.Fill(gains, 1f);
                solverGain = gains;
            }
            //骨架拓扑变化（热重载重建）后清空原有弹簧状态
            Clear();
            ApplyDefinition();
        }

        /// <summary>
        /// 从定义的 <c>reactions</c> 配置块读取参数（无该块时保持当前值），在绑定与热重载后自动调用。
        /// 配置块中包含 <c>bones</c> 或 <c>solvers</c> 时，未列出的骨骼或求解器增益重置为 1
        /// </summary>
        public void ApplyDefinition() {
            Solver2DDef p = Rig.Definition?.ReactionParams;
            if (p?.Params == null) {
                return;
            }
            Radius = p.GetFloat("radius", Radius);
            Frequency = p.GetFloat("frequency", Frequency);
            DampingRatio = p.GetFloat("dampingRatio", DampingRatio);
            Gain = p.GetFloat("gain", Gain);
            RootGain = p.GetFloat("rootGain", RootGain);
            MaxAngle = p.GetAngle("maxAngle", MaxAngle);
            EffectorFrequency = p.GetFloat("effectorFrequency", EffectorFrequency);
            EffectorDampingRatio = p.GetFloat("effectorDampingRatio", EffectorDampingRatio);
            EffectorGain = p.GetFloat("effectorGain", EffectorGain);
            MaxOffset = p.GetFloat("maxOffset", MaxOffset);
            if (p.Params["bones"] is Newtonsoft.Json.Linq.JObject bones) {
                Array.Fill(boneGain, 1f);
                foreach (Newtonsoft.Json.Linq.JProperty kv in bones.Properties()) {
                    int b = Rig.Bone(kv.Name);
                    if (b < 0) {
                        Rig2DPlatform.LogError($"[Rig2D:{Rig.Name}:reactions]", $"reactions.bones: bone '{kv.Name}' not found");
                        continue;
                    }
                    if (kv.Value.Type is Newtonsoft.Json.Linq.JTokenType.Float or Newtonsoft.Json.Linq.JTokenType.Integer) {
                        boneGain[b] = (float)kv.Value;
                    }
                }
            }
            if (p.Params["solvers"] is Newtonsoft.Json.Linq.JObject solvers) {
                Array.Fill(solverGain, 1f);
                foreach (Newtonsoft.Json.Linq.JProperty kv in solvers.Properties()) {
                    Rig2DSolver s = Rig.Solver(kv.Name);
                    if (s == null) {
                        Rig2DPlatform.LogError($"[Rig2D:{Rig.Name}:reactions]", $"reactions.solvers: solver '{kv.Name}' not found");
                        continue;
                    }
                    if (kv.Value.Type is Newtonsoft.Json.Linq.JTokenType.Float or Newtonsoft.Json.Linq.JTokenType.Integer) {
                        SetSolverGain(s, (float)kv.Value);
                    }
                }
            }
        }

        /// <summary>
        /// 单骨增益（缺省 1；0 = 这根骨不受击，例如不想让根骨转动带着全身晃）
        /// </summary>
        public void SetBoneGain(int bone, float gain) {
            if ((uint)bone < (uint)boneGain.Length) {
                boneGain[bone] = gain;
            }
        }

        /// <summary>
        /// 按名设单骨增益
        /// </summary>
        public void SetBoneGain(string bone, float gain) => SetBoneGain(Rig.Bone(bone), gain);

        /// <summary>
        /// 取单骨增益
        /// </summary>
        public float BoneGain(int bone) => (uint)bone < (uint)boneGain.Length ? boneGain[bone] : 0f;

        /// <summary>
        /// 单个肢体求解器的末端增益（默认 1；0 表示该肢体不产生末端滞后反应）
        /// </summary>
        public void SetSolverGain(Rig2DSolver solver, float gain) {
            if (solver != null && solver.Rig == Rig && (uint)solver.Slot < (uint)solverGain.Length) {
                solverGain[solver.Slot] = gain;
            }
        }

        /// <summary>
        /// 按名设肢体求解器的末端增益
        /// </summary>
        public void SetSolverGain(string solver, float gain) => SetSolverGain(Rig.Solver(solver), gain);

        /// <summary>
        /// 某骨当前的附加角（弧度，相对父骨的局部增量）
        /// </summary>
        public float BoneAngle(int bone) => (uint)bone < (uint)angle.Length ? angle[bone] : 0f;

        //==================== 打击 ====================

        /// <summary>
        /// 施加一次受击冲量：在 <paramref name="contact"/> 处施加 <paramref name="impulse"/>（作用点速度，像素 / 帧，骨架空间），
        /// 按推力场为各骨骼叠加角速度、为各肢体末端叠加滞后速度。多次冲量会累加；顿帧期间仅累积速度而不推进回弹
        /// </summary>
        /// <param name="contact">作用点（骨架空间）</param>
        /// <param name="impulse">冲量（作用点处的速度）</param>
        /// <param name="gain">本次冲量倍率</param>
        /// <param name="radius">本次推力场半径（Scale 为 1 的像素，≤ 0 取 <see cref="Radius"/>）</param>
        public void Hit(Vector2 contact, Vector2 impulse, float gain = 1f, float radius = -1f) {
            Rig2DDefinition def = Rig.Definition;
            if (def == null || Rig.Bones.Length == 0 || angle.Length != Rig.Bones.Length) {
                return;
            }
            if (impulse.LengthSquared() < 1e-8f || gain == 0f) {
                return;
            }
            float scale = MathF.Max(Rig.Scale, 0.001f);
            float r = (radius > 0f ? radius : Radius) * scale;
            float inv = 1f / MathF.Max(r * r, 1f);
            Vector2 j = impulse * gain;

            //根骨受推偏移，随后由弹簧拉回
            Vector2 rootV = j * MathF.Exp(-Vector2.DistanceSquared(Rig.RootPosition, contact) * inv) * RootGain;
            rootVelocity += rootV;

            //骨：父先子后的线性化正向运动学。近端速度取父骨的实际运动，本骨再转一个角去贴合推力场在尖端的速度
            Bone2D[] bones = Rig.Bones;
            int[] order = def.EvaluationOrder;
            for (int k = 0; k < order.Length; k++) {
                int b = order[k];
                Bone2DDef bd = def.Bones[b];
                ref Bone2D bone = ref bones[b];
                int p = bd.ParentIndex;
                Vector2 vp;
                float inherited = 0f;
                if (p < 0) {
                    vp = rootV;
                }
                else {
                    //挂点随父骨转动：父近端速度 + 父角速度 × 挂点相对父近端的力臂
                    vp = proxVel[p] + Cross(kick[p], bone.Pos - bones[p].Pos);
                    if (bd.InheritRotation) {
                        inherited = kick[p];
                    }
                }
                Vector2 axis = bone.Tip - bone.Pos;
                float l2 = axis.LengthSquared();
                float g = boneGain[b] * Gain;
                float w = inherited;
                if (l2 >= 1f && g != 0f) {
                    Vector2 want = j * MathF.Exp(-Vector2.DistanceSquared(bone.Tip, contact) * inv);
                    //只看垂直于骨轴的分量（骨长不变）：让尖端贴合推力场所需的世界角速度
                    float desired = (axis.X * (want.Y - vp.Y) - axis.Y * (want.X - vp.X)) / l2;
                    w = inherited + (desired - inherited) * g;
                    angularVelocity[b] += w - inherited;
                }
                kick[b] = w;
                proxVel[b] = vp;
            }

            //肢体末端：相对肢根的滞后
            Rig2DSolver[] solvers = Rig.Solvers;
            for (int s = 0; s < solvers.Length && s < offset.Length; s++) {
                if (solvers[s] is not IRig2DReactive limb || !solvers[s].Enabled || limb.ReactionFollows || solverGain[s] == 0f) {
                    continue;
                }
                Vector2 vb = j * MathF.Exp(-Vector2.DistanceSquared(limb.ReactionBase, contact) * inv);
                Vector2 ve = j * MathF.Exp(-Vector2.DistanceSquared(limb.ReactionEffector, contact) * inv);
                offsetVelocity[s] += (ve - vb) * EffectorGain * solverGain[s];
            }
            active = true;
        }

        //ω × r（二维）
        private static Vector2 Cross(float w, Vector2 r) => new(-w * r.Y, w * r.X);

        /// <summary>
        /// 清空全部弹簧（瞬移、复位、死亡）
        /// </summary>
        public void Clear() {
            rootOffset = rootVelocity = Vector2.Zero;
            Array.Clear(angle);
            Array.Clear(angularVelocity);
            Array.Clear(offset);
            Array.Clear(offsetVelocity);
            active = false;
            WriteOut();
        }

        //==================== 推进 ====================

        internal void Advance(float dt) {
            if (!active) {
                if (wroteNonZero) {
                    WriteOut();
                }
                return;
            }
            if (dt > 0f) {
                const float perFrame = MathHelper.TwoPi / 60f;
                float w = MathF.Max(Frequency, 0.01f) * perFrame;
                float z = MathF.Max(DampingRatio, 0f);
                float maxA = MathF.Max(MaxAngle, 0f);
                bool any = false;
                for (int b = 0; b < angle.Length; b++) {
                    float a = angle[b];
                    float v = angularVelocity[b];
                    if (a == 0f && v == 0f) {
                        continue;
                    }
                    v += (-w * w * a - 2f * z * w * v) * dt;
                    a += v * dt;
                    if (a > maxA) {
                        a = maxA;
                        v = MathF.Min(v, 0f);
                    }
                    else if (a < -maxA) {
                        a = -maxA;
                        v = MathF.Max(v, 0f);
                    }
                    if (MathF.Abs(a) < 1e-4f && MathF.Abs(v) < 1e-4f) {
                        a = v = 0f;
                    }
                    else {
                        any = true;
                    }
                    angle[b] = a;
                    angularVelocity[b] = v;
                }
                if (rootOffset != Vector2.Zero || rootVelocity != Vector2.Zero) {
                    rootVelocity += (-w * w * rootOffset - 2f * z * w * rootVelocity) * dt;
                    rootOffset += rootVelocity * dt;
                    if (rootOffset.LengthSquared() < 0.01f && rootVelocity.LengthSquared() < 0.01f) {
                        rootOffset = rootVelocity = Vector2.Zero;
                    }
                    else {
                        any = true;
                    }
                }
                float we = MathF.Max(EffectorFrequency, 0.01f) * perFrame;
                float ze = MathF.Max(EffectorDampingRatio, 0f);
                float maxO = MathF.Max(MaxOffset, 0f) * MathF.Max(Rig.Scale, 0.001f);
                for (int s = 0; s < offset.Length; s++) {
                    Vector2 o = offset[s];
                    Vector2 u = offsetVelocity[s];
                    if (o == Vector2.Zero && u == Vector2.Zero) {
                        continue;
                    }
                    u += (-we * we * o - 2f * ze * we * u) * dt;
                    o += u * dt;
                    float len = o.Length();
                    if (len > maxO && len > 0f) {
                        o *= maxO / len;
                        //贴着上限时去掉向外的速度分量
                        Vector2 dir = o / maxO;
                        float outward = Vector2.Dot(u, dir);
                        if (outward > 0f) {
                            u -= dir * outward;
                        }
                    }
                    if (o.LengthSquared() < 0.01f && u.LengthSquared() < 0.01f) {
                        o = u = Vector2.Zero;
                    }
                    else {
                        any = true;
                    }
                    offset[s] = o;
                    offsetVelocity[s] = u;
                }
                active = any;
            }
            WriteOut();
        }

        private void WriteOut() {
            float[] target = Rig.reactionRotation;
            Rig.reactionRootOffset = rootOffset;
            bool nonZero = rootOffset != Vector2.Zero;
            int n = Math.Min(target.Length, angle.Length);
            for (int b = 0; b < n; b++) {
                target[b] = angle[b];
                nonZero |= angle[b] != 0f;
            }
            Rig2DSolver[] solvers = Rig.Solvers;
            for (int s = 0; s < solvers.Length && s < offset.Length; s++) {
                if (solvers[s] is IRig2DReactive limb) {
                    limb.ReactionOffset = offset[s];
                    nonZero |= offset[s] != Vector2.Zero;
                }
            }
            wroteNonZero = nonZero;
        }
    }
}
