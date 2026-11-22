using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Terraria;
using Terraria.IO;

namespace InnoVault.GameSystem
{
    /// <summary>
    /// 用于将世界数据加载或者保存到NBT文件中
    /// 在世界加载自动调用加载逻辑，在退出世界时调用保存逻辑
    /// </summary>
    public class SaveWorld : SaveContent<SaveWorld>
    {
        //键里子目录那一段的最大长度，超过时换成它的哈希，免得文件路径过长
        private const int MaxFolderPartLength = 64;
        /// <summary>
        /// 获取世界的内部文件名，即世界文件名去掉扩展名<br/>
        /// 可以当作世界的身份记下来（例如"在哪个世界里升级过"），但文件名相同的世界会得到同一个值：
        /// 别的模组放在各主世界子目录里的同名世界、删掉后重建的同名世界都是这样。InnoVault 自己的世界数据文件按 <see cref="WorldDataKey"/> 存放
        /// </summary>
        public static string WorldFullName {
            get {
                if (!VaultLoad.LoadenContent) {
                    return string.Empty;
                }
                //在主世界中，使用当前世界数据
                return Path.GetFileNameWithoutExtension(Main.worldPathName) ?? Main.worldName + Main.worldID;
            }
        }
        /// <summary>
        /// InnoVault 每个世界的数据文件（world_、tp_ 及其备份）所用的键<br/>
        /// 世界文件直接放在 Worlds 目录（云存档是云端的 worlds 目录）下，或者放在 Worlds 目录以外时，与 <see cref="WorldFullName"/> 相同；
        /// 放在 Worlds 的子目录里时，前面加上子目录的相对路径，例如 <c>Worlds/&lt;主世界GUID&gt;/X.wld</c> 的键是 <c>&lt;主世界GUID&gt;_X</c>，
        /// 别的模组按主世界分开存放的同名世界因此各用各的文件<br/>
        /// 给每个世界单独存文件时用它；判断"是不是同一个世界"用世界的 GUID（<see cref="WorldFileData.UniqueId"/>），它在世界文件改名后也不变
        /// </summary>
        public static string WorldDataKey {
            get {
                if (!VaultLoad.LoadenContent) {
                    return string.Empty;
                }
                WorldFileData world = Main.ActiveWorldFileData;
                if (world == null || string.IsNullOrEmpty(world.Path)) {
                    return WorldFullName;
                }
                return GetWorldDataKey(world.Path, world.IsCloudSave);
            }
        }
        /// <summary>
        /// 备份世界TP实体数据的路径，包含文件名，使用 <see cref="WorldDataKey"/> 作为关键字
        /// </summary>
        public static string BackupTPDataPath => GetBackupTPDataPath(WorldDataKey);
        /// <summary>
        /// 保存世界TP实体数据的路径，包含文件名，使用 <see cref="WorldDataKey"/> 作为关键字
        /// </summary>
        public static string SaveTPDataPath => GetTPDataPath(WorldDataKey);
        /// <summary>
        /// 备份世界数据的路径，包含文件名，使用 <see cref="WorldDataKey"/> 作为关键字
        /// </summary>
        public static string BackupPath => GetBackupPath(WorldDataKey);
        /// <summary>
        /// 保存世界数据的路径，包含文件名，使用 <see cref="WorldDataKey"/> 作为关键字
        /// </summary>
        public override string SavePath => GetSavePath(WorldDataKey);

        internal static string GetSavePath(string worldDataKey) => Path.Combine(VaultSave.RootPath, "WorldDatas", $"world_{worldDataKey}.nbt");
        internal static string GetBackupPath(string worldDataKey) => Path.Combine(VaultSave.RootPath, "WorldDatas", "Backups", $"world_{worldDataKey}.zip");
        internal static string GetTPDataPath(string worldDataKey) => Path.Combine(VaultSave.RootPath, "TPDatas", $"tp_{worldDataKey}.nbt");
        internal static string GetBackupTPDataPath(string worldDataKey) => Path.Combine(VaultSave.RootPath, "TPDatas", "Backups", $"tp_{worldDataKey}.zip");

