namespace InnoVault.BehaviorTrees
{
    /// <summary>
    /// 行为树节点 <c>Tick</c> 的返回状态<br/>
    /// 复合节点根据返回值决定后续执行：<see cref="Success"/> 与 <see cref="Failure"/> 表示本轮结束，<see cref="Running"/> 表示下一帧继续执行该节点
    /// </summary>
    public enum BTStatus
    {
        /// <summary>节点本帧执行成功</summary>
        Success,
        /// <summary>节点本帧执行失败</summary>
        Failure,
        /// <summary>节点尚未完成，下一帧需要继续 tick（中断时需要调用<see cref="BTNode{TContext}.Reset"/>）</summary>
        Running,
    }
}
