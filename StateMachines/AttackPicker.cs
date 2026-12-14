using System;
using System.Collections.Generic;

namespace InnoVault.StateMachines
{
    /// <summary>
    /// 攻击/状态选择策略接口，用于替代在 <see cref="IVaultState{TContext}.OnUpdate"/> 中手写 <c>switch (counter % N)</c><br/>
    /// 三种内置实现：<see cref="FixedSequencePicker{T}"/>（固定序列）、<see cref="WeightedRandomPicker{T}"/>（权重随机）、<see cref="RoundRobinPicker{T}"/>（轮询）<br/>
    /// 多人模式约定：服务端调用 <see cref="Pick"/> 后，须把返回索引同步到客户端（通过 <c>ai[]</c> 或 <see cref="Blackboard"/>）；<br/>
    /// 客户端不直接调用 <see cref="Pick"/>，而是按同步过来的索引从 <see cref="Options"/> 取值
    /// </summary>
    /// <typeparam name="T">候选项类型，常见为 <see cref="IVaultState{TContext}"/> 的派生类型</typeparam>
    public interface IAttackPicker<T>
    {
        /// <summary>
        /// 候选项列表（按插入顺序），客户端可以直接用同步过来的索引取值
        /// </summary>
        IReadOnlyList<T> Options { get; }
        /// <summary>
        /// 服务端在切换攻击或状态时调用，返回选中的选项及其索引<br/>
        /// 调用方应将 <paramref name="seed"/> 设为稳定的计数值（例如 <see cref="VaultStateMachine{TContext}.Blackboard"/> 中的 <c>AttackCounter</c>）或服务端下发的随机种子
        /// </summary>
        (T Item, int Index) Pick(int seed);
    }

    /// <summary>
    /// 按固定序列循环取下一个选项的无状态选择器，索引由调用方自行维护与同步
    /// </summary>
    public sealed class FixedSequencePicker<T> : IAttackPicker<T>
    {
        private readonly List<T> _options;

        /// <summary>
        /// 构造一个固定序列选择器
        /// </summary>
        public FixedSequencePicker(IEnumerable<T> options) {
            _options = new List<T>(options ?? throw new ArgumentNullException(nameof(options)));
            if (_options.Count == 0) {
                throw new ArgumentException("Options must contain at least one element.", nameof(options));
            }
        }

        /// <inheritdoc/>
        public IReadOnlyList<T> Options => _options;

        /// <inheritdoc/>
        public (T Item, int Index) Pick(int seed) {
            //兼容负值的非负取模
            int idx = ((seed % _options.Count) + _options.Count) % _options.Count;
            return (_options[idx], idx);
        }
    }

    /// <summary>
    /// 权重随机选择器：基于 <see cref="Pick"/> 传入的 <c>seed</c> 构造局部 <see cref="Random"/> 进行无状态权重采样<br/>
    /// 同一 <c>seed</c> 始终返回同一结果，服务端同步 <c>seed</c> 即可保证多端一致<br/>
    /// 服务端通常用 <see cref="Terraria.Main"/>.<c>rand.Next()</c> 生成种子，不要在各端分别调用 <see cref="Terraria.Main.rand"/> 以免不同步
    /// </summary>
    public sealed class WeightedRandomPicker<T> : IAttackPicker<T>
    {
        private readonly List<T> _options;
        private readonly List<float> _weights;
        private readonly float _totalWeight;

        /// <summary>
        /// 构造一个权重随机选择器
        /// </summary>
        public WeightedRandomPicker(IEnumerable<(T Option, float Weight)> entries) {
            if (entries == null) {
                throw new ArgumentNullException(nameof(entries));
            }
            _options = [];
            _weights = [];
            float total = 0f;
            foreach ((T option, float weight) in entries) {
                if (weight <= 0f) {
                    continue;
                }
                _options.Add(option);
                _weights.Add(weight);
                total += weight;
            }
            if (_options.Count == 0) {
                throw new ArgumentException("Entries must contain at least one option with positive weight.", nameof(entries));
            }
            _totalWeight = total;
        }

        /// <inheritdoc/>
        public IReadOnlyList<T> Options => _options;

        /// <inheritdoc/>
        public (T Item, int Index) Pick(int seed) {
            //本地新建 Random 避免任何外部全局 RNG 干扰；seed 来自调用方（必须同步过来）
            Random rng = new Random(seed);
            float roll = (float)rng.NextDouble() * _totalWeight;
            float acc = 0f;
            for (int i = 0; i < _weights.Count; i++) {
                acc += _weights[i];
                if (roll <= acc) {
                    return (_options[i], i);
                }
            }
            //处理浮点累加误差，回退到最后一项
            return (_options[^1], _options.Count - 1);
        }
    }

    /// <summary>
    /// 轮询选择器：实现与 <see cref="FixedSequencePicker{T}"/> 等价，调用方每次调用时传入递增 1 的 seed 即可顺序轮换
    /// </summary>
    public sealed class RoundRobinPicker<T> : IAttackPicker<T>
    {
        private readonly List<T> _options;

        /// <summary>
        /// 构造一个轮询选择器
        /// </summary>
        public RoundRobinPicker(IEnumerable<T> options) {
            _options = new List<T>(options ?? throw new ArgumentNullException(nameof(options)));
            if (_options.Count == 0) {
                throw new ArgumentException("Options must contain at least one element.", nameof(options));
            }
        }

        /// <inheritdoc/>
        public IReadOnlyList<T> Options => _options;

        /// <inheritdoc/>
        public (T Item, int Index) Pick(int seed) {
            int idx = ((seed % _options.Count) + _options.Count) % _options.Count;
            return (_options[idx], idx);
        }
    }
}
