namespace InnoVault.Narrative.Progress
{
    /// <summary>
    /// 场景进度状态，将触发与完成区分为独立阶段，避免仅触发或入队就提前标记完成
    /// </summary>
    public enum ScenarioProgress
    {
        /// <summary>从未触发</summary>
        None = 0,
        /// <summary>已触发（开始播放或已入队），但尚未真正完成</summary>
        Triggered = 1,
        /// <summary>正在播放</summary>
        Started = 2,
        /// <summary>已完整播放完毕（含必要的阻塞弹窗领取）</summary>
        Completed = 3,
        /// <summary>被中途中止（例如世界切换 / 强制关闭）</summary>
        Aborted = 4,
    }
}
