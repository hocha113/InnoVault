using InnoVault.Rigs2D.Runtime;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Terraria;
using Terraria.DataStructures;

namespace InnoVault.Combat
{
    /// <summary>
    /// 攻击体积的生效阵营
    /// </summary>
    [Flags]
    public enum AttackTeam
    {
        /// <summary>无目标（暂存）</summary>
        None = 0,
        /// <summary>敌方攻击（命中玩家）</summary>
        Hostile = 1,
        /// <summary>友方攻击（命中 NPC）</summary>
        Friendly = 2,
        /// <summary>双方阵营</summary>
        Both = Hostile | Friendly,
    }

    /// <summary>
    /// 冲量方向的计算方式
    /// </summary>
    public enum AttackImpulseMode
    {
        /// <summary>固定世界向量 <see cref="AttackVolume.Impulse"/></summary>
        Fixed,
        /// <summary>从攻击者中心指向接触点，大小为 <see cref="AttackVolume.ImpulseMagnitude"/>，再叠加 <see cref="AttackVolume.Impulse"/>（常用于附加挑空分量）</summary>
        AwayFromOwner,
        /// <summary>沿接触法线方向（将受击方推出攻击体积），大小为 <see cref="AttackVolume.ImpulseMagnitude"/>，再叠加 <see cref="AttackVolume.Impulse"/></summary>
        AlongNormal,
        /// <summary>沿扫掠速度方向（<see cref="AttackVolume.Sweep"/> 在命中点的速度方向），大小为 <see cref="AttackVolume.ImpulseMagnitude"/>，再叠加 <see cref="AttackVolume.Impulse"/></summary>
        AlongSweep,
    }

    /// <summary>
    /// 常用的受击反应码（<see cref="AttackVolume.Reaction"/> 为调用方自定义整数，以下为常用约定值）
    /// </summary>
    public static class AttackReaction
    {
        /// <summary>轻击：闪白、受击弹簧</summary>
        public const int Flinch = 0;
        /// <summary>踉跄：打断动作、后滑</summary>
        public const int Stagger = 1;
        /// <summary>击飞：整身刚体接管</summary>
        public const int Launch = 2;
        /// <summary>击倒：原地倒地</summary>
        public const int Knockdown = 3;
        /// <summary>抓取 / 固定</summary>
        public const int Grab = 4;
    }

    /// <summary>
    /// 一次攻击体积命中记录，包含来源体积、接触信息、冲量与反应码
    /// </summary>
    public struct AttackHit
    {
        /// <summary>命中的攻击体积</summary>
        public AttackVolume Volume;
        /// <summary>接触信息（接触点位于两表面之间，法线从攻击体积指向受击方）</summary>
        public Rig2DContact Contact;
        /// <summary>按规则解析后的冲量（世界坐标，像素 / 帧）</summary>
        public Vector2 Impulse;
        /// <summary>受击方被命中的形状下标（胶囊组时为下标，矩形为 -1）</summary>
        public int VictimIndex;
        /// <summary>伤害</summary>
        public readonly int Damage => Volume?.Damage ?? 0;
        /// <summary>反应码</summary>
        public readonly int Reaction => Volume?.Reaction ?? 0;
        /// <summary>顿帧</summary>
        public readonly int HitStop => Volume?.HitStop ?? 0;
        /// <summary>能否格挡</summary>
        public readonly bool Blockable => Volume?.Blockable ?? false;
    }

    /// <summary>
    /// 攻击体积：攻击方每帧发布当前的伤害区域与附加受力信息，由受击方在本机查询并结算（与原版 NPC 接触伤害和敌方弹幕的判定端一致）。
    /// 可携带冲量、受击反应、顿帧、格挡标记与攻击 ID，无需额外生成短生命周期弹幕充当伤害窗口
    /// <br/>用法（攻击方每帧在骨架步进之后调用）：<c>volume.Clear(); volume.AddGroup(rig, "kickFoot"); volume.AttackId = attackId; volume.Publish();</c>。
    /// 仅在生效帧内发布；<see cref="AttackId"/> 每次出招更换，配合受击方的 <see cref="AttackHitMemory"/> 保证同一招多帧接触只结算一次
    /// <br/>联机：各端依据已同步的状态自行计算攻击形状，受击方在本机判定，体积本身不同步；需要服务端权威处理的受击反应通过 <see cref="HitEvents"/> 发送
    /// <br/>未自行接管受击的普通玩家，其受到的 <see cref="AttackTeam.Hostile"/> 体积由 InnoVault 按原版 <c>Player.Hurt</c> 结算，见 <see cref="IAttackVolumeReceiver"/>
    /// </summary>
    public sealed class AttackVolume
    {
        private readonly List<Rig2DCapsule> shape = [];
        internal uint expireTick;
        internal bool published;

