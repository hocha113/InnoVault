using System;
using Terraria.Localization;

namespace InnoVault.Scenarios.Presets
{
    /// <summary>
    /// 预设组件：处于挂载该组件的舞台场景时，暂停菜单（设置窗口）下方会显示返回按钮。点击后离开当前舞台：默认返回主世界，
    /// 指定 <see cref="Destination"/> 时切换至目标舞台（多人模式下转为发往服务器的请求，照常经过授权钩子）<br/>
    /// 如需在离开前执行自定义检查、演出或投票，可派生子类并重写 <see cref="Request"/><br/>
    /// 未挂载时暂停菜单保持原样。舞台内保存退出后的重登去向见 <see cref="ResumeOnRelog"/>
    /// </summary>
    public class PauseMenuReturn : ScenarioComponent
    {
        /// <summary>
        /// 按钮上的文字，为空时用框架的缺省文本：回主世界是 <see cref="ScenarioText.ReturnHome"/>，去别的舞台是 <see cref="ScenarioText.Return"/>
        /// </summary>
        public LocalizedText Text { get; init; }

        /// <summary>目的地里的落点锚点名，为空时按这次换舞台的缺省落点（回主世界时见 <see cref="ScenarioStage.ExitAnchor"/>）</summary>
        public string Anchor { get; init; }

        /// <summary>
        /// 要换去的舞台场景类型（<see cref="VaultScenario"/> 的子类），为空时回主世界。从一块舞台里再进去的下一层舞台，用它退回上一层
        /// </summary>
        public Type Destination { get; init; }

        /// <summary>
        /// 按钮当前是否可点击，默认取决于导演层是否允许换舞台（<see cref="ScenarioDirector.TravelAvailability"/>）。不可用时按钮仍显示，点击仅播放提示音
        /// </summary>
        protected internal virtual bool Available => ScenarioDirector.TravelAvailability == ScenarioRejectReason.None;

        /// <summary>
        /// 点击按钮时在触发端主线程调用，返回请求是否被受理（受理后自动关闭设置窗口）。
        /// 默认按 <see cref="Destination"/> 与 <see cref="Anchor"/> 发起切换；可重写以接入自定义离开流程
        /// </summary>
        protected internal virtual bool Request() {
            ScenarioResult result = Destination == null
                ? ScenarioDirector.ReturnHome(Anchor)
                : ScenarioDirector.Travel(VaultScenario.FindTemplate(Destination), Anchor);
            if (result.Accepted || result.Pending) {
                return true;
            }
            ScenarioPlatform.Info($"[Scenarios] Leaving {Scenario?.Key} from the pause menu was rejected: {result}");
            return false;
        }

        /// <inheritdoc/>
        protected override string Validate()
            => Destination != null && !typeof(VaultScenario).IsAssignableFrom(Destination) ? $"{Destination.FullName} is not a VaultScenario" : null;
    }
}
