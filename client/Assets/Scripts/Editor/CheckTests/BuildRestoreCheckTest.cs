using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HybridCLR.Editor.Settings;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.Build;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// G6 S17/S19 的正反例：构建状态恢复失败要让构建失败退出，CLI 输出路径按项目根解析。
    /// S17：Hosting 逐服务收集恢复失败（首个失败不跳过后续），宏/Android/PlayerBuild 状态各有失败注入。
    /// S19：ProductBuildCli 的 -planOut/-rawOut/-reportOut 相对路径按项目根解析，不按进程 cwd。
    /// N3：CodeBuild 的清理/Development/HybridCLR 恢复失败要汇总成 RestoreProblem + BUILD-RESTORE（Dispose 不抛）。
    /// 结果看 [BuildRestoreCheckTest] 日志（最后一行是 PASS / FAIL 数）。
    /// </summary>
    public static class BuildRestoreCheckTest
    {
        const string Tag = "[BuildRestoreCheckTest]";
        const string TempRoot = "Temp/JunoFramework/BuildRestoreCheckTest";
        static int _pass, _fail;
        static readonly List<string> _failed = new List<string>();

        /// <summary>跑完全部正反例并返回摘要（控制台日志可能被 MCP/domain reload 清掉，调用方以返回值核对）。</summary>
        public static string Run()
        {
            _pass = _fail = 0;
            _failed.Clear();
            try
            {
                Cleanup();
                CheckHostingRestoreCollectsAllFailures();
                CheckHostingSaveFailure();
                CheckDefineRestoreFailure();
                CheckAndroidRestoreFailure();
                CheckPlayerBuildRestoreReporting();
                CheckCodeBuildRestoreReporting();
                CheckCliPathsFromForeignCwd();
            }
            catch (Exception e)
            {
                Fail($"测试自身异常：{e}");
            }
            finally
            {
                BuildPlanScope.RestoreFailureForTest = null;
                CodeBuild.RestoreFailureForTest = null;
                Cleanup();
            }
            Debug.Log($"{Tag} 完成：PASS {_pass} / FAIL {_fail}");
            return _fail == 0
                ? $"{Tag} PASS {_pass} / FAIL 0"
                : $"{Tag} PASS {_pass} / FAIL {_fail}；失败：{string.Join("；", _failed)}";
        }

        sealed class FakeServiceRoots : ProductBuildRunner.AddressablesHostingScope.IServiceRoots
        {
            public string Key { get; }
            public bool ThrowOnRestore;
            public int Attempts;
            public bool Restored;

            public FakeServiceRoots(string key)
            {
                Key = key;
            }

            public bool Restore(IReadOnlyList<string> wanted)
            {
                Attempts++;
                if (ThrowOnRestore) throw new InvalidOperationException("模拟 Hosting 服务恢复失败");
                Restored = true;
                return true;
            }
        }

        static void CheckHostingRestoreCollectsAllFailures()
        {
            var first = new FakeServiceRoots("first") { ThrowOnRestore = true };
            var second = new FakeServiceRoots("second");
            var roots = new Dictionary<string, List<string>>
            {
                ["first"] = new List<string> { "TestOutput/BuildRestore/First" },
                ["second"] = new List<string> { "TestOutput/BuildRestore/Second" },
            };
            int saves = 0;
            var scope = ProductBuildRunner.AddressablesHostingScope.CreateForTest(
                new ProductBuildRunner.AddressablesHostingScope.IServiceRoots[] { first, second },
                roots, () => saves++);
            scope.Dispose(); // 不许抛异常：失败要汇总，不能让构建在 Dispose 里崩掉
            Check(scope.RestoreProblem != null, "S17 Hosting 恢复失败记录到 RestoreProblem");
            Check(scope.RestoreProblem != null && scope.RestoreProblem.Contains("first") &&
                  !scope.RestoreProblem.Contains("second"),
                "S17 Hosting 第一个服务失败不会跳过后续服务");
            Check(second.Attempts == 1 && second.Restored, "S17 Hosting 后续服务确实执行了还原");
            Check(saves == 1, "S17 Hosting 服务恢复失败后仍落盘一次");

            var cleanService = new FakeServiceRoots("clean");
            var clean = ProductBuildRunner.AddressablesHostingScope.CreateForTest(
                new ProductBuildRunner.AddressablesHostingScope.IServiceRoots[] { cleanService },
                new Dictionary<string, List<string>> { ["clean"] = new List<string> { "TestOutput/BuildRestore/Clean" } },
                () => { });
            clean.Dispose();
            Check(clean.RestoreProblem == null, "S17 Hosting 正常还原时 RestoreProblem 为空");
        }

        static void CheckHostingSaveFailure()
        {
            var service = new FakeServiceRoots("only");
            var scope = ProductBuildRunner.AddressablesHostingScope.CreateForTest(
                new ProductBuildRunner.AddressablesHostingScope.IServiceRoots[] { service },
                new Dictionary<string, List<string>> { ["only"] = new List<string> { "TestOutput/BuildRestore/Only" } },
                () => throw new IOException("模拟保存失败"));
            scope.Dispose();
            Check(scope.RestoreProblem != null && scope.RestoreProblem.Contains("保存"),
                "S17 Hosting 落盘失败也记录到 RestoreProblem");
            Check(service.Restored, "S17 Hosting 落盘失败前服务已还原");
        }

        static void CheckDefineRestoreFailure()
        {
            var target = EditorUserBuildSettings.activeBuildTarget;
            var named = NamedBuildTarget.FromBuildTargetGroup(BuildPipeline.GetBuildTargetGroup(target));
            string before = PlayerSettings.GetScriptingDefineSymbols(named) ?? "";
            string define = "JUNOFRAMEWORK_PRODUCT_RESTORE_CHECK_" + DateTime.UtcNow.Ticks;
            var plan = Plan(target.ToString(), "Mono", BuildPlanScope.UpdateNone);
            plan.Defines = new List<string> { define };
            try
            {
                var scope = BuildPlanScope.Enter(plan, false, false, null, out string problem);
                Check(scope != null, $"S17 宏还原失败注入：进入 scope{(problem != null ? "：" + problem : "")}");
                if (scope == null) return;
                BuildPlanScope.RestoreFailureForTest = () =>
                    throw new InvalidOperationException("模拟宏还原失败");
                scope.Dispose();
                Check(scope.RestoreProblem != null && scope.RestoreProblem.Contains("模拟宏还原失败"),
                    "S17 PlayerSettings 宏还原失败记录到 RestoreProblem");
            }
            finally
            {
                BuildPlanScope.RestoreFailureForTest = null;
                PlayerSettings.SetScriptingDefineSymbols(named, before);
                AssetDatabase.SaveAssets();
            }
            Check((PlayerSettings.GetScriptingDefineSymbols(named) ?? "") == before,
                "S17 宏还原失败注入后测试已把宏恢复原样");
        }

        sealed class FakeAndroidStore : ProductBuildRunner.IAndroidSettingsStore
        {
            public bool FailWrites;
            ScriptingImplementation _backend;
            AndroidArchitecture _architectures;
            bool _appBundle;

            public FakeAndroidStore(ScriptingImplementation backend, AndroidArchitecture architectures, bool appBundle)
            {
                _backend = backend;
                _architectures = architectures;
                _appBundle = appBundle;
            }

            public ScriptingImplementation Backend
            {
                get => _backend;
                set
                {
                    if (FailWrites) throw new InvalidOperationException("模拟 Android backend 还原失败");
                    _backend = value;
                }
            }

            public AndroidArchitecture Architectures
            {
                get => _architectures;
                set
                {
                    if (FailWrites) throw new InvalidOperationException("模拟 Android architectures 还原失败");
                    _architectures = value;
                }
            }

            public bool BuildAppBundle
            {
                get => _appBundle;
                set
                {
                    if (FailWrites) throw new InvalidOperationException("模拟 Android buildAppBundle 还原失败");
                    _appBundle = value;
                }
            }
        }

        static void CheckAndroidRestoreFailure()
        {
            var plan = Plan("Android", "IL2CPP", BuildPlanScope.UpdateResources);
            var store = new FakeAndroidStore(ScriptingImplementation.Mono2x, AndroidArchitecture.ARMv7, true);
            var report = new ResolutionReport();
            var scope = ProductBuildRunner.AndroidSettingsScope.ApplyIfNeeded(BuildTarget.Android, plan, report, store);
            Check(scope != null && !report.HasErrors, "S17 Android 设置正常应用");
            if (scope == null) return;
            store.FailWrites = true;
            scope.Dispose(); // 不许抛异常：失败要汇总
            Check(scope.RestoreProblem != null && scope.RestoreProblem.Contains("backend") &&
                  scope.RestoreProblem.Contains("architectures") && scope.RestoreProblem.Contains("buildAppBundle"),
                "S17 Android 三项还原失败都记录到 RestoreProblem");
            store.FailWrites = false;
            store.Backend = ScriptingImplementation.Mono2x;
            store.Architectures = AndroidArchitecture.ARMv7;
            store.BuildAppBundle = true;
            Check(store.Backend == ScriptingImplementation.Mono2x &&
                  store.Architectures == AndroidArchitecture.ARMv7 && store.BuildAppBundle,
                "S17 Android 失败注入后测试已把替身恢复原样");
        }

        static void CheckPlayerBuildRestoreReporting()
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
            {
                Fail("S17 PlayerBuild 状态核对：找不到 Addressables 设置");
                return;
            }
            var okReport = new ResolutionReport();
            ProductBuildRunner.VerifyPlayerBuildRestore(settings, settings.activeProfileId,
                PlayerSettings.enableFrameTimingStats, okReport);
            Check(!okReport.HasErrors, "S17 PlayerBuild 状态未变时核对不报错");
            var badReport = new ResolutionReport();
            ProductBuildRunner.VerifyPlayerBuildRestore(settings, settings.activeProfileId + "-wrong",
                !PlayerSettings.enableFrameTimingStats, badReport);
            Check(badReport.Errors.Count(issue => issue.RuleId == "BUILD-RESTORE") == 2,
                "S17 activeProfile/frameTiming 还原不一致各汇总为 BUILD-RESTORE");
        }

        static void CheckCodeBuildRestoreReporting()
        {
            var target = EditorUserBuildSettings.activeBuildTarget;
            bool developmentBefore = EditorUserBuildSettings.development;
            bool hybridEnableBefore = HybridCLRSettings.Instance.enable;
            string hybridBefore = EditorJsonUtility.ToJson(HybridCLRSettings.Instance);
            try
            {
                // 正例 1（红→绿）：三步（清理/Development/HybridCLR）都注入失败。
                // 旧的 Dispose 会把 Development/HybridCLR 的异常抛出 using（变成 BUILD-EXCEPTION），也不记录 RestoreProblem；
                // 修好后 Dispose 不抛、三步都汇总进 RestoreProblem，runner 汇总成 BUILD-RESTORE、CLI exit 1。
                EditorUserBuildSettings.development = developmentBefore;
                HybridCLRSettings.Instance.enable = hybridEnableBefore;
                CodeBuild.RestoreFailureForTest = step => throw new InvalidOperationException($"模拟 {step} 还原失败");
                var failing = new CodeBuild.Session(target, !developmentBefore, codeHot: false);
                EditorUserBuildSettings.development = !developmentBefore;
                HybridCLRSettings.Instance.enable = !hybridEnableBefore;
                bool threw = false;
                try
                {
                    failing.Dispose(); // 不许抛异常：恢复失败要汇总，不能让 using 变成 BUILD-EXCEPTION
                }
                catch (Exception e)
                {
                    threw = true;
                    Debug.LogWarning($"{Tag} N3 CodeBuild Dispose 抛出：{e.GetType().Name}：{e.Message}");
                }
                Check(!threw, "N3 CodeBuild 恢复失败时 Dispose 不抛异常");
                Check(failing.RestoreProblem != null &&
                      failing.RestoreProblem.Contains("清理生成的代码文件") &&
                      failing.RestoreProblem.Contains("Development 勾选") &&
                      failing.RestoreProblem.Contains("HybridCLR 设置"),
                    "N3 CodeBuild 三步恢复失败都汇总到 RestoreProblem");
                Check(failing.RestoreProblem != null && CodeBuild.LastRestoreProblem == failing.RestoreProblem,
                    "N3 CodeBuild 最近一次恢复问题同步到 LastRestoreProblem");
                var report = new ResolutionReport();
                ProductBuildRunner.AddCodeBuildRestoreProblem(report);
                Check(report.Errors.Count(issue => issue.RuleId == "BUILD-RESTORE") == 1 &&
                      report.Errors.Any(issue => issue.RuleId == "BUILD-RESTORE" && issue.Message.Contains("CodeBuild")),
                    "N3 CodeBuild 恢复失败汇总为 BUILD-RESTORE");
                var result = new ProductBuildResult { Report = report, Ok = !report.HasErrors };
                Check(result.ExitCode == 1, "N3 CodeBuild 恢复失败让构建结果 exit 1");

                // 正例 2：只有清理失败时，不跳过后面的 Development/HybridCLR 还原。
                EditorUserBuildSettings.development = developmentBefore;
                HybridCLRSettings.Instance.enable = hybridEnableBefore;
                CodeBuild.RestoreFailureForTest = step =>
                {
                    if (step == "cleanup") throw new InvalidOperationException("模拟 cleanup 还原失败");
                };
                var cleanupOnly = new CodeBuild.Session(target, !developmentBefore, codeHot: false);
                EditorUserBuildSettings.development = !developmentBefore;
                HybridCLRSettings.Instance.enable = !hybridEnableBefore;
                cleanupOnly.Dispose();
                Check(cleanupOnly.RestoreProblem != null && cleanupOnly.RestoreProblem.Contains("清理生成的代码文件") &&
                      !cleanupOnly.RestoreProblem.Contains("Development 勾选") && !cleanupOnly.RestoreProblem.Contains("HybridCLR 设置"),
                    "N3 只有清理失败时 RestoreProblem 不误报其它步骤");
                Check(EditorUserBuildSettings.development == developmentBefore,
                    "N3 清理失败不会跳过 Development 勾选还原");
                Check(HybridCLRSettings.Instance.enable == hybridEnableBefore,
                    "N3 清理失败不会跳过 HybridCLR 设置还原");

                // 正例 3：正常释放，不留下 RestoreProblem/BUILD-RESTORE（放在最后，清掉静态状态）。
                CodeBuild.RestoreFailureForTest = null;
                EditorUserBuildSettings.development = developmentBefore;
                HybridCLRSettings.Instance.enable = hybridEnableBefore;
                var clean = new CodeBuild.Session(target, developmentBefore, codeHot: false);
                clean.Dispose();
                Check(clean.RestoreProblem == null, "N3 CodeBuild 正常释放时 RestoreProblem 为空");
                Check(CodeBuild.LastRestoreProblem == null, "N3 CodeBuild 正常释放后 LastRestoreProblem 为空");
                var cleanReport = new ResolutionReport();
                ProductBuildRunner.AddCodeBuildRestoreProblem(cleanReport);
                Check(!cleanReport.HasErrors, "N3 CodeBuild 正常释放不产生 BUILD-RESTORE");
            }
            finally
            {
                CodeBuild.RestoreFailureForTest = null;
                EditorUserBuildSettings.development = developmentBefore;
                EditorJsonUtility.FromJsonOverwrite(hybridBefore, HybridCLRSettings.Instance);
                HybridCLRSettings.Save();
                AssetDatabase.SaveAssets();
            }
        }

        static void CheckCliPathsFromForeignCwd()
        {
            var target = EditorUserBuildSettings.activeBuildTarget;
            string productId = target switch
            {
                BuildTarget.StandaloneWindows64 => "offline-windows",
                BuildTarget.Android => "online-android",
                BuildTarget.WebGL => "online-webgl",
                _ => null,
            };
            if (productId == null)
            {
                Fail($"S19 当前平台 {target} 没有可解析的产品");
                return;
            }
            string before = Directory.GetCurrentDirectory();
            string foreign = Path.Combine(Path.GetTempPath(), "JunoFramework_CliCwd_" + DateTime.UtcNow.Ticks);
            Directory.CreateDirectory(foreign);
            string relPlan = TempRoot + "/cli/plan.json";
            string relRaw = TempRoot + "/cli/raw.json";
            string absReport = Path.Combine(foreign, "report.json");
            try
            {
                Directory.SetCurrentDirectory(foreign);
                int exit = ProductBuildCli.Execute(new[]
                {
                    "-productId", productId,
                    "-buildTarget", target.ToString(),
                    "-planOut", relPlan,
                    "-rawOut", relRaw,
                    "-reportOut", absReport,
                }, out string reportPath);
                Check(exit == 0, $"S19 从项目外 cwd 调 Resolve 成功（exit={exit}）");
                string planFull = BuildPaths.Resolve(relPlan);
                string rawFull = BuildPaths.Resolve(relRaw);
                Check(File.Exists(planFull) && File.Exists(rawFull),
                    $"S19 相对 -planOut/-rawOut 落到项目根（{BuildPaths.Relative(planFull)}）");
                Check(File.Exists(absReport), "S19 显式绝对 -reportOut 原样落盘");
                Check(!File.Exists(Path.Combine(foreign, relPlan.Replace('/', Path.DirectorySeparatorChar))),
                    "S19 相对路径没有按进程 cwd 落盘");
                if (File.Exists(absReport))
                {
                    string json = File.ReadAllText(absReport);
                    Check(json.Contains("\"ok\": true") && json.Contains("\"planWritten\": true") &&
                          json.Contains("\"rawWritten\": true"),
                        "S19 报告按项目根路径核对 planWritten/rawWritten 为 true");
                }
                Check(reportPath == absReport, "S19 返回的 reportPath 是传入的报告路径");
            }
            finally
            {
                Directory.SetCurrentDirectory(before);
                try
                {
                    if (Directory.Exists(foreign)) Directory.Delete(foreign, true);
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"{Tag} 清理 cwd 临时目录失败：{e.Message}");
                }
            }
        }

        static BuildPlan Plan(string platform, string backend, string update) => new BuildPlan
        {
            PlanKind = BuildPlan.ProductKind,
            Product = new BuildPlanProduct
            {
                Id = "restore-check",
                Platform = platform,
                ScriptingBackend = backend,
                Distribution = platform == "Android" ? "Mobile" : platform == "WebGL" ? "Web" : "Standalone",
                Update = update,
            },
            Groups = new BuildPlanGroups(),
            Defines = new List<string>(),
        };

        static void Cleanup()
        {
            try
            {
                string temp = BuildPaths.Resolve(TempRoot);
                if (Directory.Exists(temp)) Directory.Delete(temp, true);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"{Tag} 清理临时目录失败：{e.Message}");
            }
        }

        static void Check(bool ok, string what)
        {
            if (ok)
            {
                _pass++;
                Debug.Log($"{Tag} PASS {what}");
            }
            else
            {
                _fail++;
                _failed.Add(what);
                Debug.LogError($"{Tag} FAIL {what}");
            }
        }

        static void Fail(string what) => Check(false, what);
    }

    /// <summary>
    /// 出包菜单 → 产品 id 显式映射的 CheckTest（旧分发收口证据入口）。
    /// 表驱动枚举 11 个出包菜单（JunoFrameworkTools 的 build.*），逐个断言 Tool.ProductId、菜单路径、平台，
    /// 再用 ModuleResolver 真实解析产品，断言计划里的 product id/platform 与菜单绑定一致。
    /// 菜单显式绑定产品 id，出来的仍是同样的四个产品。
    /// 不注册常驻 test.* 工具（只服务一次证据，见 CheckTestEvidence 注释）；用 execute_code 直接调 Run()，
    /// 结果看 [BuildMenuProductsCheckTest] 日志和 TestOutput/legacy/L01/menu-product-checktest.log。
    /// </summary>
    public static class BuildMenuProductsCheckTest
    {
        const string Tag = "[BuildMenuProductsCheckTest]";
        const string EvidencePath = "TestOutput/legacy/L01/menu-product-checktest.log";
        static int _pass, _fail;

        sealed class ExpectedMenu
        {
            public string Id;
            public string Menu;
            public string ProductId;
            public BuildTarget Target;
        }

        // 与 JunoFrameworkTools.CreateTools 的 11 个 Build(...) 调用逐项对应；改菜单映射时两边一起改。
        static readonly ExpectedMenu[] ExpectedMenus =
        {
            new ExpectedMenu
            {
                Id = "build.windows.dev", Menu = JunoFrameworkTools.MenuBuildWindowsDev,
                ProductId = "online-windows", Target = BuildTarget.StandaloneWindows64,
            },
            new ExpectedMenu
            {
                Id = "build.windows.dev.offline", Menu = JunoFrameworkTools.MenuBuildWindowsDevOffline,
                ProductId = "offline-windows", Target = BuildTarget.StandaloneWindows64,
            },
            new ExpectedMenu
            {
                Id = "build.android.dev", Menu = JunoFrameworkTools.MenuBuildAndroidDev,
                ProductId = "online-android", Target = BuildTarget.Android,
            },
            new ExpectedMenu
            {
                Id = "build.webgl.dev", Menu = JunoFrameworkTools.MenuBuildWebGLDev,
                ProductId = "online-webgl", Target = BuildTarget.WebGL,
            },
            new ExpectedMenu
            {
                Id = "build.windows.local", Menu = JunoFrameworkTools.MenuBuildWindowsLocal,
                ProductId = "online-windows", Target = BuildTarget.StandaloneWindows64,
            },
            new ExpectedMenu
            {
                Id = "build.windows.local.offline", Menu = JunoFrameworkTools.MenuBuildWindowsLocalOffline,
                ProductId = "offline-windows", Target = BuildTarget.StandaloneWindows64,
            },
            new ExpectedMenu
            {
                Id = "build.android.local", Menu = JunoFrameworkTools.MenuBuildAndroidLocal,
                ProductId = "online-android", Target = BuildTarget.Android,
            },
            new ExpectedMenu
            {
                Id = "build.webgl.local", Menu = JunoFrameworkTools.MenuBuildWebGLLocal,
                ProductId = "online-webgl", Target = BuildTarget.WebGL,
            },
            new ExpectedMenu
            {
                Id = "build.windows.release", Menu = JunoFrameworkTools.MenuBuildWindowsRelease,
                ProductId = "online-windows", Target = BuildTarget.StandaloneWindows64,
            },
            new ExpectedMenu
            {
                Id = "build.android.release", Menu = JunoFrameworkTools.MenuBuildAndroidRelease,
                ProductId = "online-android", Target = BuildTarget.Android,
            },
            new ExpectedMenu
            {
                Id = "build.webgl.release", Menu = JunoFrameworkTools.MenuBuildWebGLRelease,
                ProductId = "online-webgl", Target = BuildTarget.WebGL,
            },
        };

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
                MenuMappingCases();
            }
            catch (Exception e)
            {
                _fail++;
                Debug.LogError($"{Tag} FAIL: 未捕获异常 {e}");
            }

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        static void MenuMappingCases()
        {
            Check(ExpectedMenus.Length == 11, $"期望表列出 11 个出包菜单（实际 {ExpectedMenus.Length}）");
            Check(ExpectedMenus.Select(item => item.Id).Distinct().Count() == ExpectedMenus.Length,
                "期望表的菜单 id 无重复");
            Check(ExpectedMenus.Select(item => item.Menu).Distinct().Count() == ExpectedMenus.Length,
                "期望表的菜单路径无重复");

            List<JunoFrameworkTools.Tool> buildTools = JunoFrameworkTools.All
                .Where(tool => tool.Id.StartsWith("build.", StringComparison.Ordinal))
                .ToList();
            Check(buildTools.Count == 11, $"JunoFrameworkTools 正好有 11 个 build.* 出包工具（实际 {buildTools.Count}）");

            var resolvedProducts = new HashSet<string>(StringComparer.Ordinal);
            foreach (ExpectedMenu expected in ExpectedMenus)
            {
                JunoFrameworkTools.Tool tool = JunoFrameworkTools.All.FirstOrDefault(item => item.Id == expected.Id);
                Check(tool != null, $"{expected.Id} 已登记");
                if (tool == null) continue;

                Check(tool.Menu == expected.Menu, $"{expected.Id} 菜单路径是 {expected.Menu}");
                Check(tool.Group == "出包", $"{expected.Id} 在“出包”分组");
                Check(tool.ProductId == expected.ProductId,
                    $"{expected.Id} 显式绑定产品 {expected.ProductId}（实际 {tool.ProductId ?? "null"}）");
                Check(tool.Action != null, $"{expected.Id} 有执行入口（经 BuildFromMenu）");

                ResolutionResult result = ModuleResolver.ResolveProduct(expected.ProductId);
                Check(result.Ok && result.Plan != null && result.Plan.Product != null,
                    $"{expected.ProductId} 解析成功" +
                    (result.Report.Errors.Count == 0 ? "" : $"（{result.Report.Errors[0].RuleId}）"));
                if (result.Ok && result.Plan?.Product != null)
                {
                    Check(result.Plan.Product.Id == expected.ProductId,
                        $"{expected.Id} 解析出的产品 id = {expected.ProductId}");
                    Check(result.Plan.Product.Platform == expected.Target.ToString(),
                        $"{expected.Id} 产品平台 = {expected.Target}");
                    resolvedProducts.Add(result.Plan.Product.Id);
                }
            }

            Check(buildTools.All(tool => tool.ProductId != null),
                "所有 build.* 出包菜单都有显式产品 id");
            Check(resolvedProducts.SetEquals(new[] { "online-windows", "offline-windows", "online-android", "online-webgl" }),
                "11 个菜单只解析到四个产品：online-windows / offline-windows / online-android / online-webgl" +
                $"（实际 {string.Join(" / ", resolvedProducts.OrderBy(id => id, StringComparer.Ordinal))}）");
        }

        static void Check(bool ok, string message)
        {
            if (ok)
            {
                _pass++;
                Debug.Log($"{Tag} PASS: {message}");
            }
            else
            {
                _fail++;
                Debug.LogError($"{Tag} FAIL: {message}");
            }
        }
    }
}
