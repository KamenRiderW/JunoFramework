using System;
using System.IO;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using UnityEngine;

namespace JunoFramework.Game.HotUpdate
{
    /// <summary>
    /// 已验证活动 catalog 的持久化和备份。真实目录不再依赖 Addressables 的运行时目录缓存
    /// （手动 locator 不经过 Addressables 的远程目录加载/更新），而是把**已验签且摘要核对通过**的 catalog 原始字节
    /// 原子写到 `persistentDataPath/JunoFrameworkContent/active-catalog/`：`catalog.json` + `meta.json`
    /// （catalogSha256/catalogHash/sequence/payloadHash/keyId）。guard 才是权威；这里只是让重启时能复用活动目录、
    /// 不重复 fetch catalog。备份在激活之前写（`JunoFrameworkHotUpdate/catalog-backup`），恢复时整体换回活动目录。
    /// WebGL 没有持久 store：只支持每个启动重新验签/注册；备份退化成“安装包基线”标记。
    /// 仅限主线程；所有写入先写临时文件/文件夹再换入。
    /// </summary>
    public sealed class HotUpdateCatalogStorage : IHotUpdateCatalogStorage
    {
        /// <summary>活动已验证目录的根（persistentDataPath/JunoFrameworkContent）。</summary>
        public const string ContentFolder = "JunoFrameworkContent";
        public const string ActiveFolder = "active-catalog";
        public const string CatalogFileName = "catalog.json";
        public const string MetaFileName = "meta.json";

        /// <summary>备份文件夹（和 guard 放在一起，不参与 内容缓存布局）。</summary>
        public const string BackupFolder = "catalog-backup";
        const string KindFile = "kind.txt";

        /// <summary>
        /// 目录换入的中间名：先把旧目录 rename 成 `<target>.prev`，再 rename 新目录到 `<target>`，最后删中间名。
        /// 崩在两步之间时下次启动由 <see cref="RecoverInterruptedReplace"/> 恢复。
        /// </summary>
        const string PreviousSuffix = ".prev";

        readonly string _root;

        /// <param name="persistentDataPath">null = Application.persistentDataPath（测试可以指定临时目录）。</param>
        public HotUpdateCatalogStorage(string persistentDataPath = null)
        {
            _root = string.IsNullOrEmpty(persistentDataPath) ? Application.persistentDataPath : persistentDataPath;
            // 上次写入在“旧目录已移走、新目录还没换入”之间崩溃时，把旧目录恢复回来（坏/缺活动目录仍然会重新 fetch/验签）。
            if (SupportsRuntimeCatalog) RecoverInterruptedReplace(ActiveDirectory);
            if (SupportsRuntimeCatalog) RecoverInterruptedReplace(BackupDirectory);
        }

        public string ContentDirectory => Path.Combine(_root, ContentFolder);
        public string ActiveDirectory => Path.Combine(ContentDirectory, ActiveFolder);
        public string BackupDirectory => Path.Combine(_root, HotUpdateGuardFile.FolderName, BackupFolder);

        public string ActiveCatalogPath => Path.Combine(ActiveDirectory, CatalogFileName);
        public string ActiveMetaPath => Path.Combine(ActiveDirectory, MetaFileName);

        public bool SupportsRuntimeCatalog =>
#if UNITY_WEBGL && !UNITY_EDITOR
            false;
#else
            true;
#endif

