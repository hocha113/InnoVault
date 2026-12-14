using InnoVault.Rigs2D.Runtime;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using Terraria;
using Terraria.ModLoader;

namespace InnoVault.Combat
{
    /// <summary>
    /// NPC 被胶囊命中的一次查询结果
    /// </summary>
    public struct NPCHurtboxHit
    {
        /// <summary>命中的 NPC</summary>
        public NPC NPC;
        /// <summary>接触（法线从攻击体指向 NPC）</summary>
        public Rig2DContact Contact;
        /// <summary>攻击体一侧的下标</summary>
        public int AttackIndex;
        /// <summary>NPC 受击胶囊的下标（按矩形判定时为 -1）</summary>
        public int HurtboxIndex;
    }

    /// <summary>
    /// NPC 胶囊受击盒：大型或多部位 NPC 每帧发布自身的身体胶囊（<see cref="Publish(NPC, Rig2DInstance, string, Func{Vector2, Vector2}, float, bool)"/>），
    /// 使玩家弹幕、近战挥砍与接触伤害改按胶囊形状判定，避免大包围盒空隙处产生误判
    /// <br/>弹幕：在 <c>CanBeHitByProjectile</c> 预筛（位于原版矩形碰撞之前，无需 IL 补丁）；自带自定义碰撞的弹幕（如激光、鞭子）使用其 <c>Colliding</c> 对胶囊采样矩形逐段测试。
    /// 近战：在 <c>CanCollideWithPlayerMeleeAttack</c> 中直接与挥砍矩形检测。接触伤害：在 <c>CanHitPlayer</c> 中与玩家碰撞箱检测
    /// <br/>各端各自计算并发布（客户端骨架原本就会每帧步进）；超过 2 个游戏帧未更新时自动回退到原版矩形判定
    /// </summary>
    public sealed class NPCHurtbox : GlobalNPC
    {
        private static readonly List<Rig2DCapsule>[] shapes = new List<Rig2DCapsule>[Main.maxNPCs];
        private static readonly uint[] ticks = new uint[Main.maxNPCs];
        private static readonly int[] types = new int[Main.maxNPCs];
        private static readonly bool[] contactByShape = new bool[Main.maxNPCs];
        private static Func<Projectile, Rectangle> damageHitbox;
        private static bool damageHitboxResolved;

        /// <summary>
        /// 发布 NPC 当前帧的世界空间受击胶囊
        /// </summary>
        /// <param name="npc">NPC</param>
        /// <param name="capsules">受击胶囊</param>
        /// <param name="contactDamage">接触伤害是否同步按胶囊判定（默认开启）</param>
        public static void Publish(NPC npc, ReadOnlySpan<Rig2DCapsule> capsules, bool contactDamage = true) {
            if (npc == null || (uint)npc.whoAmI >= (uint)Main.maxNPCs) {
                return;
            }
            List<Rig2DCapsule> list = Begin(npc, contactDamage);
            for (int i = 0; i < capsules.Length; i++) {
                list.Add(capsules[i]);
            }
        }

        /// <summary>
        /// 从骨架胶囊组发布受击盒（画布空间骨架需提供 <paramref name="transform"/> 与 <paramref name="radiusScale"/>）
        /// </summary>
        public static void Publish(NPC npc, Rig2DInstance rig, string group, Func<Vector2, Vector2> transform = null, float radiusScale = 1f, bool contactDamage = true) {
            if (npc == null || (uint)npc.whoAmI >= (uint)Main.maxNPCs) {
                return;
            }
            Rig2DHit.GatherGroup(rig, group, Begin(npc, contactDamage), transform, radiusScale);
        }

        private static List<Rig2DCapsule> Begin(NPC npc, bool contactDamage) {
            int i = npc.whoAmI;
            List<Rig2DCapsule> list = shapes[i] ??= new List<Rig2DCapsule>(16);
            list.Clear();
            ticks[i] = Main.GameUpdateCount;
            types[i] = npc.type;
            contactByShape[i] = contactDamage;
            return list;
        }

        /// <summary>
        /// 撤回指定 NPC 的胶囊受击盒（恢复为原版矩形判定）
        /// </summary>
        public static void Withdraw(NPC npc) {
            if (npc != null && (uint)npc.whoAmI < (uint)Main.maxNPCs) {
                shapes[npc.whoAmI]?.Clear();
                types[npc.whoAmI] = 0;
            }
        }

