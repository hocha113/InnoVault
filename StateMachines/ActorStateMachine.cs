using InnoVault.Actors;
using System;

namespace InnoVault.StateMachines
{
    /// <summary>
    /// 状态机上下文接口，提供关联的 <see cref="Actor"/> 实例，供 <see cref="ActorStateMachine{TContext}"/> 访问
    /// </summary>
    public interface IActorStateContext
    {
        /// <summary>
        /// 返回当前 Actor 实例
        /// </summary>
        Actor Actor { get; }
    }

    /// <summary>
    /// 面向 InnoVault <see cref="Actor"/> 的 <see cref="VaultStateMachine{TContext}"/> 适配器<br/>
    /// 由于 Actor 没有原版的 <c>ai[]</c> 数组，本类默认不挂载 <see cref="INetStateSync{TContext}"/>，<br/>
    /// 调用方可以在自定义 <see cref="Actor"/> 上添加带 <see cref="SyncVarAttribute"/> 的 <c>int</c> 状态字段并用 <see cref="UseStateNetIdField"/> 接入同步，<br/>
    /// 或自行实现 <see cref="INetStateSync{TContext}"/> 赋值给 <see cref="VaultStateMachine{TContext}.NetSync"/>
    /// </summary>
    /// <typeparam name="TContext">实现了 <see cref="IActorStateContext"/> 的上下文类型</typeparam>
    public class ActorStateMachine<TContext> : VaultStateMachine<TContext> where TContext : IActorStateContext
    {
        /// <summary>
        /// 构造一个面向 Actor 的状态机。默认无网络同步；如需同步请使用 <see cref="UseStateNetIdField"/> 或直接赋值 <see cref="VaultStateMachine{TContext}.NetSync"/>
        /// </summary>
        public ActorStateMachine(TContext context) : base(context) { }

        /// <summary>
        /// 将 Actor 上的整型状态字段接入网络同步<br/>
        /// 对应字段应标记 <see cref="SyncVarAttribute"/> 或在 <see cref="Actor"/> 子类中自行同步；<br/>
        /// 框架在状态切换时会调用 <paramref name="writer"/> 并将 <see cref="Actor.NetUpdate"/> 置为 <see langword="true"/>，以触发 <see cref="ActorNetWork"/> 发包
        /// </summary>
        /// <param name="reader">从 Actor 读取当前状态 ID 的访问器</param>
        /// <param name="writer">把新状态 ID 写入 Actor 的访问器</param>
        public ActorStateMachine<TContext> UseStateNetIdField(Func<Actor, int> reader, Action<Actor, int> writer) {
            NetSync = new ActorFieldNetSync(reader, writer);
            return this;
        }

        private sealed class ActorFieldNetSync : INetStateSync<TContext>
        {
            private readonly Func<Actor, int> _reader;
            private readonly Action<Actor, int> _writer;

            public ActorFieldNetSync(Func<Actor, int> reader, Action<Actor, int> writer) {
                _reader = reader ?? throw new ArgumentNullException(nameof(reader));
                _writer = writer ?? throw new ArgumentNullException(nameof(writer));
            }

            public void WriteState(VaultStateMachine<TContext> machine, int stateId) {
                Actor actor = machine.Context.Actor;
                if (actor == null) {
                    return;
                }
                _writer(actor, stateId);
                actor.NetUpdate = true;
            }

            public int ReadState(VaultStateMachine<TContext> machine) {
                Actor actor = machine.Context.Actor;
                return actor == null ? -1 : _reader(actor);
            }
        }
    }
}
