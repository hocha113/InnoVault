using System;

namespace InnoVault.StateMachines
{
    /// <summary>
    /// 将一台 <see cref="VaultStateMachine{TContext}"/> 封装为单个 <see cref="IVaultState{TContext}"/>，用于构建层次化状态机（HFSM）<br/>
    /// 在 <see cref="OnEnter"/> 时由内部工厂创建子状态机并设置初始子状态，外层每帧 <see cref="OnUpdate"/> 会自动驱动子状态机更新
    /// </summary>
    /// <remarks>
    /// 内层状态机默认不独立同步 <c>ai[]</c>：多人模式下通常只需同步外层所处的子状态机，内层子状态由各端依据同步参数自行推进；<br/>
    /// 若需单独同步内层子状态，可在构造时为内层配置独立的 <see cref="INetStateSync{TContext}"/> 并选用与外层不同的 <c>ai[slot]</c>
    /// </remarks>
    /// <typeparam name="TContext">状态机上下文类型</typeparam>
    public class SubStateMachine<TContext> : VaultState<TContext>
    {
        private readonly Func<TContext, VaultStateMachine<TContext>> _innerFactory;
        private readonly Func<IVaultState<TContext>> _initialInnerStateFactory;

        /// <summary>
        /// 进入子状态机后的内层运行时；外层未进入时为<see langword="null"/>
        /// </summary>
        public VaultStateMachine<TContext> Inner { get; private set; }

        /// <summary>
        /// 构造一个层次化状态。子状态机会在每次外层<see cref="OnEnter"/>时被重新构造，<br/>
        /// 保证不会跨越外层重入持有脏数据
        /// </summary>
        /// <param name="innerFactory">由当前上下文构造内层状态机的工厂；推荐返回新实例</param>
        /// <param name="initialInnerStateFactory">用于设置内层机器的初始状态的工厂</param>
        public SubStateMachine(Func<TContext, VaultStateMachine<TContext>> innerFactory, Func<IVaultState<TContext>> initialInnerStateFactory) {
            _innerFactory = innerFactory ?? throw new ArgumentNullException(nameof(innerFactory));
            _initialInnerStateFactory = initialInnerStateFactory ?? throw new ArgumentNullException(nameof(initialInnerStateFactory));
        }

        /// <inheritdoc/>
        public override void OnEnter(VaultStateMachine<TContext> machine, TContext ctx) {
            base.OnEnter(machine, ctx);
            Inner = _innerFactory(ctx);
            if (Inner != null) {
                IVaultState<TContext> initial = _initialInnerStateFactory();
                if (initial != null) {
                    Inner.SetInitialState(initial);
                }
            }
        }

        /// <inheritdoc/>
        public override IVaultState<TContext> OnUpdate(VaultStateMachine<TContext> machine, TContext ctx) {
            base.OnUpdate(machine, ctx);
            Inner?.Update();
            //外层的转移仍由外层的 Transitions / PhaseTriggers 决定，这里始终返回 null
            return null;
        }

        /// <inheritdoc/>
        public override void OnExit(VaultStateMachine<TContext> machine, TContext ctx) {
            base.OnExit(machine, ctx);
            //先让内层当前状态走完 OnExit，再标记终止，避免内层状态持有的计时器 / 事件订阅 / 副作用泄漏
            if (Inner != null) {
                Inner.CurrentState?.OnExit(Inner, ctx);
                Inner.MarkTerminated();
            }
            //帮助 GC 释放内层状态机；下次进入时由 OnEnter 重新构造
            Inner = null;
        }
    }
}
