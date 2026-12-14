namespace InnoVault.StateMachines
{
    /// <summary>
    /// 状态机的网络同步接口。实现类将当前状态 ID 写入原版网络层会自动同步的槽位（常见为 <c>npc.ai[slot]</c>），<br/>
    /// 客户端从同一位置读取并由 <see cref="VaultStateMachine{TContext}.Update"/> 同步本地状态<br/>
    /// 当 <see cref="VaultStateMachine{TContext}.NetSync"/> 为 <see langword="null"/> 时，状态机仅在本地运行，不做网络同步
    /// </summary>
    /// <typeparam name="TContext">状态机上下文类型</typeparam>
    public interface INetStateSync<TContext>
    {
        /// <summary>
        /// 服务端在切换状态后调用，将 <paramref name="stateId"/> 写入同步介质（通常为 <c>npc.ai[slot]</c>），并由实现类自行设置 <c>netUpdate</c> 等标记
        /// </summary>
        void WriteState(VaultStateMachine<TContext> machine, int stateId);
        /// <summary>
        /// 客户端每帧从同步介质读取状态 ID；返回 -1 表示未设置或无效，由 <see cref="VaultStateMachine{TContext}.Update"/> 决定是否补正本地状态
        /// </summary>
        int ReadState(VaultStateMachine<TContext> machine);
    }
}
