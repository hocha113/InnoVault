namespace InnoVault.BehaviorTrees
{
    /// <summary>
    /// 行为树系统的加载器，目前仅负责在模组卸载时清空所有调试探针（节点为普通类，无需程序集扫描）
    /// </summary>
    internal sealed class VaultBehaviorTreeLoader : IVaultLoader
    {
        /// <inheritdoc/>
        void IVaultLoader.UnLoadData() {
            BehaviorTreeDebugger.ClearAll();
        }
    }
}
