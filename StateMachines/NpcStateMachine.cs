using Terraria;

namespace InnoVault.StateMachines
{
    /// <summary>
    /// 状态机上下文接口，提供关联的 <see cref="NPC"/> 实例，供 <see cref="NpcStateMachine{TContext}"/> 自动接入 <see cref="AiSlotNetSync{TContext}"/>
    /// </summary>
    public interface INpcStateContext
    {
        /// <summary>
        /// 返回当前 NPC 实例
        /// </summary>
        NPC Npc { get; }
    }

    /// <summary>
    /// 面向 NPC 的 <see cref="VaultStateMachine{TContext}"/> 适配器<br/>
    /// 构造时自动接入 <see cref="AiSlotNetSync{TContext}"/>，调用方在 NPC 的 <c>AI()</c> 中每帧调用一次 <see cref="VaultStateMachine{TContext}.Update"/> 即可<br/>
    /// 若上下文未实现 <see cref="INpcStateContext"/>，可使用 <see cref="VaultStateMachineBuilder{TContext}.WithNetSync"/> 手动传入 <see cref="AiSlotNetSync{TContext}.ForNpc"/>
    /// </summary>
    /// <typeparam name="TContext">实现了<see cref="INpcStateContext"/>的上下文类型</typeparam>
    public class NpcStateMachine<TContext> : VaultStateMachine<TContext> where TContext : INpcStateContext
    {
        /// <summary>
        /// 状态机使用的<c>npc.ai[]</c>同步槽位
        /// </summary>
        public int AiSlot { get; }

        /// <summary>
        /// 构造一个面向 NPC 的状态机；默认槽位为<see cref="AiSlotNetSync{TContext}.RecommendedSlot"/>
        /// </summary>
        public NpcStateMachine(TContext context, int aiSlot = AiSlotNetSync<TContext>.RecommendedSlot) : base(context) {
            AiSlot = aiSlot;
            NetSync = AiSlotNetSync<TContext>.ForNpc(c => c.Npc, aiSlot);
        }
    }
}
