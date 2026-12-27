using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// Addressables 依赖报告的只读数据模型（4b plan §4.1）。模型不直接暴露 Addressables 对象，夹具可以直接构造输入；
    /// 组级 provider 只填 Group/EntryAddress，Bundle 留空（bundle 级 provider 另行填写）。
    /// </summary>
    public sealed class DependencyHost
    {
        public string Group;
        public string EntryAddress;
        public string Bundle;

        public DependencyHost()
        {
        }

        public DependencyHost(string group, string entryAddress, string bundle = null)
        {
            Group = group;
            EntryAddress = entryAddress;
            Bundle = bundle;
        }

        public override string ToString() =>
            string.IsNullOrEmpty(Bundle) ? $"{Group}:{EntryAddress}" : $"{Group}:{EntryAddress}（{Bundle}）";
    }

    /// <summary>组级近似能信任的打包方式：只有 PackTogether 的组不会在组内再分出多个 bundle（plan §4.2）。</summary>
    public enum GroupBundleMode
    {
        PackTogether,
        PackSeparately,
        PackTogetherByLabel,
        Unknown,
    }

    public enum DependencyFindingKind
    {
        PotentialScatter,
        CrossGroupCycle,
        BundleDuplicationInfo,
        GroupApproximationLimited,
        /// <summary>BuildLayout 里 bundle 之间的依赖环；与组级 CrossGroupCycle 分开，便于分别展示。</summary>
        BundleCycle,
    }

    /// <summary>一条报告项；组级报告里 Bundle 为空，DataSource 说明这条结论来自组级近似还是构建产物。</summary>
    public sealed class DependencyFinding
    {
        public DependencyFindingKind Kind;
        public string AssetPath;
        public DependencyHost[] Hosts = Array.Empty<DependencyHost>();
        public string SuggestedGroup;
        public string DataSource;
    }

    /// <summary>一次扫描的请求。自动扫描用 Fresh=false 复用本批缓存；每次都重新扫描。</summary>
    public sealed class DependencyScanRequest
    {
        public bool Fresh = true;

        /// <summary>
        /// 本次构建的开始时间（Probe/构建后自动扫描传入）。bundle 级 provider 用它判断 layout 是否旧；
        /// null 时只校验 layout 内容/平台，不把“无法证明新旧”误判成旧。
        /// </summary>
        public DateTime? BuildStartedAt;
    }

    /// <summary>报告的数据来源：组级是构建前近似，BuildLayout 是构建后的真实 bundle 边界。</summary>
    public enum DataSourceKind
    {
        GroupApproximation,
        BuildLayout,
    }

    /// <summary>扫描结果（plan §4.1）。AllHosts 是“主机根到达过的非 Addressable 依赖 → 主机”，--all 排查也用它。</summary>
    public sealed class DependencyScanResult
    {
        public DependencyFinding[] Findings = Array.Empty<DependencyFinding>();
        public IReadOnlyDictionary<string, DependencyHost[]> AllHosts = new Dictionary<string, DependencyHost[]>();
        public (string From, string To)[] GroupEdges = Array.Empty<(string, string)>();
        public string[] CycleGroups = Array.Empty<string>();
        public IReadOnlyDictionary<string, GroupBundleMode> GroupModes = new Dictionary<string, GroupBundleMode>();
        public DataSourceKind Source;
        public string BuildTarget;
        public string LayoutPath;
        public DateTime GeneratedAt;
        public double DurationSeconds;

        /// <summary>bundle 级 provider 回退组级时的原因；正常组级/构建产物扫描为 null。</summary>
        public string FallbackReason;

        /// <summary>bundle 级 provider 的真实 bundle 边；组级 provider 为空。</summary>
        public (string From, string To)[] BundleEdges = Array.Empty<(string, string)>();

        /// <summary>bundle 级 provider 里处于环上的 bundle 名；组级 provider 为空。</summary>
        public string[] CycleBundles = Array.Empty<string>();
    }

    public interface IDependencyDataSource
    {
        DependencyScanResult Scan(AddressableAssetSettings settings, DependencyScanRequest request);
    }

    /// <summary>组级 provider 的完整输出：报告 + 被默认过滤规则挡下的候选（证据里的排除清单，也供 --all 排查）。</summary>
    public sealed class DependencyScanDetails
    {
        public DependencyScanResult Result;
        public IReadOnlyList<DependencyExclusion> Exclusions = Array.Empty<DependencyExclusion>();
        public int GroupCount;
        public int EntryCount;
        public int NonAddressableDependencyCount;
        public int ExpandedAssetCount;

        /// <summary>按构建真实边界丢弃的直接依赖边数（缺失脚本组件上的序列化引用）。</summary>
        public int RemovedMissingScriptDependencyEdgeCount;

        /// <summary>场景/预制体实例化 prefab 的穿透边数：资产本身不记 host，但内容继续展开。</summary>
        public int PassThroughDependencyEdgeCount;
    }

    /// <summary>报告门面：菜单/Info 行从这里取组级结果；当前只提供扫描和文本。</summary>
    public static class AddressablesDependencyReport
    {
        public static DependencyScanResult ScanGroupLevel(AddressableAssetSettings settings = null, bool fresh = true) =>
            new GroupDependencyDataSource().Scan(settings ?? AddressableAssetSettingsDefaultObject.Settings,
                new DependencyScanRequest { Fresh = fresh });

        public static DependencyScanDetails ScanGroupLevelDetails(AddressableAssetSettings settings = null, bool includeAll = false) =>
            new GroupDependencyDataSource().ScanDetails(settings ?? AddressableAssetSettingsDefaultObject.Settings, includeAll);
    }

    /// <summary>
    /// 报告文本（中文、固定排序）。证据日志用它；菜单/Info 行复用 Summary，不另写一份格式。
    /// </summary>
    public static class DependencyReportText
    {
        public static string Summary(DependencyScanDetails details)
        {
            if (details == null || details.Result == null) return "（空报告）";
            DependencyScanResult result = details.Result;
            var builder = new StringBuilder();
            builder.Append(SourceText(result)).Append("；");
            builder.Append($"BuildTarget={result.BuildTarget}；");
            builder.Append($"分组={details.GroupCount}；条目={details.EntryCount}；");
            builder.Append($"主机可达非 Addressable 依赖={details.NonAddressableDependencyCount}；展开资产={details.ExpandedAssetCount}；");
            builder.Append($"过滤缺失脚本依赖边={details.RemovedMissingScriptDependencyEdgeCount}；场景实例 prefab 穿透边={details.PassThroughDependencyEdgeCount}；");
            AppendCounts(builder, result);
            builder.Append($";耗时={result.DurationSeconds:F2} s");
            AppendTail(builder, result);
            return builder.ToString();
        }

        public static string Summary(DependencyScanResult result)
        {
            if (result == null) return "（空报告）";
            var builder = new StringBuilder();
            builder.Append(SourceText(result)).Append("；");
            builder.Append($"BuildTarget={result.BuildTarget}；");
            AppendCounts(builder, result);
            builder.Append($";耗时={result.DurationSeconds:F2} s");
            AppendTail(builder, result);
            return builder.ToString();
        }

        public static string Describe(DependencyFinding finding)
        {
            if (finding == null) return "（空 finding）";
            string hosts = finding.Hosts == null || finding.Hosts.Length == 0
                ? "无"
                : string.Join("、", finding.Hosts.Select(host => host.ToString()));
            switch (finding.Kind)
            {
                case DependencyFindingKind.PotentialScatter:
                    return $"潜在散落 {finding.AssetPath} ← {hosts}；建议目标组={Value(finding.SuggestedGroup)}；数据源={finding.DataSource}";
                case DependencyFindingKind.CrossGroupCycle:
                    return $"跨组环 {finding.AssetPath}；环上的入口={hosts}；数据源={finding.DataSource}";
                case DependencyFindingKind.BundleCycle:
                    return $"bundle 环 {finding.AssetPath}；环上的 bundle={hosts}；数据源={finding.DataSource}";
                case DependencyFindingKind.BundleDuplicationInfo:
                    return $"bundle 重复信息（BuildLayout，不等于确认重复）{finding.AssetPath}；涉及的 bundle={hosts}；" +
                           $"建议=check.duplicates；数据源={finding.DataSource}";
                case DependencyFindingKind.GroupApproximationLimited:
                    return $"组级近似受限：分组 {finding.AssetPath} 不是 PackTogether，需要 bundle 级报告（BuildLayout）；数据源={finding.DataSource}";
                default:
                    return $"{finding.Kind} {finding.AssetPath}；主机={hosts}；数据源={finding.DataSource}";
            }
        }

        public static string Describe(DependencyExclusion exclusion)
        {
            if (exclusion == null) return "（空排除项）";
            string hosts = exclusion.Hosts == null || exclusion.Hosts.Length == 0
                ? "无"
                : string.Join("、", exclusion.Hosts.Select(host => host.ToString()));
            return $"排除 {exclusion.AssetPath}（{exclusion.Reason}）；主机={hosts}";
        }

        /// <summary>摘要 + 每条 finding + 排除清单；证据日志和 --all 的完整文本共用。</summary>
        public static string Full(DependencyScanDetails details)
        {
            if (details == null || details.Result == null) return "（空报告）";
            var builder = new StringBuilder();
            builder.AppendLine(Summary(details));
            if (details.Result.Findings.Length == 0)
                builder.AppendLine("  （没有潜在散落/跨组环/组级近似受限）");
            foreach (DependencyFinding finding in details.Result.Findings)
                builder.AppendLine("  " + Describe(finding));
            if (details.Exclusions.Count > 0)
            {
                builder.AppendLine($"  排除清单（{details.Exclusions.Count} 条，默认不报）：");
                foreach (DependencyExclusion exclusion in details.Exclusions)
                    builder.AppendLine("    " + Describe(exclusion));
            }
            return builder.ToString().TrimEnd();
        }

        static void AppendCounts(StringBuilder builder, DependencyScanResult result)
        {
            builder.Append($"潜在散落={Count(result, DependencyFindingKind.PotentialScatter)}；");
            builder.Append($"跨组环={Count(result, DependencyFindingKind.CrossGroupCycle)}；");
            builder.Append($"组级近似受限={Count(result, DependencyFindingKind.GroupApproximationLimited)}");
        }

        static void AppendTail(StringBuilder builder, DependencyScanResult result)
        {
            if (!string.IsNullOrEmpty(result.LayoutPath)) builder.Append($"；LayoutPath={result.LayoutPath}");
            if (!string.IsNullOrEmpty(result.FallbackReason)) builder.Append($"；已回退组级：{result.FallbackReason}");
            if (result.Source == DataSourceKind.GroupApproximation)
                builder.Append("；已知盲区：AssetDatabase 看不到按名字 FallBack 的 shader，构建时由 BundleDuplicateCheck/BuildLayout 兜底");
        }

        static string SourceText(DependencyScanResult result) =>
            result.Source == DataSourceKind.BuildLayout ? "BuildLayout（构建后）" : "组级近似（构建前）";

        static int Count(DependencyScanResult result, DependencyFindingKind kind) =>
            result.Findings == null ? 0 : result.Findings.Count(finding => finding.Kind == kind);

        static string Value(string text) => string.IsNullOrEmpty(text) ? "无法判断" : text;
    }
}
