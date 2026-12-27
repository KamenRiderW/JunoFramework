using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 图集整理越界改写守卫：整理前后对比 git 状态，找出整理计划外的文件改写并留清单与恢复依据。
    /// 整理当下不改计划外文件，之后由显式恢复入口按冲突状态分类恢复（未再被改动的恢复回整理前基线，被其它任务再改过的留三方材料和两段差异）。
    /// 计划内改动白名单只列实际会写的文件（图集/大图/碎图的 .meta、图集清单与改名的路径、Addressables 新旧分组文件和设置）。
    /// 没有 git 或 git 失败时只打警告、整理照常运行；守卫自身失败不抛给调用方。材料在 TestOutput/atlas-organize-guard/（不进 git）。
    /// </summary>
    internal static class UiAtlasOrganizeGuard
    {
        internal const string Tag = "[UiAtlasOrganizer]";
        internal const string EvidenceRoot = "TestOutput/atlas-organize-guard";
        internal const string RunsFolder = "runs";
        internal const string ArchiveFolder = "archive";
        internal const string ConflictsFolder = "conflicts";
        internal const string ManifestFileName = "manifest.json";
        internal const string ResultFileName = "result.txt";
        internal const int ManifestVersion = 1;
        internal const int MaxBaselineFiles = 100;
        internal const int MaxDiffChars = 2 * 1024 * 1024;

        static readonly string[] ScopePrefixes = { "Assets/", "ProjectSettings/", "Packages/" };
        static readonly TimeSpan BaselineBudget = TimeSpan.FromSeconds(30);

        // ---- 公开给测试/调用方的数据形状 ----

        internal sealed class PorcelainEntry
        {
            public string Status;
            public string Path;
            public string OriginalPath;
        }

        internal sealed class BeforeFile
        {
            public string BackupPath;
            public string Sha256;
        }

        internal sealed class GuardSession
        {
            public string Root;
            public IUiAtlasGuardIo Io;
            public string UtcStamp;
            public bool Active;
            public string BeforeHead;
            public string TempDir;
            public HashSet<string> Whitelist = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, PorcelainEntry> BeforeMap = new Dictionary<string, PorcelainEntry>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, BeforeFile> BeforeFiles = new Dictionary<string, BeforeFile>(StringComparer.OrdinalIgnoreCase);
        }

        internal sealed class GuardResult
        {
            public bool Detected;
            public bool ManifestWritten;
            public string ReportSuffix = "";
            public string RunDirRelative;
            public string ManifestRelative;
            public List<ManifestEntry> Entries = new List<ManifestEntry>();
        }

        internal sealed class Manifest
        {
            public int version;
            public string runId;
            public string utc;
            public string beforeHead;
            public string status = "pending";
            public List<ManifestEntry> entries = new List<ManifestEntry>();
        }

        internal sealed class ManifestEntry
        {
            public string path;
            public string kind; // modified | deleted | created
            public string baselineSource; // before-head | worktree-backup | none
            public string baselineFile;
            public string baselineSha256;
            public bool baselineAbsent;
            public string afterFile;
            public string afterSha256;
            public bool afterAbsent;
            public string status = "pending";
            public string message = "";
        }

        internal sealed class RestoreSummary
        {
            public int Restored;
            public int AlreadyRestored;
            public int Conflict;
            public int NewListed;
            public int Error;
            public string SummaryLine = "";
            public readonly List<string> Lines = new List<string>();
        }

        internal sealed class FileReadResult
        {
            public byte[] Bytes;
            public bool Exists;
            public string Error;
            public bool Failed => !string.IsNullOrEmpty(Error);
        }

        // ---- IO 抽象（真实现 + 测试假实现） ----

        internal interface IUiAtlasGuardIo
        {
            DateTime UtcNow { get; }
            string RandomHex4();
            string RevParseHead();
            string StatusPorcelainZ();
            byte[] ReadHeadFile(string commit, string path);
            bool FileExists(string fullPath);
            FileReadResult ReadFile(string fullPath);
            void WriteAllBytesAtomic(string fullPath, byte[] bytes);
            bool DeleteFile(string fullPath);
            string CreateTempDirectory();
            void DeleteDirectory(string path);
            string[] GetDirectories(string path);
            bool IsReparsePoint(string fullPath);
            string RunDiffNoIndex(string fullPathA, string fullPathB);
            void Log(string message);
            void LogWarning(string message);
            void LogError(string message);
        }

        // ---- 路径与工具函数 ----

        internal static string NormalizeRel(string path) => (path ?? "").Replace('\\', '/');

        internal static string FullPath(string root, string rel)
        {
            return Path.GetFullPath(Path.Combine(root, (rel ?? "").Replace('/', Path.DirectorySeparatorChar)));
        }

        internal static string RelativeToRoot(string root, string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath)) return "";
            string rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string full = Path.GetFullPath(fullPath);
            if (full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return NormalizeRel(full.Substring(rootFull.Length + 1));
            return NormalizeRel(full);
        }

        internal static bool IsInScope(string relPath)
        {
            if (string.IsNullOrEmpty(relPath)) return false;
            foreach (string prefix in ScopePrefixes)
                if (relPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        internal static string Sha256Hex(byte[] bytes)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes ?? Array.Empty<byte>());
                var sb = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }

        static bool IsValidCommit(string head)
        {
            if (string.IsNullOrEmpty(head) || head.Length != 40) return false;
            foreach (char c in head)
                if (!Uri.IsHexDigit(c)) return false;
            return true;
        }

        internal static string ResolveUtcStamp(IUiAtlasGuardIo io, string utcStamp)
        {
            if (!string.IsNullOrEmpty(utcStamp)) return utcStamp;
            return io.UtcNow.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        }

        internal static string RunIdPrefix(string utc)
        {
            return (utc ?? "").Replace("-", "").Replace(":", "").Replace(".", "");
        }

        // ---- git porcelain -z 解析 ----

        internal static List<PorcelainEntry> ParsePorcelainZ(string output)
        {
            var list = new List<PorcelainEntry>();
            if (string.IsNullOrEmpty(output)) return list;
            int i = 0, n = output.Length;
            while (i < n)
            {
                if (output[i] == '\0') { i++; continue; }
                if (i + 3 > n) break;
                char x = output[i], y = output[i + 1], sep = output[i + 2];
                if (sep != ' ')
                {
                    int skip = output.IndexOf('\0', i);
                    if (skip < 0) break;
                    i = skip + 1;
                    continue;
                }
                int start = i + 3;
                int nul = output.IndexOf('\0', start);
                string path = nul < 0 ? output.Substring(start) : output.Substring(start, nul - start);
                i = nul < 0 ? n : nul + 1;
                string original = null;
                if (x == 'R' || x == 'C' || y == 'R' || y == 'C')
                {
                    int nul2 = output.IndexOf('\0', i);
                    original = nul2 < 0 ? output.Substring(i) : output.Substring(i, nul2 - i);
                    i = nul2 < 0 ? n : nul2 + 1;
                }
                list.Add(new PorcelainEntry { Status = new string(new[] { x, y }), Path = path, OriginalPath = original });
            }
            return list;
        }

        internal static Dictionary<string, PorcelainEntry> BuildStatusMap(List<PorcelainEntry> entries)
        {
            var map = new Dictionary<string, PorcelainEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
            {
                if (entry == null || string.IsNullOrEmpty(entry.Path)) continue;
                map[NormalizeRel(entry.Path)] = entry;
                if (!string.IsNullOrEmpty(entry.OriginalPath))
                {
                    // -z 里改名/复制只给一条 R/C 记录（目标在前、原路径在后）；原路径按删除处理，检测时双方都算改动。
                    string old = NormalizeRel(entry.OriginalPath);
                    if (!map.ContainsKey(old))
                        map[old] = new PorcelainEntry { Status = "D ", Path = old, OriginalPath = null };
                }
            }
            return map;
        }

        static bool IsUntracked(PorcelainEntry entry) => entry != null && entry.Status == "??";

        // ---- 计划白名单 ----

        internal static HashSet<string> BuildWhitelist(UiAtlasOrganizer.Plan plan, UiAtlasOrganizer.IAtlasOps ops)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Add(string path)
            {
                if (!string.IsNullOrEmpty(path)) set.Add(NormalizeRel(path));
            }
            void AddWithMeta(string path)
            {
                if (string.IsNullOrEmpty(path)) return;
                Add(path);
                Add(path + ".meta");
            }

            if (plan?.Atlases != null)
            {
                foreach (var change in plan.Atlases)
                {
                    if (change == null) continue;
                    AddWithMeta(change.Path);
                    if (change.MoveFrom != null) AddWithMeta(change.MoveFrom);

                    if (change.Managed && !change.Delete && change.Sprites != null)
                        foreach (string sprite in change.Sprites)
                            if (!string.IsNullOrEmpty(sprite)) Add(sprite + ".meta");

                    bool touchesAddressables = change.Create || change.FixEntry || change.Delete;
                    if (!touchesAddressables) continue;

                    if (change.Create)
                    {
                        Add(ops.GroupAssetPath(change.Group));
                    }
                    else if (change.FixEntry)
                    {
                        Add(ops.GroupAssetPath(change.Group));
                        string oldGroup = ops.EntryGroup(change.MoveFrom ?? change.Path);
                        if (!string.IsNullOrEmpty(oldGroup) && !string.Equals(oldGroup, change.Group, StringComparison.OrdinalIgnoreCase))
                            Add(ops.GroupAssetPath(oldGroup));
                    }
                    else if (change.Delete)
                    {
                        Add(ops.GroupAssetPath(change.Group));
                        string oldGroup = ops.EntryGroup(change.Path);
                        if (!string.IsNullOrEmpty(oldGroup) && !string.Equals(oldGroup, change.Group, StringComparison.OrdinalIgnoreCase))
                            Add(ops.GroupAssetPath(oldGroup));
                    }
                    Add(ops.SettingsAssetPath());
                }
            }

            string[] atlases = ops.FindAtlases(AssetConventions.UiAtlasFolder);
            if (atlases != null)
                foreach (string path in atlases)
                    if (!string.IsNullOrEmpty(path)) Add(path + ".meta");
            string[] large = ops.FindLargeImages(AssetConventions.UiLargeFolder);
            if (large != null)
                foreach (string path in large)
                    if (!string.IsNullOrEmpty(path)) Add(path + ".meta");
            return set;
        }

        // ---- 整理前 Begin ----

        internal static GuardSession Begin(string root, UiAtlasOrganizer.Plan plan, UiAtlasOrganizer.IAtlasOps ops, IUiAtlasGuardIo io, string utcStamp = null)
        {
            string rootFull = Path.GetFullPath(root);
            var session = new GuardSession { Root = rootFull, Io = io, UtcStamp = utcStamp };
            try
            {
                string head = io.RevParseHead();
                if (!IsValidCommit(head))
                {
                    io.LogWarning($"{Tag} 图集整理越界改写守卫未生效：没有 git 或取不到当前提交，整理照常运行（无越界改写检测/恢复依据）。");
                    return session;
                }
                string statusRaw = io.StatusPorcelainZ();
                if (statusRaw == null)
                {
                    io.LogWarning($"{Tag} 图集整理越界改写守卫未生效：取不到 git 状态（没有 git 或 git 失败），整理照常运行。");
                    return session;
                }

                session.BeforeHead = head;
                session.BeforeMap = BuildStatusMap(ParsePorcelainZ(statusRaw));
                session.TempDir = io.CreateTempDirectory();
                if (string.IsNullOrEmpty(session.TempDir)) throw new IOException("临时目录不可用");

                int index = 0;
                foreach (var pair in session.BeforeMap)
                {
                    string rel = pair.Key;
                    if (!IsInScope(rel)) continue;
                    string full = FullPath(rootFull, rel);
                    var read = io.ReadFile(full);
                    if (read.Failed) throw new IOException($"读取整理前文件 {rel} 失败：{read.Error}");
                    if (!read.Exists) continue; // 整理前就不存在（被删）
                    byte[] bytes = read.Bytes;
                    string sha = Sha256Hex(bytes);
                    string backup = FullPath(session.TempDir, "dirty/" + (++index).ToString("0000", CultureInfo.InvariantCulture) + ".bin");
                    io.WriteAllBytesAtomic(backup, bytes);
                    session.BeforeFiles[rel] = new BeforeFile { BackupPath = backup, Sha256 = sha };
                }

                session.Whitelist = BuildWhitelist(plan, ops);
                session.Active = true;
                return session;
            }
            catch (Exception e)
            {
                io.LogWarning($"{Tag} 图集整理越界改写守卫未生效（整理照常运行）：{e.Message}");
                Cleanup(session);
                session.Active = false;
                return session;
            }
        }

        internal static void Cleanup(GuardSession session)
        {
            if (session == null || string.IsNullOrEmpty(session.TempDir)) return;
            try { session.Io.DeleteDirectory(session.TempDir); }
            catch { /* 清理临时目录失败不影响整理 */ }
            session.TempDir = null;
        }

        // ---- 整理后 End ----

        sealed class PlannedEntry
        {
            public string RelPath;
            public string Kind;
            public string BaselineSource;
            public byte[] BaselineBytes;
            public string BaselineSha;
            public bool BaselineAbsent;
            public byte[] AfterBytes;
            public string AfterSha;
            public bool AfterAbsent;
            public string Message = "";
            public bool AfterFromUntracked;
        }

        sealed class BaselineFetcher
        {
            readonly IUiAtlasGuardIo _io;
            readonly string _head;
            readonly DateTime _started;
            int _count;

            public BaselineFetcher(IUiAtlasGuardIo io, string head)
            {
                _io = io;
                _head = head;
                _started = io.UtcNow;
            }

            public byte[] Fetch(string relPath, out string message)
            {
                message = "";
                if (_count >= MaxBaselineFiles || _io.UtcNow - _started > BaselineBudget)
                {
                    message = "取不到整理前基线（超过抓取预算）";
                    return null;
                }
                _count++;
                byte[] bytes;
                try { bytes = _io.ReadHeadFile(_head, relPath); }
                catch (Exception e)
                {
                    message = "取不到整理前基线：" + e.Message;
                    return null;
                }
                if (bytes == null)
                {
                    message = $"取不到整理前基线（git cat-file --filters {_head}:{relPath} 失败）";
                    return null;
                }
                return bytes;
            }
        }

        internal static GuardResult End(GuardSession session)
        {
            var result = new GuardResult();
            if (session == null || !session.Active) return result;
            try
            {
                string statusRaw = session.Io.StatusPorcelainZ();
                if (statusRaw == null)
                {
                    session.Io.LogWarning($"{Tag} 图集整理越界改写守卫检查失败：取不到整理后的 git 状态，没有写冲突清单；整理结果照常。");
                    return result;
                }

                var afterMap = BuildStatusMap(ParsePorcelainZ(statusRaw));
                var candidates = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string path in session.BeforeMap.Keys)
                    if (IsInScope(path)) candidates.Add(path);
                foreach (string path in afterMap.Keys)
                    if (IsInScope(path)) candidates.Add(path);

                var planned = new List<PlannedEntry>();
                var fetcher = new BaselineFetcher(session.Io, session.BeforeHead);

                foreach (string candidate in candidates.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    string rel = NormalizeRel(candidate);
                    if (session.Whitelist.Contains(rel)) continue;

                    bool inBefore = session.BeforeMap.TryGetValue(rel, out _);
                    bool inAfter = afterMap.TryGetValue(rel, out var afterEntry);
                    BeforeFile backup = null;
                    if (inBefore) session.BeforeFiles.TryGetValue(rel, out backup);

                    string full = FullPath(session.Root, rel);
                    var currentRead = session.Io.ReadFile(full);
                    if (currentRead.Failed) throw new IOException($"读取整理后文件 {rel} 失败：{currentRead.Error}");
                    byte[] current = currentRead.Exists ? currentRead.Bytes : null;

                    if (inBefore && !inAfter)
                    {
                        // 不再出现在整理后状态里：被还原成干净、或被改回、或被删。
                        if (current != null)
                        {
                            if (backup != null)
                            {
                                if (string.Equals(Sha256Hex(current), backup.Sha256, StringComparison.OrdinalIgnoreCase)) continue;
                                AddModified(planned, rel, "worktree-backup", ReadBackup(session.Io, backup, out string msg), backup.Sha256, false, current, msg);
                            }
                            else
                            {
                                AddModified(planned, rel, "none", null, null, true, current, "");
                            }
                        }
                        else if (backup != null)
                        {
                            AddDeleted(planned, rel, "worktree-backup", ReadBackup(session.Io, backup, out string msg), backup.Sha256, msg);
                        }
                        continue;
                    }

                    if (!inAfter) continue; // 只在整理前状态里且已判断完

                    if (!inBefore)
                    {
                        if (IsUntracked(afterEntry))
                        {
                            if (current != null) AddCreated(planned, rel);
                            continue;
                        }
                        if (current == null)
                        {
                            byte[] baseBytes = fetcher.Fetch(rel, out string msg);
                            AddDeleted(planned, rel, baseBytes != null ? "before-head" : "none", baseBytes, baseBytes != null ? Sha256Hex(baseBytes) : null, msg);
                        }
                        else
                        {
                            byte[] baseBytes = fetcher.Fetch(rel, out string msg);
                            if (baseBytes != null && string.Equals(Sha256Hex(baseBytes), Sha256Hex(current), StringComparison.OrdinalIgnoreCase)) continue;
                            AddModified(planned, rel, baseBytes != null ? "before-head" : "none", baseBytes, baseBytes != null ? Sha256Hex(baseBytes) : null, false, current, msg);
                        }
                        continue;
                    }

                    // 整理前后都在状态里
                    if (backup == null)
                    {
                        if (current == null) continue;
                        if (IsUntracked(afterEntry)) AddCreated(planned, rel);
                        else AddModified(planned, rel, "none", null, null, true, current, "");
                        continue;
                    }

                    if (current == null)
                    {
                        AddDeleted(planned, rel, "worktree-backup", ReadBackup(session.Io, backup, out string msg), backup.Sha256, msg);
                    }
                    else
                    {
                        if (string.Equals(Sha256Hex(current), backup.Sha256, StringComparison.OrdinalIgnoreCase)) continue;
                        AddModified(planned, rel, "worktree-backup", ReadBackup(session.Io, backup, out string msg), backup.Sha256, false, current, msg);
                    }
                }

                if (planned.Count == 0) return result;

                planned = planned.OrderBy(p => p.RelPath, StringComparer.Ordinal).ToList();
                string utc = ResolveUtcStamp(session.Io, session.UtcStamp);
                string runId = RunIdPrefix(utc) + "-" + session.Io.RandomHex4();
                string runsRoot = FullPath(session.Root, EvidenceRoot + "/" + RunsFolder);
                string runDir = Path.Combine(runsRoot, runId);
                string relRunDir = RelativeToRoot(session.Root, runDir);

                var manifest = new Manifest
                {
                    version = ManifestVersion,
                    runId = runId,
                    utc = utc,
                    beforeHead = session.BeforeHead,
                    status = "pending",
                    entries = new List<ManifestEntry>(),
                };

                var filesToWrite = new List<(string rel, byte[] bytes)>();
                for (int i = 0; i < planned.Count; i++)
                {
                    var pe = planned[i];
                    var me = new ManifestEntry
                    {
                        path = pe.RelPath,
                        kind = pe.Kind,
                        baselineSource = pe.BaselineSource,
                        baselineFile = null,
                        baselineSha256 = null,
                        baselineAbsent = pe.BaselineAbsent,
                        afterFile = null,
                        afterSha256 = null,
                        afterAbsent = pe.AfterAbsent,
                        status = pe.Kind == "created" ? "new-listed" : "pending",
                        message = pe.Message ?? "",
                    };
                    if (pe.Kind != "created")
                    {
                        if (!pe.BaselineAbsent && pe.BaselineBytes != null)
                        {
                            string bf = "before/" + (i + 1).ToString("0000", CultureInfo.InvariantCulture) + ".bin";
                            me.baselineFile = bf;
                            me.baselineSha256 = Sha256Hex(pe.BaselineBytes);
                            filesToWrite.Add((bf, pe.BaselineBytes));
                        }
                        else if (!pe.BaselineAbsent)
                        {
                            me.baselineSource = "none";
                            me.baselineFile = null;
                            me.baselineSha256 = null;
                            if (string.IsNullOrEmpty(me.message)) me.message = "取不到整理前基线";
                        }
                        if (!pe.AfterAbsent && pe.AfterBytes != null)
                        {
                            string af = "after/" + (i + 1).ToString("0000", CultureInfo.InvariantCulture) + ".bin";
                            me.afterFile = af;
                            me.afterSha256 = Sha256Hex(pe.AfterBytes);
                            filesToWrite.Add((af, pe.AfterBytes));
                        }
                    }
                    manifest.entries.Add(me);
                }

                string writeFailure = null;
                try
                {
                    foreach (var file in filesToWrite)
                        session.Io.WriteAllBytesAtomic(FullPath(runDir, file.rel), file.bytes);
                    string reportText = BuildReportText(manifest);
                    session.Io.WriteAllBytesAtomic(FullPath(runDir, "report.txt"), Encoding.UTF8.GetBytes(reportText));
                    WriteManifestAtomic(session.Io, runDir, manifest);
                    result.ManifestWritten = true;
                }
                catch (Exception writeError)
                {
                    writeFailure = writeError.Message;
                    try { session.Io.DeleteDirectory(runDir); } catch { /* 清理半写目录 */ }
                }

                result.Detected = true;
                result.Entries = manifest.entries;
                result.ReportSuffix = BuildOrganizeError(manifest, result.ManifestWritten, writeFailure, relRunDir, session.Io, out string logError);
                session.Io.LogError(logError);
                result.RunDirRelative = result.ManifestWritten ? relRunDir : null;
                result.ManifestRelative = result.ManifestWritten ? relRunDir + "/" + ManifestFileName : null;
                return result;
            }
            catch (Exception e)
            {
                session.Io.LogWarning($"{Tag} 图集整理越界改写守卫检查失败（不阻断整理）：{e.Message}");
                return result;
            }
            finally
            {
                Cleanup(session);
            }
        }

        static byte[] ReadBackup(IUiAtlasGuardIo io, BeforeFile backup, out string message)
        {
            message = "";
            FileReadResult read;
            try { read = io.ReadFile(backup.BackupPath); }
            catch (Exception e) { read = new FileReadResult { Exists = true, Error = e.Message }; }
            if (read.Failed || !read.Exists)
            {
                message = read.Failed ? "整理前备份的临时文件读不出来：" + read.Error : "整理前备份的临时文件不存在";
                return null;
            }
            byte[] bytes = read.Bytes;
            if (!string.Equals(Sha256Hex(bytes), backup.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                message = "整理前备份的临时文件哈希不符";
                return null;
            }
            return bytes;
        }

        static void AddModified(List<PlannedEntry> planned, string rel, string baselineSource, byte[] baselineBytes, string baselineSha, bool baselineAbsent, byte[] afterBytes, string message)
        {
            planned.Add(new PlannedEntry
            {
                RelPath = rel,
                Kind = "modified",
                BaselineSource = baselineSource,
                BaselineBytes = baselineBytes,
                BaselineSha = baselineSha,
                BaselineAbsent = baselineAbsent,
                AfterBytes = afterBytes,
                AfterSha = afterBytes != null ? Sha256Hex(afterBytes) : null,
                AfterAbsent = false,
                Message = message ?? "",
            });
        }

        static void AddDeleted(List<PlannedEntry> planned, string rel, string baselineSource, byte[] baselineBytes, string baselineSha, string message)
        {
            planned.Add(new PlannedEntry
            {
                RelPath = rel,
                Kind = "deleted",
                BaselineSource = baselineSource,
                BaselineBytes = baselineBytes,
                BaselineSha = baselineSha,
                BaselineAbsent = false,
                AfterBytes = null,
                AfterSha = null,
                AfterAbsent = true,
                Message = message ?? "",
            });
        }

        static void AddCreated(List<PlannedEntry> planned, string rel)
        {
            planned.Add(new PlannedEntry
            {
                RelPath = rel,
                Kind = "created",
                BaselineSource = "none",
                BaselineBytes = null,
                BaselineSha = null,
                BaselineAbsent = false,
                AfterBytes = null,
                AfterSha = null,
                AfterAbsent = false,
                Message = "",
            });
        }

        static string BuildReportText(Manifest manifest)
        {
            var sb = new StringBuilder();
            sb.AppendLine("图集整理越界改写记录");
            sb.AppendLine("runId=" + manifest.runId);
            sb.AppendLine("utc=" + manifest.utc);
            sb.AppendLine("beforeHead=" + manifest.beforeHead);
            sb.AppendLine("status=" + manifest.status);
            sb.AppendLine("整理计划外的改动：");
            foreach (var e in manifest.entries)
            {
                sb.Append("- ").Append(e.kind).Append(' ').Append(e.path);
                if (!string.IsNullOrEmpty(e.message)) sb.Append("（").Append(e.message).Append("）");
                sb.Append("；整理前基线=").Append(e.baselineAbsent ? "absent" : (e.baselineFile ?? "none"));
                sb.Append("；整理后快照=").Append(e.afterAbsent ? "absent" : (e.afterFile ?? "none"));
                sb.AppendLine();
            }
            sb.AppendLine($"等所有任务结束或暂停后，运行菜单「JunoFramework/资源/恢复图集整理越界改动」（工具 res.restore-atlas-overshoot）分类恢复。");
            return sb.ToString();
        }

        static string BuildOrganizeError(Manifest manifest, bool manifestWritten, string writeFailure, string relRunDir, IUiAtlasGuardIo io, out string logError)
        {
            var suffix = new StringBuilder();
            suffix.Append($"\n- 守卫：发现 {manifest.entries.Count} 个整理计划外改动（");
            suffix.Append(string.Join("、", manifest.entries.Select(e => e.path + "（" + e.kind + "）")));
            if (manifestWritten)
            {
                suffix.Append($"）；冲突清单：{relRunDir}/{ManifestFileName}；");
                suffix.Append("等所有任务结束或暂停后，运行菜单「恢复图集整理越界改动」（res.restore-atlas-overshoot）分类恢复。");
            }
            else
            {
                suffix.Append($"）；冲突清单落盘失败（{writeFailure}）；请人工用 git / 备份处理。");
            }

            var sb = new StringBuilder();
            sb.Append($"{Tag} 图集整理发现 {manifest.entries.Count} 个整理计划外的改动（已保留，未自动恢复/删除）：");
            foreach (var e in manifest.entries)
            {
                sb.Append("\n- ").Append(e.kind).Append(' ').Append(e.path);
                if (!string.IsNullOrEmpty(e.message)) sb.Append("（").Append(e.message).Append("）");
            }
            if (manifestWritten)
                sb.Append($"\n清单：{relRunDir}/{ManifestFileName}");
            else
                sb.Append($"\n清单落盘失败：{writeFailure}");
            sb.Append("\n等所有任务结束或暂停后，手动运行菜单「JunoFramework/资源/恢复图集整理越界改动」（工具 res.restore-atlas-overshoot）分类恢复；恢复前请不要改动这些文件。");
            logError = sb.ToString();
            return suffix.ToString();
        }

        internal static void WriteManifestAtomic(IUiAtlasGuardIo io, string runDir, Manifest manifest)
        {
            string json = JsonConvert.SerializeObject(manifest, Formatting.Indented);
            io.WriteAllBytesAtomic(Path.Combine(runDir, ManifestFileName), new UTF8Encoding(false).GetBytes(json));
        }

        internal static Manifest TryLoadManifest(IUiAtlasGuardIo io, string runDir, out string error)
        {
            error = null;
            FileReadResult read;
            try { read = io.ReadFile(Path.Combine(runDir, ManifestFileName)); }
            catch (Exception e) { error = "manifest.json 读取失败：" + e.Message; return null; }
            if (read.Failed)
            {
                error = "manifest.json 读取失败：" + read.Error;
                return null;
            }
            if (!read.Exists)
            {
                error = "manifest.json 不存在";
                return null;
            }
            Manifest manifest;
            try
            {
                string json = Encoding.UTF8.GetString(read.Bytes);
                JObject obj;
                using (var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None })
                    obj = JObject.Load(reader);
                var versionToken = obj["version"];
                if (versionToken == null)
                {
                    error = "manifest 缺少 version 字段";
                    return null;
                }
                if (versionToken.Type != JTokenType.Integer)
                {
                    error = "manifest version 不是整数";
                    return null;
                }
                manifest = obj.ToObject<Manifest>();
            }
            catch (Exception e)
            {
                error = "manifest.json 解析失败：" + e.Message;
                return null;
            }
            if (manifest == null)
            {
                error = "manifest.json 为空";
                return null;
            }
            if (manifest.version != ManifestVersion)
            {
                error = $"manifest 版本不支持：{manifest.version}（只支持 {ManifestVersion}）";
                return null;
            }
            if (manifest.entries == null)
            {
                error = "manifest 缺少 entries";
                return null;
            }
            if (string.IsNullOrEmpty(manifest.runId) || string.IsNullOrEmpty(manifest.utc))
            {
                error = "manifest 缺少 runId / utc";
                return null;
            }
            return manifest;
        }

        // ---- 路径安全 ----

        internal static bool IsUnsafeWindowsSegment(string seg)
        {
            if (string.IsNullOrEmpty(seg)) return true;
            if (seg.EndsWith(".", StringComparison.Ordinal) || seg.EndsWith(" ", StringComparison.Ordinal)) return true;
            string stem = seg;
            int dot = stem.IndexOf('.');
            if (dot >= 0) stem = stem.Substring(0, dot);
            stem = stem.TrimEnd(' ').ToUpperInvariant();
            if (stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL") return true;
            if (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)))
            {
                char digit = stem[3];
                if (digit >= '1' && digit <= '9') return true;
            }
            return false;
        }

        internal static bool IsSafeRepoPath(string root, string relPath, IUiAtlasGuardIo io, out string fullPath, out string error)
        {
            fullPath = null;
            error = null;
            if (string.IsNullOrEmpty(relPath)) { error = "路径为空"; return false; }
            if (relPath.IndexOf('\\') >= 0) { error = "路径含反斜杠"; return false; }
            if (relPath.IndexOf(':') >= 0) { error = "路径含盘符或冒号"; return false; }
            if (relPath.IndexOf('\0') >= 0) { error = "路径含 NUL"; return false; }
            if (Path.IsPathRooted(relPath)) { error = "不是仓库相对路径"; return false; }
            string[] segments = relPath.Split('/');
            if (segments.Length < 2) { error = "路径层级不合法"; return false; }
            foreach (string seg in segments)
            {
                if (seg.Length == 0 || seg == "." || seg == "..") { error = "路径含空段或 . / .."; return false; }
                if (IsUnsafeWindowsSegment(seg)) { error = "路径段含尾随点/空格或 Windows 保留名：" + seg; return false; }
            }
            if (!IsInScope(relPath)) { error = "路径不在 Assets/ProjectSettings/Packages 内"; return false; }

            string rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string combined;
            try { combined = Path.GetFullPath(Path.Combine(rootFull, relPath.Replace('/', Path.DirectorySeparatorChar))); }
            catch (Exception e) { error = "路径无法解析：" + e.Message; return false; }
            if (!combined.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                error = "路径越出项目根目录";
                return false;
            }
            string acc = rootFull;
            foreach (string seg in segments)
            {
                acc = Path.Combine(acc, seg);
                if (io.IsReparsePoint(acc)) { error = "路径经过符号链接/重解析点：" + seg; return false; }
            }
            fullPath = combined;
            return true;
        }

        internal static bool IsSafeRunFile(string runDir, string relFile, string expectedFolder, IUiAtlasGuardIo io, out string fullPath, out string error)
        {
            fullPath = null;
            error = null;
            if (string.IsNullOrEmpty(relFile)) { error = "文件名为空"; return false; }
            if (relFile.IndexOf('\\') >= 0) { error = "文件名含反斜杠"; return false; }
            if (relFile.IndexOf(':') >= 0) { error = "文件名含盘符或冒号"; return false; }
            if (relFile.IndexOf('\0') >= 0) { error = "文件名含 NUL"; return false; }
            if (Path.IsPathRooted(relFile)) { error = "不是相对路径"; return false; }
            string[] segments = relFile.Split('/');
            if (segments.Length < 2) { error = "路径层级不合法"; return false; }
            foreach (string seg in segments)
            {
                if (seg.Length == 0 || seg == "." || seg == "..") { error = "路径含空段或 . / .."; return false; }
                if (IsUnsafeWindowsSegment(seg)) { error = "路径段含尾随点/空格或 Windows 保留名：" + seg; return false; }
            }
            if (!string.Equals(segments[0], expectedFolder, StringComparison.Ordinal))
            {
                error = $"路径不在 {expectedFolder}/ 下";
                return false;
            }
            string runFull = Path.GetFullPath(runDir);
            if (io.IsReparsePoint(runFull)) { error = "run 目录是符号链接/重解析点"; return false; }
            string folderFull = Path.GetFullPath(Path.Combine(runFull, expectedFolder));
            string combined;
            try { combined = Path.GetFullPath(Path.Combine(runFull, relFile.Replace('/', Path.DirectorySeparatorChar))); }
            catch (Exception e) { error = "路径无法解析：" + e.Message; return false; }
            if (!combined.StartsWith(folderFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                error = $"路径越出 {expectedFolder}/ 目录";
                return false;
            }
            string acc = runFull;
            foreach (string seg in segments)
            {
                acc = Path.Combine(acc, seg);
                if (io.IsReparsePoint(acc)) { error = "路径经过符号链接/重解析点：" + seg; return false; }
            }
            fullPath = combined;
            return true;
        }

        // ---- 显式恢复入口 ----

        internal static void RestoreMenu()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                Debug.LogError($"{Tag} 先退出 Play 再恢复图集整理越界改动。");
                return;
            }
            string root = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            RestoreOvershoot(root, new RealUiAtlasGuardIo(root));
        }

        internal static RestoreSummary RestoreOvershoot(string root, IUiAtlasGuardIo io)
        {
            string rootFull = Path.GetFullPath(root);
            var summary = new RestoreSummary();
            try
            {
                string runsRoot = FullPath(rootFull, EvidenceRoot + "/" + RunsFolder);
                if (io.IsReparsePoint(runsRoot))
                {
                    summary.Error++;
                    string msg = $"{Tag} 恢复图集整理越界改动：runs 目录是符号链接/重解析点，拒绝处理：{RelativeToRoot(rootFull, runsRoot)}";
                    io.LogError(msg);
                    summary.Lines.Add(msg);
                }
                else
                {
                    string[] dirs = io.GetDirectories(runsRoot) ?? Array.Empty<string>();
                    var works = new List<RunWork>();
                    foreach (string dir in dirs)
                    {
                        if (io.IsReparsePoint(dir))
                        {
                            summary.Error++;
                            string msg = $"{Tag} 恢复图集整理越界改动：跳过重解析点目录 {RelativeToRoot(rootFull, dir)}";
                            io.LogError(msg);
                            summary.Lines.Add(msg);
                            continue;
                        }
                        var work = new RunWork { Dir = dir, DirName = Path.GetFileName(dir) };
                        work.Manifest = TryLoadManifest(io, dir, out work.LoadError);
                        work.SortUtc = work.Manifest?.utc ?? "";
                        work.SortId = work.Manifest?.runId ?? work.DirName;
                        works.Add(work);
                    }
                    var ordered = works
                        .OrderByDescending(w => w.SortUtc, StringComparer.Ordinal)
                        .ThenByDescending(w => w.SortId, StringComparer.Ordinal)
                        .ThenByDescending(w => w.DirName, StringComparer.Ordinal)
                        .ToList();

                    var blockedByNewer = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var work in ordered)
                    {
                        string relRunDir = RelativeToRoot(rootFull, work.Dir);
                        if (work.Manifest == null)
                        {
                            summary.Error++;
                            string msg = $"{Tag} 恢复图集整理越界改动：跳过坏清单 {relRunDir}：{work.LoadError}";
                            io.LogError(msg);
                            summary.Lines.Add(msg);
                            continue;
                        }
                        ProcessRun(rootFull, io, work, relRunDir, blockedByNewer, summary);
                    }
                }

                summary.SummaryLine = $"{Tag} 恢复图集整理越界改动：已恢复 {summary.Restored} / 已存在（幂等）{summary.AlreadyRestored} / 冲突未恢复 {summary.Conflict} / 未自动删除 {summary.NewListed} / 错误 {summary.Error}";
                if (summary.Restored + summary.AlreadyRestored + summary.Conflict + summary.NewListed + summary.Error == 0)
                    io.Log(summary.SummaryLine + "（没有待处理的记录）");
                else
                    io.Log(summary.SummaryLine);
            }
            catch (Exception e)
            {
                summary.Error++;
                io.LogError($"{Tag} 恢复图集整理越界改动出错：{e.Message}");
                summary.SummaryLine = $"{Tag} 恢复图集整理越界改动：已恢复 {summary.Restored} / 已存在（幂等）{summary.AlreadyRestored} / 冲突未恢复 {summary.Conflict} / 未自动删除 {summary.NewListed} / 错误 {summary.Error}";
                io.Log(summary.SummaryLine);
            }
            return summary;
        }

        sealed class RunWork
        {
            public string Dir;
            public string DirName;
            public Manifest Manifest;
            public string LoadError;
            public string SortUtc;
            public string SortId;
        }

        sealed class RunContext
        {
            public string Root;
            public IUiAtlasGuardIo Io;
            public string RunDir;
            public string RelRunDir;
            public string ArchiveDirRelative;
            public RestoreSummary Summary;
            public List<string> EntryLines = new List<string>();
            public int Restored, AlreadyRestored, Conflict, NewListed, Error;
            public bool RunChanged;

            public void AddRestored() { Restored++; Summary.Restored++; RunChanged = true; }
            public void AddAlreadyRestored() { AlreadyRestored++; Summary.AlreadyRestored++; RunChanged = true; }
            public void AddConflict() { Conflict++; Summary.Conflict++; RunChanged = true; }
            public void AddNewListed() { NewListed++; Summary.NewListed++; }
            public void AddError() { Error++; Summary.Error++; RunChanged = true; }
        }

        static void ProcessRun(string root, IUiAtlasGuardIo io, RunWork work, string relRunDir, HashSet<string> blockedByNewer, RestoreSummary summary)
        {
            var manifest = work.Manifest;
            bool startedDone = manifest.status == "done";
            string archiveRel = EvidenceRoot + "/" + ArchiveFolder + "/" + work.DirName;
            var ctx = new RunContext
            {
                Root = root,
                Io = io,
                RunDir = work.Dir,
                RelRunDir = relRunDir,
                ArchiveDirRelative = archiveRel,
                Summary = summary,
            };

            for (int i = 0; i < manifest.entries.Count; i++)
            {
                var entry = manifest.entries[i];
                if (entry == null)
                {
                    ctx.AddError();
                    string msg = $"{Tag} 恢复图集整理越界改动：错误 {relRunDir} 第 {i + 1} 条为空";
                    io.LogError(msg);
                    ctx.EntryLines.Add($"[{i + 1:D4}] error <null> null entry");
                    continue;
                }
                string rawPath = entry.path ?? "";
                string rel = NormalizeRel(rawPath);
                bool safe = IsSafeRepoPath(root, rawPath, io, out string fullPath, out string pathError);
                string kind = entry.kind ?? "";
                string status = entry.status ?? "";

                if (kind == "created")
                {
                    if (!safe)
                    {
                        FailEntry(ctx, entry, i, "路径非法：" + pathError);
                        continue;
                    }
                    if (status != "new-listed")
                    {
                        entry.status = "new-listed";
                        entry.message = string.IsNullOrEmpty(entry.message) ? "意外新建的未跟踪文件（不自动删除）" : entry.message;
                        ctx.RunChanged = true;
                    }
                    ctx.AddNewListed();
                    string msg = $"{Tag} 恢复图集整理越界改动：未自动删除（意外新建的未跟踪文件）：{entry.path}";
                    io.LogError(msg);
                    ctx.EntryLines.Add($"[{i + 1:D4}] new-listed {entry.path}（只列出，不删除）");
                    continue;
                }

                // 非 pending/error 的已有结果仍遍历报告并计数（较新 run 的 pending/error 只跳过 pending/error 的写入/判定）。
                if (status == "restored" || status == "already-restored")
                {
                    io.Log($"{Tag} 恢复图集整理越界改动：已处理（不重复写）：{entry.path}（{status}）");
                    ctx.EntryLines.Add($"[{i + 1:D4}] {status} {entry.path}");
                    continue;
                }
                if (status == "conflict")
                {
                    ctx.AddConflict();
                    string matRel = relRunDir + "/" + ConflictsFolder + "/" + MaterialDirName(i, entry.path);
                    string conflictMsg = $"{Tag} 恢复图集整理越界改动：冲突未恢复：{entry.path}；三方材料：{matRel}；合并修复后把 {relRunDir}/ 移到 {archiveRel}/ 或记录后删除。";
                    io.LogError(conflictMsg);
                    ctx.EntryLines.Add($"[{i + 1:D4}] conflict {entry.path} materials={matRel}");
                    continue;
                }
                if (status == "new-listed")
                {
                    if (!safe)
                    {
                        FailEntry(ctx, entry, i, "路径非法：" + pathError);
                        continue;
                    }
                    ctx.AddNewListed();
                    io.LogError($"{Tag} 恢复图集整理越界改动：未自动删除（意外新建的未跟踪文件）：{entry.path}");
                    ctx.EntryLines.Add($"[{i + 1:D4}] new-listed {entry.path}（只列出，不删除）");
                    continue;
                }
                if (status != "pending" && status != "error")
                {
                    if (!safe)
                    {
                        FailEntry(ctx, entry, i, "路径非法：" + pathError);
                        continue;
                    }
                    FailEntry(ctx, entry, i, "未知状态：" + status);
                    continue;
                }

                if (!safe)
                {
                    FailEntry(ctx, entry, i, "路径非法：" + pathError);
                    continue;
                }

                if (blockedByNewer.Contains(rel))
                {
                    // 同一 pass 里较新的 run 对同一 path 仍 pending/error：保留本条目状态/说明不动、不写，下次重试再链式收敛。
                    io.Log($"{Tag} 恢复图集整理越界改动：跳过 {rel}（较新的整理记录里同一文件仍待处理，保留到下次重试）");
                    ctx.EntryLines.Add($"[{i + 1:D4}] skipped {rel} (newer pending/error) status={entry.status}");
                    continue;
                }

                if (kind != "modified" && kind != "deleted")
                {
                    FailEntry(ctx, entry, i, "未知类型：" + kind);
                    continue;
                }

                // 1) 基线/快照校验（含 absent 字段互斥）
                byte[] baselineBytes = null;
                if (entry.baselineAbsent)
                {
                    if (!string.IsNullOrEmpty(entry.baselineFile) || !string.IsNullOrEmpty(entry.baselineSha256))
                    {
                        FailEntry(ctx, entry, i, "manifest 字段不一致：baselineAbsent=true 却带 baselineFile/baselineSha256");
                        continue;
                    }
                }
                else
                {
                    if (entry.baselineSource != "before-head" && entry.baselineSource != "worktree-backup")
                    {
                        FailEntry(ctx, entry, i, $"缺基线（baselineSource={entry.baselineSource}）");
                        continue;
                    }
                    if (!IsSafeRunFile(work.Dir, entry.baselineFile, "before", io, out string bFull, out string bErr))
                    {
                        FailEntry(ctx, entry, i, "baselineFile 非法：" + bErr);
                        continue;
                    }
                    FileReadResult bRead;
                    try { bRead = io.ReadFile(bFull); }
                    catch (Exception e) { bRead = new FileReadResult { Exists = true, Error = e.Message }; }
                    if (bRead.Failed)
                    {
                        FailEntry(ctx, entry, i, "缺基线：读取 " + entry.baselineFile + " 失败：" + bRead.Error);
                        continue;
                    }
                    if (!bRead.Exists)
                    {
                        FailEntry(ctx, entry, i, "缺基线：读不到 " + entry.baselineFile);
                        continue;
                    }
                    baselineBytes = bRead.Bytes;
                    if (!string.Equals(Sha256Hex(baselineBytes), entry.baselineSha256 ?? "", StringComparison.OrdinalIgnoreCase))
                    {
                        FailEntry(ctx, entry, i, "基线哈希不符（baselineFile 与 baselineSha256 不一致）");
                        continue;
                    }
                }

                byte[] afterBytes = null;
                if (entry.afterAbsent)
                {
                    if (!string.IsNullOrEmpty(entry.afterFile) || !string.IsNullOrEmpty(entry.afterSha256))
                    {
                        FailEntry(ctx, entry, i, "manifest 字段不一致：afterAbsent=true 却带 afterFile/afterSha256");
                        continue;
                    }
                    if (kind == "modified")
                    {
                        FailEntry(ctx, entry, i, "manifest 字段不一致：modified 但 afterAbsent=true");
                        continue;
                    }
                }
                else
                {
                    if (kind == "deleted")
                    {
                        FailEntry(ctx, entry, i, "manifest 字段不一致：deleted 但 afterAbsent=false");
                        continue;
                    }
                    if (!IsSafeRunFile(work.Dir, entry.afterFile, "after", io, out string aFull, out string aErr))
                    {
                        FailEntry(ctx, entry, i, "afterFile 非法：" + aErr);
                        continue;
                    }
                    FileReadResult aRead;
                    try { aRead = io.ReadFile(aFull); }
                    catch (Exception e) { aRead = new FileReadResult { Exists = true, Error = e.Message }; }
                    if (aRead.Failed)
                    {
                        FailEntry(ctx, entry, i, "整理后快照读取失败：" + entry.afterFile + "：" + aRead.Error);
                        continue;
                    }
                    if (!aRead.Exists)
                    {
                        FailEntry(ctx, entry, i, "缺整理后快照文件：读不到 " + entry.afterFile);
                        continue;
                    }
                    afterBytes = aRead.Bytes;
                    if (!string.Equals(Sha256Hex(afterBytes), entry.afterSha256 ?? "", StringComparison.OrdinalIgnoreCase))
                    {
                        FailEntry(ctx, entry, i, "整理后快照哈希不符（afterFile 与 afterSha256 不一致）");
                        continue;
                    }
                }

                // 2) 读取当前文件：区分不存在与读取失败（失败是可重试 error，不写 current.absent）
                FileReadResult currentRead;
                try { currentRead = io.ReadFile(fullPath); }
                catch (Exception e) { currentRead = new FileReadResult { Exists = true, Error = e.Message }; }
                if (currentRead.Failed)
                {
                    FailEntry(ctx, entry, i, "读取当前文件失败：" + currentRead.Error);
                    continue;
                }
                byte[] current = currentRead.Exists ? currentRead.Bytes : null;
                if (SameBytes(current, baselineBytes))
                {
                    entry.status = "already-restored";
                    entry.message = "当前已与整理前基线一致，未重复写";
                    ctx.AddAlreadyRestored();
                    io.Log($"{Tag} 恢复图集整理越界改动：已存在（幂等）{entry.path}（当前已是整理前基线，不重复写）");
                    ctx.EntryLines.Add($"[{i + 1:D4}] already-restored {entry.path}");
                    continue;
                }

                // 3) 当前 == 整理后快照 → 写回基线
                if (SameBytes(current, afterBytes))
                {
                    FileReadResult recheckRead;
                    try { recheckRead = io.ReadFile(fullPath); }
                    catch (Exception e) { recheckRead = new FileReadResult { Exists = true, Error = e.Message }; }
                    if (recheckRead.Failed)
                    {
                        FailEntry(ctx, entry, i, "写前重校验读取失败：" + recheckRead.Error);
                        continue;
                    }
                    byte[] recheck = recheckRead.Exists ? recheckRead.Bytes : null;
                    if (!SameBytes(recheck, afterBytes))
                    {
                        current = recheck;
                        try { WriteConflictForEntry(ctx, work, entry, i, baselineBytes, afterBytes, current); }
                        catch (Exception materialError)
                        {
                            FailEntry(ctx, entry, i, "写冲突材料失败：" + materialError.Message);
                            continue;
                        }
                        entry.status = "conflict";
                        entry.message = "写回前重新读取发现文件已变化（可能被其它任务改动），未写回";
                        ctx.AddConflict();
                        string matRel = ctx.RelRunDir + "/" + ConflictsFolder + "/" + MaterialDirName(i, entry.path);
                        string msg = $"{Tag} 恢复图集整理越界改动：冲突未恢复：{entry.path}；三方材料：{matRel}；合并修复后把 {ctx.RelRunDir}/ 移到 {ctx.ArchiveDirRelative}/ 或记录后删除。";
                        io.LogError(msg);
                        ctx.EntryLines.Add($"[{i + 1:D4}] conflict {entry.path}（写前重校验变化）materials={matRel}");
                        continue;
                    }

                    try
                    {
                        if (entry.baselineAbsent)
                        {
                            if (!io.DeleteFile(fullPath))
                                throw new IOException("删除文件失败（基础为不存在）");
                        }
                        else
                        {
                            io.WriteAllBytesAtomic(fullPath, baselineBytes);
                        }
                    }
                    catch (Exception writeError)
                    {
                        FailEntry(ctx, entry, i, "写回失败：" + writeError.Message);
                        continue;
                    }

                    FileReadResult writtenRead;
                    try { writtenRead = io.ReadFile(fullPath); }
                    catch (Exception e) { writtenRead = new FileReadResult { Exists = true, Error = e.Message }; }
                    if (writtenRead.Failed)
                    {
                        FailEntry(ctx, entry, i, "写后核验读取失败：" + writtenRead.Error);
                        continue;
                    }
                    byte[] written = writtenRead.Exists ? writtenRead.Bytes : null;
                    if (!SameBytes(written, baselineBytes))
                    {
                        FailEntry(ctx, entry, i, "写后核验不一致（写回后的内容不等于整理前基线）");
                        continue;
                    }
                    entry.status = "restored";
                    entry.message = "";
                    ctx.AddRestored();
                    io.Log($"{Tag} 恢复图集整理越界改动：已恢复 {entry.path}");
                    ctx.EntryLines.Add($"[{i + 1:D4}] restored {entry.path}");
                    continue;
                }

                // 4) 既不是基线也不是快照 → 冲突，写三方材料，不写
                try { WriteConflictForEntry(ctx, work, entry, i, baselineBytes, afterBytes, current); }
                catch (Exception materialError)
                {
                    FailEntry(ctx, entry, i, "写冲突材料失败：" + materialError.Message);
                    continue;
                }
                entry.status = "conflict";
                entry.message = "当前内容既不是整理前基线也不是整理后快照（可能被其它任务改动），未写回";
                ctx.AddConflict();
                string materialsRel = ctx.RelRunDir + "/" + ConflictsFolder + "/" + MaterialDirName(i, entry.path);
                io.LogError($"{Tag} 恢复图集整理越界改动：冲突未恢复：{entry.path}；三方材料：{materialsRel}；合并修复后把 {ctx.RelRunDir}/ 移到 {ctx.ArchiveDirRelative}/ 或记录后删除。");
                ctx.EntryLines.Add($"[{i + 1:D4}] conflict {entry.path} materials={materialsRel}");
            }

            // 归并 run 状态
            string newStatus;
            if (manifest.entries.Any(e => e != null && (e.status == "pending" || e.status == "error"))) newStatus = "pending";
            else if (manifest.entries.Any(e => e != null && (e.status == "conflict" || e.status == "new-listed"))) newStatus = "conflict";
            else newStatus = "done";
            if (manifest.status != newStatus)
            {
                manifest.status = newStatus;
                ctx.RunChanged = true;
            }

            foreach (var entry in manifest.entries)
            {
                if (entry == null) continue;
                if (entry.status != "pending" && entry.status != "error") continue;
                string rel = NormalizeRel(entry.path ?? "");
                if (!string.IsNullOrEmpty(rel) && IsSafeRepoPath(root, rel, io, out _, out _)) blockedByNewer.Add(rel);
            }

            if (ctx.RunChanged)
            {
                try { WriteManifestAtomic(io, work.Dir, manifest); }
                catch (Exception e)
                {
                    ctx.AddError();
                    io.LogError($"{Tag} 恢复图集整理越界改动：写清单失败 {relRunDir}/{ManifestFileName}：{e.Message}");
                }
            }

            if (ctx.RunChanged || !startedDone)
            {
                var resultText = new StringBuilder();
                resultText.AppendLine("runId=" + manifest.runId);
                resultText.AppendLine("utc=" + manifest.utc);
                resultText.AppendLine("status=" + manifest.status);
                resultText.AppendLine("entries:");
                for (int i = 0; i < ctx.EntryLines.Count; i++)
                    resultText.Append("  ").AppendLine(ctx.EntryLines[i]);
                resultText.AppendLine($"summary: restored={ctx.Restored} already-restored={ctx.AlreadyRestored} conflict={ctx.Conflict} new-listed={ctx.NewListed} error={ctx.Error}");
                try { io.WriteAllBytesAtomic(Path.Combine(work.Dir, ResultFileName), new UTF8Encoding(false).GetBytes(resultText.ToString())); }
                catch (Exception e)
                {
                    ctx.AddError();
                    io.LogError($"{Tag} 恢复图集整理越界改动：写结果文件失败 {relRunDir}/{ResultFileName}：{e.Message}");
                }
            }

            if (manifest.status == "conflict")
            {
                io.Log($"{Tag} 整理记录 {relRunDir} 还有冲突或未自动删除的文件等人工处理：按 conflicts/ 材料合并修复后，把整个目录移到 {ctx.ArchiveDirRelative}/ 或记录后删除。");
            }
        }

        static void FailEntry(RunContext ctx, ManifestEntry entry, int entryIndex, string message)
        {
            entry.status = "error";
            entry.message = message;
            ctx.AddError();
            ctx.Io.LogError($"{Tag} 恢复图集整理越界改动：错误 {entry.path}：{message}");
            ctx.EntryLines.Add($"[{entryIndex + 1:D4}] error {entry.path}：{message}");
        }

        static bool SameBytes(byte[] a, byte[] b)
        {
            if (a == null || b == null) return a == null && b == null;
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        internal static string MaterialDirName(int zeroBasedIndex, string path)
        {
            return (zeroBasedIndex + 1).ToString("0000", CultureInfo.InvariantCulture) + "-" + SafeName(path);
        }

        static string SafeName(string path)
        {
            string name = Path.GetFileName(NormalizeRel(path ?? ""));
            if (string.IsNullOrEmpty(name)) name = "file";
            var sb = new StringBuilder();
            foreach (char c in name)
            {
                if (char.IsLetterOrDigit(c) || c == '.' || c == '_' || c == '-') sb.Append(c);
                else sb.Append('_');
            }
            string s = sb.ToString();
            if (s.Length > 60) s = s.Substring(0, 60);
            s = s.TrimEnd('.', ' ');
            return s.Length == 0 ? "file" : s;
        }

        static void WriteConflictForEntry(RunContext ctx, RunWork work, ManifestEntry entry, int entryIndex, byte[] baselineBytes, byte[] afterBytes, byte[] currentBytes)
        {
            string matDir = Path.Combine(work.Dir, ConflictsFolder, MaterialDirName(entryIndex, entry.path));
            bool baselineAbsent = entry.baselineAbsent || baselineBytes == null;
            bool afterAbsent = entry.afterAbsent || afterBytes == null;

            string beforeBin = null, afterBin = null, currentBin = null;
            if (baselineAbsent)
                ctx.Io.WriteAllBytesAtomic(Path.Combine(matDir, "before.absent"), Encoding.UTF8.GetBytes("整理前文件不存在（absent）\n"));
            else
            {
                beforeBin = Path.Combine(matDir, "before.bin");
                ctx.Io.WriteAllBytesAtomic(beforeBin, baselineBytes);
            }
            if (afterAbsent)
                ctx.Io.WriteAllBytesAtomic(Path.Combine(matDir, "after.absent"), Encoding.UTF8.GetBytes("整理后快照不存在（absent）\n"));
            else
            {
                afterBin = Path.Combine(matDir, "after.bin");
                ctx.Io.WriteAllBytesAtomic(afterBin, afterBytes);
            }
            if (currentBytes == null)
                ctx.Io.WriteAllBytesAtomic(Path.Combine(matDir, "current.absent"), Encoding.UTF8.GetBytes("当前文件不存在（absent）\n"));
            else
            {
                currentBin = Path.Combine(matDir, "current.bin");
                ctx.Io.WriteAllBytesAtomic(currentBin, currentBytes);
            }

            WriteDiff(ctx.Io, Path.Combine(matDir, "before-vs-after.diff.txt"), beforeBin, baselineBytes, afterBin, afterBytes, "整理前基线", "整理后快照");
            WriteDiff(ctx.Io, Path.Combine(matDir, "after-vs-current.diff.txt"), afterBin, afterBytes, currentBin, currentBytes, "整理后快照", "当前文件");

            var note = new StringBuilder();
            note.AppendLine("图集整理越界改写冲突材料");
            note.AppendLine("文件：" + entry.path);
            note.AppendLine("类型：" + entry.kind);
            note.AppendLine("整理前基线：" + DescribeSide(baselineBytes));
            note.AppendLine("整理后快照：" + DescribeSide(afterBytes));
            note.AppendLine("当前文件：" + DescribeSide(currentBytes));
            note.AppendLine("两段差异：");
            note.AppendLine("- before-vs-after.diff.txt：整理前基线 → 整理后快照（候选整理副作用）");
            note.AppendLine("- after-vs-current.diff.txt：整理后快照 → 当前文件（后续其它改动）");
            note.AppendLine("这些内容没有自动恢复/合并。请像合并版本库冲突一样按三份材料与两段差异手动合并修复；");
            note.AppendLine($"修复后把 {ctx.RelRunDir}/ 移到 {ctx.ArchiveDirRelative}/（保留记录）或记录后删除，再运行恢复入口确认没有待处理。");
            ctx.Io.WriteAllBytesAtomic(Path.Combine(matDir, "NOTE.txt"), new UTF8Encoding(false).GetBytes(note.ToString()));
        }

        static string DescribeSide(byte[] bytes)
        {
            if (bytes == null) return "不存在（absent）";
            return $"存在，{bytes.Length} 字节，SHA-256 {Sha256Hex(bytes)}";
        }

        static bool LooksText(byte[] bytes)
        {
            if (bytes == null) return false;
            int n = Math.Min(bytes.Length, 8192);
            for (int i = 0; i < n; i++)
                if (bytes[i] == 0) return false;
            return true;
        }

        static void WriteDiff(IUiAtlasGuardIo io, string outPath, string pathA, byte[] bytesA, string pathB, byte[] bytesB, string labelA, string labelB)
        {
            string note;
            if (bytesA == null || bytesB == null)
            {
                note = $"{labelA} → {labelB}：一侧不存在，无法行级比较。\n{labelA}：{DescribeSide(bytesA)}\n{labelB}：{DescribeSide(bytesB)}\n";
            }
            else if (!LooksText(bytesA) || !LooksText(bytesB))
            {
                note = $"{labelA} → {labelB}：二进制内容，不做行级比较。\n{labelA}：{DescribeSide(bytesA)}\n{labelB}：{DescribeSide(bytesB)}\n";
            }
            else
            {
                string diff = null;
                try { diff = io.RunDiffNoIndex(pathA, pathB); }
                catch { diff = null; }
                if (diff == null)
                {
                    note = $"{labelA} → {labelB}：git diff 不可用。\n{labelA}：{DescribeSide(bytesA)}\n{labelB}：{DescribeSide(bytesB)}\n";
                }
                else if (diff.Length > MaxDiffChars)
                {
                    note = diff.Substring(0, MaxDiffChars) + "\n（输出超过 2MB，已截断；完整内容见同目录 bin 文件与 SHA-256）\n";
                }
                else
                {
                    note = diff;
                }
            }
            io.WriteAllBytesAtomic(outPath, new UTF8Encoding(false).GetBytes(note));
        }

        // ---- 真实 IO：git 子进程 / 文件 / 原子写 / diff ----

        internal sealed class RealUiAtlasGuardIo : IUiAtlasGuardIo
        {
            const int GitTimeoutMs = 10000;
            readonly string _root;

            public RealUiAtlasGuardIo(string root)
            {
                _root = Path.GetFullPath(root);
            }

            public DateTime UtcNow => DateTime.UtcNow;
            public string RandomHex4() => Guid.NewGuid().ToString("N").Substring(0, 4);

            public string RevParseHead()
            {
                string output = RunGitText("rev-parse HEAD", GitTimeoutMs, out int code);
                if (code != 0 || output == null) return null;
                string head = output.Trim();
                return IsValidCommit(head) ? head : null;
            }

            public string StatusPorcelainZ()
            {
                string output = RunGitText("status --porcelain -z --untracked-files=all -- Assets ProjectSettings Packages", GitTimeoutMs, out int code);
                return code == 0 ? output : null;
            }

            public byte[] ReadHeadFile(string commit, string path)
            {
                string spec = commit + ":" + path;
                return RunGitBinary("cat-file --filters " + Quote(spec), GitTimeoutMs, out int code);
            }

            public bool FileExists(string fullPath) => File.Exists(fullPath);

            public FileReadResult ReadFile(string fullPath)
            {
                try
                {
                    if (!File.Exists(fullPath))
                        return new FileReadResult { Bytes = null, Exists = false };
                    byte[] bytes = File.ReadAllBytes(fullPath);
                    return new FileReadResult { Bytes = bytes, Exists = true };
                }
                catch (Exception e)
                {
                    return new FileReadResult { Bytes = null, Exists = true, Error = e.Message };
                }
            }

            public void WriteAllBytesAtomic(string fullPath, byte[] bytes)
            {
                string dir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string tmp = fullPath + "." + Process.GetCurrentProcess().Id + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
                try
                {
                    File.WriteAllBytes(tmp, bytes ?? Array.Empty<byte>());
                    if (File.Exists(fullPath))
                    {
                        try { File.Replace(tmp, fullPath, null); }
                        catch
                        {
                            File.Delete(fullPath);
                            File.Move(tmp, fullPath);
                        }
                    }
                    else
                    {
                        File.Move(tmp, fullPath);
                    }
                }
                catch
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 清理临时文件 */ }
                    throw;
                }
            }

            public bool DeleteFile(string fullPath)
            {
                try
                {
                    if (!File.Exists(fullPath)) return true;
                    File.Delete(fullPath);
                    return true;
                }
                catch
                {
                    return false;
                }
            }

            public string CreateTempDirectory()
            {
                string path = Path.Combine(Path.GetTempPath(), "JunoFramework-AtlasGuard-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(path);
                return path;
            }

            public void DeleteDirectory(string path)
            {
                try
                {
                    if (!string.IsNullOrEmpty(path) && Directory.Exists(path)) Directory.Delete(path, true);
                }
                catch
                {
                    // 临时目录清理失败不阻断
                }
            }

            public string[] GetDirectories(string path)
            {
                try { return Directory.Exists(path) ? Directory.GetDirectories(path) : Array.Empty<string>(); }
                catch { return Array.Empty<string>(); }
            }

            public bool IsReparsePoint(string fullPath)
            {
                try
                {
                    if (!File.Exists(fullPath) && !Directory.Exists(fullPath)) return false;
                    return (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0;
                }
                catch
                {
                    return false;
                }
            }

            public string RunDiffNoIndex(string fullPathA, string fullPathB)
            {
                string output = RunGitText("diff --no-index --no-color -- " + Quote(fullPathA) + " " + Quote(fullPathB), GitTimeoutMs, out int code);
                if (code != 0 && code != 1) return null;
                return output;
            }

            public void Log(string message) => Debug.Log(message);
            public void LogWarning(string message) => Debug.LogWarning(message);
            public void LogError(string message) => Debug.LogError(message);

            static string Quote(string arg) => "\"" + (arg ?? "").Replace("\"", "\\\"") + "\"";

            static void ObserveTimedOutStreams(params Task[] tasks)
            {
                foreach (var task in tasks)
                {
                    if (task == null) continue;
                    try { task.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted); } catch { /* 观察失败不影响返回 */ }
                    try { task.Wait(1000); } catch { /* 超时清理：已观察/忽略输出任务异常 */ }
                }
            }

            string RunGitText(string arguments, int timeoutMs, out int exitCode)
            {
                exitCode = -1;
                try
                {
                    var start = new ProcessStartInfo("git", arguments)
                    {
                        WorkingDirectory = _root,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        StandardOutputEncoding = new UTF8Encoding(false),
                        StandardErrorEncoding = new UTF8Encoding(false),
                    };
                    using (var process = Process.Start(start))
                    {
                        if (process == null) return null;
                        var outputTask = process.StandardOutput.ReadToEndAsync();
                        var errorTask = process.StandardError.ReadToEndAsync();
                        if (!process.WaitForExit(timeoutMs))
                        {
                            try { process.Kill(); } catch { /* 刚好退出了 */ }
                            try { process.WaitForExit(2000); } catch { /* 进程已结束或无法等待 */ }
                            ObserveTimedOutStreams(outputTask, errorTask);
                            return null;
                        }
                        string output = outputTask.GetAwaiter().GetResult();
                        _ = errorTask.GetAwaiter().GetResult();
                        exitCode = process.ExitCode;
                        return output;
                    }
                }
                catch
                {
                    return null;
                }
            }

            byte[] RunGitBinary(string arguments, int timeoutMs, out int exitCode)
            {
                exitCode = -1;
                try
                {
                    var start = new ProcessStartInfo("git", arguments)
                    {
                        WorkingDirectory = _root,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    };
                    using (var process = Process.Start(start))
                    {
                        if (process == null) return null;
                        var outputTask = Task.Run(() =>
                        {
                            using (var ms = new MemoryStream())
                            {
                                process.StandardOutput.BaseStream.CopyTo(ms);
                                return ms.ToArray();
                            }
                        });
                        var errorTask = process.StandardError.ReadToEndAsync();
                        if (!process.WaitForExit(timeoutMs))
                        {
                            try { process.Kill(); } catch { /* 刚好退出了 */ }
                            try { process.WaitForExit(2000); } catch { /* 进程已结束或无法等待 */ }
                            ObserveTimedOutStreams(outputTask, errorTask);
                            return null;
                        }
                        byte[] bytes = outputTask.GetAwaiter().GetResult();
                        _ = errorTask.GetAwaiter().GetResult();
                        exitCode = process.ExitCode;
                        return exitCode == 0 ? bytes : null;
                    }
                }
                catch
                {
                    return null;
                }
            }
        }
    }
}
