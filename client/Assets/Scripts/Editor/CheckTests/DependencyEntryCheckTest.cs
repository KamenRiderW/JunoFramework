using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 目标正反例：三个只读菜单、自动扫描调度、Info 三种行和冻结矩阵。
    /// 覆盖防抖、跳过、失败重排、域重载续跑、缓存、正常/回退/异常行、预算摘要和 MenuOnly 闭包。
    /// 调度和报告都用注入的扫描函数，不依赖真实的 1.4–3.3 秒重复计算；默认 Run() 只跑合成夹具，不碰真实分组/TestOutput。
    /// 例外（docs/modules/testing-and-dev-tools.md 的「编辑器检查与正反例」）：本测试不注册常驻 test.* 工具；真实菜单/Info/自动扫描路径由 MCP 日志
    /// 单独跑，不放进默认 Run()。
    /// </summary>
    public static class DependencyEntryCheckTest
    {
        const string Tag = "[DependencyEntryCheckTest]";
        const string Marker = "__PQ4B_MENU_CLOSURE_MARKER__";

        static int _pass, _fail;

        public static void Run()
        {
            _pass = _fail = 0;
            Case("菜单是只读、不确认、不清 Console", MenuReadOnlyAndNoConsoleClear);
            Case("组级菜单默认过滤和 --all", GroupMenuText);
            Case("BuildLayout 菜单缺/坏/旧/别平台和正常路径", BuildLayoutMenuStates);
            Case("BuildLayout 过期判断容差", StaleTolerance);
            Case("Info 正常行使用同一预算配置", InfoNormalLine);
            Case("Info 回退行给预算降级摘要", InfoFallbackLine);
            Case("Info 异常行内部 catch 且不失败", InfoExceptionLine);
            Case("自动扫描防抖、同批一次、缓存失效", AutoScanDebounceAndCache);
            Case("自动扫描跳过 Play/编译/构建/batch", AutoScanSkips);
            Case("自动扫描异常保留 pending 并重排", AutoScanFailureRetries);
            Case("自动扫描域重载后续跑", AutoScanContinuesAfterDomainReload);
            Case("MenuOnly 正好七个且新菜单不在映射表", MenuOnlyClosure);

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        static void Case(string name, Action action)
        {
            try
            {
                ResetAll();
                action();
            }
            catch (Exception exception)
            {
                Check(false, $"{name} 抛异常：{exception}");
            }
            finally
            {
                ResetAll();
            }
        }

        // ---- 菜单 ----

        static void MenuReadOnlyAndNoConsoleClear()
        {
            var ids = new[] { "check.dependencies", "check.dependencies-all", "check.dependencies-build" };
            foreach (string id in ids)
            {
                var tool = JunoFrameworkTools.Get(id);
                Check(tool.Kind == JunoFrameworkTools.Kind.ReadOnly && !tool.NeedsConfirm,
                    $"{id} 是只读、不弹确认");
                Check(tool.Menu.StartsWith(JunoFrameworkTools.Root + "检查/", StringComparison.Ordinal),
                    $"{id} 的菜单在 JunoFramework/检查/ 下（{tool.Menu}）");
                Check(tool.Action.Method.DeclaringType == typeof(DependencyReportMenus),
                    $"{id} 的菜单包装在 DependencyReportMenus（{tool.Action.Method.DeclaringType?.Name}）");
            }

            DependencyAutoScan.ScanOverride = GroupDetails;
            DependencyReportMenus.BuildScanOverride = () => ValidBundle();

            int before = LogCount();
            Debug.Log(Marker);
            JunoFrameworkTools.Get("check.dependencies").Action();
            JunoFrameworkTools.Get("check.dependencies-all").Action();
            JunoFrameworkTools.Get("check.dependencies-build").Action();
            int after = LogCount();
            Check(before < 0 || after >= before + 1,
                $"三个菜单只新增日志、不清 Console（{before} → {after}）");
            Check(LogContains(Marker), "三个菜单跑完 Console 里原来的标记还在（没有清 Console）");
        }

        static void GroupMenuText()
        {
            int scans = 0;
            DependencyAutoScan.ScanOverride = () => { scans++; return GroupDetails(); };
            var normal = CaptureLogs(DependencyReportMenus.CheckMenu);
            Check(normal.Any(line => line.Contains("依赖报告（组级近似，构建前）")),
                "默认菜单写数据源「组级近似，构建前」");
            Check(normal.Any(line => line.Contains("潜在散落=1") && line.Contains("跨组环=1")),
                "默认菜单有潜在散落/跨组环计数");
            Check(normal.Any(line => line.Contains("潜在散落 Assets/Art/Shared.mat")),
                "默认菜单列真实候选");
            Check(normal.Any(line => line.Contains("默认过滤 1 条 near-miss")),
                "默认菜单只给 near-miss 条数");
            Check(!normal.Any(line => line.Contains("NearMiss") || line.Contains("排除清单")),
                "默认菜单不列 near-miss 路径");
            var cached = DependencyAutoScan.ScanCached();
            Check(scans == 1 && ReferenceEquals(cached, DependencyAutoScan.Cached),
                $"同批菜单复用缓存（扫描 {scans} 次）");

            var all = CaptureLogs(DependencyReportMenus.CheckAllMenu);
            Check(all.Any(line => line.Contains("--all 全部生产依赖；默认过滤不生效")),
                "--all 菜单明确标默认过滤不生效");
            Check(all.Any(line => line.Contains("NearMiss")),
                "--all 菜单列出默认过滤项");
        }

        static void BuildLayoutMenuStates()
        {
            var cases = new[]
            {
                (BundleLayoutStatus.Missing, "找不到 BuildLayout 文件"),
                (BundleLayoutStatus.Unreadable, "BuildLayout 损坏或截断"),
                (BundleLayoutStatus.Stale, "BuildLayout 旧于本次构建"),
                (BundleLayoutStatus.PlatformMismatch, "BuildLayout 是别的平台"),
            };
            foreach (var item in cases)
            {
                DependencyReportMenus.BuildScanOverride = () => FallbackBundle(item.Item1, item.Item2);
                var logs = CaptureLogs(DependencyReportMenus.CheckBuildMenu);
                Check(logs.Any(line => line.Contains($"状态={item.Item1}")),
                    $"{item.Item1} 菜单写明状态");
                Check(logs.Any(line => line.Contains(item.Item2)),
                    $"{item.Item1} 菜单写明原因「{item.Item2}」");
                Check(logs.Any(line => line.Contains("已回退组级近似")),
                    $"{item.Item1} 菜单回退组级摘要");
                Check(logs.Any(line => line.Contains("不会把缺失、损坏、过期或别的平台的 layout")),
                    $"{item.Item1} 菜单说明不会冒充 bundle 报告");
            }

            DependencyReportMenus.BuildScanOverride = () => ValidBundle();
            var valid = CaptureLogs(DependencyReportMenus.CheckBuildMenu);
            Check(valid.Any(line => line.Contains("依赖报告（构建产物，BuildLayout）")),
                "正常菜单写 BuildLayout 数据源");
            Check(valid.Any(line => line.Contains("预算：阈值") && line.Contains("超阈值")),
                "正常菜单带预算摘要");
            Check(valid.Any(line => line.Contains("预算口径：Patch_")),
                "正常菜单记录 Patch_ 预算口径（补丁不另算）");
        }

        static void StaleTolerance()
        {
            DateTime layout = new DateTime(2026, 11, 15, 12, 0, 0, DateTimeKind.Utc);
            Check(DependencyReportMenus.PossiblyStale(layout, layout.AddSeconds(121)),
                "layout 之后 121 秒改过 Addressables：提示可能过期");
            Check(!DependencyReportMenus.PossiblyStale(layout, layout.AddSeconds(30)),
                "构建收尾 30 秒内的更新不算过期");
            Check(!DependencyReportMenus.PossiblyStale(DateTime.MinValue, layout.AddHours(1)),
                "没有 layout 写时间时不判断过期");
            Check(!DependencyReportMenus.PossiblyStale(layout, null),
                "读不到 Addressables 写时间时不判断过期");
        }

        // ---- Info 行 ----

        static void InfoNormalLine()
        {
            string budgetPath = WriteBudget(1);
            DependenciesInfoCheck.BudgetConfigPathOverride = budgetPath;
            ContentBudgetConfig seen = null;
            DependenciesInfoCheck.ScanOverride = budget =>
            {
                seen = budget;
                return ValidBundle(budget);
            };

            BuildCheckOutcome outcome = DependenciesInfoCheck.Run(Context());
            Check(outcome.Ok, "Info 正常路径 Ok");
            Check(seen != null && seen.Status == ContentBudgetStatus.Loaded && seen.WarnBytes == 1,
                "Info 把同一份 ContentBudgetConfig 传给报告（warnBytes=1）");
            string line = outcome.Line ?? "";
            Check(line.StartsWith("依赖分析：", StringComparison.Ordinal), "正常行以「依赖分析：」开头");
            Check(line.Contains("数据源=BuildLayout（构建后）"), "正常行写 BuildLayout 数据源");
            Check(line.Contains("潜在散落=2") && line.Contains("bundle 环=1") && line.Contains("bundle 边=4"),
                "正常行含潜在散落/bundle 环/边计数");
            Check(line.Contains("预算：") && line.Contains("超阈值 4 个") && line.Contains("配置Loaded"),
                "正常行含预算 Warning 摘要");
            Check(line.Contains("超阈值项：Shared_GameKit/") && line.Contains("等 4 个"),
                "预算摘要只列前三个超阈值 bundle，不输出长列表");
            Check(line.Length < 800, $"正常行保持一行摘要（{line.Length} 字符）");
        }

        static void InfoFallbackLine()
        {
            string budgetPath = WriteBudget(1);
            DependenciesInfoCheck.BudgetConfigPathOverride = budgetPath;
            DependenciesInfoCheck.ScanOverride = _ => FallbackBundle(BundleLayoutStatus.Missing, "找不到 layout");
            BuildCheckOutcome outcome = DependenciesInfoCheck.Run(Context());
            Check(outcome.Ok, "Info 回退路径仍 Ok");
            string line = outcome.Line ?? "";
            Check(line.Contains("数据源=组级近似（构建前；BuildLayout 不可用：Missing）"),
                "回退行写组级数据源和 layout 状态");
            Check(line.Contains("潜在散落=1") && line.Contains("跨组环=1"),
                "回退行有组级潜在散落/跨组环计数");
            Check(line.Contains("预算：无 bundle 级数据（回退组级）") && line.Contains("阈值 1 B") &&
                  line.Contains("配置加载成功"),
                "回退行仍给预算阈值/配置状态，并说明没有 bundle 级数据");
        }

        static void InfoExceptionLine()
        {
            DependenciesInfoCheck.ScanOverride = _ => throw new InvalidOperationException("注入失败");
            BuildCheckOutcome outcome = DependenciesInfoCheck.Run(Context());
            Check(outcome.Ok, "Info delegate 抛异常时仍返回 Success");
            Check((outcome.Line ?? "").Contains("依赖分析失败：注入失败"),
                "Info 异常行含「依赖分析失败：<message>」");

            var specs = new List<BuildCheckSpec>
            {
                Spec("release.heat-code-info", _ => BuildCheckOutcome.Success(line: "热更代码：heat"),
                    Bind("release.heat-code-info", 75, BuildCheckRole.Info, BuildCheckRunScope.OutsideRun,
                        BuildCheckExceptionPolicy.Propagate, "热更代码")),
                Spec("release.dependencies-info", _ => DependenciesInfoCheck.Run(null),
                    Bind("release.dependencies-info", 230, BuildCheckRole.Info, BuildCheckRunScope.InsideRun,
                        BuildCheckExceptionPolicy.CatchAsFailure, "依赖分析")),
            };
            var table = new BuildCheckTable(specs);
            Check(table.Validate().Count == 0,
                "Info 夹具表校验通过：" + string.Join("；", table.Validate()));
            var report = new BuildCheckRunner(table).Run(BuildCheckEntry.Release, Context());
            var result = report.Results.Single(item => item.Id == "release.dependencies-info");
            Check(report.Ok && !report.Stopped, "Info 异常不改变 Release 总体");
            Check(result.Status == BuildCheckStatus.Info, $"Info 结果是 Info（{result.Status}）");
            Check((result.Line ?? "").Contains("依赖分析失败：注入失败"),
                $"Info 异常行进 ReleaseLines（{result.Line}）");
            Check(report.ReleaseLines.Any(line => line.Contains("依赖分析失败：注入失败")),
                "Info 异常行进 runner 的 ReleaseLines");
        }

        // ---- 自动扫描 ----

        static void AutoScanDebounceAndCache()
        {
            int scans = 0;
            double clock = 100;
            DependencyAutoScan.DebounceSeconds = 0.5;
            DependencyAutoScan.ClockOverride = () => clock;
            DependencyAutoScan.ScanOverride = () => { scans++; return GroupDetails(); };

            DependencyAutoScan.NotifyModifiedForTests();
            Check(DependencyAutoScan.IsScheduled && DependencyAutoScan.HasPending,
                "Addressables 变化后排上扫描并记 pending");
            DependencyAutoScan.TickForTests();
            Check(scans == 0, "防抖窗口内不扫");
            clock = 100.6;
            DependencyAutoScan.TickForTests();
            Check(scans == 1, "防抖结束后只扫一次");
            Check(!DependencyAutoScan.IsScheduled && !DependencyAutoScan.HasPending,
                "成功扫描后清调度和 pending");
            DependencyAutoScan.TickForTests();
            Check(scans == 1, "同一批不会因为 update 再扫一次");

            var cached = DependencyAutoScan.ScanCached();
            Check(scans == 1 && ReferenceEquals(cached, DependencyAutoScan.Cached),
                "菜单/Info 复用本批缓存");
            DependencyAutoScan.NotifyModifiedForTests();
            Check(DependencyAutoScan.Cached == null, "Addressables 再变后缓存失效");
            DependencyAutoScan.ScanCached();
            Check(scans == 2, "缓存失效后重新扫一次");
        }

        static void AutoScanSkips()
        {
            CheckSkip("Play/切 Play", value => DependencyAutoScan.PlayingOverride = () => value);
            CheckSkip("编译", value => DependencyAutoScan.CompilingOverride = () => value);
            CheckSkip("构建", value => DependencyAutoScan.BuildingOverride = () => value);
            CheckSkip("batch mode", value => DependencyAutoScan.BatchModeOverride = () => value);
        }

        static void CheckSkip(string label, Action<bool> set)
        {
            DependencyAutoScan.ResetForTests();
            int scans = 0;
            double clock = 100;
            DependencyAutoScan.DebounceSeconds = 0;
            DependencyAutoScan.ClockOverride = () => clock;
            DependencyAutoScan.ScanOverride = () => { scans++; return GroupDetails(); };
            set(true);
            DependencyAutoScan.NotifyModifiedForTests();
            DependencyAutoScan.TickForTests();
            Check(scans == 0 && DependencyAutoScan.IsScheduled && DependencyAutoScan.HasPending,
                $"{label} 时不扫描、保留 pending 和调度");
            set(false);
            clock = 101;
            DependencyAutoScan.TickForTests();
            Check(scans == 1 && !DependencyAutoScan.HasPending,
                $"{label} 结束后接着扫一次");
            DependencyAutoScan.ResetForTests();
        }

        static void AutoScanFailureRetries()
        {
            int scans = 0;
            double clock = 100;
            DependencyAutoScan.DebounceSeconds = 0;
            DependencyAutoScan.RetryDelaySeconds = 2;
            DependencyAutoScan.ClockOverride = () => clock;
            DependencyAutoScan.ScanOverride = () =>
            {
                scans++;
                if (scans == 1) throw new InvalidOperationException("注入扫描失败");
                return GroupDetails();
            };

            DependencyAutoScan.NotifyModifiedForTests();
            var logs = CaptureLogs(DependencyAutoScan.TickForTests);
            Check(scans == 1 && DependencyAutoScan.IsScheduled && DependencyAutoScan.HasPending,
                "扫描异常后保留 pending 并重排");
            Check(logs.Any(line => line.Contains("自动扫描失败：注入扫描失败") && line.Contains("保留 pending")),
                "扫描异常写警告并说明会重试");
            DependencyAutoScan.TickForTests();
            Check(scans == 1, "重试间隔内不立刻重复扫");
            clock = 102.1;
            DependencyAutoScan.TickForTests();
            Check(scans == 2 && !DependencyAutoScan.IsScheduled && !DependencyAutoScan.HasPending,
                "重试成功后清 pending 和调度");
        }

        static void AutoScanContinuesAfterDomainReload()
        {
            int scans = 0;
            double clock = 100;
            DependencyAutoScan.DebounceSeconds = 0;
            DependencyAutoScan.ClockOverride = () => clock;
            DependencyAutoScan.ScanOverride = () => { scans++; return GroupDetails(); };
            DependencyAutoScan.NotifyModifiedForTests();
            Check(DependencyAutoScan.IsScheduled && DependencyAutoScan.HasPending,
                "域重载前已排上扫描");

            DependencyAutoScan.SimulateDomainReloadForTests();
            Check(DependencyAutoScan.IsScheduled && DependencyAutoScan.HasPending,
                "模拟域重载后靠 SessionState pending 续排");
            clock = 101;
            DependencyAutoScan.TickForTests();
            Check(scans == 1 && !DependencyAutoScan.HasPending,
                "域重载后续扫一次并清 pending");
        }

        static void MenuOnlyClosure()
        {
            var ids = new HashSet<string>(BuildCheckToolMap.MenuOnly.Select(item => item.ToolId));
            Check(ids.SetEquals(new[]
            {
                "check.release", "check.ui-layout-sheets",
                "check.dependencies", "check.dependencies-all", "check.dependencies-build",
                "check.resource-matrix-full", "check.resource-paths",
            }), "MenuOnly 正好七个工具");
            Check(!BuildCheckToolMap.Mappings.Any(mapping => ids.Contains(mapping.ToolId)),
                "MenuOnly 工具不进出包检查映射表（7 个）");
            var spec = BuildCheckDefinitions.Table.Specs.Single(item => item.Id == "release.dependencies-info");
            var binding = spec.Bindings.Single();
            Check(binding.Entry == BuildCheckEntry.Release && binding.Order == 230 &&
                  binding.Role == BuildCheckRole.Info && binding.Packages == BuildCheckPackages.Release &&
                  binding.RunScope == BuildCheckRunScope.InsideRun &&
                  binding.ExceptionPolicy == BuildCheckExceptionPolicy.CatchAsFailure,
                "release.dependencies-info 是 Release-only order 230 Info、InsideRun、CatchAsFailure");
        }

        // ---- 夹具和反射 ----

        static BuildCheckContext Context() =>
            new BuildCheckContext(BuildCheckEntry.Release, Tag, BuildTarget.StandaloneWindows64,
                development: false, localTest: false, checkProtocolVersion: false);

        static BuildCheckSpec Spec(string id, Func<BuildCheckContext, BuildCheckOutcome> run,
            params BuildCheckBinding[] bindings) =>
            new BuildCheckSpec(id, "依赖分析（信息行）", BuildCheckEffects.ReadOnly, run, bindings);

        static BuildCheckBinding Bind(string id, int order, BuildCheckRole role, BuildCheckRunScope runScope,
            BuildCheckExceptionPolicy policy, string label) =>
            new BuildCheckBinding(BuildCheckEntry.Release, order, role, BuildCheckPackages.Release,
                BuildCheckTargets.None, false, runScope, policy, label, id, null, outcome => outcome.Line);

        static DependencyScanDetails GroupDetails()
        {
            var finding = new DependencyFinding
            {
                Kind = DependencyFindingKind.PotentialScatter,
                AssetPath = "Assets/Art/Shared.mat",
                Hosts = new[] { new DependencyHost("UI", "ui_prefab") },
                SuggestedGroup = "Shared_UI",
                DataSource = "组级近似",
            };
            var cycle = new DependencyFinding
            {
                Kind = DependencyFindingKind.CrossGroupCycle,
                AssetPath = "Assets/Art/Cycle.mat",
                Hosts = new[] { new DependencyHost("GameKit", "game_prefab") },
                DataSource = "组级近似",
            };
            var exclusion = new DependencyExclusion
            {
                AssetPath = "Assets/Art/NearMiss.asset",
                Reason = "near-miss",
                Hosts = new[] { new DependencyHost("UI", "ui_prefab") },
            };
            return new DependencyScanDetails
            {
                Result = new DependencyScanResult
                {
                    Source = DataSourceKind.GroupApproximation,
                    BuildTarget = "StandaloneWindows64",
                    Findings = new[] { finding, cycle },
                    DurationSeconds = 0.01,
                },
                GroupCount = 2,
                EntryCount = 3,
                NonAddressableDependencyCount = 2,
                ExpandedAssetCount = 5,
                Exclusions = new[] { exclusion },
            };
        }

        static BundleDependencyScanDetails ValidBundle(ContentBudgetConfig budget = null)
        {
            long warnBytes = budget?.WarnBytes ?? 1;
            string status = budget?.Status.ToString() ?? "Loaded";
            var warnings = new[]
            {
                new BundleBudgetWarning { Group = "Shared_GameKit", Bundle = "shared_gamekit_assets", Bytes = 100 },
                new BundleBudgetWarning { Group = "Shared_GameKit", Bundle = "gamekit_textures", Bytes = 200 },
                new BundleBudgetWarning { Group = "Shared_GameKit", Bundle = "gamekit_audio", Bytes = 300 },
                new BundleBudgetWarning { Group = "Shared_GameKit", Bundle = "gamekit_misc", Bytes = 400 },
            };
            return new BundleDependencyScanDetails
            {
                LayoutStatus = BundleLayoutStatus.Valid,
                LayoutPath = "Library/com.unity.addressables/BuildReports/buildlayout_test.json",
                LayoutBuildTarget = "StandaloneWindows64",
                Result = new DependencyScanResult
                {
                    Source = DataSourceKind.BuildLayout,
                    BuildTarget = "StandaloneWindows64",
                    Findings = Array.Empty<DependencyFinding>(),
                    DurationSeconds = 0.01,
                },
                GroupCount = 2,
                BundleCount = 4,
                GroupBundleCount = 3,
                BuiltInBundleCount = 1,
                ExplicitAssetCount = 10,
                ImplicitAssetCount = 5,
                DuplicatedAssetCount = 0,
                DuplicatedObjectCount = 0,
                BundleEdgeCount = 4,
                BundleCycleCount = 1,
                PotentialScatterCount = 2,
                BudgetStatus = budget?.Status ?? ContentBudgetStatus.Loaded,
                BudgetWarnBytes = warnBytes,
                BudgetSummary = $"阈值 {warnBytes} B；监视 bundle 4 个共 1000 B；超阈值 4 个；配置{status}",
                BudgetWarnings = warnings,
                BudgetPatchPrefixNote = "Patch_ 开头的补丁组由代码排除；预算只盯源组，补丁不另算。",
            };
        }

        static BundleDependencyScanDetails FallbackBundle(BundleLayoutStatus status, string reason) =>
            new BundleDependencyScanDetails
            {
                LayoutStatus = status,
                FellBackToGroupLevel = true,
                FallbackReason = reason,
                FallbackGroupDetails = GroupDetails(),
                Exclusions = GroupDetails().Exclusions,
                BudgetSummary = "（回退组级，没有 bundle 级预算）",
            };

        static string WriteBudget(long warnBytes)
        {
            const string folder = "Library/JunoFramework/4b-tests";
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, $"budget-{warnBytes}.json");
            File.WriteAllText(path,
                "{\"schemaVersion\":1,\"warnBytes\":" + warnBytes +
                ",\"groupPrefixes\":[\"Shared_\"],\"exemptGroupPrefixes\":[],\"exemptGroups\":[]}");
            return path;
        }

        static List<string> CaptureLogs(Action action)
        {
            var messages = new List<string>();
            Application.LogCallback handler = (condition, stackTrace, type) => messages.Add(condition);
            Application.logMessageReceived += handler;
            try
            {
                action();
            }
            finally
            {
                Application.logMessageReceived -= handler;
            }
            return messages;
        }

        static int LogCount()
        {
            try
            {
                return (int)LogEntriesMethod("GetCount").Invoke(null, null);
            }
            catch (Exception)
            {
                return -1;
            }
        }

        static bool LogContains(string text)
        {
            try
            {
                Type entryType = LogEntryType();
                object entry = Activator.CreateInstance(entryType);
                MethodInfo getEntry = LogEntriesType().GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                    .First(method => method.Name == "GetEntryInternal" && method.GetParameters().Length == 2);
                FieldInfo message = entryType.GetField("message", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                int count = LogCount();
                LogEntriesMethod("StartGettingEntries").Invoke(null, null);
                try
                {
                    for (int i = 0; i < count; i++)
                    {
                        getEntry.Invoke(null, new[] { (object)i, entry });
                        string value = message?.GetValue(entry) as string;
                        if (value != null && value.Contains(text)) return true;
                    }
                }
                finally
                {
                    LogEntriesMethod("EndGettingEntries").Invoke(null, null);
                }
            }
            catch (Exception)
            {
                return false;
            }
            return false;
        }

        static Type LogEntriesType() =>
            AppDomain.CurrentDomain.GetAssemblies().Select(assembly => assembly.GetType("UnityEditor.LogEntries"))
                .FirstOrDefault(type => type != null)
            ?? throw new InvalidOperationException("找不到 UnityEditor.LogEntries");

        static Type LogEntryType() =>
            AppDomain.CurrentDomain.GetAssemblies().Select(assembly => assembly.GetType("UnityEditor.LogEntry"))
                .FirstOrDefault(type => type != null)
            ?? throw new InvalidOperationException("找不到 UnityEditor.LogEntry");

        static MethodInfo LogEntriesMethod(string name) =>
            LogEntriesType().GetMethod(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"找不到 LogEntries.{name}");

        static void ResetAll()
        {
            DependencyAutoScan.ResetForTests();
            DependencyReportMenus.ResetForTests();
            DependenciesInfoCheck.ResetForTests();
        }

        static void Check(bool condition, string what)
        {
            if (condition)
            {
                _pass++;
                return;
            }
            _fail++;
            Debug.LogError($"{Tag} FAIL: {what}");
        }
    }
}