        /// <summary>
        /// 创建一个攻击体积
        /// </summary>
        /// <param name="owner">攻击者（NPC / 弹幕 / 玩家）</param>
        /// <param name="slot">同一攻击者的体积槽位（用于区分多个独立部位）</param>
        public AttackVolume(Entity owner = null, int slot = 0) {
            Owner = owner;
            Slot = slot;
        }

        /// <summary>攻击者（用于推导死亡原因、身份标识与方向）</summary>
        public Entity Owner { get; set; }
        /// <summary>同一攻击者的体积槽位</summary>
        public int Slot { get; set; }
        /// <summary>攻击 ID：每次出招更换，受击方按 (攻击者, 槽位, 攻击 ID) 避免同一招重复命中</summary>
        public int AttackId { get; set; }
        /// <summary>目标阵营</summary>
        public AttackTeam Team { get; set; } = AttackTeam.Hostile;
        /// <summary>伤害</summary>
        public int Damage { get; set; }
        /// <summary>原版击退（普通玩家走 <c>Player.Hurt</c> 时使用）</summary>
        public float Knockback { get; set; } = 6f;
        /// <summary>冲量（<see cref="AttackImpulseMode.Fixed"/> 时为全部冲量，其余模式下叠加在方向冲量上）</summary>
        public Vector2 Impulse { get; set; }
        /// <summary>冲量方向规则</summary>
        public AttackImpulseMode ImpulseMode { get; set; } = AttackImpulseMode.Fixed;
        /// <summary>方向冲量的大小（像素 / 帧）</summary>
        public float ImpulseMagnitude { get; set; }
        /// <summary>反应码（见 <see cref="AttackReaction"/>，由调用方自定义）</summary>
        public int Reaction { get; set; }
        /// <summary>顿帧（帧）</summary>
        public int HitStop { get; set; }
        /// <summary>能否格挡</summary>
        public bool Blockable { get; set; } = true;
        /// <summary>扫掠轨迹：用于高速挥动部位的帧间连续碰撞检测（可与静态形状列表同时使用）</summary>
        public Rig2DBoneSweep Sweep { get; set; }
        /// <summary>扫掠线段的半径（世界像素）</summary>
        public float SweepRadius { get; set; } = 16f;
        /// <summary>扫掠刃段起点（占线段长度比例）</summary>
        public float SweepFromFrac { get; set; }
        /// <summary>普通玩家结算时的免疫槽（<c>ImmunityCooldownID</c>，-1 表示通用无敌帧）</summary>
        public int CooldownSlot { get; set; } = -1;
        /// <summary>死亡原因（为空时按攻击者类型自动生成）</summary>
        public PlayerDeathReason DeathReason { get; set; }
        /// <summary>是否允许 InnoVault 按原版 <c>Player.Hurt</c> 直接结算普通玩家（关闭时仅供查询）</summary>
        public bool HurtsPlayers { get; set; } = true;
        /// <summary>调用方附加的自定义数据</summary>
        public object Payload { get; set; }
        /// <summary>静态形状列表（世界空间胶囊）</summary>
        public IReadOnlyList<Rig2DCapsule> Shape => shape;
        /// <summary>当前帧是否已发布</summary>
        public bool Published => published && AttackVolumes.IsLive(this);

        //==================== 形状 ====================

        /// <summary>清空形状（每帧重建前调用）</summary>
        public AttackVolume Clear() {
            shape.Clear();
            return this;
        }

        /// <summary>添加一个胶囊</summary>
        public AttackVolume Add(in Rig2DCapsule capsule) {
            shape.Add(capsule);
            return this;
        }

        /// <summary>添加一个胶囊</summary>
        public AttackVolume Add(Vector2 a, Vector2 b, float radius) => Add(new Rig2DCapsule(a, b, radius, shape.Count));

        /// <summary>添加一个圆形</summary>
        public AttackVolume AddCircle(Vector2 center, float radius) => Add(Rig2DCapsule.Circle(center, radius, shape.Count));

        /// <summary>
        /// 将骨架指定胶囊组当前帧的世界形状加入体积（画布空间骨架需提供 <paramref name="transform"/> 与 <paramref name="radiusScale"/>）
        /// </summary>
        public AttackVolume AddGroup(Rig2DInstance rig, string group, Func<Vector2, Vector2> transform = null, float radiusScale = 1f) {
            Rig2DHit.GatherGroup(rig, group, shape, transform, radiusScale);
            return this;
        }

