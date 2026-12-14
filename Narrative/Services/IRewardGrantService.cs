using InnoVault.Narrative.Core;
using Terraria;

namespace InnoVault.Narrative.Services
{
    /// <summary>
    /// 奖励发放服务，由接入模组实现并注入。框架在弹窗被领取时调用它，<br/>
    /// 自身不直接发放物品，将奖励展示与发放逻辑（含多人同步）解耦
    /// </summary>
    public interface IRewardGrantService
    {
        /// <summary>实际发放一个奖励给玩家</summary>
        void Grant(RewardPayload reward, Player player);
    }
}
