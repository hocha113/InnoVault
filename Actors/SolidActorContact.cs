using Microsoft.Xna.Framework;
using Terraria;

namespace InnoVault.Actors
{
    /// <summary>
    /// 描述玩家站在 <see cref="SolidActor"/> 顶面被其承载时的单帧上下文
    /// <para>
    /// 承载逻辑通过累加 <see cref="Displacement"/> 指定本帧对玩家施加的额外位移，由承载驱动器
    /// （<see cref="SolidActorPlayer"/>）在实体自身与全局 <see cref="GlobalActor"/> 全部处理完毕后
    /// 一次性施加到玩家位置，避免各处直接改写玩家坐标造成的叠加或抖动
    /// </para>
    /// </summary>
    public struct SolidActorCarryContext
    {
        /// <summary>承载玩家的实体</summary>
        public readonly SolidActor Carrier;
        /// <summary>被承载的玩家</summary>
        public readonly Player Player;
        /// <summary>承载实体本帧自身的位移（等于 <see cref="SolidActor.FrameVelocity"/>）</summary>
        public readonly Vector2 CarrierDelta;
        /// <summary>本帧要施加给玩家的累计额外位移；承载驱动器会在所有处理器执行完毕后统一应用</summary>
        public Vector2 Displacement;
        /// <summary>
        /// 是否把玩家锁定为站在固体上的接地状态：承载驱动器会在施加位移后清除向下速度并复位
        /// <see cref="Terraria.Player.fallStart"/>，避免平台升降时玩家被误判为腾空而抖动 / 扑动翅膀
        /// <para>刚体承载默认 <see langword="true"/>；弹床等需要保留竖直速度的承载应在重写中置为 <see langword="false"/></para>
        /// </summary>
        public bool KeepGrounded;

        /// <summary>构造一次承载上下文</summary>
        public SolidActorCarryContext(SolidActor carrier, Player player) {
            Carrier = carrier;
            Player = player;
            CarrierDelta = carrier.FrameVelocity;
            Displacement = Vector2.Zero;
            KeepGrounded = false;
        }
    }

    /// <summary>
    /// 全局承载钩子委托：当任意玩家被某个 <see cref="SolidActor"/> 承载时回调，
    /// 供 <see cref="GlobalActor.CarryPlayer"/> 接入 InnoVault 的全局钩子派发缓存
    /// </summary>
    /// <param name="actor">承载玩家的实体</param>
    /// <param name="ctx">承载上下文，可继续累加 <see cref="SolidActorCarryContext.Displacement"/></param>
    public delegate void CarryPlayerHook(SolidActor actor, ref SolidActorCarryContext ctx);
}
