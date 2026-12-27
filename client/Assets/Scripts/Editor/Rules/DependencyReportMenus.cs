using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 三个只读依赖报告菜单（4b plan §4.5）：组级近似、组级 --all、最新 BuildLayout。
    /// 不清 Console、不跑 BundleDuplicateCheck 的构建计算；组级结果复用 DependencyAutoScan 的本批缓存。
    /// 菜单只打印摘要和每条结论；缺/坏/旧/别平台的 BuildLayout 明确说明并回退组级，不把它当真实 bundle 边界。
    /// </summary>
    public static class DependencyReportMenus
    {
        public const string Tag = GroupDependencyDataSource.Tag;

        /// <summary>BuildLayout 写完后 Addressables 设置/分组还会在构建收尾时存盘；这个容差内的更新不算“报告过期”。</summary>
        internal const double StaleToleranceSeconds = 120;

        // 测试注入：正常路径都是 null。
        internal static Func<BundleDependencyScanDetails> BuildScanOverride;
        internal static Func<DateTime, DateTime?, bool> StaleCheckOverride;

        /// <summary>菜单 check.dependencies：组级近似，默认过滤 near-miss。</summary>
        public static void CheckMenu() => CheckGroupLevel(includeAll: false);

        /// <summary>菜单 check.dependencies-all：组级 --all，显示被默认过滤挡下的生产依赖。</summary>
        public static void CheckAllMenu() => CheckGroupLevel(includeAll: true);

        /// <summary>菜单 check.dependencies-build：读最新 BuildLayout 的 bundle 级报告。</summary>
        public static void CheckBuildMenu() => CheckBuildLayout(null, null);

        internal static void CheckGroupLevel(bool includeAll)
        {
            DependencyScanDetails details = DependencyAutoScan.ScanCached(includeAll);
            LogGroupLevel(details, includeAll);
        }

        internal static void LogGroupLevel(DependencyScanDetails details, bool includeAll)
        {
            string kind = includeAll
                ? "--all 全部生产依赖；默认过滤不生效"
                : "组级近似，构建前";
            Debug.Log($"{Tag} 依赖报告（{kind}）：{DependencyReportText.Summary(details)}");

            DependencyScanResult result = details?.Result;
            if (result?.Findings != null)
            {
                foreach (DependencyFinding finding in result.Findings)
                    Debug.Log($"{Tag}   {DependencyReportText.Describe(finding)}");
            }
            int exclusions = details?.Exclusions?.Count ?? 0;
            if (includeAll)
            {
                // includeAll 正常没有排除清单；保留这段是为了夹具/以后换数据源时也说得清。
                if (exclusions > 0)
                    foreach (DependencyExclusion exclusion in details.Exclusions)
                        Debug.Log($"{Tag}   {DependencyReportText.Describe(exclusion)}");
            }
            else if (exclusions > 0)
            {
                // 默认报告只报真实候选；near-miss 只给条数，不列路径。
                Debug.Log($"{Tag}   默认过滤 {exclusions} 条 near-miss（需要逐条看时用 check.dependencies-all）");
            }
        }

        /// <summary>
        /// 读 BuildLayout。layoutPath/buildStartedAt 为 null 时用最新 layout、不比较构建开始时间；
        /// 显式传入供夹具和过期检查用。返回报告，菜单日志已经按缺/坏/旧/别平台分别写清。
        /// </summary>
        internal static BundleDependencyScanDetails CheckBuildLayout(string layoutPath, DateTime? buildStartedAt)
        {
            ContentBudgetConfig budget = ContentBudgetConfig.Load();
            BundleDependencyScanDetails details = BuildScanOverride != null
                ? BuildScanOverride()
                : new BundleDependencyDataSource().ScanDetails(
                    AddressableAssetSettingsDefaultObject.GetSettings(false), buildStartedAt, layoutPath, budget);
            LogBuildLayout(details);
            return details;
        }

        internal static void LogBuildLayout(BundleDependencyScanDetails details)
        {
            if (details == null)
            {
                Debug.LogWarning($"{Tag} 依赖报告（构建产物）：没有拿到报告；先完整构建当前平台或运行 BuildLayout Probe。");
                return;
            }

            if (details.FellBackToGroupLevel)
            {
                Debug.LogWarning($"{Tag} 依赖报告（构建产物）：没有可用的 BuildLayout（状态={details.LayoutStatus}）：{details.FallbackReason}");
                if (details.FallbackGroupDetails != null)
                {
                    Debug.Log($"{Tag} 已回退组级近似：{DependencyReportText.Summary(details.FallbackGroupDetails)}");
                    int findings = details.FallbackGroupDetails.Result?.Findings?.Length ?? 0;
                    Debug.Log($"{Tag} 组级候选 {findings} 条；要真实 bundle 边界，先完整构建当前平台（菜单 JunoFramework/远程内容/完整构建）或运行 BuildLayout Probe。");
                }
                Debug.LogWarning($"{Tag} 菜单不会把缺失、损坏、过期或别的平台的 layout 当成真实 bundle 报告。");
                return;
            }

            bool stale = PossiblyStale(details.LayoutLastWriteTime, NewestAddressablesWriteUtc());
            if (stale)
            {
                Debug.LogWarning($"{Tag} 注意：这份 BuildLayout 可能已过期——Addressables 设置/分组在它之后改过；先重新完整构建再看。" +
                                 $"Layout 写于 {details.LayoutLastWriteTime:yyyy-MM-dd HH:mm:ss} UTC。下面是这份 layout 的结果。");
            }
            Debug.Log($"{Tag} 依赖报告（构建产物，BuildLayout）：{BundleDependencyReportText.Full(details)}");
            if (!string.IsNullOrEmpty(details.BudgetPatchPrefixNote))
                Debug.Log($"{Tag} 预算口径：{details.BudgetPatchPrefixNote}");
        }

        /// <summary>
        /// layout 写完后 Addressables 数据又改过（超过构建收尾容差）就算可能过期。只提醒、不替换数据：
        /// 最新 layout 仍是当前最好的构建产物证据。时间都是 UTC。
        /// </summary>
        internal static bool PossiblyStale(DateTime layoutWriteUtc, DateTime? newestSourceUtc) =>
            StaleCheckOverride?.Invoke(layoutWriteUtc, newestSourceUtc)
            ?? (newestSourceUtc.HasValue && layoutWriteUtc != DateTime.MinValue &&
                newestSourceUtc.Value > layoutWriteUtc.AddSeconds(StaleToleranceSeconds));

        /// <summary>当前 Addressables 设置和各分组资产的最新写时间（UTC）；找不到时 null。</summary>
        static DateTime? NewestAddressablesWriteUtc()
        {
            var paths = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                var settings = AddressableAssetSettingsDefaultObject.GetSettings(false);
                if (settings != null)
                {
                    AddPath(paths, AssetDatabase.GetAssetPath(settings));
                    foreach (var group in settings.groups)
                        if (group != null) AddPath(paths, AssetDatabase.GetAssetPath(group));
                }
            }
            catch (Exception)
            {
                // 读不到已加载对象时退回下面的目录扫描；都失败就当无法判断新旧。
            }
            if (paths.Count == 0)
            {
                const string folder = "Assets/AddressableAssetsData";
                try
                {
                    if (Directory.Exists(folder))
                        foreach (string path in Directory.GetFiles(folder, "*.asset", SearchOption.AllDirectories))
                            AddPath(paths, path);
                }
                catch (Exception)
                {
                    // 目录读不了时不判断新旧。
                }
            }
            if (paths.Count == 0) return null;
            DateTime newest = DateTime.MinValue;
            foreach (string path in paths)
            {
                try
                {
                    DateTime write = File.GetLastWriteTimeUtc(path);
                    if (write > newest) newest = write;
                }
                catch (Exception)
                {
                    // 单个文件读不到不影响其它文件。
                }
            }
            return newest == DateTime.MinValue ? (DateTime?)null : newest;
        }

        static void AddPath(ICollection<string> paths, string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            paths.Add(path);
        }

        internal static void ResetForTests()
        {
            BuildScanOverride = null;
            StaleCheckOverride = null;
        }
    }
}
