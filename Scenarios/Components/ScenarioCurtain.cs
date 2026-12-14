using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameContent;

namespace InnoVault.Scenarios
{
    /// <summary>
    /// 转场幕布组件：换舞台前合上幕布（离场），存盘、生成、读档期间由加载画面衔接遮盖，抵达后拉开幕布（入场）<br/>
    /// 选择规则：进入场景用目标场景的幕布，返回主世界用离开场景的幕布，场景间互切用目标场景的；未挂载时使用默认黑色幕布（合上与拉开各 <see cref="DefaultFrames"/> 帧）。
    /// 合上与拉开帧数均设为 0 时关闭幕布，加载期间显示原版加载文字<br/>
    /// 离场期间锁定玩家输入并拒绝新的场景请求；若后端检查未通过则取消本次换舞台并拉开幕布
    /// </summary>
    public class ScenarioCurtain : ScenarioComponent
    {
        /// <summary>缺省的合上、拉开帧数</summary>
        public const int DefaultFrames = 20;

        /// <summary>合上用的帧数，0 表示立即合上</summary>
        public int CloseFrames { get; init; } = DefaultFrames;

        /// <summary>拉开用的帧数，0 表示立即拉开</summary>
        public int OpenFrames { get; init; } = DefaultFrames;

        /// <summary>幕布颜色</summary>
        public Color Color { get; init; } = Color.Black;

        /// <summary>
        /// 幕布是否启用了合上或拉开过渡（至少一侧帧数大于 0）。两侧均为 0 时不显示幕布，加载期间显示原版文字。
        /// 节点自身受 <see cref="ScenarioNode.Enabled"/> 控制：停用的幕布节点视作未挂载，回退使用默认幕布
        /// </summary>
        public bool HasFrames => CloseFrames > 0 || OpenFrames > 0;

        /// <summary>
        /// 多人模式下本地玩家已经就绪、盖着幕布等其他玩家时，是否在幕布中央画一行“等待其他玩家”（<see cref="ScenarioText.WaitingForPlayers"/>），缺省为真。
        /// 自己在 <see cref="Draw"/> 里画等待提示的幕布把它关掉
        /// </summary>
        public bool ShowWaitingText { get; init; } = true;

        /// <summary>
        /// 绘制幕布，SpriteBatch 已按 UI 缩放矩阵开启。缺省按 <paramref name="coverage"/> 铺一层半透明的 <see cref="Color"/>
        /// </summary>
        /// <param name="spriteBatch">已开启的 SpriteBatch</param>
        /// <param name="coverage">遮盖程度，0 为完全拉开，1 为完全合上</param>
        public virtual void Draw(SpriteBatch spriteBatch, float coverage) {
            spriteBatch.Draw(TextureAssets.MagicPixel.Value, new Rectangle(0, 0, Main.screenWidth, Main.screenHeight), Color * coverage);
        }
    }
}
