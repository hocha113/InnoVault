using InnoVault.Narrative.Presentation.Backlog;

namespace InnoVault.Narrative.Presentation
{
    /// <summary>
    /// 框架内置默认 backlog 视图。模组可关闭默认视图（<see cref="NarrativeViews.UseDefaultBacklogView"/>）
    /// 并注册自己的 <see cref="NarrativeBacklogViewBase{TSelf}"/> 派生实现
    /// </summary>
    public sealed class BacklogView : NarrativeBacklogViewBase<BacklogView>
    {
        /// <inheritdoc/>
        protected override bool IsDefaultBacklogView => true;
    }
}
