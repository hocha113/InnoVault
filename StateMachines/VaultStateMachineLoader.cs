using System;
using System.Reflection;

namespace InnoVault.StateMachines
{
    /// <summary>
    /// 状态机加载器：在 <c>VaultMod.Load</c> 阶段反射收集所有标记了 <see cref="VaultStateAttribute"/> 的类型并填入 <see cref="VaultStateRegistry{TContext}"/>，卸载时清空全部注册表<br/>
    /// 由 <see cref="IVaultLoader"/> 自动接入生命周期，无需外部调用
    /// </summary>
    internal sealed class VaultStateMachineLoader : IVaultLoader
    {
        /// <summary>扫描所有标记了 <see cref="VaultStateAttribute"/> 的类型并注册到对应的 <see cref="VaultStateRegistry{TContext}"/></summary>
        void IVaultLoader.LoadData() {
            //遍历所有已加载模组中的类型（一次性 O(N) 扫描）
            Type[] allTypes = VaultUtils.GetAnyModCodeType();
            if (allTypes == null) {
                return;
            }

            foreach (Type type in allTypes) {
                if (type == null || !type.IsClass || type.IsAbstract) {
                    continue;
                }

                VaultStateAttribute attr = VaultUtils.GetAttributeSafely<VaultStateAttribute>(type, (phase, ex) => {
                    VaultMod.LoggerError(
                        $"VaultStateMachineLoader:attr:{type.FullName}",
                        $"Failed to read VaultStateAttribute on {type.FullName} during {phase}: {ex.Message}");
                });
                if (attr == null) {
                    continue;
                }
                if (attr.ContextType == null) {
                    VaultMod.LoggerError(
                        $"VaultStateMachineLoader:bad_ctx:{type.FullName}",
                        $"VaultStateAttribute on {type.FullName} has null ContextType; skipped.");
                    continue;
                }

                //反射式调用 VaultStateRegistry<TContext>.Register(int, Type)
                try {
                    Type registryType = typeof(VaultStateRegistry<>).MakeGenericType(attr.ContextType);
                    MethodInfo register = registryType.GetMethod(
                        nameof(VaultStateRegistry<object>.Register),
                        BindingFlags.Public | BindingFlags.Static,
                        binder: null,
                        types: [typeof(int), typeof(Type)],
                        modifiers: null);
                    if (register == null) {
                        VaultMod.LoggerError(
                            $"VaultStateMachineLoader:no_register:{attr.ContextType.FullName}",
                            $"Could not find VaultStateRegistry<{attr.ContextType.FullName}>.Register(int, Type); state {type.FullName} skipped.");
                        continue;
                    }
                    register.Invoke(null, [attr.Id, type]);
                } catch (Exception ex) {
                    VaultMod.LoggerError(
                        $"VaultStateMachineLoader:invoke:{type.FullName}",
                        $"Failed to register state {type.FullName} (id={attr.Id}, ctx={attr.ContextType.FullName}): {ex.Message}");
                }
            }
        }

        /// <summary>统一清理所有泛型<see cref="VaultStateRegistry{TContext}"/>与所有探针，避免热重载残留</summary>
        void IVaultLoader.UnLoadData() {
            VaultStateRegistryManager.ClearAll();
            StateMachineDebugger.ClearAll();
        }
    }
}
