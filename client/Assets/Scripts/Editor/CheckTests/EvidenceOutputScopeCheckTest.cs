using System;
using System.IO;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>证据输出覆盖的正反例：using 作用域恢复、菜单守卫清空和入口输出目标。</summary>
    public static class EvidenceOutputScopeCheckTest
    {
        const string Tag = "[EvidenceOutputScopeCheckTest]";
        const string EvidencePath = "TestOutput/CheckTests/test.evidence-overrides-reset.log";
        const string ScopeRoot = "TestOutput/CheckTests/evidence-scope";

        static int _pass, _fail;

        public static void Run()
        {
            CheckTestEvidence.Result evidence = CheckTestEvidence.Capture(RunChecks, EvidencePath, Tag);
            Debug.Log($"{Tag} 证据日志：{evidence.Path}（{evidence.Lines} 行）");
        }

        static void RunChecks()
        {
            _pass = _fail = 0;
            try
            {
                // 先按外层证据重定向算出测试报告目录；守卫清空覆盖后这个具体路径仍然有效。
                string scopeRoot = CheckTestEvidence.ResolvePath(ScopeRoot);
                string preflightFolder = scopeRoot + "/preflight";
                string fullFolder = scopeRoot + "/full";
                string ambientOverride = CheckTestEvidence.OutputRootOverride;
                string ambientEnvironment = Environment.GetEnvironmentVariable(
                    CheckTestEvidence.OutputRootEnvironmentVariable);
                string ambientReportFolder = ResourceMatrixScanner.ReportFolderOverride;

                using (CheckTestEvidence.UseOutputRoot(ambientOverride))
                using (CheckTestEvidence.UseOutputRootEnvironment(ambientEnvironment))
                using (ResourceMatrixScanner.UseReportFolder(ambientReportFolder))
                {
                    EvidenceOutputScope.ClearForMenu(Tag);
                    ScopesRestoreToNull();
                    MenuGuardClearsOverrides();
                    PreflightEntryDoesNotInherit(preflightFolder);
                    FullEntryDoesNotInherit(fullFolder);
                }

                Check(CheckTestEvidence.OutputRootOverride == ambientOverride,
                    $"静态证据根应恢复为进入前的值（期望 {ambientOverride ?? "null"}，实际 {CheckTestEvidence.OutputRootOverride ?? "null"}）");
                Check(Environment.GetEnvironmentVariable(CheckTestEvidence.OutputRootEnvironmentVariable) ==
                      ambientEnvironment,
                    "环境变量证据根应恢复为进入前的值");
                Check(ResourceMatrixScanner.ReportFolderOverride == ambientReportFolder,
                    "资源矩阵报告目录应恢复为进入前的值");
            }
            catch (Exception e)
            {
                Check(false, "证据覆盖测试异常：" + e);
            }

            if (_fail == 0) Debug.Log($"{Tag} ALL OK: {_pass} PASS, 0 FAIL");
            else Debug.LogError($"{Tag} HAS FAILURES: {_pass} PASS, {_fail} FAIL");
        }

        static void ScopesRestoreToNull()
        {
            const string scopedRoot = "TestOutput/CheckTests/scoped-root";
            const string scopedEnvironment = "TestOutput/CheckTests/scoped-env";
            const string scopedReport = "TestOutput/CheckTests/scoped-report";
            string testOutputPath = "TestOutput/4c-a/matrix/resource-matrix.json";

            Check(CheckTestEvidence.OutputRootOverride == null, "起点静态证据根应为 null");
            using (CheckTestEvidence.UseOutputRoot(scopedRoot))
            {
                Check(CheckTestEvidence.OutputRootOverride == scopedRoot, "using 内静态覆盖应生效");
                Check(CheckTestEvidence.ResolvePath(testOutputPath) == scopedRoot + "/4c-a/matrix/resource-matrix.json",
                    "静态覆盖应重写 TestOutput/ 前缀");
            }
            Check(CheckTestEvidence.OutputRootOverride == null, "静态覆盖 Dispose 后应恢复 null");
            Check(CheckTestEvidence.ResolvePath(testOutputPath) == testOutputPath,
                "静态覆盖恢复后 ResolvePath 应原样返回");

            using (CheckTestEvidence.UseOutputRoot(""))
            {
                Check(CheckTestEvidence.OutputRootOverride == null, "空静态覆盖应归一成 null");
            }

            Check(Environment.GetEnvironmentVariable(CheckTestEvidence.OutputRootEnvironmentVariable) == null,
                "起点环境变量证据根应为 null");
            using (CheckTestEvidence.UseOutputRootEnvironment(scopedEnvironment))
            {
                Check(Environment.GetEnvironmentVariable(CheckTestEvidence.OutputRootEnvironmentVariable) ==
                      scopedEnvironment,
                    "using 内环境变量覆盖应生效");
                Check(CheckTestEvidence.ResolvePath("TestOutput/x.log") == scopedEnvironment + "/x.log",
                    "环境变量覆盖应重写 TestOutput/ 前缀");
            }
            Check(Environment.GetEnvironmentVariable(CheckTestEvidence.OutputRootEnvironmentVariable) == null,
                "环境变量覆盖 Dispose 后应恢复 null");
            Check(CheckTestEvidence.ResolvePath("TestOutput/x.log") == "TestOutput/x.log",
                "环境变量覆盖恢复后 ResolvePath 应原样返回");

            using (ResourceMatrixScanner.UseReportFolder(scopedReport))
            {
                Check(ResourceMatrixScanner.ActiveReportFolder == scopedReport, "using 内报告目录覆盖应生效");
            }
            Check(ResourceMatrixScanner.ActiveReportFolder == ResourceMatrixScanner.ReportFolder,
                "报告目录覆盖 Dispose 后应回到 canonical");
        }

        static void MenuGuardClearsOverrides()
        {
            const string guardRoot = "TestOutput/CheckTests/guard-root";
            const string guardEnvironment = "TestOutput/CheckTests/guard-env";
            const string guardReport = "TestOutput/CheckTests/guard-report";

            using (CheckTestEvidence.UseOutputRoot(guardRoot))
            using (CheckTestEvidence.UseOutputRootEnvironment(guardEnvironment))
            using (ResourceMatrixScanner.UseReportFolder(guardReport))
            {
                string summary = EvidenceOutputScope.ClearForMenu(Tag);
                Check(!string.IsNullOrEmpty(summary) && summary.Contains(guardRoot) &&
                      summary.Contains(guardEnvironment) && summary.Contains(guardReport),
                    "菜单守卫应报出清掉的三个覆盖：" + (summary ?? "null"));
                Check(CheckTestEvidence.OutputRootOverride == null, "菜单守卫应清空静态证据根");
                Check(Environment.GetEnvironmentVariable(CheckTestEvidence.OutputRootEnvironmentVariable) == null,
                    "菜单守卫应清空环境变量证据根");
                Check(ResourceMatrixScanner.ActiveReportFolder == ResourceMatrixScanner.ReportFolder,
                    "菜单守卫清空报告目录后应回到 canonical");
            }

            Check(CheckTestEvidence.OutputRootOverride == null &&
                  Environment.GetEnvironmentVariable(CheckTestEvidence.OutputRootEnvironmentVariable) == null &&
                  ResourceMatrixScanner.ReportFolderOverride == null,
                "菜单守卫测试的作用域退出后覆盖仍应为 null");
        }

        static void PreflightEntryDoesNotInherit(string reportFolder)
        {
            using (CheckTestEvidence.UseOutputRoot("TestOutput/CheckTests/stale-root"))
            using (CheckTestEvidence.UseOutputRootEnvironment("TestOutput/CheckTests/stale-env"))
            using (ResourceMatrixScanner.UseReportFolder("TestOutput/CheckTests/stale-report"))
            {
                ResourceMatrixPreflightCheck.Result result = ResourceMatrixPreflightCheck.Run(reportFolder);
                Check(result != null, "只读矩阵入口应返回结果");
                Check(CheckTestEvidence.OutputRootOverride == null,
                    "只读矩阵入口应清掉静态证据根覆盖");
                Check(Environment.GetEnvironmentVariable(CheckTestEvidence.OutputRootEnvironmentVariable) == null,
                    "只读矩阵入口应清掉环境变量证据根覆盖");
                Check(ResourceMatrixScanner.ActiveReportFolder == ResourceMatrixScanner.ReportFolder,
                    "只读矩阵入口返回后报告目录应回到 canonical");
                Check(result != null && result.Summary.Contains(reportFolder),
                    "只读矩阵结果摘要应指向测试指定的报告目录");
                Check(File.Exists(reportFolder + "/resource-matrix.json") &&
                      File.Exists(reportFolder + "/resource-matrix.md") &&
                      File.Exists(reportFolder + "/resource-matrix.log"),
                    "只读矩阵应把报告写进测试指定目录：" + reportFolder);
            }
        }

        static void FullEntryDoesNotInherit(string reportFolder)
        {
            using (CheckTestEvidence.UseOutputRoot("TestOutput/CheckTests/stale-full-root"))
            using (CheckTestEvidence.UseOutputRootEnvironment("TestOutput/CheckTests/stale-full-env"))
            using (ResourceMatrixScanner.UseReportFolder("TestOutput/CheckTests/stale-full-report"))
            {
                ResourceMatrixFullCheck.FullResult result = ResourceMatrixFullCheck.Run(
                    new ResourceMatrixFullCheck.Options
                    {
                        IncludeProjectContent = false,
                        IncludeProjectShaders = false,
                        RunUiAudio = false,
                    }, reportFolder);
                Check(result != null, "full 入口应返回结果");
                Check(CheckTestEvidence.OutputRootOverride == null,
                    "full 入口应清掉静态证据根覆盖");
                Check(Environment.GetEnvironmentVariable(CheckTestEvidence.OutputRootEnvironmentVariable) == null,
                    "full 入口应清掉环境变量证据根覆盖");
                Check(ResourceMatrixScanner.ActiveReportFolder == ResourceMatrixScanner.ReportFolder,
                    "full 入口返回后报告目录应回到 canonical");
                Check(result != null && result.Imports != null && result.Imports.ScopeCount == 0,
                    "full 入口的空范围应只重导入 0 个文件");
                Check(result != null && result.MarkdownPath == reportFolder + "/resource-matrix-full.md" &&
                      File.Exists(result.MarkdownPath) && File.Exists(result.JsonPath) && File.Exists(result.LogPath),
                    "full 报告应写进测试指定目录：" + reportFolder);
            }
        }

        static void Check(bool condition, string message)
        {
            if (condition)
            {
                _pass++;
                return;
            }
            _fail++;
            Debug.LogError($"{Tag} FAIL: {message}");
        }
    }
}
