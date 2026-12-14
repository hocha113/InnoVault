using InnoVault.StateMachines;
using System;

namespace InnoVault.BehaviorTrees
{
    /// <summary>
    /// 将一棵行为树包装为 <see cref="IVaultState{TContext}"/> 的桥接状态<br/>
    /// 进入状态时调用 <see cref="BTNode{TContext}.Reset"/>，每帧 <see cref="OnUpdate"/> 使用宿主 <see cref="VaultStateMachine{TContext}.Blackboard"/> 驱动子树<br/>
    /// 子树返回非 <see cref="BTStatus.Running"/> 时，按 <see cref="OnSuccessTransition"/> 或 <see cref="OnFailureTransition"/> 决定是否切换外层状态；<br/>
    /// 若对应工厂为空或返回 <see langword="null"/>，下一帧更新前会自动重置整棵行为树以循环执行
    /// </summary>
    public sealed class BehaviorTreeAsState<TContext> : VaultState<TContext>
    {
        private readonly BTNode<TContext> _root;
        private BTStatus _lastTick = BTStatus.Running;
        //标记上一帧行为树已结束但未触发外层切换，下一帧前需先重置
        private bool _needsRestartNextTick;

        /// <summary>行为树返回 <see cref="BTStatus.Success"/> 时的目标状态工厂，为 <see langword="null"/> 表示保持当前状态</summary>
        public Func<IVaultState<TContext>> OnSuccessTransition { get; init; }
        /// <summary>行为树返回 <see cref="BTStatus.Failure"/> 时的目标状态工厂，为 <see langword="null"/> 表示保持当前状态</summary>
        public Func<IVaultState<TContext>> OnFailureTransition { get; init; }

        /// <summary>构造一个 BT 包装状态</summary>
        public BehaviorTreeAsState(BTNode<TContext> root) {
            _root = root ?? throw new ArgumentNullException(nameof(root));
        }

        /// <inheritdoc/>
        public override void OnEnter(VaultStateMachine<TContext> machine, TContext ctx) {
            base.OnEnter(machine, ctx);
            _root.Reset();
            _lastTick = BTStatus.Running;
            _needsRestartNextTick = false;
        }

        /// <inheritdoc/>
        public override IVaultState<TContext> OnUpdate(VaultStateMachine<TContext> machine, TContext ctx) {
            base.OnUpdate(machine, ctx);
            if (_needsRestartNextTick) {
                _root.Reset();
                _needsRestartNextTick = false;
            }
            _lastTick = _root.Tick(ctx, machine.Blackboard);
            IVaultState<TContext> next = _lastTick switch {
                BTStatus.Success => OnSuccessTransition?.Invoke(),
                BTStatus.Failure => OnFailureTransition?.Invoke(),
                _ => null,
            };
            //行为树已结束且未切换状态，标记下一帧先重置再继续执行
            if (_lastTick != BTStatus.Running && next == null) {
                _needsRestartNextTick = true;
            }
            return next;
        }

        /// <inheritdoc/>
        public override void OnExit(VaultStateMachine<TContext> machine, TContext ctx) {
            base.OnExit(machine, ctx);
            _root.Reset();
            _needsRestartNextTick = false;
        }
    }

    /// <summary>
    /// 将一台 <see cref="VaultStateMachine{TContext}"/> 包装为 <see cref="BTNode{TContext}"/> 的桥接叶节点<br/>
    /// 每帧 <see cref="Tick"/> 调用 <see cref="VaultStateMachine{TContext}.Update"/>；当状态机 <see cref="VaultStateMachine{TContext}.IsTerminated"/> 为 <see langword="true"/> 时，<br/>
    /// 根据 <see cref="SuccessOnTerminate"/> 返回 <see cref="BTStatus.Success"/> 或 <see cref="BTStatus.Failure"/>，否则返回 <see cref="BTStatus.Running"/><br/>
    /// 如需与外层行为树共享 <see cref="Blackboard"/>，请在构造内层状态机时通过 <see cref="VaultStateMachineBuilder{TContext}.WithBlackboard"/> 传入同一黑板实例
    /// </summary>
    public sealed class VaultStateMachineAsBtLeaf<TContext> : BTNode<TContext>
    {
        private readonly VaultStateMachine<TContext> _machine;
        private bool _warnedBlackboardMismatch;

        /// <summary>状态机终止时返回的 BT 状态</summary>
        public bool SuccessOnTerminate { get; }
        /// <summary>所包装的<see cref="VaultStateMachine{TContext}"/>实例</summary>
        public VaultStateMachine<TContext> Machine => _machine;

        /// <summary>构造一个 FSM 桥接叶</summary>
        public VaultStateMachineAsBtLeaf(VaultStateMachine<TContext> machine, bool successOnTerminate = true) {
            _machine = machine ?? throw new ArgumentNullException(nameof(machine));
            SuccessOnTerminate = successOnTerminate;
        }

        /// <inheritdoc/>
        public override BTStatus Tick(TContext ctx, Blackboard blackboard) {
            //在外层 BT 提供了黑板的情况下，校验内外是否同一引用；不一致时打一次警告便于排查
            if (blackboard != null && !ReferenceEquals(blackboard, _machine.Blackboard) && !_warnedBlackboardMismatch) {
                _warnedBlackboardMismatch = true;
                VaultMod.LoggerError(
                    $"VaultStateMachineAsBtLeaf<{typeof(TContext).Name}>:bb",
                    $"Inner FSM has its own Blackboard while the wrapping BT supplied a different one. " +
                    "Inject the outer Blackboard via VaultStateMachineBuilder.WithBlackboard(...) to enable shared blackboard semantics.");
            }
            _machine.Update();
            BTStatus result;
            if (_machine.IsTerminated) {
                result = SuccessOnTerminate ? BTStatus.Success : BTStatus.Failure;
            }
            else {
                result = BTStatus.Running;
            }
            LastStatus = result;
            return result;
        }

        /// <inheritdoc/>
        public override void Reset() {
            base.Reset();
            //外层重置后清除终止标记以便重新返回 Running；当前状态与黑板保留，需要彻底重启时由调用方调用 Restart
            _machine.ResetTerminated();
        }
    }
}
