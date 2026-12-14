using System;
using System.Collections.Generic;

namespace InnoVault.Scenarios
{
    //Mod.Call 场景查询入口，供不引用 InnoVault 程序集的模组使用（仅返回 bool 与 string）。
    //舞台相关查询基于 ScenarioDirector.LoadedStage，在读档线程、世界载入/卸载钩子、换舞台途中以及客户端收到场景树快照前均可正常返回
    internal static class ScenarioCalls
    {
        private static readonly Dictionary<string, Func<object[], object>> Handlers = new(StringComparer.OrdinalIgnoreCase) {
            ["InScenarioStage"] = _ => LoadedScenarioStage != null,
            ["InMainWorld"] = _ => ScenarioDirector.LoadedStage is RootScenario && !LoadedElsewhere,
            ["StageKey"] = _ => LoadedScenarioStage?.Key,
            ["StageMod"] = _ => LoadedScenarioStage?.Mod?.Name,
            ["IsStageLoaded"] = IsStageLoaded,
            ["IsTraveling"] = _ => ScenarioDirector.IsTraveling,
            ["HasScenario"] = HasScenario,
        };

        //识别到对应消息名时返回 true；参数非法时 result 为空并记录日志
        internal static bool TryHandle(string message, object[] args, out object result) {
            if (!Handlers.TryGetValue(message, out Func<object[], object> handler)) {
                result = null;
                return false;
            }
            result = handler(args);
            return true;
        }

        //别的模组用自己的读档代码换进来的世界：后端照常在里面开一个根会话，但它不是玩家在菜单里选的主世界。
        //单独起进程跑这种世界时那个进程里没有会话，联机客户端收不到场景树，那两处本来就答不是主世界，这里与它们一致
        private static bool LoadedElsewhere => ScenarioPlatform.StageBackend is TmlStageBackend { LoadedElsewhere: true };

        //内存里的舞台属于一个场景舞台时是那个场景，主世界与主菜单里为空
        private static VaultScenario LoadedScenarioStage {
            get {
                VaultScenario stage = ScenarioDirector.LoadedStage;
                return stage is RootScenario ? null : stage;
            }
        }

        //内存里的舞台是不是这个 Key 的场景；主世界的 Key 也认
        private static object IsStageLoaded(object[] args) {
            if (!TryReadKey(args, out string key)) {
                return null;
            }
            VaultScenario template = VaultScenario.FindTemplate(key);
            return template != null && ReferenceEquals(ScenarioDirector.LoadedStage?.Template, template);
        }

        //这个 Key 的场景有没有处于激活中的实例：舞台场景、区域场景、会话层场景都算
        private static object HasScenario(object[] args) {
            if (!TryReadKey(args, out string key)) {
                return null;
            }
            VaultScenario template = VaultScenario.FindTemplate(key);
            if (template == null) {
                return false;
            }
            IReadOnlyList<VaultScenario> active = ScenarioDirector.Active;
            try {
                for (int i = 0; i < active.Count; i++) {
                    VaultScenario scenario = active[i];
                    if (scenario != null && ReferenceEquals(scenario.Template, template) && scenario.Status == ScenarioStatus.Active) {
                        return true;
                    }
                }
            } catch (ArgumentOutOfRangeException) {
                //从读档线程上问的时候，主线程可能正在改这份列表
            }
            return false;
        }

        private static bool TryReadKey(object[] args, out string key) {
            key = args.Length > 1 ? args[1] as string : null;
            if (!string.IsNullOrEmpty(key)) {
                return true;
            }
            VaultMod.LoggerError($"Call.Key.{args[0]}", $"[Call] '{args[0]}' needs a scenario key (ModName/TypeName) as its second argument");
            return false;
        }
    }
}
