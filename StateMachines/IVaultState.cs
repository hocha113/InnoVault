namespace InnoVault.StateMachines
{
    /// <summary>
    /// 表示<see cref="VaultStateMachine{TContext}"/>所驱动的一个具体状态<br/>
    /// 任何状态都必须显式公开<see cref="StateId"/>（建议由<see cref="VaultStateAttribute"/>统一分配）<br/>
    /// 框架内部以<see cref="StateId"/>为唯一身份用于网络同步与日志，请勿在运行期动态改变
    /// </summary>
    /// <typeparam name="TContext">承载状态机的上下文类型，通常是与某个实体（NPC、Projectile、Actor）关联的数据容器</typeparam>
    public interface IVaultState<TContext>
    {
        /// <summary>
        /// 当前状态在所属<typeparamref name="TContext"/>注册表中的唯一整型标识，用于网络同步与重建
        /// </summary>
        int StateId { get; }
        /// <summary>
        /// 状态显示名称，默认取类型短名，用于调试与日志
        /// </summary>
        string StateName { get; }
        /// <summary>
        /// 在状态成为 <see cref="VaultStateMachine{TContext}.CurrentState"/> 时调用一次，适合放置初始化、计数器归零与动作起手逻辑
        /// </summary>
        /// <param name="machine">驱动该状态的状态机实例，可用于直接调用 <see cref="VaultStateMachine{TContext}.ChangeState(IVaultState{TContext}, string)"/> 切换</param>
        /// <param name="ctx">状态所处的上下文实例</param>
        void OnEnter(VaultStateMachine<TContext> machine, TContext ctx);
        /// <summary>
        /// 在状态保持期间每帧调用一次<br/>
        /// 多人模式下客户端与服务端均会调用此方法；当 <see cref="VaultStateMachine{TContext}.ServerAuthoritative"/> 为 <see langword="true"/>（默认）时，<br/>
        /// 仅服务端返回的非空新状态会触发切换，客户端会忽略返回值，并通过 <see cref="INetStateSync{TContext}"/> 被动同步服务端状态<br/>
        /// 因此，双端一致的视觉表现与局部计时可写在 <see cref="OnUpdate"/> 中；条件切换应声明为 <see cref="VaultStateTransition{TContext}"/> 或 <see cref="PhaseTrigger{TContext}"/>，由服务端统一判定后同步
        /// </summary>
        /// <param name="machine">驱动该状态的状态机实例</param>
        /// <param name="ctx">状态所处的上下文实例</param>
        /// <returns>返回非 <see langword="null"/> 表示请求切换到该新状态；返回 <see langword="null"/> 表示保持当前状态（服务端权威模式下客户端会忽略返回值）</returns>
        IVaultState<TContext> OnUpdate(VaultStateMachine<TContext> machine, TContext ctx);
        /// <summary>
        /// 在该状态被替换前调用一次，配对于<see cref="OnEnter"/><br/>
        /// 适合放置资源释放、特效收尾、清理临时计数器等逻辑
        /// </summary>
        /// <param name="machine">驱动该状态的状态机实例</param>
        /// <param name="ctx">状态所处的上下文实例</param>
        void OnExit(VaultStateMachine<TContext> machine, TContext ctx);
    }
}
