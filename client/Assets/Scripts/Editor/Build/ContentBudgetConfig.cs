using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 内容预算配置：读 ProjectSettings/JunoFrameworkContentBudget.json，按组前缀和阈值决定构建后只警告不阻断。
    /// 阈值（warnBytes）、监视前缀（groupPrefixes）、豁免前缀（exemptGroupPrefixes）、豁免组（exemptGroups）都从文件读，改文件立即生效，不写死 GameKit；
    /// `Patch_` 开头的补丁组由代码固定排除（AssetConventions.PatchGroupPrefix），不参与内容预算；
    /// 文件缺失时按默认 80 MiB（83886080 B）继续，但因为没有监视前缀，不检查任何组。坏 JSON、未知 schemaVersion、非法阈值都降级成同样的默认值，
    /// 只把原因放在 Problem 里，不抛异常、不中止构建。完整构建用它打 Warning（AddressablesBuild.ContentBudgetReport）；bundle 级报告和
    /// check.release 摘要也读同一个 Load()，不要另写一份解析。格式见 docs/architecture.md。
    /// </summary>
    public sealed class ContentBudgetConfig
    {
        /// <summary>配置文件（相对项目根目录，进 git，手改）。</summary>
        public const string FilePath = "ProjectSettings/JunoFrameworkContentBudget.json";

        /// <summary>配置缺失或不可用时的默认阈值：80 MiB。</summary>
        public const long DefaultWarnBytes = 80L * 1024 * 1024;

        /// <summary>认识的 schemaVersion；不认识就整体降级，避免按错误语义解释新配置。</summary>
        public const int SupportedSchemaVersion = 1;

        [Serializable]
        class Data
        {
            public int schemaVersion;
            public long warnBytes;
            public List<string> groupPrefixes = new List<string>();
            public List<string> exemptGroupPrefixes = new List<string>();
            public List<string> exemptGroups = new List<string>();
        }

        readonly List<string> _groupPrefixes = new List<string>();
        readonly List<string> _exemptGroupPrefixes = new List<string>();
        readonly List<string> _exemptGroups = new List<string>();

        ContentBudgetConfig()
        {
        }

        /// <summary>配置读取结果；Loaded 以外的状态都表示已降级到 DefaultWarnBytes，原因见 Problem。</summary>
        public ContentBudgetStatus Status { get; private set; }

        /// <summary>可读的降级原因；Loaded 时是 null。调用方决定怎么展示（完整构建会打一条 Warning）。</summary>
        public string Problem { get; private set; }

        /// <summary>单平台内容预算的阈值（字节）；超过（严格大于）就报警。缺失/不可用时是 DefaultWarnBytes。</summary>
        public long WarnBytes { get; private set; }

        /// <summary>要监视的组名前缀（区分大小写，按 Ordinal 比较）；组名以前缀开头就算命中。</summary>
        public IReadOnlyList<string> GroupPrefixes => _groupPrefixes;

        /// <summary>豁免的组名前缀（区分大小写，按 Ordinal 比较）；命中后即使也在监视前缀里也不报警。</summary>
        public IReadOnlyList<string> ExemptGroupPrefixes => _exemptGroupPrefixes;

        /// <summary>豁免的完整组名（区分大小写，按 Ordinal 比较）；只按全名匹配，不当前缀用。</summary>
        public IReadOnlyList<string> ExemptGroups => _exemptGroups;

        /// <summary>
        /// 读配置文件；path 为 null/空时用 FilePath（相对项目根目录）。不抛异常：缺失、读不了、坏 JSON、未知 schemaVersion、
        /// 非法 warnBytes 都返回降级后的配置，并把原因写进 Problem。每次调用都重新读文件，所以改配置后下一次 Load 就生效（包括没做域重载时）。
        /// </summary>
        public static ContentBudgetConfig Load(string path = null)
        {
            path = string.IsNullOrEmpty(path) ? FilePath : path;
            string fullPath = BuildPaths.Resolve(path);
            var config = new ContentBudgetConfig();
            if (!File.Exists(fullPath))
                return config.Degraded(ContentBudgetStatus.Missing,
                    $"找不到内容预算配置 {path}：按默认阈值 {DefaultWarnBytes} B（80.00 MB）继续，但没有监视前缀，不检查任何组；" +
                    "要恢复按组检查，在文件里写 groupPrefixes（格式见 docs/architecture.md）");

            string json;
            try
            {
                json = File.ReadAllText(fullPath);
            }
            catch (Exception e)
            {
                return config.Degraded(ContentBudgetStatus.InvalidJson,
                    $"内容预算配置 {path} 读不了：{e.Message}。按默认阈值 {DefaultWarnBytes} B（80.00 MB）继续，不检查任何组");
            }

            Data data;
            try
            {
                data = JsonUtility.FromJson<Data>(json);
            }
            catch (Exception e)
            {
                return config.Degraded(ContentBudgetStatus.InvalidJson,
                    $"内容预算配置 {path} 不是合法 JSON：{e.Message}。按默认阈值 {DefaultWarnBytes} B（80.00 MB）继续，不检查任何组");
            }
            if (data == null)
                return config.Degraded(ContentBudgetStatus.InvalidJson,
                    $"内容预算配置 {path} 不是合法的 JSON 对象。按默认阈值 {DefaultWarnBytes} B（80.00 MB）继续，不检查任何组");
            if (data.schemaVersion != SupportedSchemaVersion)
                return config.Degraded(ContentBudgetStatus.UnsupportedSchema,
                    $"内容预算配置 {path} 的 schemaVersion 是 {data.schemaVersion}，这个版本只认识 {SupportedSchemaVersion}：" +
                    $"按默认阈值 {DefaultWarnBytes} B（80.00 MB）继续，不检查任何组；改回 {SupportedSchemaVersion} 或更新工具");
            if (data.warnBytes <= 0)
                return config.Degraded(ContentBudgetStatus.InvalidValues,
                    $"内容预算配置 {path} 的 warnBytes 是 {data.warnBytes}，必须是正整数（字节）：" +
                    $"按默认阈值 {DefaultWarnBytes} B（80.00 MB）继续，不检查任何组");

            config.Status = ContentBudgetStatus.Loaded;
            config.WarnBytes = data.warnBytes;
            config._groupPrefixes.AddRange(Normalize(data.groupPrefixes));
            config._exemptGroupPrefixes.AddRange(Normalize(data.exemptGroupPrefixes));
            config._exemptGroups.AddRange(Normalize(data.exemptGroups));
            return config;
        }

        /// <summary>组是不是被豁免：先看完整组名，再看豁免前缀；null/空组名不算。</summary>
        public bool IsExempt(string group)
        {
            if (string.IsNullOrEmpty(group)) return false;
            return _exemptGroups.Contains(group)
                   || _exemptGroupPrefixes.Any(prefix => group.StartsWith(prefix, StringComparison.Ordinal));
        }

        /// <summary>组要不要检查：命中监视前缀且没被豁免；`Patch_` 补丁组由代码排除。null/空组名、豁免组都返回 false。</summary>
        public bool IsWatchedGroup(string group)
        {
            if (string.IsNullOrEmpty(group) || IsExempt(group)) return false;
            if (group.StartsWith(AssetConventions.PatchGroupPrefix, StringComparison.Ordinal)) return false;
            return _groupPrefixes.Any(prefix => group.StartsWith(prefix, StringComparison.Ordinal));
        }

        /// <summary>一个 bundle 的字节数要不要报警：组被监视、字节数是正的、并且严格大于 WarnBytes。只影响报警，不阻断构建。</summary>
        public bool ShouldWarn(string group, long bytes) => bytes > 0 && IsWatchedGroup(group) && bytes > WarnBytes;

        /// <summary>一行说明配置（阈值、监视前缀、豁免、读取状态），给构建日志和 check.release 摘要复用。</summary>
        public string Describe()
        {
            string watched = _groupPrefixes.Count == 0 ? "无（不检查任何组）" : string.Join("、", _groupPrefixes);
            string exemptPrefixes = _exemptGroupPrefixes.Count == 0 ? "无" : string.Join("、", _exemptGroupPrefixes);
            string exemptGroups = _exemptGroups.Count == 0 ? "无" : string.Join("、", _exemptGroups);
            string status = Status == ContentBudgetStatus.Loaded ? "加载成功" : $"降级（{Status}）";
            return $"阈值 {WarnBytes} B（{Size(WarnBytes)}）；监视前缀 {watched}；豁免前缀 {exemptPrefixes}；豁免组 {exemptGroups}；配置{status}";
        }

        ContentBudgetConfig Degraded(ContentBudgetStatus status, string problem)
        {
            Status = status;
            Problem = problem;
            WarnBytes = DefaultWarnBytes;
            _groupPrefixes.Clear();
            _exemptGroupPrefixes.Clear();
            _exemptGroups.Clear();
            return this;
        }

        static IEnumerable<string> Normalize(IEnumerable<string> values)
        {
            var result = new List<string>();
            if (values == null) return result;
            foreach (string value in values)
            {
                string trimmed = value?.Trim();
                if (string.IsNullOrEmpty(trimmed) || result.Contains(trimmed)) continue;
                result.Add(trimmed);
            }
            return result;
        }

        static string Size(long bytes) =>
            bytes >= 1024 * 1024 ? $"{bytes / (1024.0 * 1024.0):F2} MB" : $"{bytes / 1024.0:F1} KB";
    }

    /// <summary>内容预算配置的读取结果；只有 Loaded 是按文件内容生效，其余都降级到默认 80 MiB 且不检查任何组。</summary>
    public enum ContentBudgetStatus
    {
        /// <summary>文件存在、JSON 合法、schemaVersion 认识、warnBytes 是正数。</summary>
        Loaded,
        /// <summary>文件不存在（默认值继续）。</summary>
        Missing,
        /// <summary>读不了或不是合法 JSON（默认值继续）。</summary>
        InvalidJson,
        /// <summary>schemaVersion 不认识（默认值继续）。</summary>
        UnsupportedSchema,
        /// <summary>warnBytes 不是正数等取值问题（默认值继续）。</summary>
        InvalidValues,
    }
}
