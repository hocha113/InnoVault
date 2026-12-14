using InnoVault.Rigs2D.Runtime;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using Terraria;

namespace InnoVault.Combat
{
    /// <summary>
    /// 攻击体积登记表：供攻击方每帧发布、受击方查询。每个体积带有过期帧（默认发布后 2 个游戏帧内有效），过期或所属实体失效时自动清理
    /// <br/>纯本地状态，不进行网络同步（各端依据同步状态各自计算相同的体积）；世界卸载时清空
    /// </summary>
    public static class AttackVolumes
    {
        private static readonly List<AttackVolume> live = [];

        /// <summary>
        /// 发布（或续期）一个攻击体积
        /// </summary>
        public static void Publish(AttackVolume volume, int lifeFrames = 2) {
            if (volume == null) {
                return;
            }
            volume.expireTick = Main.GameUpdateCount + (uint)Math.Max(lifeFrames, 1);
            if (!volume.published) {
                volume.published = true;
                live.Add(volume);
            }
        }

        /// <summary>
        /// 收回一个体积
        /// </summary>
        public static void Retract(AttackVolume volume) {
            if (volume != null && volume.published) {
                volume.published = false;
                live.Remove(volume);
            }
        }

        /// <summary>
        /// 收回某攻击者的全部体积（死亡、瞬移、招式被打断）
        /// </summary>
        public static void RetractAll(Entity owner) {
            for (int i = live.Count - 1; i >= 0; i--) {
                if (live[i].Owner == owner) {
                    live[i].published = false;
                    live.RemoveAt(i);
                }
            }
        }

        internal static bool IsLive(AttackVolume volume) => volume.published && Main.GameUpdateCount < volume.expireTick;

        private static void Prune() {
            uint now = Main.GameUpdateCount;
            for (int i = live.Count - 1; i >= 0; i--) {
                AttackVolume v = live[i];
                bool ownerGone = v.Owner != null && !v.Owner.active;
                if (now >= v.expireTick || ownerGone) {
                    v.published = false;
                    live.RemoveAt(i);
                }
            }
        }

        /// <summary>
        /// 当前有效的体积
        /// </summary>
        public static IReadOnlyList<AttackVolume> Live {
            get {
                Prune();
                return live;
            }
        }

        /// <summary>
        /// 使用受击胶囊组查询所有接触到且目标阵营包含 <paramref name="team"/> 的攻击体积，将结果（每个体积取最深接触）写入 <paramref name="results"/> 并返回命中数。
        /// <paramref name="exclude"/> 用于排除自身发布的体积；同一招的去重由 <see cref="AttackHitMemory"/> 处理
        /// </summary>
        public static int Query(ReadOnlySpan<Rig2DCapsule> victim, AttackTeam team, List<AttackHit> results, Entity exclude = null) {
            Prune();
            int added = 0;
            for (int i = 0; i < live.Count; i++) {
                AttackVolume v = live[i];
                if ((v.Team & team) == 0 || exclude != null && v.Owner == exclude) {
                    continue;
                }
                if (v.Test(victim, out AttackHit hit)) {
                    results?.Add(hit);
                    added++;
                }
            }
            return added;
        }

        /// <summary>
        /// 用一个受击矩形查询（玩家、普通 NPC）
        /// </summary>
        public static int Query(Rectangle victim, AttackTeam team, List<AttackHit> results, Entity exclude = null) {
            Prune();
            int added = 0;
            for (int i = 0; i < live.Count; i++) {
                AttackVolume v = live[i];
                if ((v.Team & team) == 0 || exclude != null && v.Owner == exclude) {
                    continue;
                }
                if (v.Test(victim, out AttackHit hit)) {
                    results?.Add(hit);
                    added++;
                }
            }
            return added;
        }

        internal static void Clear() {
            for (int i = 0; i < live.Count; i++) {
                live[i].published = false;
            }
            live.Clear();
        }
    }

    /// <summary>
    /// 受击去重记录：按 (攻击者, 槽位, 攻击 ID) 避免同一招在多帧接触中重复结算，记录超过 <see cref="Lifetime"/> 帧后自动过期。
    /// 每个受击方各自持有实例（玩家放在 ModPlayer 中，NPC 放在自身 AI 状态中）
    /// </summary>
    public sealed class AttackHitMemory
    {
        private readonly List<(long owner, int slot, int id, uint tick)> entries = [];

        /// <summary>条目保留帧数</summary>
        public int Lifetime { get; set; } = 600;

        /// <summary>
        /// 首次遇到该攻击 ID 时记录并返回 <see langword="true"/>，后续同招返回 <see langword="false"/>
        /// </summary>
        public bool TryConsume(AttackVolume volume) {
            if (volume == null) {
                return false;
            }
            uint now = Main.GameUpdateCount;
            long owner = volume.OwnerKey;
            for (int i = entries.Count - 1; i >= 0; i--) {
                var e = entries[i];
                if (now - e.tick > (uint)Math.Max(Lifetime, 1)) {
                    entries.RemoveAt(i);
                    continue;
                }
                if (e.owner == owner && e.slot == volume.Slot && e.id == volume.AttackId) {
                    return false;
                }
            }
            entries.Add((owner, volume.Slot, volume.AttackId, now));
            return true;
        }

        /// <summary>
        /// 同上（按命中）
        /// </summary>
        public bool TryConsume(in AttackHit hit) => TryConsume(hit.Volume);

        /// <summary>
        /// 清空全部命中记录
        /// </summary>
        public void Clear() => entries.Clear();
    }
}
