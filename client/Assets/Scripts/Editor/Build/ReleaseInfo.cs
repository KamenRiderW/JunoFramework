using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 发版信息：完整构建时记下 Boot 场景、表格结构、协议这些热更换不了的东西，热更构建时核对。
    /// 完整构建时写在内容状态存档旁边（release_info.json，跟着存档进不进 git），热更构建时用：
    /// - Boot 场景和它引用的资源（脚本除外）的文件 hash：Boot 场景在 Build Settings 里、不在 Addressables 里，热更换不了它，
    ///   Addressables 也查不到它变没变，所以自己比；变了就中止热更（要发新版本）。脚本不算：代码改动本来就只能发新版本，这里报出来反而误导。
    /// - 进包内容的大小：热更时补丁总量超过它的 AssetConventions.PatchWarnRatio 就醒目警告（这时发新版本通常更合适）。
    /// - 每张表格数据文件头里的结构 hash：表结构变了等于改了代码（读表代码在安装包里），热更换不了，变了、多了、少了都中止。
    /// - 协议版本和每个 .proto 的 hash（docs/decisions/protocol-tables-and-server.md）：协议随包、不走热更，热更构建时变了中止（所有平台）；
    ///   完整构建、出包时拿上一个版本的存档查"协议变了而 Protocol/VERSION 没加"（ProtocolRules.VersionBumpProblem）。
    /// </summary>
    public static class ReleaseInfo
    {
        [Serializable]
        class Data
        {
            public long packagedBytes;
            public List<Dep> bootScene = new List<Dep>();

            /// <summary>记没记表格（旧版发版信息没有这一项）。</summary>
            public bool tablesRecorded;

            /// <summary>表格数据文件名 → 结构 hash。</summary>
            public List<Dep> tables = new List<Dep>();

            /// <summary>记没记协议（旧版发版信息没有这一项）。</summary>
            public bool protocolRecorded;

            public uint protocolVersion;

            /// <summary>每个 .proto 的路径 → hash。</summary>
            public List<Dep> protocol = new List<Dep>();
        }

        [Serializable]
        class Dep
        {
            public string path;
            public string hash;
        }

        public static string PathFor(string archive) => Path.Combine(Path.GetDirectoryName(archive) ?? "", AssetConventions.ReleaseInfoFileName).Replace('\\', '/');

        /// <summary>发版信息的读取结果：没有文件（旧存档，可以降级） / 正常 / 坏了（JSON 或 IO 错误，不能当成没有）。</summary>
        public enum ReadResult
        {
            Missing,
            Ok,
            Corrupt,
        }

        /// <summary>
        /// 写发版信息。先写同一目录下的临时文件再原子替换：写一半崩溃、磁盘满时不会留下半个 JSON，
        /// 完整构建也不会把原来能读的发版信息弄坏。存档目录不存在时先建。
        /// </summary>
        public static void Write(string archive, long packagedBytes)
        {
            var data = new Data { packagedBytes = packagedBytes, tablesRecorded = true, protocolRecorded = true, protocolVersion = ProtocolRules.CurrentVersion() };
            foreach (var pair in BootSceneHashes()) data.bootScene.Add(new Dep { path = pair.Key, hash = pair.Value });
            foreach (var pair in TableRules.DataHashes()) data.tables.Add(new Dep { path = pair.Key, hash = pair.Value });
            foreach (var pair in ProtocolRules.SourceFileHashes()) data.protocol.Add(new Dep { path = pair.Key, hash = pair.Value });

            string path = PathFor(archive);
            string temp = path + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
                File.WriteAllText(temp, JsonUtility.ToJson(data, true) + "\n");
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            catch
            {
                if (File.Exists(temp)) File.Delete(temp);
                throw;
            }
        }

        /// <summary>存档旁边的发版信息；没有时 problem 为 null，JSON / IO 坏了时 problem 是原因。两种都返回 null。</summary>
        static Data Read(string archive, out string problem)
        {
            problem = null;
            string path = PathFor(archive);
            if (!File.Exists(path)) return null;
            try
            {
                var data = JsonUtility.FromJson<Data>(File.ReadAllText(path));
                if (data == null)
                {
                    problem = "内容为空或不是发版信息的 JSON";
                    return null;
                }
                // 旧版本没记某些字段时 JsonUtility 会留 null，按空表处理（缺失是降级，不是损坏）。
                data.bootScene ??= new List<Dep>();
                data.tables ??= new List<Dep>();
                data.protocol ??= new List<Dep>();
                return data;
            }
            catch (Exception e)
            {
                problem = e.Message;
                return null;
            }
        }

        /// <summary>读发版信息：区分缺失（第 ② 步之前的旧存档，降级）和损坏（必须中止，不能当成没有）。</summary>
        public static ReadResult TryRead(string archive, out long packagedBytes, out Dictionary<string, string> bootScene, out string problem)
        {
            packagedBytes = 0;
            bootScene = null;
            var data = Read(archive, out problem);
            if (data == null) return problem == null ? ReadResult.Missing : ReadResult.Corrupt;
            try
            {
                packagedBytes = data.packagedBytes;
                bootScene = data.bootScene.ToDictionary(d => d.path, d => d.hash);
                return ReadResult.Ok;
            }
            catch (Exception e)
            {
                problem = e.Message;
                return ReadResult.Corrupt;
            }
        }

        /// <summary>旧签名：读得到返回 true（缺失和损坏都是 false）。新的调用点用带 ReadResult 的重载区分两种。</summary>
        public static bool TryRead(string archive, out long packagedBytes, out Dictionary<string, string> bootScene) =>
            TryRead(archive, out packagedBytes, out bootScene, out _) == ReadResult.Ok;

        /// <summary>发版时每张表的结构 hash（数据文件名 → hash）。旧版发版信息没有这一项，返回 false。</summary>
        public static bool TryReadTables(string archive, out Dictionary<string, string> tables)
        {
            tables = null;
            var data = Read(archive, out _);
            if (data == null || !data.tablesRecorded) return false;
            tables = data.tables.ToDictionary(d => d.path, d => d.hash);
            return true;
        }

        /// <summary>发版时的协议版本和每个 .proto 的 hash（路径 → hash）。旧版发版信息没有这一项，返回 false。</summary>
        public static bool TryReadProtocol(string archive, out uint version, out Dictionary<string, string> files)
        {
            version = 0;
            files = null;
            var data = Read(archive, out _);
            if (data == null || !data.protocolRecorded) return false;
            version = data.protocolVersion;
            files = data.protocol.ToDictionary(d => d.path, d => d.hash);
            return true;
        }

        /// <summary>和发版时相比结构变了、新加、删掉的表（数据文件名）。</summary>
        public static List<string> TableChanges(Dictionary<string, string> atRelease, Dictionary<string, string> now) =>
            Diff(atRelease, now, "（发版后新加的表）", "（发版后删掉的表）", (old, current) => $"（结构变了：{old} → {current}）");

        /// <summary>
        /// 两份"路径 → hash"的差别（Boot 场景、表格、协议都用它）：现在有、发版时没有的接 added；都有但不一样的接 changed(发版时, 现在)；发版时有、现在没有的接 removed。
        /// 按路径排序。
        /// </summary>
        public static List<string> Diff(Dictionary<string, string> atRelease, Dictionary<string, string> now, string added, string removed, Func<string, string, string> changed)
        {
            var changes = new List<string>();
            foreach (var pair in now.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (!atRelease.TryGetValue(pair.Key, out var old)) changes.Add(pair.Key + added);
                else if (old != pair.Value) changes.Add(pair.Key + changed(old, pair.Value));
            }
            foreach (var key in atRelease.Keys.Where(k => !now.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal))
                changes.Add(key + removed);
            return changes;
        }

        /// <summary>Boot 场景和它引用的资源（脚本除外）：路径 → 文件内容和 .meta 的 MD5。</summary>
        public static Dictionary<string, string> BootSceneHashes()
        {
            var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
            using var md5 = MD5.Create();
            foreach (var path in AssetDatabase.GetDependencies(AssetConventions.BootScenePath, true))
            {
                if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue;
                string physical = FileUtil.GetPhysicalPath(path);
                if (string.IsNullOrEmpty(physical) || !File.Exists(physical)) continue;
                var bytes = File.ReadAllBytes(physical);
                string meta = physical + ".meta";
                if (File.Exists(meta)) bytes = bytes.Concat(File.ReadAllBytes(meta)).ToArray();
                result[path] = BitConverter.ToString(md5.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
            }
            return new Dictionary<string, string>(result);
        }

        /// <summary>和发版时相比变了、新加、去掉的 Boot 场景依赖。</summary>
        public static List<string> Changes(Dictionary<string, string> atRelease, Dictionary<string, string> now) =>
            Diff(atRelease, now, "（新引用的）", "（不再引用）", (old, current) => "（变了）");
    }
}
