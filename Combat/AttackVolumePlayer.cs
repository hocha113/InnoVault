using System.Collections.Generic;
using Terraria;
using Terraria.DataStructures;
using Terraria.ModLoader;

namespace InnoVault.Combat
{
    /// <summary>
    /// 由 <c>ModPlayer</c> 实现：本地玩家与 <see cref="AttackTeam.Hostile"/> 攻击体积发生接触时优先回调。
    /// 返回 <see langword="true"/> 表示已由实现方接管受击结算（例如替身或护盾状态），InnoVault 将跳过默认的原版伤害结算；
    /// 同一攻击 ID 仅回调一次
    /// <br/>若替身等代理体的受击体独立于玩家本体，实现方应自行使用代理胶囊调用 <see cref="AttackVolumes.Query(System.ReadOnlySpan{Rigs2D.Runtime.Rig2DCapsule}, AttackTeam, List{AttackHit}, Entity)"/>，
    /// 并在此回调中对本体命中返回 <see langword="true"/> 以屏蔽本体结算
    /// </summary>
    public interface IAttackVolumeReceiver
    {
        /// <summary>
        /// 本地玩家本体碰撞箱首次接触到该攻击体积时调用
        /// </summary>
        bool OnAttackVolume(in AttackHit hit);
    }

    /// <summary>
    /// 普通玩家的默认受击结算：本地玩家每帧查询敌方攻击体积，每个攻击 ID 结算一次；先回调 <see cref="IAttackVolumeReceiver"/>，
    /// 未被接管时按原版 <c>Player.Hurt</c> 处理（无敌帧、闪避、减伤与联机同步均走原版流程）
    /// </summary>
    internal sealed class AttackVolumePlayer : ModPlayer
    {
        private readonly List<AttackHit> hits = [];

        /// <summary>记录该玩家已结算过的攻击 ID，防止同一招多帧重复命中</summary>
        public AttackHitMemory Memory { get; } = new();

        public override void OnEnterWorld() => Memory.Clear();

        public override void PostUpdate() {
            if (Player.whoAmI != Main.myPlayer || Player.dead || !Player.active || Main.gameMenu) {
                return;
            }
            IReadOnlyList<AttackVolume> live = AttackVolumes.Live;
            if (live.Count == 0) {
                return;
            }
            hits.Clear();
            AttackVolumes.Query(Player.Hitbox, AttackTeam.Hostile, hits, Player);
            for (int i = 0; i < hits.Count; i++) {
                AttackHit hit = hits[i];
                if (!hit.Volume.HurtsPlayers && !HasReceiver()) {
                    continue;
                }
                if (!Memory.TryConsume(hit)) {
                    continue;
                }
                if (Intercepted(hit) || !hit.Volume.HurtsPlayers || hit.Damage <= 0) {
                    continue;
                }
                int dir = hit.Impulse.X != 0f ? (hit.Impulse.X > 0f ? 1 : -1) : (hit.Contact.Normal.X >= 0f ? 1 : -1);
                PlayerDeathReason reason = hit.Volume.DeathReason ?? DefaultReason(hit.Volume.Owner);
                Player.Hurt(reason, hit.Damage, dir, cooldownCounter: hit.Volume.CooldownSlot, knockback: hit.Volume.Knockback);
            }
        }

        private bool HasReceiver() {
            foreach (ModPlayer mp in Player.ModPlayers) {
                if (mp is IAttackVolumeReceiver) {
                    return true;
                }
            }
            return false;
        }

        private bool Intercepted(in AttackHit hit) {
            bool handled = false;
            foreach (ModPlayer mp in Player.ModPlayers) {
                if (mp is IAttackVolumeReceiver r) {
                    try {
                        handled |= r.OnAttackVolume(in hit);
                    } catch (System.Exception ex) {
                        VaultMod.LoggerError($"[AttackVolume:{mp.GetType().Name}]", $"OnAttackVolume threw: {ex.Message}");
                    }
                }
            }
            return handled;
        }

        private static PlayerDeathReason DefaultReason(Entity owner) => owner switch {
            NPC npc => PlayerDeathReason.ByNPC(npc.whoAmI),
            Projectile p => PlayerDeathReason.ByProjectile(p.owner, p.whoAmI),
            Player pl => PlayerDeathReason.ByPlayerItem(pl.whoAmI, pl.HeldItem),
            _ => PlayerDeathReason.LegacyDefault(),
        };
    }
}
