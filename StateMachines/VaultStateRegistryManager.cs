using System;
using System.Collections.Generic;

namespace InnoVault.StateMachines
{
    /// <summary>
    /// 集中托管所有泛型 <see cref="VaultStateRegistry{TContext}"/> 的清理回调<br/>
    /// 由于外部无法枚举已关闭的泛型静态类，各 <see cref="VaultStateRegistry{TContext}"/> 在首次注册时将自身的 <c>Clear()</c> 登记到此处，<br/>
    /// 以便 <see cref="VaultStateMachineLoader"/> 在卸载阶段统一清空，防止重新加载时出现 ID 冲突
    /// </summary>
    internal static class VaultStateRegistryManager
    {
        //使用 HashSet 而非 List：同一个 Clear 委托不应被重复登记
        private static readonly HashSet<Action> _clearActions = [];

        /// <summary>
        /// 由<see cref="VaultStateRegistry{TContext}"/>在首次<c>Register</c>时调用，登记自己的<c>Clear()</c>
        /// </summary>
        public static void RegisterClearAction(Action clear) {
            if (clear != null) {
                _clearActions.Add(clear);
            }
        }

        /// <summary>
        /// 调用所有已登记的清理委托，并清空 Manager 自身<br/>
        /// 仅供<see cref="VaultStateMachineLoader"/>在<c>UnLoadData</c>阶段使用
        /// </summary>
        public static void ClearAll() {
            foreach (Action action in _clearActions) {
                try {
                    action?.Invoke();
                } catch (Exception ex) {
                    VaultMod.LoggerError("VaultStateRegistryManager.ClearAll", $"Clear action threw: {ex}");
                }
            }
            _clearActions.Clear();
        }
    }
}
