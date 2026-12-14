using InnoVault.GameSystem;
using Microsoft.Xna.Framework;
using System.Collections.Generic;
using Terraria;
using Terraria.ID;

namespace InnoVault.Actors
{
    /// <summary>
    /// 让钩爪（aiStyle 7）能够勾住可移动的 <see cref="SolidActor"/> 并被其带着走
    /// <para>
    /// 作为 <see cref="ProjOverride"/> 的全局覆盖（<see cref="TargetID"/> 为 -1），通过 InnoVault 在
    /// <c>ProjectileLoader.GrappleCanLatchOnTo</c> 上挂载的统一钩子，将被 <see cref="SolidActor"/> 覆盖的图格声明为可勾图格。
    /// 原版钩爪 AI（<c>AI_007_GrapplingHooks</c>）随后会按原生流程处理锚点吸附、勾住音效、瞬移钩瞬移、网络同步、
    /// 多钩数量裁剪、拉拽、缩回判定、链条与特殊视觉等，从而兼容原版与模组钩爪
    /// </para>
    /// <para>
    /// 额外补充的能力在于：原版 latched 锚点默认位于静止图格，本类在 <see cref="PostAI"/> 中让锚点随盒子位移而平移，
    /// 使钩住移动平台并随其移动生效。由于全局 <see cref="ProjOverride"/> 是无每弹幕状态的共享单例，跟随采用无状态的
    /// 速度增量方式（每帧把盒子本帧位移叠加到钩头），无需保存勾附偏移
    /// </para>
    /// </summary>
    public sealed class SolidActorGrapple : ProjOverride
    {
        /// <summary>作用于所有钩爪类弹幕，故为全局覆盖</summary>
        public override int TargetID => -1;

        /// <summary>
        /// 将被 <see cref="SolidActor"/> 覆盖的图格声明为可勾附，交由原版钩爪 AI 处理完整 latch 流程
        /// 飞行时的勾住判定与 latched 后的保持判定都会经过此处
        /// </summary>
        public override bool? GrappleCanLatchOnTo(Player player, int x, int y) {
            if (SolidActorCollision.ActiveCount == 0) {
                return null;//没有盒子，完全交给原版图格判定
            }

            Rectangle tileRect = new(x * 16, y * 16, 16, 16);
            IReadOnlyList<SolidActor> solids = SolidActorCollision.ActiveSolids;
            for (int i = 0; i < solids.Count; i++) {
                if (solids[i].SolidBox.Intersects(tileRect)) {
                    return true;//该格被盒子覆盖，可勾
                }
            }

            //该格不属于任何盒子，返回 null 交给原版判定真实图格；绝不返回 false 以免否决原版的勾附判定
            return null;
        }

        /// <summary>
        /// 原版唯一缺失的能力：latched 锚点是静止图格，这里让它随盒子平移
        /// 在原版 AI 之后执行，且原版 latched 分支不会改写锚点位置，这里的写入可稳定生效
        /// </summary>
        public override void PostAI() {
            //快速早退：无盒子时一次静态读取即返回（全局覆盖会对所有弹幕调用 PostAI）
            if (SolidActorCollision.ActiveCount == 0) {
                return;
            }

            Projectile proj = projectile;
            //仅处理已勾住（ai[0]==2）的钩爪
            if (proj.aiStyle != ProjAIStyleID.Hook || proj.ai[0] != 2f) {
                return;
            }

            //找到当前钩头所附着的盒子，按其本帧位移平移锚点（无状态：相对位置由同步平移自然保持）
            IReadOnlyList<SolidActor> solids = SolidActorCollision.ActiveSolids;
            Rectangle hook = proj.Hitbox;
            for (int i = 0; i < solids.Count; i++) {
                SolidActor box = solids[i];
                if (box.SolidBox.Intersects(hook)) {
                    proj.position += box.FrameVelocity;
                    return;
                }
            }
        }
    }
}
