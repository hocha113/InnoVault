using System;

namespace InnoVault.Scenarios.Presets
{
    /// <summary>
    /// 世界档案里的条目：原版按世界文件记录、换一块舞台就会从头开始的那几类状态，见 <see cref="WorldLedger"/>
    /// </summary>
    [Flags]
    public enum LedgerEntries
    {
        /// <summary>什么都不带</summary>
        None = 0,
        /// <summary>进度：困难模式、各首领与事件的击败记录。写回时只增不减</summary>
        Progress = 1,
        /// <summary>特殊种子旗标（醉酒世界、For the worthy、天顶世界等）。带入时在生成步骤执行之前就写好，生成步骤读得到；不写回</summary>
        SpecialSeeds = 2,
        /// <summary>图鉴：击杀数、见过与交谈过的记录，含模组 NPC。带入与写回都是合并（取并集与较大的击杀数）</summary>
        Bestiary = 4,
        /// <summary>旗帜的击杀计数。带入与写回都取较大值</summary>
        KillCounts = 8,
        /// <summary>旅途模式的世界级能力（时间流速与冻结、难度滑块、天气与风的冻结、群落蔓延）。带入与写回都是照搬</summary>
        JourneyPowers = 16,
        /// <summary>时间：时刻、昼夜与月相。带入后新舞台接着离开时的时间走，写回后在外面度过的时间也算在主世界里</summary>
        Time = 32,
        /// <summary>各类记录：进度、特殊种子、图鉴、旗帜计数与旅途能力，不含时间</summary>
        Records = Progress | SpecialSeeds | Bestiary | KillCounts | JourneyPowers,
        /// <summary>全部条目</summary>
        All = Records | Time,
    }

    /// <summary>
    /// 预设组件：跨舞台继承与回写原版世界记录。原版将进度、图鉴、旅途能力等记录在各自的世界文件中；
    /// 挂载此组件的舞台在进入时会从离开的舞台带入 <see cref="Inherit"/> 指定的条目，返回主世界时将 <see cref="WriteBack"/> 指定的条目合并回主世界<br/>
    /// 仅在权威端（单人与服务器）抓取与写入，写入时机早于场景自身的 OnActivate，客户端通过原版进服同步获取结果。
    /// 其他模组的自定义世界状态可通过转场数据包与 <see cref="GlobalScenario"/> 自行携带<br/>
    /// <see cref="InheritVanillaProgress"/> 是只带进度的简写形式，同时挂载时取并集
    /// </summary>
    public sealed class WorldLedger : ScenarioComponent
    {
        /// <summary>进入这块舞台时带入的条目，缺省是各类记录（不含时间）</summary>
        public LedgerEntries Inherit { get; init; } = LedgerEntries.Records;

        /// <summary>从这块舞台回到主世界时写回的条目，缺省不写回。特殊种子不会写回</summary>
        public LedgerEntries WriteBack { get; init; }
    }
}
