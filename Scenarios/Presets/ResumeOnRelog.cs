namespace InnoVault.Scenarios.Presets
{
    /// <summary>
    /// 预设组件：玩家在挂载该组件的舞台场景中保存退出后，下次从菜单进入根世界时自动切回该场景<br/>
    /// 框架默认留在根世界；<see cref="GlobalScenario.ResumeAfterRelog"/> 的返回值优先于此组件
    /// </summary>
    public sealed class ResumeOnRelog : ScenarioComponent
    {
    }
}