        /// <summary>
        /// 发布体积并保持 <paramref name="lifeFrames"/> 个游戏帧（默认 2 帧，用于覆盖 NPC 更新与玩家更新之间的帧序差）
        /// </summary>
        public void Publish(int lifeFrames = 2) => AttackVolumes.Publish(this, lifeFrames);

        /// <summary>提前收回体积</summary>
        public void Retract() => AttackVolumes.Retract(this);

        //==================== 测试 ====================

        /// <summary>
        /// 与受击胶囊组检测最深接触（优先检测扫掠轨迹以捕获帧间穿透）
        /// </summary>
        public bool Test(ReadOnlySpan<Rig2DCapsule> victim, out AttackHit hit) {
            hit = default;
            hit.Volume = this;
            hit.VictimIndex = -1;
            if (victim.Length == 0) {
                return false;
            }
            if (Sweep != null && Sweep.Count > 0 && Sweep.SweepContact(victim, SweepRadius, SweepFromFrac, out Rig2DSweepHit sh)) {
                hit.Contact = sh.Contact;
                hit.VictimIndex = sh.TargetIndex;
                hit.Impulse = ResolveImpulse(hit.Contact);
                return true;
            }
            if (shape.Count == 0) {
                return false;
            }
            //法线约定为从攻击体指向受击方，因此将受击方作为 A
            if (Rig2DHit.CapsulesContact(victim, CollectionsMarshal.AsSpan(shape), out Rig2DGroupContact gc)) {
                hit.Contact = gc.Contact;
                hit.VictimIndex = gc.IndexA;
                hit.Impulse = ResolveImpulse(hit.Contact);
                return true;
            }
            return false;
        }

        /// <summary>
        /// 与受击矩形（玩家或普通 NPC 的碰撞箱）检测接触
        /// </summary>
        public bool Test(Rectangle victim, out AttackHit hit) {
            hit = default;
            hit.Volume = this;
            hit.VictimIndex = -1;
            if (Sweep != null && Sweep.Count > 0 && Sweep.SweepIntersects(victim, SweepRadius, SweepFromFrac, out _)) {
                Vector2 center = new(victim.X + victim.Width * 0.5f, victim.Y + victim.Height * 0.5f);
                Vector2 tip = Sweep.History[^1].Tip;
                Vector2 n = center - tip;
                hit.Contact = new Rig2DContact(center, n.LengthSquared() > 1e-4f ? Vector2.Normalize(n) : Vector2.UnitX, SweepRadius);
                hit.Impulse = ResolveImpulse(hit.Contact);
                return true;
            }
            float deepest = float.MinValue;
            bool any = false;
            for (int i = 0; i < shape.Count; i++) {
                if (Rig2DHit.CapsuleRectContact(shape[i], victim, out Rig2DContact c) && c.Depth > deepest) {
                    deepest = c.Depth;
                    //胶囊对矩形返回的法线从矩形指向胶囊，取反以保持从攻击体指向受击方
                    hit.Contact = new Rig2DContact(c.Point, -c.Normal, c.Depth);
                    any = true;
                }
            }
            if (any) {
                hit.Impulse = ResolveImpulse(hit.Contact);
            }
            return any;
        }

        /// <summary>
        /// 按 <see cref="ImpulseMode"/> 解析一处接触的冲量
        /// </summary>
        public Vector2 ResolveImpulse(in Rig2DContact contact) {
            Vector2 dir;
            switch (ImpulseMode) {
                case AttackImpulseMode.AwayFromOwner:
                    dir = Owner != null ? contact.Point - Owner.Center : contact.Normal;
                    break;
                case AttackImpulseMode.AlongNormal:
                    dir = contact.Normal;
                    break;
                case AttackImpulseMode.AlongSweep:
                    dir = Sweep != null ? Sweep.PointVelocity(1f) : contact.Normal;
                    break;
                default:
                    return Impulse;
            }
            if (dir.LengthSquared() < 1e-6f) {
                dir = contact.Normal;
            }
            if (dir.LengthSquared() > 1e-6f) {
                dir.Normalize();
            }
            return dir * ImpulseMagnitude + Impulse;
        }

        /// <summary>
        /// 攻击者身份键（受击记忆用）：类别 + 下标 + 类型
        /// </summary>
        internal long OwnerKey {
            get {
                return Owner switch {
                    NPC npc => (1L << 60) | ((long)npc.whoAmI << 32) | (uint)npc.type,
                    Projectile p => (2L << 60) | ((long)p.owner << 40) | ((long)p.identity << 16) | (uint)(p.type & 0xFFFF),
                    Player pl => (3L << 60) | (uint)pl.whoAmI,
                    null => 0L,
                    _ => (4L << 60) | (uint)Owner.whoAmI,
                };
            }
        }
    }
}
