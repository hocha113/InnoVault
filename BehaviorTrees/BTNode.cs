using InnoVault.StateMachines;

namespace InnoVault.BehaviorTrees
{
    /// <summary>
    /// 行为树节点的抽象基类<br/>
    /// 每帧由根节点向下递归调用 <see cref="Tick"/>，复合节点根据子节点返回值决定继续或终止；<br/>
    /// 当外部中断执行时（例如行为树作为状态机状态被切走），应调用 <see cref="Reset"/> 复位内部进度
    /// </summary>
    /// <typeparam name="TContext">行为树上下文类型，通常与外层 <see cref="VaultStateMachine{TContext}"/> 共享</typeparam>
    public abstract class BTNode<TContext>
    {
        /// <summary>
        /// 上一次 <see cref="Tick"/> 返回的状态；子类在 <see cref="Tick"/> 返回前应更新此字段，供复合节点与调试器读取
        /// </summary>
        public BTStatus LastStatus { get; protected set; } = BTStatus.Failure;

        /// <summary>
        /// 单帧推进。<see cref="Blackboard"/> 由根节点或 <see cref="BehaviorTrees.BehaviorTreeBuilder"/> 传入，可与外层状态机共享<br/>
        /// 自定义节点实现要求：当本次 <see cref="Tick"/> 返回 <see cref="BTStatus.Success"/> 或 <see cref="BTStatus.Failure"/> 时，<br/>
        /// 节点须自行将内部进度（计时器、子节点索引、临时缓存等）复位到初始状态；父复合节点只会在外层中止时对仍处于 <see cref="BTStatus.Running"/> 的子节点调用 <see cref="Reset"/>。<br/>
        /// 所有内置节点（<see cref="BehaviorTrees.Sequence{TContext}"/>、<see cref="BehaviorTrees.Selector{TContext}"/>、<see cref="BehaviorTrees.WaitLeaf{TContext}"/> 等）均遵守此约定
        /// </summary>
        /// <param name="ctx">上下文实例</param>
        /// <param name="blackboard">参数存储；可与状态机共享</param>
        /// <returns>本帧执行结果</returns>
        public abstract BTStatus Tick(TContext ctx, Blackboard blackboard);

        /// <summary>
        /// 重置节点内部进度（计时器、子节点索引等）；复合节点应递归重置所有子节点，供运行中被外部中断时调用
        /// </summary>
        public virtual void Reset() {
            LastStatus = BTStatus.Failure;
        }
    }
}
