using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>batchmode 的 Resolve 入口：解析产品配置并原子写 raw/plan/report，返回退出码。</summary>
    public static class ProductBuildCli
    {
        public const string ResolveEntryPoint = "JunoFramework.EditorTools.ProductBuildCli.Resolve";
        public const string BuildEntryPoint = "JunoFramework.EditorTools.ProductBuildCli.Build";
        public const string PatchEntryPoint = "JunoFramework.EditorTools.ProductBuildCli.Patch";

        sealed class Options
        {
            public string ProductId;
            public string BuildTarget;
            public string PlanOut;
            public string RawOut;
            public string ReportOut;
            public string ModulesPath;
            public string ProjectRoot;
            public string Output;
            public bool Development;
            public bool LocalTest;
            public bool? StripL3;
        }

        /// <summary>Unity -executeMethod 入口；参数从命令行读取，不在 Editor 里直接调用。</summary>
        public static void Resolve()
        {
            int exitCode;
            try
            {
                exitCode = Execute(Environment.GetCommandLineArgs(), out _);
            }
            catch (Exception e)
            {
                Debug.LogError($"[ProductBuildCli] 未捕获异常：{e}");
                exitCode = 1;
            }
            Debug.Log($"[ProductBuildCli] exit {exitCode}");
            EditorApplication.Exit(exitCode);
        }

        /// <summary>batchmode 的产品构建入口（成功后 exit 0，失败 exit 1）。</summary>
        public static void Build()
        {
            int exitCode;
            try
            {
                exitCode = ExecuteBuild(Environment.GetCommandLineArgs(), out _);
            }
            catch (Exception e)
            {
                Debug.LogError($"[ProductBuildCli] Build 未捕获异常：{e}");
                exitCode = 1;
            }
            Debug.Log($"[ProductBuildCli] Build exit {exitCode}");
            EditorApplication.Exit(exitCode);
        }

        /// <summary>batchmode 的资源更新（ContentUpdate）入口；只对已出过基线/已有发版存档的产品。</summary>
        public static void Patch()
        {
            int exitCode;
            try
            {
                exitCode = ExecutePatch(Environment.GetCommandLineArgs(), out _);
            }
            catch (Exception e)
            {
                Debug.LogError($"[ProductBuildCli] Patch 未捕获异常：{e}");
                exitCode = 1;
            }
            Debug.Log($"[ProductBuildCli] Patch exit {exitCode}");
            EditorApplication.Exit(exitCode);
        }

        /// <summary>可测试的产品构建入口；不调用 EditorApplication.Exit。返回 0 成功，1 失败。</summary>
        public static int ExecuteBuild(string[] args, out string reportPath)
        {
            Options cli = Parse(args);
            reportPath = cli.ReportOut;
            BuildTarget? buildTarget;
            var validation = ValidateRunOptions(cli, patch: false, out buildTarget);
            if (validation.HasErrors)
            {
                DeleteOutputs(cli);
                LogReport(validation);
                TryWriteRunReport(cli, null, validation);
                return 1;
            }
            var result = ProductBuildRunner.Build(new ProductBuildOptions
            {
                ProductId = cli.ProductId,
                ExpectedBuildTarget = buildTarget,
                Development = cli.Development,
                LocalTest = cli.LocalTest,
                Output = cli.Output,
                PlanOut = cli.PlanOut,
                RawOut = cli.RawOut,
                ReportOut = cli.ReportOut,
                ResolveOptions = ResolveOptionsFor(cli),
            });
            if (!TryWriteRunReport(cli, result, null)) return 1;
            return result.Ok ? 0 : 1;
        }

        /// <summary>可测试的补丁构建入口；不调用 EditorApplication.Exit。返回 0 成功，1 失败。</summary>
        public static int ExecutePatch(string[] args, out string reportPath)
        {
            Options cli = Parse(args);
            reportPath = cli.ReportOut;
            BuildTarget? buildTarget;
            var validation = ValidateRunOptions(cli, patch: true, out buildTarget);
            if (validation.HasErrors)
            {
                DeleteOutputs(cli);
                LogReport(validation);
                TryWriteRunReport(cli, null, validation);
                return 1;
            }
            var result = ProductBuildRunner.Patch(new ProductBuildOptions
            {
                ProductId = cli.ProductId,
                ExpectedBuildTarget = buildTarget,
                Development = false,
                LocalTest = cli.LocalTest,
                PlanOut = cli.PlanOut,
                RawOut = cli.RawOut,
                ReportOut = cli.ReportOut,
                ResolveOptions = ResolveOptionsFor(cli),
            });
            if (!TryWriteRunReport(cli, result, null)) return 1;
            return result.Ok ? 0 : 1;
        }

        static ModuleResolveOptions ResolveOptionsFor(Options cli) => new ModuleResolveOptions
        {
            // 只有显式 -projectRoot 才覆盖；默认用 Application.dataPath/..，batchmode 的 cwd 不可靠。
            ProjectRoot = string.IsNullOrWhiteSpace(cli.ProjectRoot) ? null : cli.ProjectRoot,
            ModulesPath = string.IsNullOrWhiteSpace(cli.ModulesPath) ? JunoFrameworkModuleCatalog.ModulesPath : cli.ModulesPath,
            StripL3 = cli.StripL3,
        };

        static ResolutionReport ValidateRunOptions(Options cli, bool patch, out BuildTarget? buildTarget)
        {
            var report = new ResolutionReport();
            buildTarget = null;
            if (string.IsNullOrWhiteSpace(cli.ProductId))
                report.AddError(ResolutionRules.ProductMissing,
                    $"缺少 -productId；ProductBuildCli.{(patch ? "Patch" : "Build")} 必须指定产品。");
            if (string.IsNullOrWhiteSpace(cli.BuildTarget))
                report.AddError(ResolutionRules.BuildTarget, "缺少 -buildTarget；产品平台必须等于活动构建平台。");
            else if (!BuildPlanScope.TryParseTarget(cli.BuildTarget, out BuildTarget parsed))
                report.AddError(ResolutionRules.BuildTarget,
                    $"-buildTarget \"{cli.BuildTarget}\" 不是有效的 BuildTarget（只接受精确的枚举名）。");
            else
                buildTarget = parsed;
            if (string.IsNullOrWhiteSpace(cli.PlanOut))
                report.AddError(ResolutionRules.Schema, "缺少 -planOut；构建成功时必须写出 canonical plan。");
            if (string.IsNullOrWhiteSpace(cli.RawOut))
                report.AddError(ResolutionRules.Schema, "缺少 -rawOut；构建成功时必须写出 raw plan。");
            if (string.IsNullOrWhiteSpace(cli.ReportOut))
                report.AddError(ResolutionRules.Schema, "缺少 -reportOut；构建报告必须落盘。");
            if (cli.Development && cli.LocalTest)
                report.AddError("BUILD-OPTION", "-development 和 -localTest 不能同时为 true（开发包和本地测试正式包是两个口径）。");
            if (patch && cli.Development)
                report.AddError("BUILD-PATCH-DEVELOPMENT", "Patch 只对正式包；不能带 -development。");
            if (patch && !string.IsNullOrWhiteSpace(cli.Output))
                report.AddError("BUILD-PATCH-OUTPUT", "Patch 不出安装包，不能带 -output。");
            return report;
        }

        static bool TryWriteRunReport(Options cli, ProductBuildResult result, ResolutionReport validation)
        {
            if (string.IsNullOrWhiteSpace(cli.ReportOut))
            {
                Debug.LogError("[ProductBuildCli] 无法写构建报告：缺少 -reportOut。");
                return false;
            }
            var report = validation ?? result?.Report ?? new ResolutionReport();
            bool ok = result != null && result.Ok && !report.HasErrors;
            int exitCode = ok ? 0 : 1;
            var root = new JObject
            {
                ["schemaVersion"] = JunoFrameworkModuleCatalog.SchemaVersion,
                ["ok"] = ok,
                ["status"] = ok ? "ok" : "failed",
                ["exitCode"] = exitCode,
                ["operation"] = result?.Operation ?? (validation != null ? "validation" : "build"),
                ["productId"] = cli.ProductId ?? "",
                ["buildTarget"] = cli.BuildTarget ?? "",
                ["development"] = cli.Development,
                ["localTest"] = cli.LocalTest,
                ["output"] = cli.Output ?? "",
                ["planOut"] = cli.PlanOut ?? "",
                ["rawOut"] = cli.RawOut ?? "",
                ["reportOut"] = cli.ReportOut ?? "",
                ["planWritten"] = BuildPaths.Exists(cli.PlanOut),
                ["rawWritten"] = BuildPaths.Exists(cli.RawOut),
                ["distributionSource"] = result?.Plan?.DistributionSource ?? "",
                ["buildResult"] = result?.BuildReport?.summary.result.ToString() ?? "",
                ["outputPath"] = result?.OutputPath ?? "",
                ["durationSeconds"] = result?.DurationSeconds ?? 0,
                ["baselineDir"] = result?.BaselineDir ?? "",
                ["artifactManifest"] = result?.ArtifactManifestPath ?? "",
                ["patchManifest"] = result?.PatchManifestPath ?? "",
                ["artifacts"] = ArtifactArray(result?.Artifacts),
                ["errors"] = IssueArray(report.Errors),
                ["warnings"] = IssueArray(report.Warnings),
            };
            try
            {
                WriteAtomic(cli.ReportOut, root.ToString(Formatting.Indented).Replace("\r\n", "\n") + "\n");
                LogReport(report);
                return true;
            }
            catch (Exception e)
            {
                Debug.LogError($"[ProductBuildCli] 写构建报告 {cli.ReportOut} 失败：{e.Message}");
                return false;
            }
        }

        static JArray ArtifactArray(System.Collections.Generic.IReadOnlyList<BuildArtifactAudit.Artifact> artifacts)
        {
            var array = new JArray();
            if (artifacts == null) return array;
            foreach (var artifact in artifacts)
                array.Add(new JObject
                {
                    ["path"] = artifact.Path,
                    ["kind"] = artifact.Kind,
                    ["size"] = artifact.Size,
                    ["sha256"] = artifact.Sha256,
                });
            return array;
        }

        /// <summary>可测试的执行入口；不调用 EditorApplication.Exit。返回 0 成功，1 失败。</summary>
        public static int Execute(string[] args, out string reportPath)
        {
            Options cli = Parse(args);
            reportPath = cli.ReportOut;
            var resolveOptions = new ModuleResolveOptions
            {
                // 只有显式 -projectRoot 才覆盖；默认用 Application.dataPath/..，batchmode 的 cwd 不可靠。
                ProjectRoot = string.IsNullOrWhiteSpace(cli.ProjectRoot) ? null : cli.ProjectRoot,
                ModulesPath = string.IsNullOrWhiteSpace(cli.ModulesPath)
                    ? JunoFrameworkModuleCatalog.ModulesPath
                    : cli.ModulesPath,
                StripL3 = cli.StripL3,
            };

            var argumentReport = new ResolutionReport();
            bool argumentsOk = true;
            BuildTarget? buildTarget = null;
            if (string.IsNullOrWhiteSpace(cli.ProductId))
            {
                argumentReport.AddError(ResolutionRules.ProductMissing,
                    "缺少 -productId；ProductBuildCli.Resolve 必须指定产品。");
                argumentsOk = false;
            }
            if (string.IsNullOrWhiteSpace(cli.BuildTarget))
            {
                argumentReport.AddError(ResolutionRules.BuildTarget,
                    "缺少 -buildTarget；产品平台必须等于活动构建平台。");
                argumentsOk = false;
            }
            else if (!BuildPlanScope.TryParseTarget(cli.BuildTarget, out BuildTarget parsed))
            {
                argumentReport.AddError(ResolutionRules.BuildTarget,
                    $"-buildTarget \"{cli.BuildTarget}\" 不是有效的 BuildTarget（只接受精确的枚举名）。");
                argumentsOk = false;
            }
            else
            {
                buildTarget = parsed;
            }
            if (string.IsNullOrWhiteSpace(cli.PlanOut))
            {
                argumentReport.AddError(ResolutionRules.Schema, "缺少 -planOut；成功时必须写出 canonical plan。");
                argumentsOk = false;
            }
            if (string.IsNullOrWhiteSpace(cli.RawOut))
            {
                argumentReport.AddError(ResolutionRules.Schema, "缺少 -rawOut；成功时必须写出 raw plan。");
                argumentsOk = false;
            }
            if (string.IsNullOrWhiteSpace(cli.ReportOut))
            {
                argumentReport.AddError(ResolutionRules.Schema, "缺少 -reportOut；解析报告必须落盘。");
                argumentsOk = false;
            }

            if (!argumentsOk)
            {
                DeleteOutputs(cli);
                LogReport(argumentReport);
                TryWriteReport(cli, false, 1, argumentReport, false, false, null);
                return 1;
            }

            resolveOptions.ExpectedBuildTarget = buildTarget;
            ResolutionResult result;
            try
            {
                result = ModuleResolver.ResolveProduct(cli.ProductId, resolveOptions);
            }
            catch (Exception e)
            {
                var report = new ResolutionReport();
                report.AddError(ResolutionRules.Schema, $"解析时出现未捕获异常：{e.Message}");
                DeleteOutputs(cli);
                LogReport(report);
                TryWriteReport(cli, false, 1, report, false, false, null);
                return 1;
            }

            if (!result.Ok)
            {
                DeleteOutputs(cli);
                LogReport(result.Report);
                TryWriteReport(cli, false, 1, result.Report, false, false, null);
                return 1;
            }

            try
            {
                string rawJson = result.RawPlan.ToJson();
                string planJson = result.Plan.ToJson();
                WriteAtomic(cli.RawOut, rawJson);
                WriteAtomic(cli.PlanOut, planJson);
                LogReport(result.Report);
                if (!TryWriteReport(cli, true, 0, result.Report, true, true, result.Plan.DistributionSource))
                {
                    DeleteOutputs(cli);
                    return 1;
                }
                Debug.Log($"[ProductBuildCli] product={cli.ProductId} platform={cli.BuildTarget} " +
                          $"plan={cli.PlanOut} raw={cli.RawOut}");
                return 0;
            }
            catch (Exception e)
            {
                var report = new ResolutionReport();
                report.AddError(ResolutionRules.Schema, $"写输出失败：{e.Message}");
                DeleteOutputs(cli);
                LogReport(report);
                TryWriteReport(cli, false, 1, report, false, false, null);
                return 1;
            }
        }

        static Options Parse(string[] args)
        {
            var options = new Options();
            if (args == null) return options;
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "-productId":
                        options.ProductId = Next(args, ref i);
                        break;
                    case "-buildTarget":
                        options.BuildTarget = Next(args, ref i);
                        break;
                    case "-planOut":
                        options.PlanOut = Next(args, ref i);
                        break;
                    case "-rawOut":
                        options.RawOut = Next(args, ref i);
                        break;
                    case "-reportOut":
                        options.ReportOut = Next(args, ref i);
                        break;
                    case "-modulesPath":
                        options.ModulesPath = Next(args, ref i);
                        break;
                    case "-projectRoot":
                        options.ProjectRoot = Next(args, ref i);
                        break;
                    case "-output":
                        options.Output = Next(args, ref i);
                        break;
                    case "-development":
                        if (i + 1 < args.Length && bool.TryParse(args[i + 1], out bool development))
                        {
                            options.Development = development;
                            i++;
                        }
                        else
                        {
                            options.Development = true;
                        }
                        break;
                    case "-localTest":
                        if (i + 1 < args.Length && bool.TryParse(args[i + 1], out bool localTest))
                        {
                            options.LocalTest = localTest;
                            i++;
                        }
                        else
                        {
                            options.LocalTest = true;
                        }
                        break;
                    case "-stripL3":
                        if (i + 1 < args.Length && bool.TryParse(args[i + 1], out bool strip))
                        {
                            options.StripL3 = strip;
                            i++;
                        }
                        else
                        {
                            options.StripL3 = true;
                        }
                        break;
                }
            }
            return options;
        }

        static string Next(string[] args, ref int index)
        {
            if (index + 1 >= args.Length) return null;
            string value = args[index + 1];
            if (value.StartsWith("-", StringComparison.Ordinal)) return null;
            index++;
            return value;
        }

        static void LogReport(ResolutionReport report)
        {
            foreach (ResolutionIssue issue in report.Errors)
                Debug.LogError($"[ProductBuildCli] {issue.RuleId}: {issue.Message}");
            foreach (ResolutionIssue issue in report.Warnings)
                Debug.LogWarning($"[ProductBuildCli] {issue.RuleId}: {issue.Message}");
        }

        static bool TryWriteReport(Options cli, bool ok, int exitCode, ResolutionReport report,
            bool planWritten, bool rawWritten, string distributionSource)
        {
            if (string.IsNullOrWhiteSpace(cli.ReportOut))
            {
                Debug.LogError("[ProductBuildCli] 无法写报告：缺少 -reportOut。");
                return false;
            }
            try
            {
                WriteAtomic(cli.ReportOut, BuildReportJson(cli, ok, exitCode, report, planWritten, rawWritten,
                    distributionSource));
                return true;
            }
            catch (Exception e)
            {
                Debug.LogError($"[ProductBuildCli] 写报告 {cli.ReportOut} 失败：{e.Message}");
                return false;
            }
        }

        static string BuildReportJson(Options cli, bool ok, int exitCode, ResolutionReport report,
            bool planWritten, bool rawWritten, string distributionSource)
        {
            var root = new JObject
            {
                ["schemaVersion"] = JunoFrameworkModuleCatalog.SchemaVersion,
                ["ok"] = ok,
                ["exitCode"] = exitCode,
                ["productId"] = cli.ProductId ?? "",
                ["buildTarget"] = cli.BuildTarget ?? "",
                ["stripL3"] = EffectiveStripL3(cli),
                ["planOut"] = cli.PlanOut ?? "",
                ["rawOut"] = cli.RawOut ?? "",
                ["planWritten"] = planWritten,
                ["rawWritten"] = rawWritten,
                ["distributionSource"] = distributionSource ?? "",
                ["errors"] = IssueArray(report.Errors),
                ["warnings"] = IssueArray(report.Warnings),
            };
            string json = root.ToString(Formatting.Indented);
            return json.Replace("\r\n", "\n") + "\n";
        }

        static bool EffectiveStripL3(Options cli)
        {
            if (cli.StripL3.HasValue) return cli.StripL3.Value;
#if JUNOFRAMEWORK_L3_STRIP
            return true;
#else
            return false;
#endif
        }

        static JArray IssueArray(System.Collections.Generic.IReadOnlyList<ResolutionIssue> issues)
        {
            var array = new JArray();
            foreach (ResolutionIssue issue in issues) array.Add(JObject.FromObject(issue));
            return array;
        }

        static void DeleteOutputs(Options cli)
        {
            Delete(cli.PlanOut);
            Delete(cli.RawOut);
        }

        static void Delete(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                // G6-S19：相对路径按项目根解析（见 WriteAtomic）。
                string full = BuildPaths.Resolve(path);
                if (File.Exists(full)) File.Delete(full);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[ProductBuildCli] 删除旧计划 {path} 失败：{e.Message}");
            }
        }

        /// <summary>
        /// 先写同目录临时文件再替换，失败不留下半个计划；UTF-8 无 BOM、LF。
        /// G6-S19：相对路径按项目根（<see cref="BuildPaths.ProjectRoot"/>）解析，不按进程 cwd
        /// （batchmode 从别处启动时 cwd 不可靠，和 -modulesPath 的口径一致）。
        /// </summary>
        internal static void WriteAtomic(string path, string content)
        {
            string fullPath = BuildPaths.Resolve(path);
            string directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            string temp = fullPath + ".tmp";
            try
            {
                File.WriteAllText(temp, content, new UTF8Encoding(false));
                if (File.Exists(fullPath)) File.Replace(temp, fullPath, null);
                else File.Move(temp, fullPath);
            }
            finally
            {
                if (File.Exists(temp))
                {
                    try { File.Delete(temp); }
                    catch (IOException) { }
                }
            }
        }
    }
}