        public bool RuntimeCatalogExists
        {
            get
            {
                try
                {
                    // meta 也要能按当前 schema 解析：坏/旧 schema 的 meta 等同于“没有活动目录”，
                    // 让备份/回退按安装包基线处理，而不是一边认它存在一边读不出 hash。
                    return SupportsRuntimeCatalog && ReadMeta() != null && File.Exists(ActiveCatalogPath);
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        public string CurrentRuntimeCatalogHash
        {
            get
            {
                var meta = ReadMeta();
                return meta != null && !string.IsNullOrEmpty(meta.catalogHash) ? meta.catalogHash : null;
            }
        }

        /// <summary>活动目录元数据；没有/损坏时为 null。</summary>
        public ActiveCatalogMeta ReadMeta()
        {
            try
            {
                if (!SupportsRuntimeCatalog || !File.Exists(ActiveMetaPath)) return null;
                var meta = JsonUtility.FromJson<ActiveCatalogMeta>(File.ReadAllText(ActiveMetaPath));
                if (meta == null || string.IsNullOrEmpty(meta.catalogSha256)) return null;
                if (meta.schema != ActiveCatalogMeta.CurrentSchema)
                {
                    // 未来/旧 schema 不猜字段语义：按“没有活动目录”处理，重新 fetch/验签（fail closed）。
                    GameLog.Warn($"[HotUpdate] The active verified catalog metadata has schema {meta.schema}, expected " +
                                 $"{ActiveCatalogMeta.CurrentSchema}; ignoring the active catalog and verifying again.");
                    return null;
                }
                return meta;
            }
            catch (Exception e)
            {
                GameLog.Warn($"[HotUpdate] Could not read the active verified catalog metadata: {e.Message}");
                return null;
            }
        }

        /// <summary>
        /// 读活动 catalog 原始字节（不在这里校验；调用方必须按签名索引重新算 SHA-256）。
        /// 没有活动目录、或元数据里的 SHA 和文件不符时返回 false（调用方重新 fetch）。
        /// </summary>
        public bool TryReadActiveCatalog(out byte[] bytes, out string sha256, out string catalogHash)
        {
            bytes = null;
            sha256 = null;
            catalogHash = null;
            var meta = ReadMeta();
            if (meta == null) return false;
            try
            {
                if (!File.Exists(ActiveCatalogPath)) return false;
                byte[] data = File.ReadAllBytes(ActiveCatalogPath);
                string actual = Sha256Hex(data);
                if (!string.Equals(actual, meta.catalogSha256, StringComparison.OrdinalIgnoreCase))
                {
                    GameLog.Warn($"[HotUpdate] The active verified catalog does not match its metadata (sha {Short(actual)} vs {Short(meta.catalogSha256)}).");
                    return false;
                }
                bytes = data;
                sha256 = actual;
                catalogHash = meta.catalogHash;
                return true;
            }
            catch (Exception e)
            {
                GameLog.Warn($"[HotUpdate] Could not read the active verified catalog: {e.Message}");
                return false;
            }
        }

        /// <summary>原子写活动 catalog（已验证字节）：先写临时文件夹，再换掉旧活动目录。返回是否成功。</summary>
        public UniTask<bool> WriteActiveCatalogAsync(byte[] catalogBytes, string catalogSha256, string catalogHash, long sequence,
            string payloadHash, string keyId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return UniTask.FromResult(WriteActiveCatalog(catalogBytes, catalogSha256, catalogHash, sequence, payloadHash, keyId));
        }

        bool WriteActiveCatalog(byte[] catalogBytes, string catalogSha256, string catalogHash, long sequence, string payloadHash, string keyId)
        {
            if (!SupportsRuntimeCatalog)
            {
                GameLog.Info("[HotUpdate] This platform has no persistent verified catalog store; the catalog is re-verified each start.");
                return false;
            }
            if (catalogBytes == null || catalogBytes.Length == 0 || string.IsNullOrEmpty(catalogSha256))
            {
                GameLog.Error("[HotUpdate] Refusing to persist an empty verified catalog.");
                return false;
            }
            string temp = ActiveDirectory + ".tmp";
            try
            {
                DeleteDirectory(temp);
                Directory.CreateDirectory(temp);
                File.WriteAllBytes(Path.Combine(temp, CatalogFileName), catalogBytes);
                var meta = new ActiveCatalogMeta
                {
                    schema = ActiveCatalogMeta.CurrentSchema,
                    catalogSha256 = catalogSha256,
                    catalogHash = catalogHash ?? "",
                    sequence = sequence,
                    payloadHash = payloadHash ?? "",
                    keyId = keyId ?? "",
                    installBaseline = Application.version,
                    timeUtc = DateTime.UtcNow.ToString("o"),
                };
                File.WriteAllText(Path.Combine(temp, MetaFileName), JsonUtility.ToJson(meta, true));
                ReplaceDirectory(temp, ActiveDirectory);
                GameLog.Info($"[HotUpdate] Persisted the verified active catalog {Short(catalogSha256)} (hash {Short(catalogHash)}, sequence {sequence}).");
                return true;
            }
            catch (Exception e)
            {
                GameLog.Error($"[HotUpdate] Could not persist the verified active catalog: {e}");
                try
                {
                    DeleteDirectory(temp);
                }
                catch (Exception cleanup)
                {
                    GameLog.Warn($"[HotUpdate] Could not clean up {temp}: {cleanup.Message}");
                }
                return false;
            }
        }

        public UniTask<bool> BackupAsync(string catalogHash, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return UniTask.FromResult(Backup(catalogHash));
        }

        bool Backup(string catalogHash)
        {
            string temp = BackupDirectory + ".tmp";
            try
            {
                DeleteDirectory(temp);
                Directory.CreateDirectory(temp);
                if (!SupportsRuntimeCatalog || string.IsNullOrEmpty(catalogHash) || !RuntimeCatalogExists)
                {
                    File.WriteAllText(Path.Combine(temp, KindFile), HotUpdateGuard.BackupInfo.BaselineKind);
                }
                else
                {
                    CopyDirectory(ActiveDirectory, temp, true);
                    File.WriteAllText(Path.Combine(temp, KindFile), HotUpdateGuard.BackupInfo.RuntimeKind);
                }

                // 先拷到临时文件夹再换掉旧备份：拷贝失败时旧备份还在，下一次还能回退（换入过程可恢复）。
                ReplaceDirectory(temp, BackupDirectory);
                if (!SupportsRuntimeCatalog || string.IsNullOrEmpty(catalogHash) || !RuntimeCatalogExists)
                    GameLog.Info($"[HotUpdate] Recorded the built-in baseline as the previous usable version ({BackupDirectory}).");
                else
                    GameLog.Info($"[HotUpdate] Backed up the verified active catalog ({catalogHash}) to {BackupDirectory}.");
                return true;
            }
            catch (Exception e)
            {
                GameLog.Error($"[HotUpdate] Could not back up the verified active catalog to {BackupDirectory}: {e}");
                try
                {
                    DeleteDirectory(temp);
                }
                catch (Exception cleanup)
                {
                    GameLog.Warn($"[HotUpdate] Could not clean up the temporary backup folder {temp}: {cleanup.Message}");
                }
                return false;
            }
        }

        public UniTask<bool> RestoreAsync(HotUpdateGuard.BackupInfo backup, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return UniTask.FromResult(Restore(backup));
        }

        bool Restore(HotUpdateGuard.BackupInfo backup)
        {
            if (backup == null) return false;
            try
            {
                if (backup.IsBaseline)
                {
                    DeleteDirectory(ActiveDirectory);
                    DeleteDirectory(ActiveDirectory + ".tmp");
                    DeleteDirectory(ActiveDirectory + PreviousSuffix);
                    bool ok = !Directory.Exists(ActiveDirectory);
                    if (ok) GameLog.Info("[HotUpdate] Restored the built-in baseline (verified active catalog deleted).");
                    else GameLog.Error($"[HotUpdate] Could not delete the verified active catalog at {ActiveDirectory}.");
                    return ok;
                }

                if (!Directory.Exists(BackupDirectory))
                {
                    GameLog.Error($"[HotUpdate] The verified catalog backup folder {BackupDirectory} is missing.");
                    return false;
                }
                // 恢复也走临时目录 + 可恢复换入：不会出现“活动目录已删、备份还没拷完”的不可恢复窗口。
                string temp = ActiveDirectory + ".tmp";
                DeleteDirectory(temp);
                CopyDirectory(BackupDirectory, temp, true);
                ReplaceDirectory(temp, ActiveDirectory);
                GameLog.Info($"[HotUpdate] Restored the verified catalog backup from {BackupDirectory}.");
                return true;
            }
            catch (Exception e)
            {
                GameLog.Error($"[HotUpdate] Could not restore the verified catalog backup from {BackupDirectory}: {e}");
                return false;
            }
        }

        public UniTask<bool> DeleteRuntimeCatalogAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return UniTask.FromResult(DeleteRuntimeCatalog());
        }

        public UniTask<bool> DeleteBackupAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return UniTask.FromResult(DeleteBackup());
        }

        bool DeleteBackup()
        {
            try
            {
                DeleteDirectory(BackupDirectory);
                DeleteDirectory(BackupDirectory + ".tmp");
                DeleteDirectory(BackupDirectory + PreviousSuffix);
                bool deleted = !Directory.Exists(BackupDirectory);
                if (deleted) GameLog.Info("[HotUpdate] Deleted the previous usable version backup.");
                else GameLog.Error($"[HotUpdate] The backup folder at {BackupDirectory} is still there after deleting it.");
                return deleted;
            }
            catch (Exception e)
            {
                GameLog.Error($"[HotUpdate] Could not delete the backup folder at {BackupDirectory}: {e}");
                return false;
            }
        }

        bool DeleteRuntimeCatalog()
        {
            try
            {
                DeleteDirectory(ActiveDirectory);
                DeleteDirectory(ActiveDirectory + ".tmp");
                DeleteDirectory(ActiveDirectory + PreviousSuffix);
                bool deleted = !Directory.Exists(ActiveDirectory);
                if (deleted) GameLog.Info("[HotUpdate] Deleted the verified active catalog; the next start uses the catalog in the installation package.");
                else GameLog.Error($"[HotUpdate] The verified active catalog at {ActiveDirectory} is still there after deleting it.");
                return deleted;
            }
            catch (Exception e)
            {
                GameLog.Error($"[HotUpdate] Could not delete the verified active catalog at {ActiveDirectory}: {e}");
                return false;
            }
        }

        /// <summary>已验证活动 catalog 的元数据（JsonUtility 序列化；字段名就是 JSON 字段名）。</summary>
        [Serializable]
        public sealed class ActiveCatalogMeta
        {
            public const int CurrentSchema = 1;

            public int schema = CurrentSchema;
            public string catalogSha256;
            public string catalogHash;
            public long sequence;
            public string payloadHash;
            public string keyId;
            public string installBaseline;
            public string timeUtc;
        }

        /// <summary>
        /// 把目录换入目标位置：旧目录先 rename 到 `<target>.prev`，新目录 rename 到 `<target>`，再删中间名。
        /// 崩在“旧目录已移走、新目录还没换入”之间时活动目录暂时缺失，下次构造本类时由 <see cref="RecoverInterruptedReplace"/> 恢复。
        /// 换入失败时尽力把旧目录放回去，保持“失败不破坏旧版本”的语义。
        /// </summary>
        void ReplaceDirectory(string temp, string target)
        {
            string previous = target + PreviousSuffix;
            string parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            DeleteDirectory(previous);
            if (Directory.Exists(target)) Directory.Move(target, previous);
            try
            {
                Directory.Move(temp, target);
            }
            catch
            {
                if (!Directory.Exists(target) && Directory.Exists(previous))
                {
                    try
                    {
                        Directory.Move(previous, target);
                    }
                    catch (Exception restoreError)
                    {
                        GameLog.Warn($"[HotUpdate] Could not move the old catalog back to {target}: {restoreError.Message}");
                    }
                }
                throw;
            }
            DeleteDirectory(previous);
        }

        /// <summary>上次换入在两步之间崩溃时恢复旧目录；活动目录和备份目录都适用。</summary>
        void RecoverInterruptedReplace(string target)
        {
            string previous = target + PreviousSuffix;
            try
            {
                if (!Directory.Exists(previous)) return;
                if (!Directory.Exists(target))
                {
                    string parent = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                    Directory.Move(previous, target);
                    GameLog.Warn($"[HotUpdate] Recovered an interrupted catalog replacement at {target} (the previous version is back).");
                }
                else
                {
                    // 新目录已经换入，只是中间名没来得及删：清掉即可。
                    DeleteDirectory(previous);
                }
            }
            catch (Exception e)
            {
                GameLog.Warn($"[HotUpdate] Could not recover an interrupted catalog replacement at {target}: {e.Message}");
            }
        }

        static void CopyDirectory(string source, string destination, bool skipMarkers)
        {
            Directory.CreateDirectory(destination);
            foreach (string file in Directory.GetFiles(source))
            {
                string name = Path.GetFileName(file);
                if (skipMarkers && name == KindFile) continue;
                File.Copy(file, Path.Combine(destination, name), true);
            }
            foreach (string dir in Directory.GetDirectories(source))
                CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)), skipMarkers);
        }

        static void DeleteDirectory(string path)
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }

        static string Sha256Hex(byte[] bytes)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes);
                var text = new System.Text.StringBuilder(hash.Length * 2);
                foreach (byte b in hash) text.Append(b.ToString("x2"));
                return text.ToString();
            }
        }

        static string Short(string hash) => string.IsNullOrEmpty(hash) ? "-" : hash.Length <= 12 ? hash : hash.Substring(0, 12);
    }
}