        /// <summary>
        /// 获取指定 NPC 当前有效的受击胶囊（2 个游戏帧内发布且 NPC 类型一致）
        /// </summary>
        public static bool TryGet(NPC npc, out ReadOnlySpan<Rig2DCapsule> capsules) {
            capsules = default;
            if (npc == null || !npc.active || (uint)npc.whoAmI >= (uint)Main.maxNPCs) {
                return false;
            }
            int i = npc.whoAmI;
            List<Rig2DCapsule> list = shapes[i];
            if (list == null || list.Count == 0 || types[i] != npc.type || Main.GameUpdateCount - ticks[i] > 2u) {
                return false;
            }
            capsules = CollectionsMarshal.AsSpan(list);
            return true;
        }

        /// <summary>
        /// 判断矩形是否与 NPC 身体相交（有有效受击盒时按胶囊判定，否则按原版矩形判定）
        /// </summary>
        public static bool Intersects(NPC npc, Rectangle rect) {
            if (TryGet(npc, out ReadOnlySpan<Rig2DCapsule> caps)) {
                return Rig2DHit.CapsulesIntersect(caps, rect, out _);
            }
            return npc != null && npc.Hitbox.Intersects(rect);
        }

        /// <summary>
        /// 计算攻击胶囊组与 NPC 身体的最深接触（有有效受击盒时按胶囊对胶囊，否则按胶囊对矩形）
        /// </summary>
        public static bool Contact(NPC npc, ReadOnlySpan<Rig2DCapsule> attack, out NPCHurtboxHit hit) {
            hit = default;
            hit.NPC = npc;
            hit.AttackIndex = hit.HurtboxIndex = -1;
            if (npc == null || !npc.active || attack.Length == 0) {
                return false;
            }
            if (TryGet(npc, out ReadOnlySpan<Rig2DCapsule> caps)) {
                if (Rig2DHit.CapsulesContact(caps, attack, out Rig2DGroupContact gc)) {
                    hit.Contact = gc.Contact;
                    hit.HurtboxIndex = gc.IndexA;
                    hit.AttackIndex = gc.IndexB;
                    return true;
                }
                return false;
            }
            if (Rig2DHit.CapsulesRectContact(attack, npc.Hitbox, out Rig2DContact c, out int index)) {
                hit.Contact = new Rig2DContact(c.Point, -c.Normal, c.Depth);
                hit.AttackIndex = index;
                return true;
            }
            return false;
        }

        /// <summary>
        /// 计算扫掠轨迹（高速挥动的武器或肢体）与 NPC 身体的最早接触
        /// </summary>
        public static bool Contact(NPC npc, Rig2DBoneSweep sweep, float radius, float fromFrac, out NPCHurtboxHit hit) {
            hit = default;
            hit.NPC = npc;
            hit.AttackIndex = hit.HurtboxIndex = -1;
            if (npc == null || !npc.active || sweep == null || sweep.Count == 0) {
                return false;
            }
            if (TryGet(npc, out ReadOnlySpan<Rig2DCapsule> caps)) {
                if (sweep.SweepContact(caps, radius, fromFrac, out Rig2DSweepHit sh)) {
                    hit.Contact = sh.Contact;
                    hit.HurtboxIndex = sh.TargetIndex;
                    return true;
                }
                return false;
            }
            if (sweep.SweepIntersects(npc.Hitbox, radius, fromFrac, out _)) {
                Vector2 tip = sweep.History[^1].Tip;
                Vector2 n = npc.Center - tip;
                hit.Contact = new Rig2DContact(npc.Hitbox.ClosestPointInRect(tip), n.LengthSquared() > 1e-4f ? Vector2.Normalize(n) : Vector2.UnitX, radius);
                return true;
            }
            return false;
        }

