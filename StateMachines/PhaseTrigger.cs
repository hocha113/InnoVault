using System;

namespace InnoVault.StateMachines
{
    /// <summary>
    /// 阶段触发器：当条件 <see cref="When"/> 满足时，状态机自动切换到 <see cref="Transition"/> 返回的新状态，并执行 <see cref="OnFire"/> 回调<br/>
    /// 适用于血量阈值、伴生死亡、狂暴阶段、登场结束等全局阶段事件
    /// </summary>
    /// <typeparam name="TContext">承载状态机的上下文类型</typeparam>
    public sealed class PhaseTrigger<TContext>
    {
        /// <summary>
        /// 触发条件谓词；建议无副作用、可重复调用<br/>
        /// 在 <see cref="VaultStateMachine{TContext}.Update"/> 中每帧检测一次（直到触发并标记 <see cref="Fired"/>）
        /// </summary>
        public Func<TContext, bool> When { get; init; }
        /// <summary>
        /// 目标状态工厂；为 <see langword="null"/> 时不切换状态，仅执行 <see cref="OnFire"/>（例如达到血量阈值时只播放音效而不切换状态）
        /// </summary>
        public Func<IVaultState<TContext>> Transition { get; init; }
        /// <summary>
        /// 触发时的附加回调，仅在服务端或单人端运行<br/>
        /// 若需各客户端同步播放表现效果，应将参数写入 <see cref="VaultStateMachine{TContext}.Blackboard"/> 或经网络同步后由各端驱动
        /// </summary>
        public Action<TContext> OnFire { get; init; }
        /// <summary>
        /// 是否允许重复触发，默认 <see langword="false"/>（一次性）<br/>
        /// 设为 <see langword="true"/> 时，每次 <see cref="When"/> 返回 <see langword="true"/> 都会再次触发，谓词内部需自行处理边沿触发
        /// </summary>
        public bool Repeatable { get; init; }
        /// <summary>
        /// 内部状态标记：是否已经触发过。<see cref="Repeatable"/>为<see langword="false"/>的触发器在触发后会置为<see langword="true"/>
        /// </summary>
        internal bool Fired;
        /// <summary>
        /// 可选标签，用于<see cref="StateMachineDebugger"/>显示，无业务作用
        /// </summary>
        public string Label { get; init; }
    }
}
