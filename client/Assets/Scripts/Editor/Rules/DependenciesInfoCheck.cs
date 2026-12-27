using System;
using System.Linq;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// `release.dependencies-info`（4b plan §4.5）：只读信息行，order 230，正式包检查时打印依赖摘要。
    /// 内部 catch 所有异常并返回 Success(line)，所以依赖分析本身永远不会让正式包检查失败；异常行固定以
    /// “依赖分析失败：<message>”开头。正常行只有数据源、潜在散落/环计数和预算摘要，不列长清单。
    /// 预算和bundle 报告读同一个 ContentBudgetConfig.Load()，不另写 JSON 解析。
    /// </summary>
    public static class DependenciesInfoCheck
    {
        public const string Tag = GroupDependencyDataSource.Tag;

        // 测试注入：ScanOverride 收到生产路径实际加载的预算配置，证明 Info 和报告用的是同一份配置。
        internal static Func<ContentBudgetConfig, BundleDependencyScanDetails> ScanOverride;
        internal static string BudgetConfigPathOverride;

        public static BuildCheckOutcome Run(BuildCheckContext context)
        {
            try
            {
                ContentBudgetConfig budget = ContentBudgetConfig.Load(BudgetConfigPathOverride);
                BundleDependencyScanDetails details = ScanOverride != null
                    ? ScanOverride(budget)
                    : new BundleDependencyDataSource().ScanDetails(context?.Settings, budget: budget);
                string line = BuildLine(details, budget);
                Debug.Log($"{Tag} release.dependencies-info：{line}");
                return BuildCheckOutcome.Success(line: line);
            }
            catch (Exception exception)
            {
                string line = $"依赖分析失败：{exception.Message}";
                Debug.LogWarning($"{Tag} release.dependencies-info：{line}");
                return BuildCheckOutcome.Success(line: line);
            }
        }

        /// <summary>正常行：数据源 + 潜在散落/环 + 预算摘要；一行，不列具体资源/主机清单。</summary>
        internal static string BuildLine(BundleDependencyScanDetails details, ContentBudgetConfig budget)
        {
            budget ??= ContentBudgetConfig.Load();
            if (details == null) return "依赖分析失败：没有返回依赖报告";

            string data;
            string counts;
            if (details.FellBackToGroupLevel)
            {
                data = $"组级近似（构建前；BuildLayout 不可用：{details.LayoutStatus}）";
                DependencyScanResult group = details.FallbackGroupDetails?.Result;
                counts = group == null
                    ? "潜在散落=0；跨组环=0；组级近似受限=0"
                    : $"潜在散落={Count(group, DependencyFindingKind.PotentialScatter)}；" +
                      $"跨组环={Count(group, DependencyFindingKind.CrossGroupCycle)}；" +
                      $"组级近似受限={Count(group, DependencyFindingKind.GroupApproximationLimited)}";
            }
            else
            {
                data = "BuildLayout（构建后）";
                counts = $"潜在散落={details.PotentialScatterCount}；" +
                         $"bundle 环={details.BundleCycleCount}；bundle 边={details.BundleEdgeCount}";
            }

            return $"依赖分析：数据源={data}；{counts}；预算：{BudgetText(details, budget)}";
        }

        static string BudgetText(BundleDependencyScanDetails details, ContentBudgetConfig budget)
        {
            if (!details.FellBackToGroupLevel && !string.IsNullOrEmpty(details.BudgetSummary))
            {
                string warnings = details.BudgetWarnings == null || details.BudgetWarnings.Count == 0
                    ? ""
                    : $"；超阈值项：{string.Join("、", details.BudgetWarnings.Take(3).Select(WarningName))}" +
                      (details.BudgetWarnings.Count > 3 ? $" 等 {details.BudgetWarnings.Count} 个" : "");
                return details.BudgetSummary + warnings;
            }
            // 回退时没有 bundle 大小，但阈值/监视前缀/配置状态仍要显示，说明为什么没有 Warning。
            return $"无 bundle 级数据（回退组级）；{budget.Describe()}";
        }

        static string WarningName(BundleBudgetWarning warning) =>
            $"{warning.Group}/{warning.Bundle} {warning.Bytes} B";

        static int Count(DependencyScanResult result, DependencyFindingKind kind) =>
            result?.Findings == null ? 0 : result.Findings.Count(finding => finding.Kind == kind);

        internal static void ResetForTests()
        {
            ScanOverride = null;
            BudgetConfigPathOverride = null;
        }
    }
}
