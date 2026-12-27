using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEngine;
using Layer = JunoFramework.EditorTools.AssetConventions.ContentLayer;
using Mode = JunoFramework.EditorTools.AssetConventions.DistributionMode;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// A-4 边界/消费者检查（E-12 回门）：游戏名单只来自 BuildPlan，框架源码里没有旧读取。
    /// 故意传入旧的写死文本时检查必须红。覆盖：facade 读 editor-all plan（正例）、测试替换快照后读新计划（负例）、递归守卫回退框架默认计划、
    /// CodeRules 三个游戏值从 plan 读、非产品路径按在线产品解析（未知平台 fail-closed）、Editor 热更顺序回退、TableRules 常驻层、快照 Version/Report 生命周期、
    /// 生产文件源码扫描（全部消费者，显式 legacy fallback 用精确 allowlist，注释/字符串不误报）和故意红样例。
    /// 菜单未注册（内部检查不常驻菜单）；用 execute_code 直接调 Run()，结果看 [BoundaryConsumerCheckTest] 日志。
    /// </summary>
    public static class BoundaryConsumerCheckTest
    {
        const string Tag = "[BoundaryConsumerCheckTest]";
        static int _pass, _fail;

        public static void Run()
        {
            _pass = _fail = 0;
            try
            {
                FacadeCases();
                SnapshotReplaceCases();
                SnapshotLifecycleCases();
                RecursionGuardCases();
                CodeRulesInjectionCases();
                EditorHotOrderCases();
                TableRulesResidentCases();
                OnlineProductFallbackCases();
                ProductionSourceCases();
                RedFixtureCases();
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

        static string ProjectRoot => Path.GetFullPath(Path.Combine(Application.dataPath, ".."));

        // ---- 1. facade：Editor 里读 editor-all plan ----

        static void FacadeCases()
        {
            BuildPlan plan = EditorAllSnapshot.Plan;
            Check(plan != null && plan.PlanKind == BuildPlan.EditorAllKind,
                "A-4 facade：EditorAllSnapshot 提供 editor-all 计划（不是产品）");
            if (plan == null) return;

            var expectedHot = plan.HotUpdate != null ? plan.HotUpdate.HotOrder : new List<BuildPlanHotEntry>();
            var actualHot = AssetConventions.HotAssemblies;
            Check(actualHot.Length == expectedHot.Count &&
                  actualHot.Select(h => h.Name).SequenceEqual(expectedHot.Select(h => h.Name)) &&
                  actualHot.Select(h => h.DevOnly).SequenceEqual(expectedHot.Select(h => h.DevOnly)),
                $"A-4 facade：HotAssemblies 来自 editor-all plan 的 hotOrder（{string.Join(", ", actualHot.Select(h => h.Name))}）");
            Check(plan.Groups != null &&
                  AssetConventions.ResidentGroups.SequenceEqual(plan.Groups.Resident),
                $"A-4 facade：ResidentGroups 来自 editor-all plan 的 groups.resident（{string.Join(", ", AssetConventions.ResidentGroups)}）");
            Check(AssetConventions.LayerOf("Boot") == Layer.Boot &&
                  AssetConventions.LayerOf("UI") == Layer.Resident &&
                  AssetConventions.LayerOf("Scene_TargetPractice") == Layer.OnDemand &&
                  AssetConventions.LayerOf("A4_NotInPlan") == Layer.OnDemand,
                "A-4 facade：LayerOf 按 plan 的 local/resident 分层（计划外的分组按按需层）");
            Check(expectedHot.Count > 0 &&
                  AssetConventions.IsHotAssembly(expectedHot[0].Name) &&
                  !AssetConventions.IsHotAssembly("A4.Not.Hot"),
                "A-4 facade：IsHotAssembly 读 plan 的热更名单");
        }

        // ---- 2. 替换快照：facade 必须跟着新计划变 ----

        static BuildPlan SyntheticPlan() => new BuildPlan
        {
            PlanKind = BuildPlan.EditorAllKind,
            Groups = new BuildPlanGroups
            {
                Local = new List<string> { "Boot" },
                Resident = new List<string> { "A4_Resident" },
                OnDemand = new List<string> { "A4_OnDemand" },
            },
            HotUpdate = new BuildPlanHotUpdate
            {
                HotOrder = new List<BuildPlanHotEntry>
                {
                    new BuildPlanHotEntry { Name = "A4.Hot", DevOnly = false },
                },
            },
            CodeRules = new BuildPlanCodeRules
            {
                ProtocolFreeAssemblies = new List<string> { "A4.ProtocolFree" },
                GameLayerFolder = "Assets/Scripts/A4Game/",
                GameLayerUntilSplit = new List<string> { "A4.Tests" },
            },
        };

        static void SnapshotReplaceCases()
        {
            BuildPlan synthetic = SyntheticPlan();
            string beforeResident = string.Join(",", AssetConventions.ResidentGroups);
            using (EditorAllSnapshot.ReplacePlanForTest(synthetic))
            {
                Check(AssetConventions.HotAssemblies.Length == 1 &&
                      AssetConventions.HotAssemblies[0].Name == "A4.Hot" &&
                      !AssetConventions.IsHotAssembly("JunoFramework.Game.Hot"),
                    "A-4 负例：替换成合成计划后热更名单只读计划（游戏条目消失）");
                Check(AssetConventions.ResidentGroups.SequenceEqual(new[] { "A4_Resident" }),
                    "A-4 负例：替换成合成计划后常驻名单只读计划");
                Check(AssetConventions.LayerOf("A4_Resident") == Layer.Resident &&
                      AssetConventions.LayerOf("A4_OnDemand") == Layer.OnDemand,
                    "A-4 负例：替换成合成计划后 LayerOf 读计划的层");
                Check(CodeRules.ProtocolFreeAssemblies.SequenceEqual(new[] { "A4.ProtocolFree" }) &&
                      CodeRules.GameLayerFolder == "Assets/Scripts/A4Game/" &&
                      CodeRules.GameLayerUntilSplit.SequenceEqual(new[] { "A4.Tests" }),
                    "A-4 负例：替换成合成计划后 CodeRules 三个游戏值读计划的 codeRules");
            }

            Check(string.Join(",", AssetConventions.ResidentGroups) == beforeResident &&
                  CodeRules.GameLayerFolder != "Assets/Scripts/A4Game/",
                "A-4 facade：ReplacePlanForTest 用完还原回 editor-all plan");
        }

        // ---- 3. 快照生命周期：Version / Report 正反例 ----

        static void SnapshotLifecycleCases()
        {
            int before = EditorAllSnapshot.Version;
            EditorAllSnapshot.Refresh();
            Check(EditorAllSnapshot.Version == before + 1,
                $"A-4 快照：Refresh 后 Version +1（{before}→{EditorAllSnapshot.Version}）");
            Check(EditorAllSnapshot.Report != null && !EditorAllSnapshot.Report.HasErrors &&
                  EditorAllSnapshot.Plan != null && EditorAllSnapshot.Plan.PlanKind == BuildPlan.EditorAllKind,
                "A-4 快照：正常 Refresh 有报告、无错误、计划是 editor-all");

            int afterOk = EditorAllSnapshot.Version;
            EditorAllSnapshot.RefreshForTest(() => throw new InvalidOperationException("A-4 模拟解析异常"));
            Check(EditorAllSnapshot.Version == afterOk + 1,
                "A-4 快照负例：解析抛异常也推进 Version（读者能看出换过一版）");
            Check(ReferenceEquals(EditorAllSnapshot.Plan, EditorAllSnapshot.FrameworkPlan),
                "A-4 快照负例：解析抛异常时回退框架默认计划");
            Check(EditorAllSnapshot.Report == null,
                "A-4 快照负例：解析抛异常时 Report 清空（不残留上一版报告）");

            EditorAllSnapshot.Refresh();
            Check(EditorAllSnapshot.Report != null && EditorAllSnapshot.Plan != null &&
                  !ReferenceEquals(EditorAllSnapshot.Plan, EditorAllSnapshot.FrameworkPlan),
                "A-4 快照：异常后正常 Refresh 恢复 editor-all 计划/报告");
        }

        // ---- 4. 递归守卫：解析期间读快照拿框架默认计划 ----

        static void RecursionGuardCases()
        {
            using (EditorAllSnapshot.ReplacePlanForTest(SyntheticPlan()))
            {
                bool sawResolving = false;
                bool planIsFramework = false;
                bool hotIsFramework = false;
                bool residentIsFramework = false;
                EditorAllSnapshot.RunWithResolvingForTest(() =>
                {
                    sawResolving = EditorAllSnapshot.IsResolvingForTest;
                    planIsFramework = ReferenceEquals(EditorAllSnapshot.Plan, EditorAllSnapshot.FrameworkPlan);
                    hotIsFramework = AssetConventions.HotAssemblies.Select(h => h.Name)
                        .SequenceEqual(new[] { "JunoFramework.Game.Hot", "JunoFramework.Dev.Hot", "JunoFramework.Tests.Framework" });
                    residentIsFramework = !AssetConventions.ResidentGroups.Contains("UI") &&
                                          AssetConventions.ResidentGroups.Contains(AssetConventions.ConfigGroup);
                });
                Check(sawResolving && planIsFramework,
                    "A-4 递归守卫：解析中快照返回框架默认计划，不返回上一版/半成品计划");
                Check(hotIsFramework && residentIsFramework,
                    "A-4 递归守卫：解析中 facade 读框架默认热更/常驻名单（没有游戏条目）");
            }
            Check(!EditorAllSnapshot.IsResolvingForTest,
                "A-4 递归守卫：回调结束后守卫复位");
        }

        // ---- 5. CodeRules 注入（不依赖生产 JSON） ----

        static void CodeRulesInjectionCases()
        {
            var asmdefs = new[]
            {
                new CodeRules.AsmdefInfo { Path = "Assets/Scripts/A4Game/Game.asmdef", Name = "A4.Game" },
                new CodeRules.AsmdefInfo { Path = "Assets/Scripts/A4Tests/Game.asmdef", Name = "A4.Tests" },
                new CodeRules.AsmdefInfo { Path = "Assets/Scripts/Game/Framework.asmdef", Name = "A4.Framework" },
            };
            var layer = CodeRules.GameLayerAssemblies(asmdefs, new[] { "A4.Tests" }, "Assets/Scripts/A4Game/");
            Check(layer.SetEquals(new[] { "A4.Game", "A4.Tests" }) &&
                  CodeRules.IsGameLayerFolder("Assets/Scripts/A4Game/Sub/", asmdefs, layer, "Assets/Scripts/A4Game/") &&
                  CodeRules.IsGameLayerFolder("Assets/Scripts/A4Tests/", asmdefs, layer, "Assets/Scripts/A4Game/") &&
                  !CodeRules.IsGameLayerFolder("Assets/Scripts/Game/", asmdefs, layer, "Assets/Scripts/A4Game/"),
                "A-4 CodeRules 注入：显式传文件夹和程序集名单，正反例不依赖生产 JSON");
            Check(CodeRules.CheckProtocolFree("A4.ProtocolFree", new[] { CodeRules.ProtocolAssembly }, false, new string[0],
                    new[] { "A4.ProtocolFree" }) != null,
                "A-4 CodeRules 注入：显式传碰不到协议的名单");
        }

        // ---- 6. Editor 热更顺序：计划优先、解析失败才回退旧名单 ----

        static void EditorHotOrderCases()
        {
            var plan = new BuildPlan
            {
                HotUpdate = new BuildPlanHotUpdate
                {
                    HotOrder = new List<BuildPlanHotEntry>
                    {
                        new BuildPlanHotEntry { Name = "A4.Editor.Hot", DevOnly = false },
                        new BuildPlanHotEntry { Name = "A4.Editor.DevHot", DevOnly = true },
                    },
                },
            };
            var fromPlan = CodeBuild.EditorHotOrderFromPlan(plan);
            Check(fromPlan.Count >= 2 && fromPlan[0] == "A4.Editor.Hot" && fromPlan[1] == "A4.Editor.DevHot",
                "A-4 Editor 热更顺序正例：计划 hotOrder 按显式顺序排在前");
            Check(fromPlan.Distinct().Count() == fromPlan.Count,
                "A-4 Editor 热更顺序正例：旧名单只补计划漏掉的，不产生重复");
            Check(fromPlan.Skip(2).All(name => name != "A4.Editor.Hot" && name != "A4.Editor.DevHot"),
                "A-4 Editor 热更顺序正例：计划里的条目不会被旧名单重复追加");

            var fallback = CodeBuild.EditorHotOrderFromPlan(null);
            Check(fallback.SequenceEqual(CodeBuild.HotAssembliesFor(true)),
                "A-4 Editor 热更顺序负例：计划为空/解析失败时整份回退旧名单");
            var emptyPlan = new BuildPlan { HotUpdate = new BuildPlanHotUpdate() };
            Check(CodeBuild.EditorHotOrderFromPlan(emptyPlan).SequenceEqual(CodeBuild.HotAssembliesFor(true)),
                "A-4 Editor 热更顺序负例：计划没有 hotOrder 时同样回退旧名单（不会得到空顺序）");
        }

        // ---- 7. TableRules 常驻层：读 plan-backed facade ----

        static void TableRulesResidentCases()
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
            {
                Check(false, "A-4 TableRules：没有 Addressables 设置，无法检查常驻层");
                return;
            }

            var empty = new TablePipeline.Result();
            var positive = TableRules.Compare(empty, "Temp/A4/none-code", "Temp/A4/none-data", settings);
            Check(!positive.Any(p => p.Contains("要在常驻层")),
                "A-4 TableRules 正例：当前 editor-all plan 的常驻层包含 Config，不报常驻问题");

            using (EditorAllSnapshot.ReplacePlanForTest(SyntheticPlan()))
            {
                var negative = TableRules.Compare(empty, "Temp/A4/none-code", "Temp/A4/none-data", settings);
                Check(negative.Any(p => p.Contains(AssetConventions.ConfigGroup) && p.Contains("要在常驻层")),
                    "A-4 TableRules 负例：计划常驻层没有 Config 时报表（跟着 plan 变，不是旧 FrameworkResidentGroups）");
            }
        }

        // ---- 8. 非产品路径按在线产品解析（没有产品 scope 时的唯一来源） ----

        static void OnlineProductFallbackCases()
        {
            Check(BuildPlanScope.Current == null,
                "A-4 在线产品：这次检查没有产品构建作用域（非产品路径）");
            Check(ProductDefaults.OnlineProductFor(BuildTarget.StandaloneWindows64) == ProductDefaults.OnlineWindowsProductId &&
                  ProductDefaults.OnlineProductFor(BuildTarget.Android) == ProductDefaults.OnlineAndroidProductId &&
                  ProductDefaults.OnlineProductFor(BuildTarget.WebGL) == ProductDefaults.OnlineWebGLProductId,
                "A-4 在线产品：平台→在线产品映射显式（Windows/Android/WebGL）");
            Check(ProductDefaults.TryOnlinePlanFor(BuildTarget.StandaloneWindows64, out BuildPlan windows,
                      out string windowsProblem) &&
                  windows.Product.Id == ProductDefaults.OnlineWindowsProductId &&
                  windows.Product.Platform == nameof(BuildTarget.StandaloneWindows64) &&
                  windows.Product.Update != BuildPlanScope.UpdateNone,
                $"A-4 在线产品：没有 scope 时解析到 online-windows（update={windows?.Product?.Update}）" +
                (windowsProblem != null ? "：" + windowsProblem : ""));
            Check(BuildPlanScope.DistributionFor(BuildTarget.Android) == Mode.Mobile &&
                  BuildPlanScope.DistributionFor(BuildTarget.WebGL) == Mode.Web &&
                  BuildPlanScope.DistributionFor(BuildTarget.StandaloneWindows64) == Mode.Standalone,
                "A-4 在线产品：非产品路径的分发来自在线产品（Android=Mobile、WebGL=Web、Windows=Standalone）");
            Check(BuildTargetFacts.TryFromActive(BuildTarget.StandaloneWindows64, out BuildTargetFacts facts,
                      out string factsProblem) &&
                  facts.Distribution == Mode.Standalone &&
                  windows != null && facts.Update == windows.Product.Update && facts.FromProduct,
                "A-4 在线产品：BuildTargetFacts.FromActive 用在线产品计划" +
                (factsProblem != null ? "：" + factsProblem : ""));

            bool unknownRejected = false;
            string unknownProblem = null;
            try
            {
                BuildPlanScope.DistributionFor(BuildTarget.iOS);
            }
            catch (InvalidOperationException e)
            {
                unknownRejected = true;
                unknownProblem = e.Message;
            }
            Check(unknownRejected && unknownProblem != null &&
                  unknownProblem.Contains("没有对应的在线产品") &&
                  unknownProblem.Contains("online-windows") && unknownProblem.Contains("切换平台"),
                $"A-4 在线产品负例：iOS 未知平台 fail-closed，分发解析报可操作错误（{unknownProblem}）");
            Check(!ProductDefaults.TryOnlinePlanFor(BuildTarget.iOS, out _, out string iosProblem) &&
                  !string.IsNullOrEmpty(iosProblem) && iosProblem.Contains("没有对应的在线产品"),
                $"A-4 在线产品负例：TryOnlinePlanFor 对 iOS 返回 false 和原因（{iosProblem}）");
            bool factsRejected = false;
            try
            {
                BuildTargetFacts.FromActive(BuildTarget.iOS);
            }
            catch (InvalidOperationException)
            {
                factsRejected = true;
            }
            Check(factsRejected, "A-4 在线产品负例：BuildTargetFacts.FromActive 对未知平台 fail-closed");

            if (windows == null) return;
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings != null)
            {
                var local = new HashSet<string>(windows.Groups.Local ?? new List<string>(), StringComparer.Ordinal);
                var resident = new HashSet<string>(windows.Groups.Resident ?? new List<string>(), StringComparer.Ordinal);
                var plan = ContentDistribution.Plan(settings, Mode.Mobile);
                Check(plan.Count > 0 && plan.All(p => p.InPackage == (local.Contains(p.Group.Name) || resident.Contains(p.Group.Name))),
                    $"A-4 在线产品：没有 scope 时分组按 online-windows 计划（local+resident 进包，共 {plan.Count} 个计划内分组）");

                var checkContext = new BuildCheckContext(BuildCheckEntry.Preflight, "A-4 在线产品",
                    BuildTarget.StandaloneWindows64, false, false, false)
                {
                    Settings = settings,
                };
                var outcome = BuildCheckDefinitions.Table.Specs.First(spec => spec.Id == "preflight.distribution").Run(checkContext);
                Check(outcome.Ok,
                    $"A-4 在线产品：facts 为空的检查按在线产品解析并通过{(outcome.Ok ? "" : "：" + outcome.Problem)}");

                var unknownContext = new BuildCheckContext(BuildCheckEntry.Preflight, "A-4 在线产品负例",
                    BuildTarget.iOS, false, false, false)
                {
                    Settings = settings,
                };
                var unknownOutcome = BuildCheckDefinitions.Table.Specs.First(spec => spec.Id == "preflight.distribution")
                    .Run(unknownContext);
                Check(!unknownOutcome.Ok && unknownOutcome.Problem != null &&
                      unknownOutcome.Problem.Contains("没有对应的在线产品"),
                    $"A-4 在线产品负例：检查在未知平台失败并给出可操作原因（{unknownOutcome.Problem}）");
            }
        }

        // ---- 9. 生产文件源码扫描（全部消费者 + 精确 allowlist） ----

        static void ProductionSourceCases()
        {
            var assetConventions = ReadProduction("Assets/Scripts/Editor/Groups/AssetConventions.cs");
            var codeRules = ReadProduction("Assets/Scripts/Editor/Rules/CodeRules.cs");
            var catalog = ReadProduction("Assets/Scripts/Editor/Modules/JunoFrameworkModuleCatalog.cs");

            List<string> facadeViolations = assetConventions != null
                ? ScanAssetConventions(assetConventions) : new List<string> { "文件缺失" };
            Check(assetConventions != null && facadeViolations.Count == 0,
                "A-4 回门：AssetConventions.cs 没有游戏条目/旧静态名单" + Describe(facadeViolations));
            List<string> rulesViolations = codeRules != null
                ? ScanCodeRules(codeRules) : new List<string> { "文件缺失" };
            Check(codeRules != null && rulesViolations.Count == 0,
                "A-4 回门：CodeRules.cs 没有写死的游戏值（协议名单/游戏层文件夹/拆分名单）" + Describe(rulesViolations));
            List<string> catalogViolations = catalog != null
                ? ScanFrameworkCatalog(catalog) : new List<string> { "文件缺失" };
            Check(catalog != null && catalogViolations.Count == 0,
                "A-4/A10 回门：JunoFrameworkModuleCatalog.cs 没有游戏模块名/能力→游戏模块表" + Describe(catalogViolations));

            var targets = new List<SourceTarget>
            {
                Target("Assets/Scripts/Editor/Build/PlayerBuild.cs"),
                Target("Assets/Scripts/Editor/Build/AddressablesBuild.cs"),
                Target("Assets/Scripts/Editor/Build/ContentDistribution.cs"),
                Target("Assets/Scripts/Editor/Build/BuildCheckDefinitions.cs"),
                Target("Assets/Scripts/Editor/Build/CodeBuild.cs",
                    Allowed("AssetConventions.HotAssemblies.Where(a => development || !a.DevOnly)", "旧入口/Editor 兼容名单 HotAssembliesFor")),
                Target("Assets/Scripts/Editor/Build/BuildPlanScope.cs",
                    Allowed("AssetConventions.HotAssemblies", "无产品 scope 的旧热更名单 fallback")),
                Target("Assets/Scripts/Editor/Build/BuildTargetFacts.cs"),
                Target("Assets/Scripts/Editor/Build/ProductDefaults.cs"),
                Target("Assets/Scripts/Editor/Rules/TableRules.cs",
                    Allowed("Array.IndexOf(AssetConventions.ResidentGroups, AssetConventions.ConfigGroup) < 0", "Editor 检查读 plan-backed facade（不是旧静态名单）")),
                Target("Assets/Scripts/Editor/Menus/JunoFrameworkTools.cs"),
                Target("Assets/Scripts/Editor/Menus/ToolWindow.cs"),
            };

            foreach (SourceTarget target in targets)
            {
                string source = ReadProduction(target.Path);
                if (source == null) continue;
                List<string> violations = ScanProductSource(source, target.Allowed);
                Check(violations.Count == 0,
                    $"A-4 回门：{Path.GetFileName(target.Path)} 的旧读取都在 allowlist 内（{target.Allowed.Count} 条）" + Describe(violations));
                List<string> unused = target.Allowed.Where(a => !a.Used).Select(a => a.Snippet).ToList();
                Check(unused.Count == 0,
                    $"A-4 回门：{Path.GetFileName(target.Path)} 的 allowlist 没有过期项" + Describe(unused));
            }

            Check(typeof(AssetConventions).GetProperty("HotAssemblies", BindingFlags.Static | BindingFlags.Public) != null &&
                  typeof(AssetConventions).GetField("HotAssemblies", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic) == null &&
                  typeof(AssetConventions).GetProperty("ResidentGroups", BindingFlags.Static | BindingFlags.Public) != null &&
                  typeof(AssetConventions).GetField("ResidentGroups", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic) == null,
                "A-4 回门：AssetConventions 的 HotAssemblies/ResidentGroups 是只读属性，不是静态字段");
            Check(typeof(CodeRules).GetProperty("ProtocolFreeAssemblies", BindingFlags.Static | BindingFlags.Public) != null &&
                  typeof(CodeRules).GetField("ProtocolFreeAssemblies", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic) == null &&
                  typeof(CodeRules).GetProperty("GameLayerFolder", BindingFlags.Static | BindingFlags.Public) != null &&
                  typeof(CodeRules).GetField("GameLayerFolder", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic) == null &&
                  typeof(CodeRules).GetProperty("GameLayerUntilSplit", BindingFlags.Static | BindingFlags.Public) != null &&
                  typeof(CodeRules).GetField("GameLayerUntilSplit", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic) == null,
                "A-4 回门：CodeRules 的三个游戏值是属性，不是常量/静态字段");
            Check(typeof(JunoFrameworkModuleCatalog).GetField("CapabilityModules",
                      BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic) == null,
                "A-4/A10 回门：框架 catalog 不再有 CapabilityModules（能力→模块在游戏 JSON）");
        }

        sealed class SourceTarget
        {
            public string Path;
            public List<AllowedRead> Allowed = new List<AllowedRead>();
        }

        sealed class AllowedRead
        {
            public string Snippet;
            public string Reason;
            public bool Used;
        }

        static SourceTarget Target(string path, params AllowedRead[] allowed)
        {
            var target = new SourceTarget { Path = path };
            if (allowed != null) target.Allowed.AddRange(allowed);
            return target;
        }

        static AllowedRead Allowed(string snippet, string reason) =>
            new AllowedRead { Snippet = snippet, Reason = reason };

        static string ReadProduction(string relativePath)
        {
            string path = Path.Combine(ProjectRoot, relativePath);
            if (!File.Exists(path))
            {
                _fail++;
                Debug.LogError($"{Tag} FAIL: 生产文件不存在：{relativePath}");
                return null;
            }
            return File.ReadAllText(path);
        }

        // ---- 10. 故意红样例：同一套扫描器必须报出旧读取 ----

        static void RedFixtureCases()
        {
            const string redHot = "public static readonly (string Name, bool DevOnly)[] HotAssemblies =\n{\n    (\"JunoFramework.Gameplay\", false),\n};";
            Check(ScanAssetConventions(redHot).Count > 0,
                "A-4 负例红：AssetConventions 里写死游戏热更名单会被扫描器报出" + Describe(ScanAssetConventions(redHot)));

            const string redResident = "public static readonly string[] ResidentGroups = { \"UI\", \"Scene_Login\" };";
            Check(ScanAssetConventions(redResident).Count > 0,
                "A-4 负例红：AssetConventions 里写死游戏常驻分组会被扫描器报出" + Describe(ScanAssetConventions(redResident)));

            const string redMultiline = "public static readonly string[] HotAssemblies\n    = { \"JunoFramework.Gameplay\" };";
            Check(ScanAssetConventions(redMultiline).Count > 0,
                "A-4 负例红：跨行的旧静态名单声明也能被扫描器报出" + Describe(ScanAssetConventions(redMultiline)));

            const string redProtocol = "public static readonly string[] ProtocolFreeAssemblies = { \"JunoFramework.Gameplay\" };";
            Check(ScanCodeRules(redProtocol).Count > 0,
                "A-4 负例红：CodeRules 里写死碰不到协议的游戏程序集会被扫描器报出" + Describe(ScanCodeRules(redProtocol)));

            const string redFolder = "public const string GameLayerFolder = \"Assets/Scripts/Gameplay/\";";
            Check(ScanCodeRules(redFolder).Count > 0,
                "A-4 负例红：CodeRules 里写死游戏层文件夹会被扫描器报出" + Describe(ScanCodeRules(redFolder)));

            const string redBuild = "var hot = AssetConventions.HotAssemblies;";
            Check(ScanProductSource(redBuild, new List<AllowedRead>()).Count > 0,
                "A-4 负例红：产品构建路径里读旧热更名单会被扫描器报出");

            // 注释/字符串不误报：行注释、跨行块注释、普通字符串、内联块注释。
            const string comments = "// 旧读取：AssetConventions.HotAssemblies\n/// JunoFramework.Gameplay 在注释里\n/* Scene_Login 也不在代码里 */";
            Check(ScanAssetConventions(comments).Count == 0 && ScanCodeRules(comments).Count == 0 &&
                  ScanProductSource(comments, new List<AllowedRead>()).Count == 0,
                "A-4 回门：注释里的旧名字不算违反（不误报）");
            const string blockComment = "/*\nAssetConventions.HotAssemblies\n*/\nvar x = 1;";
            Check(ScanProductSource(blockComment, new List<AllowedRead>()).Count == 0,
                "A-4 回门：跨行块注释里的旧名字不算违反（不误报）");
            const string inlineBlock = "var x = 1; /* AssetConventions.HotAssemblies */";
            Check(ScanProductSource(inlineBlock, new List<AllowedRead>()).Count == 0,
                "A-4 回门：行内块注释里的旧名字不算违反（不误报）");
            const string message = "Debug.Log(\"AssetConventions.HotAssemblies\");";
            Check(ScanProductSource(message, new List<AllowedRead>()).Count == 0,
                "A-4 回门：字符串文案里的旧名字不算读取（不误报）");

            // allowlist 不是“整文件豁免”：故意放入一段旧的静态名单读取，去掉 allowlist 必须红。
            const string redFallback = "var hot = AssetConventions.HotAssemblies.Where(a => !a.DevOnly);";
            Check(ScanProductSource(redFallback, new List<AllowedRead>()).Count > 0,
                "A-4 负例红：旧的静态名单读取去掉 allowlist 会被扫描器报出");
        }

        // ---- 扫描器：去注释（含跨行块注释）、忽略字符串里的符号、跨行声明 ----

        static readonly string[] GameAssemblies =
        {
            "JunoFramework.Gameplay.Service",
            "JunoFramework.Gameplay",
            "JunoFramework.Tests.Gameplay",
        };

        static readonly string[] GameGroups = { "Scene_Login", "Scene_Main" };

        static readonly string[] LegacyReadPatterns =
        {
            "AssetConventions.HotAssemblies",
            "AssetConventions.ResidentGroups",
            "AssetConventions.LayerOf",
            "CodeRules.ProtocolFreeAssemblies",
            "CodeRules.GameLayerFolder",
            "CodeRules.GameLayerUntilSplit",
        };

        static List<string> ScanAssetConventions(string source)
        {
            var violations = new List<string>();
            string code = StripComments(source);
            foreach (string raw in code.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                foreach (string name in GameAssemblies)
                    if (line.Contains("\"" + name + "\"")) violations.Add($"硬编码游戏程序集 {name}");
                foreach (string name in GameGroups)
                    if (line.Contains("\"" + name + "\"")) violations.Add($"硬编码游戏分组 {name}");
            }
            if (DeclaresInSource(code, "HotAssemblies")) violations.Add("旧的静态热更名单声明");
            if (DeclaresInSource(code, "ResidentGroups")) violations.Add("旧的静态常驻名单声明");
            return violations;
        }

        static List<string> ScanCodeRules(string source)
        {
            var violations = new List<string>();
            string code = StripComments(source);
            foreach (string raw in code.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                foreach (string name in GameAssemblies)
                    if (line.Contains("\"" + name + "\"")) violations.Add($"硬编码游戏程序集 {name}");
            }
            foreach (string name in new[] { "ProtocolFreeAssemblies", "GameLayerFolder", "GameLayerUntilSplit" })
                if (DeclaresInSource(code, name)) violations.Add($"旧的 CodeRules 游戏值声明 {name}");
            return violations;
        }

        static List<string> ScanFrameworkCatalog(string source)
        {
            var violations = new List<string>();
            string code = StripComments(source);
            foreach (string raw in code.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                foreach (string name in GameAssemblies)
                    if (line.Contains("\"" + name + "\"")) violations.Add($"框架 catalog 硬编码游戏程序集 {name}");
                foreach (string name in GameGroups)
                    if (line.Contains("\"" + name + "\"")) violations.Add($"框架 catalog 硬编码游戏分组 {name}");
                if (line.Contains("\"game-")) violations.Add("框架 catalog 硬编码游戏模块 id");
            }
            if (code.Contains("CapabilityModules")) violations.Add("框架 catalog 里还有能力→游戏模块表 CapabilityModules");
            return violations;
        }

        static List<string> ScanProductSource(string source, List<AllowedRead> allowed)
        {
            var violations = new List<string>();
            string code = StripComments(source);
            foreach (string raw in code.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                var hits = LegacyReadPatterns.Where(pattern => ContainsCode(line, pattern)).ToList();
                if (hits.Count == 0) continue;
                AllowedRead match = allowed?.FirstOrDefault(a => !a.Used && ContainsCode(line, a.Snippet));
                if (match != null)
                {
                    match.Used = true;
                    continue;
                }
                violations.Add($"读取旧来源（{string.Join("/", hits)}）：{line}");
            }
            return violations;
        }

        /// <summary>把 //、/* */ 注释替换成空格（保留换行和字符串内容）；跨行块注释也处理。</summary>
        static string StripComments(string source)
        {
            var result = new StringBuilder(source.Length);
            bool lineComment = false, blockComment = false, str = false, verbatim = false, chr = false, escaped = false;
            for (int i = 0; i < source.Length; i++)
            {
                char c = source[i];
                char next = i + 1 < source.Length ? source[i + 1] : '\0';
                if (lineComment)
                {
                    if (c == '\n') { lineComment = false; result.Append('\n'); }
                    else result.Append(' ');
                    continue;
                }
                if (blockComment)
                {
                    if (c == '*' && next == '/') { result.Append("  "); i++; blockComment = false; }
                    else result.Append(c == '\n' ? '\n' : ' ');
                    continue;
                }
                if (str)
                {
                    result.Append(c);
                    if (escaped) escaped = false;
                    else if (c == '\\') escaped = true;
                    else if (c == '"') str = false;
                    continue;
                }
                if (verbatim)
                {
                    result.Append(c);
                    if (c == '"')
                    {
                        if (next == '"') { result.Append(next); i++; }
                        else verbatim = false;
                    }
                    continue;
                }
                if (chr)
                {
                    result.Append(c);
                    if (escaped) escaped = false;
                    else if (c == '\\') escaped = true;
                    else if (c == '\'') chr = false;
                    continue;
                }
                if (c == '/' && next == '/') { result.Append("  "); i++; lineComment = true; continue; }
                if (c == '/' && next == '*') { result.Append("  "); i++; blockComment = true; continue; }
                if (c == '"') { result.Append(c); str = true; continue; }
                if (c == '\'') { result.Append(c); chr = true; continue; }
                if (c == '@' && next == '"') { result.Append("@\""); i++; verbatim = true; continue; }
                result.Append(c);
            }
            return result.ToString();
        }

        /// <summary>needle 是否出现在代码里（不在字符串/字符字面量里）。</summary>
        static bool ContainsCode(string line, string needle)
        {
            bool str = false, verbatim = false, chr = false, escaped = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (str)
                {
                    if (escaped) escaped = false;
                    else if (c == '\\') escaped = true;
                    else if (c == '"') str = false;
                    continue;
                }
                if (verbatim)
                {
                    if (c == '"')
                    {
                        if (i + 1 < line.Length && line[i + 1] == '"') i++;
                        else verbatim = false;
                    }
                    continue;
                }
                if (chr)
                {
                    if (escaped) escaped = false;
                    else if (c == '\\') escaped = true;
                    else if (c == '\'') chr = false;
                    continue;
                }
                if (c == '"') { str = true; continue; }
                if (c == '\'') { chr = true; continue; }
                if (c == '@' && i + 1 < line.Length && line[i + 1] == '"') { verbatim = true; i++; continue; }
                if (c == needle[0] && i + needle.Length <= line.Length &&
                    string.CompareOrdinal(line, i, needle, 0, needle.Length) == 0)
                    return true;
            }
            return false;
        }

        /// <summary>代码里是否声明了某个字段/属性（名字后可跨行、可带空白，紧跟 = 但不是 == / =>）。</summary>
        static bool DeclaresInSource(string strippedCode, string name) =>
            Regex.IsMatch(strippedCode, @"(?<![A-Za-z0-9_])" + Regex.Escape(name) + @"\s*=(?![=>])");

        static string Describe(List<string> violations) =>
            violations.Count == 0 ? "" : "；扫描到：" + string.Join("、", violations.Distinct());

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
