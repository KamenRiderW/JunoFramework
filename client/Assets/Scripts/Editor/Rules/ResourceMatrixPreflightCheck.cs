using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// preflight/Release 的资源完备入口：只读资源矩阵（<see cref="ResourceMatrixScanner"/>）+ 稳定资源路径清单校验
    /// （<see cref="ResourcePathManifestCore.Validate"/>）。矩阵会叠加打开显式场景集再恢复，清单只读；
    /// 不重导入、不跑 BundleDuplicateCheck、不写 Library。菜单 check.resource-matrix 和 spec preflight.resource-matrix
    /// 都走 <see cref="Check"/> / <see cref="Run"/>，保证 BuildCheckToolMap 的菜单包装、Underlying 和 spec.Run 是同一底层检查。
    /// </summary>
    public static class ResourceMatrixPreflightCheck
    {
        public const string Tag = ResourceMatrixScanner.Tag;

        /// <summary>一次合成检查的结果：矩阵报告、清单快照/问题、总体 PASS/FAIL 和可读说明。</summary>
        public sealed class Result
        {
            public MatrixReport Report;
            public ResourcePathManifestCore.LiveSnapshot Snapshot;
            public List<ResourcePathManifestCore.ManifestProblem> ManifestProblems =
                new List<ResourcePathManifestCore.ManifestProblem>();
            public bool ManifestApplicable;
            public bool Pass;
            public string Problem;
            public string Summary;
        }

        /// <summary>
        /// 只读跑矩阵和清单校验并写矩阵报告，打一行合成判定。菜单传 null，清掉测试覆盖后写 canonical 目录；
        /// reportFolder 只给测试指定安全输出目录，作用域结束自动恢复。
        /// </summary>
        public static Result Run(string reportFolder = null)
        {
            EvidenceOutputScope.ClearForMenu(Tag);
            using (IDisposable reportScope = string.IsNullOrEmpty(reportFolder)
                       ? null
                       : ResourceMatrixScanner.UseReportFolder(reportFolder))
            {
                ResourceMatrixScanner.ScanResult scan = ResourceMatrixScanner.Scan();
                ResourceMatrixScanner.WriteReports(scan);
                ResourcePathManifestCore.LiveSnapshot snapshot = ResourcePathManifest.Collect();
                List<ResourcePathManifestCore.ManifestProblem> manifestProblems = ValidateManifest(snapshot);
                Result result = Evaluate(scan.Report, manifestProblems);
                result.Snapshot = snapshot;
                if (result.Pass)
                    Debug.Log($"{Tag} 资源完备矩阵 PASS：{result.Summary}");
                else
                    Debug.LogError($"{Tag} 资源完备矩阵 FAIL：{result.Problem}");
                return result;
            }
        }

        /// <summary>构建检查入口：Preflight/Release 的 spec 委托和 BuildCheckToolMap 的 Underlying 共用。</summary>
        public static BuildCheckOutcome Check()
        {
            Result result = Run();
            return result.Pass
                ? BuildCheckOutcome.Success(result.Summary)
                : BuildCheckOutcome.Failure(result.Problem);
        }

        /// <summary>
        /// 纯合成判定：矩阵报告 + 清单问题 → PASS/FAIL。矩阵红状态/红发现/问题/校验器失败都 FAIL；
        /// 清单问题非空也 FAIL（包括没有分组但采集失败的情况，不能按 N/A 假绿）。
        /// 抽成纯函数供测试用合成报告和真实 <see cref="ResourcePathManifestCore.Validate"/> 结果验证判定映射。
        /// </summary>
        public static Result Evaluate(MatrixReport report, IReadOnlyList<ResourcePathManifestCore.ManifestProblem> manifestProblems)
        {
            if (report == null) throw new ArgumentNullException(nameof(report));
            var problems = manifestProblems == null
                ? new List<ResourcePathManifestCore.ManifestProblem>()
                : manifestProblems.ToList();
            bool applicable = report.Addressables.Groups > 0;
            int redValidators = report.Validators.Count(validator =>
                validator.Status == "fail" || validator.Status == "error");
            string matrix = ResourceMatrixScanner.SummaryLine(report);
            string manifest = problems.Count > 0
                ? $"清单 FAIL（{problems.Count} 条）"
                : applicable ? "清单 PASS" : "清单 N/A（没有 Addressables 分组）";
            var result = new Result
            {
                Report = report,
                ManifestProblems = problems,
                ManifestApplicable = applicable,
                Pass = report.Pass && problems.Count == 0,
                Summary = $"{matrix}；{manifest}；报告 {ResourceMatrixScanner.ActiveReportFolder}/resource-matrix.md",
            };
            if (result.Pass) return result;

            var parts = new List<string>();
            if (!report.Pass)
            {
                parts.Add("矩阵不通过：" + matrix);
                if (report.Problems.Count > 0)
                    parts.Add("矩阵问题：" + string.Join("；", report.Problems.Take(8)));
                foreach (var item in report.Items.Where(item => item.Red).Take(8))
                    parts.Add($"红主状态 {MatrixReport.StateName(item.State)}：{MatrixReport.ItemLabel(item)}");
                foreach (var finding in report.Findings.Where(finding => finding.Red).Take(8))
                    parts.Add($"红发现 {MatrixReport.FindingName(finding.Kind)}：{finding.Summary}");
                if (redValidators > 0)
                    foreach (var validator in report.Validators
                                 .Where(validator => validator.Status == "fail" || validator.Status == "error").Take(8))
                        parts.Add($"校验器 {validator.Name}：{validator.Status}；{validator.Detail}");
            }
            if (problems.Count > 0)
            {
                parts.Add($"稳定资源路径清单不通过（{problems.Count} 条）：");
                parts.AddRange(problems.Select(problem => "- " + problem));
            }
            result.Problem = string.Join("\n", parts);
            return result;
        }

        /// <summary>
        /// 只读校验清单：直接转发 <see cref="ResourcePathManifest.LoadAndValidate"/>（读取、坏 JSON、缺清单都在那里收敛）。
        /// 不生成、不写清单（生成菜单在 <see cref="ResourcePathManifest.GenerateMenu"/>）。
        /// </summary>
        public static List<ResourcePathManifestCore.ManifestProblem> ValidateManifest(
            ResourcePathManifestCore.LiveSnapshot snapshot)
        {
            return ResourcePathManifest.LoadAndValidate(snapshot);
        }
    }
}
