using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 转换表格菜单：把 Excel 表格转成读表代码和数据，没问题才同步进工程、放进 Config 分组。
    /// 菜单 JunoFramework/资源/转换表格，docs/modules/tables-text-and-localization.md。用 TablePipeline 转换，有问题就什么都不写、列出每一处；
    /// 没问题就同步进工程——生成的代码到 Game/Generated/Tables/、数据到 Assets/Data/Tables/（只写有变化的文件、删多出来的，.meta 留着），
    /// 数据标进 Config 分组（没有就按 Remote 模板建），key 按表的全名；文本表的启动阶段文字写到 Assets/Data/Text/BootTexts.json。
    /// 只改了数据时代码文件不变、不重新编译。文本超过最大长度只提醒（打警告），照样转换。
    /// 转换成功后记下源文件的 hash（Library/JunoFramework/TableSources.json），进 Play 时 TableRules 用它提醒"表格改了还没转换"。
    /// 同步是一个事务：先把所有新内容写进 Library 下的临时目录，全部写好才换进工程；
    /// 换文件、刷新资源、改 Addressables 分组、写记录任何一步失败，都把旧文件、.meta 和记录原样还原，抛出的仍是原始异常；
    /// 还原本身也失败时，原始异常放在 InnerException 里，异常文字说明备份留在哪。
    /// </summary>
    public static class TableConverter
    {
        public const string SourcesRecordPath = "Library/JunoFramework/TableSources.json";

        internal const string DefaultStagingFolder = "Library/JunoFramework/TableConverter/staging";
        internal const string DefaultBackupFolder = "Library/JunoFramework/TableConverter/backup";

        /// <summary>测试用：写第 N 个临时输出之前调用（抛异常模拟输出写失败）。</summary>
        internal static Action<string> BeforeStageWriteForTest;
        /// <summary>测试用：EnsureEntries 开头调用（抛异常模拟 Addressables 失败）。</summary>
        internal static Action BeforeEnsureEntriesForTest;
        /// <summary>测试用：Addressables 分组/条目保存后调用（抛异常模拟保存后失败，验证分组/条目能还原）。</summary>
        internal static Action AfterEntriesSavedForTest;
        /// <summary>测试用：AssetDatabase.Refresh 之前调用（抛异常模拟刷新资源失败）。</summary>
        internal static Action BeforeRefreshForTest;
        /// <summary>测试用：还原每个文件之前调用（抛异常模拟还原也失败）。</summary>
        internal static Action<string> BeforeRestoreForTest;

        /// <summary>同步目标；测试换成 Library 下的临时目录，不碰真实生成物。</summary>
        internal sealed class SyncTargets
        {
            public string CodeFolder = AssetConventions.TableCodeFolder;
            public string DataFolder = AssetConventions.TableDataFolder;
            public string BootTextsPath = AssetConventions.BootTextsPath;
            public string ServerTablesFolder = AssetConventions.ServerExportTablesFolder;
            public string SourcesRecordPath = TableConverter.SourcesRecordPath;
            public string StagingFolder = DefaultStagingFolder;
            public string BackupFolder = DefaultBackupFolder;
            public bool ManageAddressables = true;
        }

        internal static void ConvertMenu() => Convert(out _);

        /// <summary>转换并同步进工程。返回是否成功；report 是改了什么（失败时是问题清单）。</summary>
        public static bool Convert(out string report)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                report = "先退出 Play 再转换表格。";
                Debug.LogError("[Tables] " + report);
                return false;
            }
            var result = TablePipeline.RunForProject();
            if (!result.Ok)
            {
                TablePipeline.LogErrors("转换没做（工程里的文件没动）", result);
                report = string.Join("\n", result.Errors);
                return false;
            }
            return SyncResult(result, new SyncTargets(), out report);
        }

        /// <summary>把已经转换好的结果同步进工程（事务）。失败抛异常，工程里的文件、.meta、记录保持原样。</summary>
        internal static bool SyncResult(TablePipeline.Result result, SyncTargets targets, out string report)
        {
            var changes = new List<string>();
            string codeFolder = BuildPaths.Resolve(targets.CodeFolder);
            string dataFolder = BuildPaths.Resolve(targets.DataFolder);
            string bootTextsPath = BuildPaths.Resolve(targets.BootTextsPath);
            string serverTablesFolder = BuildPaths.Resolve(targets.ServerTablesFolder);
            string sourcesRecordPath = BuildPaths.Resolve(targets.SourcesRecordPath);
            var transaction = new ContentFileTransaction(targets.StagingFolder, targets.BackupFolder);
            int code = PlanFolder(transaction, codeFolder, "*.cs", result.Code, changes);
            int data = PlanFolder(transaction, dataFolder, "*.bytes", result.Data, changes);
            data += PlanFile(transaction, bootTextsPath, result.BootTexts, changes);
            int server = 0;
            if (result.HasServerExport)
            {
                server += PlanFolder(transaction, serverTablesFolder + "/Code", "*.cs", result.ServerCode, changes);
                server += PlanFolder(transaction, serverTablesFolder + "/Data", "*.bytes", result.ServerData, changes);
            }

            string entriesMessage;
            EntriesRollback entries = null;
            try
            {
                transaction.Stage();
                transaction.Apply();
                BeforeRefreshForTest?.Invoke();
                AssetDatabase.Refresh();
                entriesMessage = targets.ManageAddressables ? EnsureEntries(result, changes, out entries) : "";
                WriteSourcesRecord(sourcesRecordPath);
                transaction.Commit();
            }
            catch (Exception original)
            {
                string rollbackProblem;
                try
                {
                    rollbackProblem = transaction.Rollback();
                }
                catch (Exception rollbackException)
                {
                    rollbackProblem = $"还原文件：{rollbackException.Message}";
                }
                if (entries != null)
                {
                    string entriesProblem = entries.Restore();
                    if (!string.IsNullOrEmpty(entriesProblem))
                        rollbackProblem = string.IsNullOrEmpty(rollbackProblem) ? entriesProblem : rollbackProblem + "；" + entriesProblem;
                }
                try
                {
                    AssetDatabase.Refresh();
                }
                catch (Exception refreshException)
                {
                    rollbackProblem = string.IsNullOrEmpty(rollbackProblem) ? $"还原后刷新资源：{refreshException.Message}" : rollbackProblem + $"；还原后刷新资源：{refreshException.Message}";
                }
                if (string.IsNullOrEmpty(rollbackProblem)) throw;
                throw new IOException($"转换失败，回滚也没能完全还原（{rollbackProblem}）。原始错误：{original.Message}", original);
            }

            var sb = new StringBuilder();
            sb.Append($"[Tables] 转换完成（Luban {result.Seconds:F1} 秒）：{result.Tables.Count} 张表；");
            sb.Append(code > 0 ? $"代码 {code} 个文件有变化（会重新编译）；" : "代码没变；");
            sb.Append(data > 0 ? $"数据 {data} 个文件有变化；" : "数据没变；");
            if (result.HasServerExport) sb.Append(server > 0 ? $"服务器导出 {server} 个文件有变化（服务器代码需要重新同步）；" : "服务器导出没变；");
            sb.Append($"#asset {result.AssetReferences} 处、#sound {result.SoundReferences} 处都在；");
            sb.Append($"文本 {result.TextRows} 条（{string.Join("、", result.TextLanguages)}）{(result.Warnings.Count > 0 ? $"，{result.Warnings.Count} 条超过最大长度（见警告）" : "")}。{entriesMessage}");
            if (changes.Count > 0) sb.Append("\n- " + string.Join("\n- ", changes));
            report = sb.ToString();
            Debug.Log(report);
            TablePipeline.LogWarnings(result);
            return true;
        }

        /// <summary>单个生成的文件：内容为 null 时删掉（连 .meta），否则有变化才写。返回改了几个文件。</summary>
        internal static int PlanFile(ContentFileTransaction transaction, string path, byte[] wanted, List<string> changes)
        {
            string fullPath = BuildPaths.Resolve(path);
            bool exists = File.Exists(fullPath);
            if (wanted == null)
            {
                if (!exists) return 0;
                transaction.Delete(fullPath);
                changes.Add($"删了 {BuildPaths.Relative(fullPath)}");
                return 1;
            }
            if (exists && File.ReadAllBytes(fullPath).SequenceEqual(wanted)) return 0;
            transaction.Write(fullPath, wanted);
            changes.Add($"{(exists ? "改了" : "新加")} {BuildPaths.Relative(fullPath)}");
            return 1;
        }

        /// <summary>
        /// 目录里 pattern 的文件和 wanted（相对路径 → 内容）一致：先删多出来的（连 .meta）和空目录，再写有变化的。返回改了几个文件。
        /// 路径只差大小写的也算多出来的（Windows、macOS 的文件名不分大小写：模块改了大小写时旧文件夹要先删掉，否则新文件会写进旧名字的文件夹）。
        /// 只做计划，不碰目标：真正换文件由 ContentFileTransaction 在全部临时文件写好后一次做。
        /// </summary>
        internal static int PlanFolder(ContentFileTransaction transaction, string folder, string pattern, IReadOnlyDictionary<string, byte[]> wanted, List<string> changes)
        {
            string fullFolder = BuildPaths.Resolve(folder);
            transaction.AddRoot(fullFolder);
            int count = 0;
            if (Directory.Exists(fullFolder))
            {
                foreach (string file in Directory.GetFiles(fullFolder, pattern, SearchOption.AllDirectories))
                {
                    string relative = file.Substring(fullFolder.Length + 1).Replace('\\', '/');
                    if (wanted.ContainsKey(relative)) continue;
                    transaction.Delete(file);
                    changes.Add($"删了 {BuildPaths.Relative(file)}");
                    count++;
                }
            }
            foreach (var pair in wanted)
            {
                string path = Path.Combine(fullFolder, pair.Key).Replace('\\', '/');
                bool exists = File.Exists(path);
                if (exists && File.ReadAllBytes(path).SequenceEqual(pair.Value)) continue;
                transaction.Write(path, pair.Value);
                changes.Add($"{(exists ? "改了" : "新加")} {BuildPaths.Relative(path)}");
                count++;
            }
            return count;
        }

        // ---- Addressables 分组/条目（失败可还原） ----

        sealed class EntryState
        {
            public string Guid;
            public AddressableAssetGroup Group;
            public string Address;
            public List<string> Labels = new List<string>();
            public bool Existed;
        }

        /// <summary>改分组之前拍的快照；同步失败时按快照把条目挪回原分组、key 和 label 改回去，新建的分组删掉。</summary>
        sealed class EntriesRollback
        {
            readonly AddressableAssetSettings _settings;
            readonly List<EntryState> _entries;
            readonly AddressableAssetGroup _createdGroup;

            public EntriesRollback(AddressableAssetSettings settings, List<EntryState> entries, AddressableAssetGroup createdGroup)
            {
                _settings = settings;
                _entries = entries;
                _createdGroup = createdGroup;
            }

            public bool HasChanges => _entries.Count > 0 || _createdGroup != null;

            /// <summary>还原；返回 null 表示还原成功，否则是没还原成功的原因。</summary>
            public string Restore()
            {
                if (_settings == null || !HasChanges) return null;
                try
                {
                    foreach (var state in _entries)
                    {
                        if (!state.Existed)
                        {
                            _settings.RemoveAssetEntry(state.Guid, false);
                            continue;
                        }
                        if (state.Group == null) continue;
                        var entry = _settings.CreateOrMoveEntry(state.Guid, state.Group, false, false);
                        if (entry == null) continue;
                        if (entry.address != state.Address) entry.SetAddress(state.Address, false);
                        foreach (string label in entry.labels.ToList())
                        {
                            if (!state.Labels.Contains(label)) entry.SetLabel(label, false, false, false);
                        }
                        foreach (string label in state.Labels)
                        {
                            if (!entry.labels.Contains(label)) entry.SetLabel(label, true, false, false);
                        }
                    }
                    if (_createdGroup != null && _createdGroup.entries.Count == 0) _settings.RemoveGroup(_createdGroup);
                    _settings.SetDirty(AddressableAssetSettings.ModificationEvent.BatchModification, null, true, true);
                    AssetDatabase.SaveAssets();
                    return null;
                }
                catch (Exception e)
                {
                    return $"还原 Addressables 分组/条目：{e.Message}";
                }
            }
        }

        /// <summary>每个数据文件都在 Config 分组、key 对、没有 label；Config 分组没有就建。失败时先自己还原再往外抛。</summary>
        static string EnsureEntries(TablePipeline.Result result, List<string> changes, out EntriesRollback rollback)
        {
            rollback = null;
            BeforeEnsureEntriesForTest?.Invoke();

            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null) return "（找不到 Addressables 设置，没有标进分组）";
            AddressableAssetGroup createdGroup = null;
            var states = new List<EntryState>();
            try
            {
                var group = settings.FindGroup(AssetConventions.ConfigGroup);
                if (group == null)
                {
                    var template = settings.GroupTemplateObjects.OfType<AddressableAssetGroupTemplate>().FirstOrDefault(t => t.Name == AssetConventions.RemoteTemplate);
                    if (template == null) return $"（找不到 {AssetConventions.RemoteTemplate} 组模板，没有建 {AssetConventions.ConfigGroup} 分组）";
                    group = settings.CreateGroup(AssetConventions.ConfigGroup, false, false, true, template.SchemaObjects);
                    createdGroup = group;
                    // 建组之后马上有回滚对象：模板套用失败时也能把新建的空分组删掉。
                    rollback = new EntriesRollback(settings, states, createdGroup);
                    template.ApplyToAddressableAssetGroup(group);
                    changes.Add($"新建分组 {AssetConventions.ConfigGroup}（{AssetConventions.RemoteTemplate} 模板）");
                }
                if (rollback == null) rollback = new EntriesRollback(settings, states, createdGroup);
                bool modified = false;
                foreach (var info in result.Tables)
                {
                    string path = $"{AssetConventions.TableDataFolder}/{info.File}.bytes";
                    string guid = AssetDatabase.AssetPathToGUID(path);
                    if (string.IsNullOrEmpty(guid)) continue;
                    var entry = settings.FindAssetEntry(guid);
                    bool needsMove = entry == null || entry.parentGroup != group;
                    bool changesEntry = needsMove || entry != null && (entry.address != info.Key || entry.labels.Count > 0);
                    if (changesEntry && !states.Any(s => s.Guid == guid))
                    {
                        // 第一次要改这个条目时拍快照；同一个条目后面再改不重复拍。
                        states.Add(new EntryState
                        {
                            Guid = guid,
                            Existed = entry != null,
                            Group = entry != null ? entry.parentGroup : null,
                            Address = entry != null ? entry.address : null,
                            Labels = entry != null ? entry.labels.ToList() : new List<string>(),
                        });
                    }
                    if (needsMove)
                    {
                        entry = settings.CreateOrMoveEntry(guid, group, false, false);
                        changes.Add($"{path} 标进 {group.Name} 分组");
                        modified = true;
                    }
                    if (entry.address != info.Key)
                    {
                        entry.SetAddress(info.Key, false);
                        changes.Add($"{path} 的 key = {info.Key}");
                        modified = true;
                    }
                    foreach (string label in entry.labels.ToList())
                    {
                        entry.SetLabel(label, false, false, false);
                        modified = true;
                    }
                }
                if (modified)
                {
                    settings.SetDirty(AddressableAssetSettings.ModificationEvent.BatchModification, null, true, true);
                    AssetDatabase.SaveAssets();
                }
                AfterEntriesSavedForTest?.Invoke();
                return "";
            }
            catch (Exception)
            {
                rollback?.Restore();
                throw;
            }
        }

        // ---- 源文件的 hash（进 Play 时的提醒用） ----

        /// <summary>Tables/ 下所有文件（Excel 的锁文件 ~$ 除外）和 Luban 本体：路径 → MD5。</summary>
        public static SortedDictionary<string, string> SourceHashes()
        {
            var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
            using var md5 = MD5.Create();
            var files = new List<string>();
            string tablesFolder = BuildPaths.Resolve(AssetConventions.TablesFolder);
            string lubanDll = BuildPaths.Resolve(AssetConventions.LubanDll);
            if (Directory.Exists(tablesFolder)) files.AddRange(Directory.GetFiles(tablesFolder, "*", SearchOption.AllDirectories));
            if (File.Exists(lubanDll)) files.Add(lubanDll);
            foreach (string file in files)
            {
                string path = BuildPaths.Relative(file);
                if (Path.GetFileName(path).StartsWith("~$")) continue;
                try
                {
                    using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    result[path] = BitConverter.ToString(md5.ComputeHash(stream)).Replace("-", "");
                }
                catch (IOException)
                {
                    result[path] = "unreadable";
                }
            }
            return result;
        }

        [Serializable]
        class SourcesRecord
        {
            public List<string> files = new List<string>();
        }

        public static void WriteSourcesRecord() => WriteSourcesRecord(SourcesRecordPath);

        /// <summary>记录最后写、原子写：临时文件写好后替换正式记录；失败时删临时文件、旧记录原样保留。</summary>
        internal static void WriteSourcesRecord(string path)
        {
            var record = new SourcesRecord();
            foreach (var pair in SourceHashes()) record.files.Add($"{pair.Key}={pair.Value}");
            WriteAtomicText(path, JsonUtility.ToJson(record, true));
        }

        internal static void WriteAtomicText(string path, string text)
        {
            path = BuildPaths.Resolve(path);
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            string temp = path + ".tmp";
            try
            {
                File.WriteAllText(temp, text);
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            catch
            {
                try
                {
                    if (File.Exists(temp)) File.Delete(temp);
                }
                catch (Exception)
                {
                    // 删临时文件失败不盖掉原始异常。
                }
                throw;
            }
        }

        /// <summary>上次转换（或检查通过）时记下的源文件 hash；没有记录时返回 null。</summary>
        public static List<string> ReadSourcesRecord()
        {
            string fullPath = BuildPaths.Resolve(SourcesRecordPath);
            if (!File.Exists(fullPath)) return null;
            try
            {
                return JsonUtility.FromJson<SourcesRecord>(File.ReadAllText(fullPath))?.files;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// 同步生成物的文件事务：只登记要写/删的文件，Stage 先把所有新内容写进临时目录，
    /// Apply 再逐个换进目标（旧文件挪到备份目录，删除的文件和 .meta 也进备份），Rollback 按相反顺序还原。
    /// 全部成功由调用方 Commit 删掉备份；还原失败时备份保留，异常文字里给出路径。
    /// 只负责文件；Addressables 和记录由调用方在同一事务里处理。
    /// </summary>
    internal sealed class ContentFileTransaction
    {
        sealed class Change
        {
            public string Path;
            public byte[] Bytes;
            public string StagedPath;
            public string BackupPath;
            public bool IsDelete;
            public bool TargetExisted;
            public bool MetaExisted;
            public bool Applied;
        }

        sealed class RemovedDirectory
        {
            public string Path;
            public string MetaBackupPath;
            public bool MetaExisted;
        }

        sealed class CreatedDirectory
        {
            public string Path;
            public bool MetaExisted;
        }

        readonly string _stagingRoot;
        readonly string _backupRoot;
        readonly string _runFolder = Guid.NewGuid().ToString("N");
        readonly List<Change> _changes = new List<Change>();
        readonly List<string> _roots = new List<string>();
        readonly List<RemovedDirectory> _removedDirectories = new List<RemovedDirectory>();
        readonly List<CreatedDirectory> _createdDirectories = new List<CreatedDirectory>();
        int _stageIndex;
        int _backupIndex;

        public ContentFileTransaction(string stagingRoot, string backupRoot)
        {
            _stagingRoot = BuildPaths.Resolve(stagingRoot);
            _backupRoot = BuildPaths.Resolve(backupRoot);
        }

        string StagingFolder => Path.Combine(_stagingRoot, _runFolder);
        string BackupFolder => Path.Combine(_backupRoot, _runFolder);

        public void AddRoot(string folder)
        {
            if (!string.IsNullOrEmpty(folder)) _roots.Add(folder);
        }

        public void Write(string path, byte[] bytes)
        {
            _changes.Add(new Change { Path = path, Bytes = bytes });
        }

        public void Delete(string path)
        {
            _changes.Add(new Change { Path = path, IsDelete = true });
        }

        /// <summary>先把所有新内容写到临时目录；这一步失败时目标一个都没动。</summary>
        public void Stage()
        {
            try
            {
                Directory.CreateDirectory(StagingFolder);
                foreach (var change in _changes)
                {
                    if (change.IsDelete) continue;
                    TableConverter.BeforeStageWriteForTest?.Invoke(BuildPaths.Relative(change.Path));
                    change.StagedPath = Path.Combine(StagingFolder, (_stageIndex++).ToString("D4") + ".bin");
                    File.WriteAllBytes(change.StagedPath, change.Bytes);
                }
            }
            catch
            {
                TryDeleteTree(StagingFolder, "临时目录");
                throw;
            }
        }

        /// <summary>换进目标：先删多出来的和空目录，再写新文件。旧内容都进备份目录。</summary>
        public void Apply()
        {
            foreach (string root in _roots) EnsureDirectory(root);

            foreach (var change in _changes)
            {
                if (!change.IsDelete) continue;
                if (!File.Exists(change.Path)) continue;
                change.TargetExisted = true;
                change.MetaExisted = File.Exists(change.Path + ".meta");
                change.Applied = true;
                change.BackupPath = NextBackupPath(change.Path);
                File.Move(change.Path, change.BackupPath);
                if (change.MetaExisted) File.Move(change.Path + ".meta", change.BackupPath + ".meta");
            }

            RemoveEmptyDirectories();

            foreach (var change in _changes)
            {
                if (change.IsDelete) continue;
                string directory = Path.GetDirectoryName(change.Path);
                EnsureDirectory(directory);
                change.TargetExisted = File.Exists(change.Path);
                change.MetaExisted = File.Exists(change.Path + ".meta");
                change.Applied = true;
                if (change.TargetExisted)
                {
                    change.BackupPath = NextBackupPath(change.Path);
                    Directory.CreateDirectory(Path.GetDirectoryName(change.BackupPath));
                    File.Replace(change.StagedPath, change.Path, change.BackupPath);
                }
                else
                {
                    File.Move(change.StagedPath, change.Path);
                }
            }
        }

        /// <summary>全部成功：删掉临时目录和备份目录（删不掉只警告，不影响转换结果）。</summary>
        public void Commit()
        {
            TryDeleteTree(StagingFolder, "临时目录");
            TryDeleteTree(BackupFolder, "备份目录");
        }

        /// <summary>失败还原：按相反顺序把旧文件、旧 .meta、删掉的空目录放回去。返回 null 表示全部还原成功。</summary>
        public string Rollback()
        {
            var problems = new List<string>();
            for (int i = _changes.Count - 1; i >= 0; i--)
            {
                var change = _changes[i];
                if (!change.Applied) continue;
                try
                {
                    TableConverter.BeforeRestoreForTest?.Invoke(BuildPaths.Relative(change.Path));
                    if (change.IsDelete)
                    {
                        if (change.BackupPath != null && File.Exists(change.BackupPath))
                        {
                            EnsureDirectory(Path.GetDirectoryName(change.Path));
                            File.Move(change.BackupPath, change.Path);
                        }
                        string metaBackup = change.BackupPath != null ? change.BackupPath + ".meta" : null;
                        if (change.MetaExisted && metaBackup != null && File.Exists(metaBackup))
                        {
                            EnsureDirectory(Path.GetDirectoryName(change.Path));
                            File.Move(metaBackup, change.Path + ".meta");
                        }
                    }
                    else if (change.BackupPath != null && File.Exists(change.BackupPath))
                    {
                        // File.Replace 已经把旧内容存进备份：先删掉新文件，再把备份挪回原名。
                        if (File.Exists(change.Path)) File.Delete(change.Path);
                        EnsureDirectory(Path.GetDirectoryName(change.Path));
                        File.Move(change.BackupPath, change.Path);
                    }
                    else if (!change.TargetExisted && File.Exists(change.Path))
                    {
                        // 新加的文件没有旧内容：删掉它；刷新资源时可能生成了 .meta，也一起删。
                        File.Delete(change.Path);
                        if (!change.MetaExisted && File.Exists(change.Path + ".meta")) File.Delete(change.Path + ".meta");
                    }
                }
                catch (Exception e)
                {
                    problems.Add($"{BuildPaths.Relative(change.Path)}：{e.Message}");
                }
            }

            foreach (var removed in _removedDirectories.OrderBy(d => d.Path.Length))
            {
                try
                {
                    if (!Directory.Exists(removed.Path)) Directory.CreateDirectory(removed.Path);
                    if (removed.MetaExisted && removed.MetaBackupPath != null && File.Exists(removed.MetaBackupPath))
                        File.Move(removed.MetaBackupPath, removed.Path + ".meta");
                }
                catch (Exception e)
                {
                    problems.Add($"{BuildPaths.Relative(removed.Path)}：{e.Message}");
                }
            }

            foreach (var created in _createdDirectories.OrderByDescending(d => d.Path.Length))
            {
                try
                {
                    if (_removedDirectories.Any(d => d.Path == created.Path)) continue;
                    if (!Directory.Exists(created.Path)) continue;
                    if (Directory.EnumerateFileSystemEntries(created.Path).Any()) continue;
                    Directory.Delete(created.Path);
                    if (!created.MetaExisted && File.Exists(created.Path + ".meta")) File.Delete(created.Path + ".meta");
                }
                catch (Exception e)
                {
                    problems.Add($"{BuildPaths.Relative(created.Path)}：{e.Message}");
                }
            }

            if (problems.Count == 0)
            {
                TryDeleteTree(StagingFolder, "临时目录");
                TryDeleteTree(BackupFolder, "备份目录");
                return null;
            }
            return string.Join("；", problems) + $"（旧文件备份留在 {BuildPaths.Relative(BackupFolder)}，不要删）";
        }

        void RemoveEmptyDirectories()
        {
            foreach (string root in _roots)
            {
                if (!Directory.Exists(root)) continue;
                foreach (string dir in Directory.GetDirectories(root, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length).ToList())
                {
                    if (Directory.EnumerateFileSystemEntries(dir).Any()) continue;
                    var removed = new RemovedDirectory { Path = dir, MetaExisted = File.Exists(dir + ".meta") };
                    if (removed.MetaExisted)
                    {
                        removed.MetaBackupPath = NextBackupPath(dir + ".meta");
                        File.Move(dir + ".meta", removed.MetaBackupPath);
                    }
                    // 先登记再删：Directory.Delete 抛异常时，回滚也要知道这个目录的 .meta 在备份里。
                    _removedDirectories.Add(removed);
                    Directory.Delete(dir);
                }
            }
        }

        void EnsureDirectory(string directory)
        {
            if (string.IsNullOrEmpty(directory) || Directory.Exists(directory)) return;
            var missing = new Stack<string>();
            for (string current = directory; !string.IsNullOrEmpty(current) && !Directory.Exists(current); current = Path.GetDirectoryName(current))
                missing.Push(current);
            while (missing.Count > 0)
            {
                string current = missing.Pop();
                bool metaExisted = File.Exists(current + ".meta");
                Directory.CreateDirectory(current);
                _createdDirectories.Add(new CreatedDirectory { Path = current, MetaExisted = metaExisted });
            }
        }

        string NextBackupPath(string path)
        {
            Directory.CreateDirectory(BackupFolder);
            return Path.Combine(BackupFolder, (_backupIndex++).ToString("D4") + "_" + Path.GetFileName(path));
        }

        static void TryDeleteTree(string folder, string what)
        {
            if (!Directory.Exists(folder)) return;
            try
            {
                Directory.Delete(folder, true);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[转换] 没删掉{what} {BuildPaths.Relative(folder)}：{e.Message}");
            }
        }
    }
}