        /// <summary>
        /// 按世界文件的路径算出它的 <see cref="WorldDataKey"/>
        /// </summary>
        /// <param name="worldPath">世界文件的路径，云存档是云端路径</param>
        /// <param name="isCloudSave">这个世界是否是云存档</param>
        public static string GetWorldDataKey(string worldPath, bool isCloudSave) {
            string name = Path.GetFileNameWithoutExtension(worldPath);
            string folder = NestedFolder(worldPath, isCloudSave);
            if (string.IsNullOrEmpty(folder)) {
                return name;
            }
            if (folder.Length > MaxFolderPartLength) {
                folder = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(folder.ToLowerInvariant())), 0, 4).ToLowerInvariant();
            }
            return folder + "_" + name;
        }

        //世界文件所在目录相对 Worlds 目录的路径，分隔符换成下划线；直接在 Worlds 目录下、或者不在它下面时为空
        private static string NestedFolder(string worldPath, bool isCloudSave) {
            try {
                string root = NormalizeFolder(isCloudSave ? Main.CloudWorldPath : Main.WorldPath, isCloudSave);
                string folder = NormalizeFolder(Path.GetDirectoryName(worldPath), isCloudSave);
                if (root.Length == 0 || folder.Length <= root.Length + 1
                    || !folder.StartsWith(root, StringComparison.OrdinalIgnoreCase) || folder[root.Length] != '/') {
                    return null;
                }
                return folder[(root.Length + 1)..].Replace('/', '_');
            } catch (Exception) {
                return null;
            }
        }

        //本地路径展开成绝对路径，云端路径只统一分隔符；都换成正斜杠，去掉末尾的分隔符
        private static string NormalizeFolder(string path, bool isCloudSave) {
            if (string.IsNullOrEmpty(path)) {
                return string.Empty;
            }
            if (!isCloudSave) {
                path = Path.GetFullPath(path);
            }
            return path.Replace('\\', '/').TrimEnd('/');
        }

        //放在 Worlds 子目录里的世界以前也按文件名存数据，不同主世界下的同名世界共用一份文件；现在键里带上了子目录。
        //按新键第一次进入时还没有文件，就把旧键的文件复制过来。旧文件留在原处：同名的世界在别的主世界下也要从它复制一份
        internal static void CopyLegacyData() {
            string key = WorldDataKey;
            string legacy = WorldFullName;
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(legacy) || key == legacy) {
                return;
            }
            CopyLegacyFile(GetSavePath(legacy), GetSavePath(key));
            CopyLegacyFile(GetTPDataPath(legacy), GetTPDataPath(key));
        }

        private static void CopyLegacyFile(string from, string to) {
            if (File.Exists(to) || File.Exists(to + ".bak")) {
                return;
            }
            bool main = File.Exists(from);
            bool backup = File.Exists(from + ".bak");
            if (!main && !backup) {
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(to));
            if (main) {
                File.Copy(from, to);
            }
            if (backup) {
                File.Copy(from + ".bak", to + ".bak");
            }
            TagCache.Invalidate(to);
            VaultMod.Instance.Logger.Info($"[SaveWorld] {Path.GetFileName(to)} did not exist yet; copied it from {Path.GetFileName(from)}, the file this world used before (worlds with the same file name under other folders may share it)");
        }

        //删除某个世界数据键对应的全部 InnoVault 世界数据（主文件、.bak、备份 zip）并清掉缓存，
        //用于会被重新生成的场景世界：否则新世界读档时会读回旧数据，或在主文件缺失时从备份 zip 复活旧数据
        internal static void DeleteWorldData(string worldDataKey) {
            foreach (string path in new[] { GetSavePath(worldDataKey), GetTPDataPath(worldDataKey) }) {
                TagCache.Invalidate(path);
                TryDelete(path);
                TryDelete(path + ".bak");
            }
            DeleteBackups(GetBackupPath(worldDataKey));
            DeleteBackups(GetBackupTPDataPath(worldDataKey));
        }

        private static void TryDelete(string path) {
            try {
                if (File.Exists(path)) {
                    File.Delete(path);
                }
            } catch (Exception ex) {
                VaultMod.Instance.Logger.Warn($"[SaveWorld] Failed to delete {path}: {ex.Message}");
            }
        }

        /// <summary>
        /// 扫描 VaultSave 根目录下 WorldDatas / TPDatas（含其 Backups 子目录）中失去对应原版 .wld 世界文件的存档：
        /// 1. world_*.nbt / tp_*.nbt
        /// 2. world_*.zip / tp_*.zip（含时间戳前缀：yyyy-MM-dd-world_... / yyyy-MM-dd-tp_...）
        /// 将它们移动到 RootPath/Orphaned 目录，并删除该目录下超过保留天数 (默认7天) 未修改的 .nbt/.zip 文件
        /// </summary>
        /// <param name="retentionDays">孤立文件保留天数，默认 7 天</param>
        /// <returns>被移动到 Orphaned 的文件数量</returns>
        [Obsolete("此方法尚未实现，并且已经弃用")]
        public static int CleanupOrphanedSaves(int retentionDays = 7) {
            return 0;
        }
    }
}
