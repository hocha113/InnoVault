using InnoVault.Rigs2D.Runtime;
using InnoVault.Rigs2D.Solvers;
using Microsoft.Xna.Framework;
using System;

namespace InnoVault.Rigs2D.Physics
{
    /// <summary>
    /// 将世界物体挂接到骨骼上：拾起时先保持物体当时的相对骨骼位姿（避免瞬间跳移），
    /// 再在若干帧内平滑过渡到目标握点与握角；脱离时按最近一帧的位移给出线速度与角速度，供调用方生成抛射体
    /// <br/>骨骼局部系：原点为骨骼近端，x 沿骨轴、y 沿骨骼侧向（镜像骨架时侧向和握角同步取反，与贴图件的镜像规则一致）
    /// <br/>双手持械使用 <see cref="WeaponGripSolver"/> 的世界来源（<c>worldWeight</c>）；此类用于单骨挂接（例如手持物件或附着在身上的物体）
    /// <br/>纯本地表现量，挂接与脱离的时机由调用方已同步的状态决定
    /// </summary>
    public sealed class Rig2DAttachment
    {
        private Vector2 fromOffset;
        private float fromRotation;
        private float blendFrames;
        private float blendTime;
        private Vector2 lastPosition;
        private float lastRotation;
        private bool hasLast;

        /// <summary>挂接的目标骨架（脱离后保留，便于再次挂接）</summary>
        public Rig2DInstance Rig { get; private set; }
        /// <summary>挂接的骨骼索引；未挂接时为 -1</summary>
        public int Bone { get; private set; } = -1;
        /// <summary>当前是否处于挂接状态</summary>
        public bool Attached => Bone >= 0 && Rig != null;
        /// <summary>物体位置（骨架空间，世界骨架即世界坐标）；未挂接时由调用方写入</summary>
        public Vector2 Position { get; set; }
        /// <summary>物体朝向（弧度）；未挂接时由调用方写入</summary>
        public float Rotation { get; set; }
        /// <summary>目标握点（骨骼局部，Scale 为 1 的像素）</summary>
        public Vector2 GripOffset { get; set; }
        /// <summary>目标握角（相对骨轴，弧度）</summary>
        public float GripRotation { get; set; }
        /// <summary>最近一帧的线速度（像素 / 帧）：扔出时的初速度</summary>
        public Vector2 Velocity { get; private set; }
        /// <summary>最近一帧的角速度（弧度 / 帧）：扔出时的自转</summary>
        public float AngularVelocity { get; private set; }
        /// <summary>混入握法的进度（0 = 刚抓住时的相对位姿，1 = 握法）</summary>
        public float Blend => blendFrames <= 0f ? 1f : MathHelper.Clamp(blendTime / blendFrames, 0f, 1f);

        /// <summary>
        /// 未挂接时直接设置世界位姿，并按帧间位移更新速度
        /// </summary>
        public void SetWorld(Vector2 position, float rotation) {
            Position = position;
            Rotation = rotation;
            Track();
        }

        /// <summary>
        /// 挂接到指定骨骼：记录当前相对位姿，并在 <paramref name="blendFrames"/> 帧内过渡到 (<paramref name="gripOffset"/>, <paramref name="gripRotation"/>)
        /// </summary>
        public void Attach(Rig2DInstance rig, int bone, Vector2 gripOffset, float gripRotation, int blendFrames = 8) {
            if (rig == null || (uint)bone >= (uint)rig.Bones.Length) {
                return;
            }
            Rig = rig;
            Bone = bone;
            GripOffset = gripOffset;
            GripRotation = gripRotation;
            ToLocal(Position, Rotation, out fromOffset, out fromRotation);
            this.blendFrames = Math.Max(blendFrames, 0);
            blendTime = 0f;
        }

        /// <summary>
        /// 按骨骼名称挂接
        /// </summary>
        public void Attach(Rig2DInstance rig, string bone, Vector2 gripOffset, float gripRotation, int blendFrames = 8)
            => Attach(rig, rig?.Bone(bone) ?? -1, gripOffset, gripRotation, blendFrames);

        /// <summary>
        /// 脱离骨骼：位姿停留在最后一帧，保留 <see cref="Velocity"/> 与 <see cref="AngularVelocity"/> 供抛出初速度使用
        /// </summary>
        public void Detach() => Bone = -1;

        /// <summary>
        /// 每帧在 <c>rig.Step()</c> 之后调用：挂接期间按混合后的骨骼局部位姿计算世界位姿，并更新速度
        /// </summary>
        public void Update(float dt = 1f) {
            if (Attached) {
                if (dt > 0f) {
                    blendTime += dt;
                }
                float e = Spring2D.SmoothStep01(Blend);
                Vector2 offset = Vector2.Lerp(fromOffset, GripOffset, e);
                float rot = fromRotation + MathHelper.WrapAngle(GripRotation - fromRotation) * e;
                FromLocal(offset, rot, out Vector2 p, out float r);
                Position = p;
                Rotation = r;
            }
            if (dt > 0f) {
                Track(dt);
            }
        }

        private void Track(float dt = 1f) {
            if (hasLast && dt > 0f) {
                Velocity = (Position - lastPosition) / dt;
                AngularVelocity = MathHelper.WrapAngle(Rotation - lastRotation) / dt;
            }
            lastPosition = Position;
            lastRotation = Rotation;
            hasLast = true;
        }

        /// <summary>
        /// 骨骼局部位姿 → 骨架空间
        /// </summary>
        public void FromLocal(Vector2 offset, float localRotation, out Vector2 position, out float rotation) {
            ref Bone2D b = ref Rig.Bones[Bone];
            float sign = Rig.MirrorSign;
            float s = MathF.Max(Rig.Scale, 0.001f);
            Vector2 ex = Rig2DMath.Dir(b.Dir);
            Vector2 ey = new Vector2(-ex.Y, ex.X) * sign;
            position = b.Pos + (ex * offset.X + ey * offset.Y) * s;
            rotation = b.Dir + localRotation * sign;
        }

        /// <summary>
        /// 骨架空间位姿 → 骨骼局部
        /// </summary>
        public void ToLocal(Vector2 position, float rotation, out Vector2 offset, out float localRotation) {
            ref Bone2D b = ref Rig.Bones[Bone];
            float sign = Rig.MirrorSign;
            float s = MathF.Max(Rig.Scale, 0.001f);
            Vector2 ex = Rig2DMath.Dir(b.Dir);
            Vector2 ey = new Vector2(-ex.Y, ex.X) * sign;
            Vector2 d = (position - b.Pos) / s;
            offset = new Vector2(Vector2.Dot(d, ex), Vector2.Dot(d, ey));
            localRotation = MathHelper.WrapAngle(rotation - b.Dir) * sign;
        }
    }
}
