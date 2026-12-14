namespace InnoVault.Scenarios
{
    /// <summary>
    /// 场景请求的种类
    /// </summary>
    public enum ScenarioRequestKind
    {
        /// <summary>激活一个不拥有舞台的场景</summary>
        Activate,
        /// <summary>停用一个不拥有舞台的场景实例</summary>
        Deactivate,
        /// <summary>换到一个拥有舞台的场景；回到主世界也是它，目标是 <see cref="RootScenario"/></summary>
        Travel,
    }

    /// <summary>
    /// 多人模式下客户端发往服务器的场景请求。服务器执行前会将其交给 <see cref="VaultScenario.AuthorizeRequest"/> 与
    /// <see cref="GlobalScenario.AuthorizeRequest"/> 进行权限校验<br/>
    /// 框架默认放行所有客户端请求，且换舞台会带走服务器上的全部玩家。发起权限或多人投票逻辑可在授权钩子中实现：
    /// 若需延迟确认，可在钩子中拒绝并暂存该请求对象，待条件满足后在服务器调用 <see cref="ScenarioDirector.Execute"/> 执行<br/>
    /// 请求参数来自客户端，不可信：授权钩子应自行校验 <see cref="Instance"/> 上的字段与 <see cref="Requester"/> 的状态
    /// </summary>
    public sealed class ScenarioRequest
    {
        internal ScenarioRequest(ScenarioRequestKind kind, VaultScenario template, VaultScenario instance, VaultScenario parent,
            VaultScenario from, string anchor, int requester, byte[] arguments) {
            Kind = kind;
            Template = template;
            Instance = instance;
            Parent = parent;
            From = from;
            Anchor = anchor;
            Requester = requester;
            Arguments = arguments ?? [];
        }

        /// <summary>请求的种类</summary>
        public ScenarioRequestKind Kind { get; }

        /// <summary>目标场景的模板；停用请求里是要停用的实例的模板</summary>
        public VaultScenario Template { get; }

        /// <summary>
        /// 激活与换舞台：已经按请求里的参数组合好、尚未激活的实例，可以读它的字段与组件来校验；
        /// 停用：要停用的那个处于激活中的实例
        /// </summary>
        public VaultScenario Instance { get; }

        /// <summary>激活请求指定的父场景实例，没有指定时为空</summary>
        public VaultScenario Parent { get; }

        /// <summary>
        /// 换舞台请求中表示当前即将离开的舞台场景实例，其余请求为空。
        /// 它的 <see cref="VaultScenario.AuthorizeRequest"/> 同样会被调用，用于决定是否允许离开当前舞台
        /// </summary>
        public VaultScenario From { get; }

        /// <summary>换舞台请求的落点锚点名，没有指定时为空</summary>
        public string Anchor { get; }

        /// <summary>发来请求的玩家索引（<c>Main.player</c> 的下标）</summary>
        public int Requester { get; }

        //客户端按 [SyncVar] 成员序列化的激活参数，Execute 时原样套用到新实例上
        internal byte[] Arguments { get; }
    }
}
