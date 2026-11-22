using InnoVault.TileProcessors;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Terraria;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace InnoVault.GameSystem
{
    /// <summary>
    /// 管理文件加载与读取数据相关的内容
    /// </summary>
    public sealed class VaultSave : ModSystem
    {
        /// <summary>
        /// 是否正在加载好了世界相关<br/>
        /// 该状态现已由 <see cref="VaultLoadingProgress"/> 统一管理，此处仅作兼容转发
        /// </summary>
        public static bool LoadenWorld {
            get => VaultLoadingProgress.WorldDataLoaded;
            set => VaultLoadingProgress.WorldDataLoaded = value;
        }
        /// <summary>
        /// 是否正在保存好了世界相关<br/>
        /// 该状态现已由 <see cref="VaultLoadingProgress"/> 统一管理，此处仅作兼容转发
        /// </summary>
        public static bool SavedWorld {
            get => VaultLoadingProgress.WorldSaved;
            set => VaultLoadingProgress.WorldSaved = value;
        }
        /// <summary>
        /// 存档的根节点文件名
        /// </summary>
        public const string RootFilesName = nameof(VaultSave);
        /// <summary>
        /// 存档的根路径
        /// </summary>
        public static string RootPath => Path.Combine(Main.SavePath, RootFilesName);
        /// <summary>
        /// 在加载世界时被调用，运行在TP实体加载完成后
        /// </summary>
        public static event Action LoadWorldEvent;
        /// <summary>
        /// 在保存世界时被调用，运行在主要NBT数据保存完成后
        /// </summary>
        public static event Action SaveWorldEvent;
        //用于串行化世界保存任务的锁，避免多个后台保存任务并发写入同一批文件造成损坏
        private static readonly object saveLock = new();
        //指向最近一次排队的保存任务，世界 / 模组卸载时可等待其完成，确保后台写盘不被中断
        private static Task saveTask = Task.CompletedTask;
        //首先我们要明白一点，在多人模式的情况下，只有服务器会加载这两个钩子，其他客户端并不会正常运行
        //所以，如果想数据正常加载，就需要发一个巨大的数据包来让其他的端同步，Save的时候要保证世界数据同步，而Load的时候要保证其他端也被加载
        //这个钩子的调用顺序先与LoadData，可以错开加载压力，同时不会因为没有存储数据就不会调用
        /// <inheritdoc/>
        public override void OnWorldLoad() {
            if (VaultUtils.isClient) {
                //在多人模式中，客户端不需要加载世界存档数据，因为存档文件只被服务器管理
                //所以允许客户端直接把世界加载标签设置为true
                VaultLoadingProgress.WorldDataLoaded = true;
            }
        }
        //当前世界的存档数据读取有没有发起过。tML 只在世界存档里存有本模组的数据时才派发 LoadWorldData：
        //从没带着本模组存过盘的世界、别的模组在内存里生成后直接进入的世界都不会派发，见 EnsureWorldLoadDispatched
        private static volatile bool _worldLoadDispatched;
        /// <inheritdoc/>
        public override void OnWorldUnload() {
            _worldLoadDispatched = false;
            VaultLoadingProgress.WorldDataLoaded = false;
            VaultLoadingProgress.ResetSession();
            //世界卸载前等待挂起的保存任务完成，避免后台写盘被打断导致存档不完整
            WaitForPendingSave();
        }
        /// <inheritdoc/>
        public override void SaveWorldData(TagCompound tag) {
            tag["root:worldData"] = "";
            //将本次保存串联到上一个保存任务之后执行，确保任意时刻只有一个后台写盘在进行，避免并发写文件
            lock (saveLock) {
                saveTask = saveTask.ContinueWith(_ => {
                    VaultLoadingProgress.EnterPhase(LoadingPhase.Saving);
                    VaultLoadingProgress.WorldSaved = false;
                    try {
                        DoSaveWorld();
                        SaveWorldEvent?.Invoke();
                    } catch (Exception ex) {
                        VaultMod.Instance.Logger.Error($"An error occurred while saving the world:{ex.Message}");
                    } finally {
                        VaultLoadingProgress.WorldSaved = true;
                    }
                }, TaskScheduler.Default);
            }
        }
        /// <inheritdoc/>
        public override void LoadWorldData(TagCompound tag) {
            tag.TryGet("root:worldData", out string _);
            _worldLoadDispatched = true;
            Task.Run(LoadWorldInBackground);
        }
        /// <summary>
        /// 当前世界不是从存档读出来的（场景舞台生成后直接进入）时调用：这样的世界没有模组存档，tML 不会派发 <see cref="LoadWorldData"/>，
        /// 这里照同样的步骤走一遍，等待世界数据就绪的各处（TP 加载、<see cref="LoadWorldEvent"/> 的订阅者）才不会空等
        /// </summary>
        internal static void LoadWithoutWorldFile() {
            _worldLoadDispatched = true;
            Task.Run(LoadWorldInBackground);
        }
        /// <summary>
        /// 进入世界时（世界已经读完或生成完）调用：到这时还没有人发起过世界数据的读取，就在这里发起。
        /// 客户端不读世界存档，就绪标记在 <see cref="OnWorldLoad"/> 里已经置好
        /// </summary>
        internal static void EnsureWorldLoadDispatched() {
            if (_worldLoadDispatched || VaultUtils.isClient) {
                return;
            }
            LoadWithoutWorldFile();
        }
        private static void LoadWorldInBackground() {
            VaultLoadingProgress.WorldDataLoaded = false;
            //若存在尚未落盘的后台保存（例如世界刚生成完毕、玩家紧接着进入该世界），先等待其完成，
            //避免读取到缺失或写到一半的NBT文件
            WaitForPendingSave();
            DoLoadWorld();
            LoadWorldEvent?.Invoke();
            VaultLoadingProgress.WorldDataLoaded = true;
        }
        /// <inheritdoc/>
        public override void Unload() {
            //卸载前等待挂起的保存任务完成，避免后台任务在类型卸载后继续访问已失效的内容
            WaitForPendingSave();
            LoadWorldEvent = null;
            SaveWorldEvent = null;
        }
        //等待挂起的世界保存任务完成（带超时上限），用于世界加载 / 世界卸载 / 世界生成 / 模组卸载等关键节点
        internal static void WaitForPendingSave() {
            Task pending;
            lock (saveLock) {
                pending = saveTask;
            }
            if (pending == null || pending.IsCompleted) {
                return;
            }
            try {
                if (!pending.Wait(TimeSpan.FromSeconds(30))) {
                    VaultMod.Instance.Logger.Warn("[VaultSave] Timed out waiting for the pending world save to finish.");
                }
            } catch (Exception ex) {
                VaultMod.Instance.Logger.Warn($"[VaultSave] Waiting for the pending world save failed: {ex}");
            }
        }
        //统一保存世界相关数据
        private static void DoSaveWorld() {
            TryDo(() => {
                SaveWorld.DoSave();
                //仅在确有世界数据时维护 zip 备份，避免空数据世界反复生成空备份
                if (TagCache.TryGet(SaveWorld.GetInstance<SaveWorld>().SavePath, out var tag) && tag.Count > 0) {
                    SaveMod.SaveTagToZip(tag, SaveWorld.BackupPath, true);
                    SaveMod.PruneBackups(SaveWorld.BackupPath, 7);
                }
            }, "[SaveWorld] Failed to save world data");
            TryDo(SaveTileProcessors, "[SaveWorld] Failed to save TileProcessor data");
        }
        //统一加载世界相关数据
        //TP实体的NBT数据不再在此处预读进静态缓存：TileProcessorLoader 会在消费点（ReadSavedDataForLoad）
        //通过 TryReadSavedTPData 实时读取，这里只需保证备份修复先于读取发生（LoadenWorld 握手保证了这一点）
        private static void DoLoadWorld() {
            //Worlds 子目录里的世界改用带子目录的键之后，按新键第一次进入时先把旧键的文件复制过来，下面的修复与读取都按新键
            TryDo(SaveWorld.CopyLegacyData, "[LoadWorld] Failed to copy the world data saved under the old file-name key");
            //加载前先检查主文件是否可用，必要时用备份 zip 恢复，避免主文件损坏直接导致整份世界数据回退默认值
            TryDo(() => RepairFromBackupIfNeeded(SaveWorld.GetInstance<SaveWorld>().SavePath, SaveWorld.BackupPath)
                , "[LoadWorld] Failed to repair world data from backup");
            TryDo(() => RepairFromBackupIfNeeded(SaveWorld.SaveTPDataPath, SaveWorld.BackupTPDataPath)
                , "[LoadWorld] Failed to repair TileProcessor data from backup");
            TryDo(() => SaveWorld.DoLoad(), "[LoadWorld] Failed to load world data");
        }
        //主文件（含 .bak）缺失或损坏时，尝试用最新的备份 zip 恢复并写回主文件，使后续正常加载流程可以读到
        private static void RepairFromBackupIfNeeded(string savePath, string backupBaseZipPath) {
            if (SaveMod.TryLoadRootTag(savePath, out _, forceReload: true)) {
                return;//主文件或 .bak 可正常读取，无需恢复
            }
            if (SaveMod.TryRestoreFromBackupZips(backupBaseZipPath, out var tag)) {
                SaveMod.SaveTagToFile(tag, savePath);
                VaultMod.Instance.Logger.Warn($"[VaultSave] '{savePath}' was missing or corrupt; restored from backup zip.");
            }
        }
        //将TP数据保存进对应的NBT文件中
        private static void SaveTileProcessors() {
            //TP 加载管线进行中时不要保存，避免用不完整 / 空的运行时状态覆盖磁盘上的有效数据
            //注意一：不能以"本会话从未完成过加载"（旧 LoadenTP）作为门控，否则世界生成结束后的那次自动存档会被拦下，
            //导致生成期写入的TP数据（如结构间的链接）永远无法落盘，新世界首次进入时全部回退为默认值
            //注意二：不能以"没有活跃 TP"为由跳过保存，否则当世界内 TP 全部被移除时旧文件不会更新，下次加载会复活幽灵数据
            if (VaultLoadingProgress.LocalTPLoadInProgress) {
                return;
            }
            //服务器上世界已经读进来、本地加载还没开始（读档流程没有触发 WorldGen.Hooks.OnWorldLoad，等第一个更新帧补上）：
            //TP_InWorld 里不是这个世界的实体，这时保存会把文件写成空表。世界生成发生在读档之前，生成后的那次存档不受影响
            if (TileProcessorLoader.LocalLoadPending) {
                return;
            }

            bool hasActive = TileProcessorLoader.TP_InWorld.Any(tp => tp?.Active == true);

            //从未有过 TP 且当前也没有时，无需创建空文件（与 SaveContent.DoSave 处理一致）；
            //若主文件或其 .bak 已存在（说明曾经有 TP），即使现在为空也要写入以清除残留，防止下次加载复活幽灵数据
            if (!hasActive
                && !File.Exists(SaveWorld.SaveTPDataPath)
                && !File.Exists(SaveWorld.SaveTPDataPath + ".bak")) {
                return;
            }

            //existingTag 可能是 TagCache 中的活引用；后台保存任务若就地 mutate 它，主线程并发读同一对象会脏读/枚举异常
            //SaveWorldData 只替换顶层 key（不改嵌套对象），故浅拷贝出新对象再写入即可隔离写入，SaveTagToFile 随后会把新对象重新入缓存
            TagCompound tpTag = [];
            if (SaveMod.TryLoadRootTag(SaveWorld.SaveTPDataPath, out var existingTag)) {
                foreach (var pair in existingTag) {
                    tpTag[pair.Key] = pair.Value;
                }
            }
            TileProcessorLoader.SaveWorldData(tpTag);
            SaveMod.SaveTagToFile(tpTag, SaveWorld.SaveTPDataPath);

            //仅在确有 TP 数据时维护 zip 备份，避免空世界反复生成空备份
            if (hasActive) {
                SaveMod.SaveTagToZip(tpTag, SaveWorld.BackupTPDataPath, true);
                SaveMod.PruneBackups(SaveWorld.BackupTPDataPath, 7);
            }
        }
        //快速处理异常所使用的套壳函数
        private static void TryDo(Action action, string errorMessage) {
            try {
                action();
            } catch (Exception ex) {
                VaultMod.Instance.Logger.Warn($"{errorMessage}: {ex}");
            }
        }
    }
}