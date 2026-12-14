using System;
using System.Collections.Generic;

namespace InnoVault.StateMachines
{
    /// <summary>
    /// 通用强类型参数存储，供 <see cref="VaultStateMachine{TContext}"/> 与 <c>BehaviorTrees</c> 子系统共享<br/>
    /// 纯运行时内存结构，不做序列化；用法：声明 <c>static readonly BlackboardKey&lt;float&gt; SomeKey = new("some_key");</c> 后调用 <c>Set/Get</c>
    /// </summary>
    /// <remarks>
    /// 本类非线程安全，假定所有读写均在游戏主循环（Update / AI 钩子）内发生；若需跨线程读写，请改用 <see cref="System.Collections.Concurrent.ConcurrentDictionary{TKey, TValue}"/>
    /// </remarks>
    public sealed class Blackboard
    {
        //内部用 (Type, Name) 作为复合键，避免不同类型同名键冲突
        private readonly Dictionary<(Type, string), object> _entries = [];

        /// <summary>
        /// 任一键经 <see cref="Set{T}"/> 发生值变化时触发，参数为 <see cref="BlackboardKey{T}.Name"/>（常用于 UI 或日志监听）
        /// </summary>
        public event Action<string> OnChanged;

        /// <summary>
        /// 写入或更新一个键值。仅当新旧值不等（按 <see cref="EqualityComparer{T}.Default"/>）时触发 <see cref="OnChanged"/>，避免重复写入相同值导致冗余通知
        /// </summary>
        public void Set<T>(BlackboardKey<T> key, T value) {
            (Type, string) lookup = (typeof(T), key.Name);
            if (_entries.TryGetValue(lookup, out object boxed) && boxed is T existing
                && EqualityComparer<T>.Default.Equals(existing, value)) {
                _entries[lookup] = value;
                return;
            }
            _entries[lookup] = value;
            OnChanged?.Invoke(key.Name);
        }

        /// <summary>
        /// 读取指定键的值；不存在时返回 <paramref name="defaultValue"/>，不抛异常
        /// </summary>
        public T Get<T>(BlackboardKey<T> key, T defaultValue = default) {
            if (_entries.TryGetValue((typeof(T), key.Name), out object boxed) && boxed is T typed) {
                return typed;
            }
            return defaultValue;
        }

        /// <summary>
        /// 尝试读取指定键的值，返回值表示是否命中
        /// </summary>
        public bool TryGet<T>(BlackboardKey<T> key, out T value) {
            if (_entries.TryGetValue((typeof(T), key.Name), out object boxed) && boxed is T typed) {
                value = typed;
                return true;
            }
            value = default;
            return false;
        }

        /// <summary>
        /// 判断指定键是否已被赋值（类型也要匹配）
        /// </summary>
        public bool Contains<T>(BlackboardKey<T> key)
            => _entries.ContainsKey((typeof(T), key.Name));

        /// <summary>
        /// 移除指定键，返回是否实际移除了条目（移除不会触发 <see cref="OnChanged"/>）
        /// </summary>
        public bool Remove<T>(BlackboardKey<T> key)
            => _entries.Remove((typeof(T), key.Name));

        /// <summary>
        /// 清空所有键值。供热重载或上下文换帧前重置使用
        /// </summary>
        public void Clear() => _entries.Clear();

        /// <summary>
        /// 当前已注册的键值数量，仅用于调试展示
        /// </summary>
        public int Count => _entries.Count;

        /// <summary>
        /// 返回供调试器使用的只读快照，包含 (类型, 键名, 装箱值) 三元组；遍历会装箱所有值类型，不适合热路径调用
        /// </summary>
        internal IEnumerable<(Type Type, string Name, object Value)> Snapshot() {
            foreach (KeyValuePair<(Type, string), object> kvp in _entries) {
                yield return (kvp.Key.Item1, kvp.Key.Item2, kvp.Value);
            }
        }
    }
}