        /// <summary>
        /// 使用攻击胶囊组遍历全部 NPC，将命中结果（每个 NPC 取最深接触）写入 <paramref name="results"/> 并返回命中数。
        /// <paramref name="filter"/> 为空时默认跳过友好 NPC 与不可受伤的 NPC
        /// </summary>
        public static int Query(ReadOnlySpan<Rig2DCapsule> attack, List<NPCHurtboxHit> results, Func<NPC, bool> filter = null) {
            if (attack.Length == 0) {
                return 0;
            }
            Rectangle bounds = attack[0].Bounds;
            for (int i = 1; i < attack.Length; i++) {
                bounds = Rectangle.Union(bounds, attack[i].Bounds);
            }
            int added = 0;
            for (int i = 0; i < Main.maxNPCs; i++) {
                NPC npc = Main.npc[i];
                if (!npc.active) {
                    continue;
                }
                if (filter != null ? !filter(npc) : npc.friendly || npc.dontTakeDamage) {
                    continue;
                }
                if (!npc.Hitbox.Intersects(bounds)) {
                    continue;
                }
                if (Contact(npc, attack, out NPCHurtboxHit hit)) {
                    results?.Add(hit);
                    added++;
                }
            }
            return added;
        }

        //==================== 原版判定预筛 ====================

        /// <inheritdoc/>
        public override bool? CanBeHitByProjectile(NPC npc, Projectile projectile) {
            if (!TryGet(npc, out ReadOnlySpan<Rig2DCapsule> caps)) {
                return null;
            }
            Rectangle myRect = DamageHitbox(projectile);
            if (Rig2DHit.CapsulesIntersect(caps, myRect, out _)) {
                return null;
            }
            //常规矩形未命中胶囊时，对自带自定义碰撞的弹幕（激光、鞭子等）先用整框快速排除，再沿胶囊分段探测
            if (!projectile.Colliding(myRect, npc.Hitbox)) {
                return false;
            }
            for (int c = 0; c < caps.Length; c++) {
                Rig2DCapsule cap = caps[c];
                float len = cap.Length;
                int n = Math.Max(1, (int)MathF.Ceiling(len / MathF.Max(cap.Radius, 1f)) + 1);
                int half = Math.Max(1, (int)(cap.Radius * 0.85f));
                for (int k = 0; k < n; k++) {
                    Vector2 p = n == 1 ? cap.A : Vector2.Lerp(cap.A, cap.B, k / (float)(n - 1));
                    Rectangle probe = new((int)p.X - half, (int)p.Y - half, half * 2, half * 2);
                    if (projectile.Colliding(myRect, probe)) {
                        return null;
                    }
                }
            }
            return false;
        }

        /// <inheritdoc/>
        public override bool? CanCollideWithPlayerMeleeAttack(NPC npc, Player player, Item item, Rectangle meleeAttackHitbox) {
            if (!TryGet(npc, out ReadOnlySpan<Rig2DCapsule> caps)) {
                return null;
            }
            return Rig2DHit.CapsulesIntersect(caps, meleeAttackHitbox, out _) ? null : false;
        }

        /// <inheritdoc/>
        public override bool CanHitPlayer(NPC npc, Player target, ref int cooldownSlot) {
            if (!contactByShape[npc.whoAmI] || !TryGet(npc, out ReadOnlySpan<Rig2DCapsule> caps)) {
                return true;
            }
            return Rig2DHit.CapsulesIntersect(caps, target.Hitbox, out _);
        }

        //原版 Projectile.Damage 用的伤害矩形（私有方法：部分弹种外扩 + ModifyDamageHitbox）
        private static Rectangle DamageHitbox(Projectile projectile) {
            if (!damageHitboxResolved) {
                damageHitboxResolved = true;
                MethodInfo m = typeof(Projectile).GetMethod("Damage_GetHitbox", BindingFlags.NonPublic | BindingFlags.Instance);
                if (m != null) {
                    try {
                        damageHitbox = m.CreateDelegate<Func<Projectile, Rectangle>>();
                    } catch {
                        damageHitbox = null;
                    }
                }
            }
            if (damageHitbox != null) {
                return damageHitbox(projectile);
            }
            Rectangle r = projectile.Hitbox;
            ProjectileLoader.ModifyDamageHitbox(projectile, ref r);
            return r;
        }

        internal static void ClearAll() {
            for (int i = 0; i < shapes.Length; i++) {
                shapes[i]?.Clear();
                types[i] = 0;
            }
        }

        /// <inheritdoc/>
        public override void Unload() {
            ClearAll();
            damageHitbox = null;
            damageHitboxResolved = false;
        }
    }
}
