namespace InnoVault.Scenarios.Progress
{
    /// <summary>
    /// 场景持久化进度，用于跨多次激活记录场景所处的阶段；与描述单次实例生命周期的 <see cref="ScenarioStatus"/> 分工不同<br/>
    /// 枚举值与 <see cref="Narrative.Progress.ScenarioProgress"/> 一一对应，可直接按数值互转。
    /// 若同时引用两个命名空间，需使用完整名称或别名区分
    /// </summary>
    public enum ScenarioProgress
    {
        /// <summary>从未触发</summary>
        None = 0,
        /// <summary>已被请求（例如正在等待世界切换完成），尚未真正开始</summary>
        Triggered = 1,
        /// <summary>已经开始（至少激活过一次）</summary>
        Started = 2,
        /// <summary>已完成；由场景或调用方自行判定与写入，框架不会自动设置</summary>
        Completed = 3,
        /// <summary>被中途中止（例如切换失败、会话被强制结束）</summary>
        Aborted = 4,
    }
}
