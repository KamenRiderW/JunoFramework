using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
using UnityEditor.Build;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>模块配置正反例：生产 JSON、所有 MOD-* 规则、editor-all 合成和 CLI 原子写。</summary>
    public static class ModuleResolverCheckTest
    {
        const string Tag = "[ModuleResolverCheckTest]";
        static int _pass, _fail;
        static string _dir;

        static string ProjectRoot => Path.GetFullPath(Path.Combine(Application.dataPath, ".."));

        public static void Run()
        {
            _pass = _fail = 0;
            _dir = Path.Combine(Path.GetTempPath(), "JunoFrameworkModuleResolverCheckTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            try
            {
                int boundaryFailures = LoadingInterfaceBoundaryCheckTest.Run();
                if (boundaryFailures > 0)
                {
                    _fail += boundaryFailures;
                    Debug.LogError($"{Tag} FAIL: LoadingInterfaceBoundaryCheckTest 报告 {boundaryFailures} 项失败");
                }
                ProductionPlan();
                OfflineGameKitProduct();
                ProductMatrixRules();
                DevelopmentProductsRule();
                AdsFixtures();
                LoginFixtures();
                NetFixtures();
                CodeRulesAndHotOrderFixture();
                DefaultOptionsRule();
                MissingConfig();
                SchemaRules();
                DistributionRules();
                ProductFieldRules();
                UnknownAndDuplicateRules();
                DependencyRules();
                ConflictRules();
                PlatformRules();
                BuildTargetRule();
                UpdateRules();
                SingleFieldUpdateRule();
                ProductMissingRule();
                L3StripRule();
                NativeRule();
                EditorAllRules();
                CliRules();
                BuildCheckCounts();
            }
            catch (Exception e)
            {
                _fail++;
                Debug.LogError($"{Tag} FAIL: 未捕获异常 {e}");
            }
            finally
            {
                try { Directory.Delete(_dir, true); }
                catch (Exception e) { Debug.LogWarning($"{Tag} 清理临时目录失败：{e.Message}"); }
            }

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        // ---- 生产配置 ----

        static void ProductionPlan()
        {
            string config = Path.Combine(ProjectRoot, JunoFrameworkModuleCatalog.ModulesPath);
            // 组名/条目数/onDemand 名单的唯一来源是 3D Game Kit 的 addressables-expected.json（moduleClosure）。
            // 测试不再硬编码 9+2：expected 少一组/多一组、module 或 live Addressables 有旧组/多组都会红。
            GroupClosure expectedGroups = LoadGroupClosure();
            VerifyModuleClosure(expectedGroups);
            VerifyLiveGroups(expectedGroups);
            List<string> gameKitGroups = expectedGroups.OnDemand;

            ResolutionResult offline = Resolve(config, "offline-windows", BuildTarget.StandaloneWindows64,
                false);
            Check(offline.Ok && offline.Plan != null, "生产配置 offline-windows 解析成功");
            if (offline.Plan != null)
            {
                Check(offline.Plan.IsProduct && offline.Plan.Product != null &&
                      offline.Plan.Product.Id == "offline-windows", "offline-windows 是产品计划");
                Check(offline.Plan.Product.Platform == "StandaloneWindows64" &&
                      offline.Plan.Product.Update == "None" &&
                      offline.Plan.Product.OfflineGameplay, "offline-windows 平台/update/离线字段正确");
                Check(offline.Plan.Tests.Profile == JunoFrameworkModuleCatalog.TestProfileFrameworkOnly,
                    "offline-windows 用 FrameworkOnly");
                Check(offline.Plan.Modules.Enabled.Contains("core") &&
                      offline.Plan.Modules.Enabled.Contains("game-gameplay") &&
                      offline.Plan.Modules.Enabled.Contains("tests-framework") &&
                      !offline.Plan.Modules.Enabled.Contains("game-tests"),
                    "offline-windows 模块闭包含玩法和框架测试、不含游戏测试");
                Check(offline.Plan.Assemblies.Compile.Contains("JunoFramework.Gameplay") &&
                      offline.Plan.HotUpdate.HotOrder.Any(h => h.Name == "JunoFramework.Gameplay"),
                    "offline-windows 计划带游戏程序集和热更顺序");
                Check(!offline.Plan.Assemblies.Compile.Contains("JunoFramework.Tests.Framework") &&
                      offline.Plan.Assemblies.Optional.Contains("JunoFramework.Tests.Framework") &&
                      offline.Plan.Assemblies.Compile.Contains("JunoFramework.Dev"),
                    "offline-windows 测试程序集只在 Optional，普通可选项仍在 Compile");
                Check(offline.Plan.Groups.Resident.Contains("UI") &&
                      offline.Plan.Groups.OnDemand.Contains("Scene_TargetPractice") &&
                      offline.Plan.Groups.OnDemand.Contains("Test"),
                    "offline-windows 分组带游戏按需场景和框架测试内容组（Test 归 tests-framework）");
                Check(offline.Plan.NativePlugins.Count == 0, "offline-windows 无原生插件");
                Check(!offline.Plan.Modules.Enabled.Contains(expectedGroups.ModuleId) &&
                      !gameKitGroups.Any(group => offline.Plan.Groups.OnDemand.Contains(group)) &&
                      !offline.Plan.Groups.OnDemand.Contains(LegacyGroupName),
                    $"offline-windows 不含 {expectedGroups.ModuleId}、{gameKitGroups.Count} 个 expected 按需组和旧组 {LegacyGroupName}（框架离线切片）");
                Check(offline.Plan.DistributionSource == "product" &&
                      offline.Plan.ToJson().Contains("\"distributionSource\": \"product\""),
                    "产品计划 distributionSource 只有 product");
                Check(!HasWarning(offline, ResolutionRules.L3Strip), "正常 Full 不过滤 L3");
                // 这里只断言结构；具体值属于游戏 JSON，由临时 fixture 用例证明“JSON 写什么计划就是什么”，
                // 不把当前游戏的 codeRules 值钉死在框架测试里（否则改 JSON 还得改 Editor 源码，A5 不成立）。
                Check(offline.Plan.CodeRules != null &&
                      offline.Plan.CodeRules.ProtocolFreeAssemblies != null &&
                      offline.Plan.CodeRules.GameLayerUntilSplit != null,
                    "codeRules 承载存在（具体游戏值由 fixture 用例断言）");
                Check(IsSorted(offline.Plan.Modules.Enabled), "canonical 模块集合有序");
                List<string> closure = offline.Plan.Modules.Closure;
                Check(closure.IndexOf("game-services") >= 0 &&
                      closure.IndexOf("game-services") < closure.IndexOf("game-gameplay") &&
                      offline.RawPlan != null &&
                      closure.SequenceEqual(offline.RawPlan.Modules.Closure),
                    "canonical closure 保持依赖顺序（依赖在前）且与 raw 相同");

                // 不钉死生产 JSON 的 hotOrder 顺序；显式顺序由 fixture 用例断言。
                List<string> hotNames = offline.Plan.HotUpdate.HotOrder.Select(h => h.Name).ToList();
                Check(hotNames.Count > 0 && hotNames.Distinct().Count() == hotNames.Count &&
                      offline.RawPlan != null &&
                      hotNames.SequenceEqual(offline.RawPlan.HotUpdate.HotOrder.Select(h => h.Name)),
                    "hotOrder 非空、无重复，canonical 保持 raw 的显式顺序（具体顺序由 fixture 用例断言）");
            }

            string raw1 = offline.RawPlan?.ToJson();
            string canonical1 = offline.Plan?.ToJson();
            ResolutionResult offline2 = Resolve(config, "offline-windows", BuildTarget.StandaloneWindows64,
                false);
            Check(raw1 != null && raw1 == offline2.RawPlan?.ToJson(), "双跑 raw 逐字节相同");
            Check(canonical1 != null && canonical1 == offline2.Plan?.ToJson(), "双跑 canonical 逐字节相同");
            Check(raw1 != canonical1, "raw 与 canonical 是两份不同排序的计划");

            ResolutionResult online = Resolve(config, "online-android", BuildTarget.Android, false);
            Check(online.Ok && online.Plan.Product.Distribution == "Mobile" &&
                  online.Plan.Product.ScriptingBackend == "IL2CPP", "online-android 分发/后端正确");
            Check(online.Plan.NativePlugins.Any(p => p.Path.EndsWith("JunoFrameworkSdk.androidlib")) &&
                  online.Plan.NativePlugins.All(p => !p.Path.EndsWith(".mm")),
                "online-android 只记录 Android 原生插件");
            Check(online.Plan.Modules.Enabled.Contains("tests-framework") &&
                  online.Plan.Groups.OnDemand.Contains("Test"),
                "online-android 含 tests-framework 声明的 Test 内容组");
            Check(!online.Plan.Assemblies.Compile.Contains("JunoFramework.Tests.Gameplay") &&
                  online.Plan.Assemblies.Optional.Contains("JunoFramework.Tests.Gameplay"),
                "online-android 测试程序集只在 Optional，不进 Compile");
            CheckOnlineGameKit(online, expectedGroups, "online-android");

            ResolutionResult webgl = Resolve(config, "online-webgl", BuildTarget.WebGL, false);
            Check(webgl.Ok && webgl.Plan.NativePlugins.Any(p => p.Path.EndsWith("JunoFrameworkSocket.jslib")),
                "online-webgl 记录 WebGL jslib");
            CheckOnlineGameKit(webgl, expectedGroups, "online-webgl");

            ResolutionResult windows = Resolve(config, "online-windows", BuildTarget.StandaloneWindows64, false);
            Check(windows.Ok, "online-windows 解析成功");
            CheckOnlineGameKit(windows, expectedGroups, "online-windows");
        }

        /// <summary>
        /// 离线验证产品 offline-gamekit-windows：精确配置、模块闭包、能力/expectedSkip、有效首场景组和 developmentProducts。
        /// 3D Game Kit 已整体移除（无 expected）时改为断言该验证产品也随内容一起移除。
        /// </summary>
        static void OfflineGameKitProduct()
        {
            string config = Path.Combine(ProjectRoot, JunoFrameworkModuleCatalog.ModulesPath);
            string expectedPath = Path.Combine(ProjectRoot, ExpectedGroupsPath);
            if (!File.Exists(expectedPath))
            {
                JObject removedRoot = null;
                try { removedRoot = JObject.Parse(File.ReadAllText(config)); }
                catch (Exception e) { Check(false, $"3D Game Kit 已移除时 JunoFrameworkModules.json 可解析：{e.Message}"); return; }
                bool declared = (removedRoot["products"] as JArray)?.OfType<JObject>()
                    .Any(item => (string)item["id"] == "offline-gamekit-windows") == true;
                bool inDevelopment = (removedRoot["developmentProducts"] as JArray)?
                    .Values<string>().Contains("offline-gamekit-windows") == true;
                Check(!declared && !inDevelopment,
                    "3D Game Kit 已移除：offline-gamekit-windows 验证产品与 developmentProducts 条目都不存在");
                return;
            }

            ResolutionResult result = Resolve(config, "offline-gamekit-windows", BuildTarget.StandaloneWindows64, false);
            Check(result.Ok && result.Plan?.Product != null, "生产配置 offline-gamekit-windows 解析成功");
            if (result.Plan?.Product == null) return;
            BuildPlan plan = result.Plan;
            Check(plan.Product.Platform == "StandaloneWindows64" && plan.Product.ScriptingBackend == "Mono" &&
                  plan.Product.Distribution == "Standalone" && plan.Product.Update == "None" &&
                  plan.Product.OfflineGameplay && plan.Product.TestProfile == JunoFrameworkModuleCatalog.TestProfileFrameworkOnly,
                "offline-gamekit-windows 字段：StandaloneWindows64/Mono/Standalone/None/offlineGameplay=true/FrameworkOnly");
            string[] expectedEnabled =
            {
                "core", "dev", "game-gamekit-content", "game-gameplay", "game-services", "protocol", "tables", "tests-framework",
            };
            string[] expectedClosure =
            {
                "core", "protocol", "tables", "dev", "tests-framework", "game-services", "game-gameplay", "game-gamekit-content",
            };
            Check(plan.Modules.Enabled.SequenceEqual(expectedEnabled),
                "offline-gamekit-windows 启用模块 = core + protocol/tables/dev/tests-framework/game-services/game-gameplay/game-gamekit-content");
            Check(plan.Modules.Closure.SequenceEqual(expectedClosure),
                "offline-gamekit-windows 模块闭包依赖在前（game-services 在 game-gameplay 前）");
            Check(!plan.Modules.Enabled.Contains("game-scenes") && !plan.Modules.Enabled.Contains("game-tests") &&
                  !plan.Modules.Enabled.Contains("game-login") && !plan.Modules.Enabled.Contains("game-net"),
                "offline-gamekit-windows 不含 game-scenes/game-tests/game-login/game-net（FrameworkOnly 离线内容产品）");
            Check(plan.Defines.Contains("JUNOFRAMEWORK_OFFLINE") &&
                  plan.Defines.Contains("JUNOFRAMEWORK_MODULE_GAME_GAMEKIT_CONTENT") &&
                  plan.Defines.Contains("JUNOFRAMEWORK_PRODUCT_OFFLINE_GAMEKIT_WINDOWS") &&
                  plan.Defines.Contains("JUNOFRAMEWORK_TEST_PROFILE_FRAMEWORKONLY") &&
                  !plan.Defines.Any(define => define.StartsWith("JUNOFRAMEWORK_TEST_CAP_", StringComparison.Ordinal)),
                "offline-gamekit-windows 宏：JUNOFRAMEWORK_OFFLINE、JUNOFRAMEWORK_MODULE_GAME_GAMEKIT_CONTENT、产品/框架测试 profile，无能力宏");
            Check(plan.Tests.Capabilities.Count == 0, "offline-gamekit-windows 能力为空（capabilities=[]）");
            string[] expectedSkip =
            {
                "[AudioSmokeTest]", "[HotUpdateFlowSmokeTest]", "[NetSmokeTest]", "[RemoteContentSmokeTest]", "[ScreenSmokeTest]",
            };
            Check(plan.Tests.ExpectedSkip.Count == expectedSkip.Length &&
                  plan.Tests.ExpectedSkip.SequenceEqual(expectedSkip) &&
                  result.RawPlan != null && result.RawPlan.Tests.ExpectedSkip.SequenceEqual(expectedSkip),
                "offline-gamekit-windows expectedSkip 正好 5 项（Audio/HotUpdate/Net/RemoteContent/Screen）");
            string[] development = { "offline-windows", "online-windows", "online-android", "online-webgl", "offline-gamekit-windows" };
            Check(plan.DevelopmentProducts.Count == 5 &&
                  new HashSet<string>(plan.DevelopmentProducts, StringComparer.Ordinal).SetEquals(development) &&
                  result.RawPlan != null && result.RawPlan.DevelopmentProducts.Count == 5 &&
                  result.RawPlan.DevelopmentProducts.Contains("offline-gamekit-windows"),
                "developmentProducts 为 5 项：现有 4 个产品 + offline-gamekit-windows");
            Check(plan.Groups.OnDemand.Contains("Scene_Level01Full") && plan.Groups.OnDemand.Contains("Scene_Level01Slice") &&
                  plan.Groups.OnDemand.Contains("Shared_GameKitUI") && plan.Groups.OnDemand.Contains("Scene_TargetPractice") &&
                  plan.Groups.OnDemand.Contains("Test"),
                "offline-gamekit-windows 按需组含 GameKit 内容组（Level01Full/Slice/Shared_GameKitUI）、目标练习场景和 Test 组");
            Check(!plan.Groups.Resident.Contains("Scene_Login") && !plan.Groups.Resident.Contains("Scene_Main") &&
                  !plan.Groups.OnDemand.Contains("Scene_Login") && !plan.Groups.OnDemand.Contains("Scene_Main"),
                "offline-gamekit-windows 不含 Login/Main 场景组（无 game-scenes）");

            AddressableAssetSettings settings = AddressableAssetSettingsDefaultObject.Settings;
            AddressableAssetEntry fullEntry = settings?.groups.Where(group => group != null).SelectMany(group => group.entries)
                .FirstOrDefault(entry => entry != null && entry.address == "Scene/Level01Full");
            bool firstSceneOk = fullEntry != null && AssetConventions.IsSceneFile(fullEntry.AssetPath) &&
                                AssetDatabase.LoadAssetAtPath<SceneAsset>(fullEntry.AssetPath) != null &&
                                fullEntry.parentGroup != null && fullEntry.parentGroup.Name == "Scene_Level01Full" &&
                                plan.Groups.OnDemand.Contains(fullEntry.parentGroup.Name);
            Check(firstSceneOk,
                "offline-gamekit-windows 有效首场景 Scene/Level01Full 在 Addressables 的 Scene_Level01Full 组、可加载且在产品启用按需组内");
            AddressableAssetEntry prefabEntry = settings?.groups.Where(group => group != null).SelectMany(group => group.entries)
                .FirstOrDefault(entry => entry != null && entry.address == "UI/GameKitLoadingInterface");
            bool prefabOk = prefabEntry != null && prefabEntry.parentGroup != null &&
                            prefabEntry.parentGroup.Name == "Shared_GameKitUI" &&
                            plan.Groups.OnDemand.Contains(prefabEntry.parentGroup.Name) &&
                            prefabEntry.AssetPath == "Assets/Prefabs/GameKit/GameKitLoadingInterface.prefab" &&
                            AssetDatabase.LoadAssetAtPath<GameObject>(prefabEntry.AssetPath) != null;
            Check(prefabOk,
                "offline-gamekit-windows 的 prefab key UI/GameKitLoadingInterface 在 Shared_GameKitUI 组、在产品启用按需组内且可加载");
        }

        /// <summary>
        /// Windows 远程测试产品 test-windows-web 的真实仓库配置和发布根隔离。
        /// 它只做 Windows 远程证据：不进 developmentProducts，模块/能力同 online-windows，
        /// 发布根按 product/platform 分开；development 构建必须被 BUILD-DEV-FULL-ONLY 拦住。
        /// </summary>
        static void ProductMatrixRules()
        {
            string config = Path.Combine(ProjectRoot, JunoFrameworkModuleCatalog.ModulesPath);

            ResolutionResult online = Resolve(config, "online-windows", BuildTarget.StandaloneWindows64,
                false);
            ResolutionResult testWeb = Resolve(config, "test-windows-web", BuildTarget.StandaloneWindows64,
                false);
            Check(testWeb.Ok && testWeb.Plan?.Product != null, "生产配置 test-windows-web 解析成功");
            if (testWeb.Plan?.Product == null) return;

            BuildPlanProduct product = testWeb.Plan.Product;
            Check(product.Platform == "StandaloneWindows64" && product.ScriptingBackend == "Mono" &&
                  product.Distribution == "Web" && product.Update == "Resources" && !product.OfflineGameplay,
                "test-windows-web 平台/后端/分发/更新/离线字段正确（Windows/Mono/Web/Resources）");
            Check(testWeb.Plan.Tests.Profile == JunoFrameworkModuleCatalog.TestProfileFull,
                "test-windows-web 用 Full 测试 profile");
            Check(testWeb.Plan.HotUpdate.Mode == "Resources",
                "test-windows-web hotUpdate.mode=Resources");
            Check(online.Ok && online.Plan?.Product != null &&
                  testWeb.Plan.Modules.Enabled.SequenceEqual(online.Plan.Modules.Enabled) &&
                  testWeb.Plan.Modules.Closure.SequenceEqual(online.Plan.Modules.Closure),
                "test-windows-web 模块闭包同 online-windows");
            Check(online.Plan?.Product != null &&
                  testWeb.Plan.Tests.Capabilities.SequenceEqual(online.Plan.Tests.Capabilities) &&
                  testWeb.Plan.Tests.ExpectedSkip.SequenceEqual(online.Plan.Tests.ExpectedSkip),
                "test-windows-web 能力和预期 Skip 同 online-windows");
            Check(!testWeb.Plan.DevelopmentProducts.Contains("test-windows-web"),
                "test-windows-web 不在 developmentProducts（不能做 development 构建）");
            Check(testWeb.Plan.DistributionSource == "product",
                "test-windows-web 的分发来源是产品字段（没有默认产品映射）");

            string testRoot = ContentSigningBuild.ReleaseRoot(testWeb.Plan, BuildTarget.StandaloneWindows64);
            string onlineRoot = online.Plan != null
                ? ContentSigningBuild.ReleaseRoot(online.Plan, BuildTarget.StandaloneWindows64)
                : null;
            string productionRemotePath = AssetConventions.ProductionRemoteBuildPath.Replace("[BuildTarget]", "").TrimEnd('/');
            string remoteReleasePrefix = productionRemotePath.Substring(0, productionRemotePath.LastIndexOf('/') + 1) + "Release/";
            Check(testRoot == remoteReleasePrefix + "test-windows-web/StandaloneWindows64",
                "test-windows-web 发布根按 product/platform");
            Check(onlineRoot != null && onlineRoot != testRoot,
                "同平台 online-windows 与 test-windows-web 发布根不同");

            NamedBuildTarget windows = NamedBuildTarget.FromBuildTargetGroup(
                BuildPipeline.GetBuildTargetGroup(BuildTarget.StandaloneWindows64));
            string before = PlayerSettings.GetScriptingDefineSymbols(windows) ?? "";
            BuildPlanScope scope = null;
            try
            {
                scope = BuildPlanScope.Enter(testWeb.Plan, true, false, null,
                    out string problem, out string ruleId);
                Check(scope == null && ruleId == BuildPlanScope.DevFullOnlyRuleId &&
                      problem != null && problem.Contains("developmentProducts"),
                    "test-windows-web 的 development 构建被 BUILD-DEV-FULL-ONLY 拦住");
                Check((PlayerSettings.GetScriptingDefineSymbols(windows) ?? "") == before,
                    "test-windows-web 被拦后 PlayerSettings 宏没有变化");
            }
            finally
            {
                if (scope != null) scope.Dispose();
                PlayerSettings.SetScriptingDefineSymbols(windows, before);
                AssetDatabase.SaveAssets();
            }
            BuildPlanScope.Enter(null, false, false, null, out _, out _);
            Check(BuildPlanScope.FailureRuleId == null, "test-windows-web 用例结束 BuildPlanScope.FailureRuleId 已复位");
        }

        // ---- 3D Game Kit 组闭包：expected 是唯一来源 ----

        const string ExpectedGroupsPath = "ArtSource/3DGameKit/addressables-expected.json";
        const string LegacyGroupName = "Shared_GameKit";
        const string GameKitModuleId = "game-gamekit-content";
        const string ContentRootPath = "Assets/ThirdParty/3DGameKit";
        const string SharedShadersGroupName = "Shared_Shaders";
        static readonly string[] RemovalGroupPrefixes = { "Shared_GameKit", "Scene_Level" };
        static readonly string[] RemovalLabelPrefixes = { "Preload_Level" };
        // Shared_Shaders 只留框架的 6 条 shader；expected 删掉后由这组常量兜底，少一条必须红。
        static readonly string[] FrameworkShaderKeys =
        {
            "Shader/UrpLit", "Shader/UrpUnlit", "Shader/UrpParticlesUnlit",
            "Shader/UrpFallbackError", "Shader/CoreFallback", "Shader/TmpMobileSdf",
        };

        sealed class GroupClosure
        {
            /// <summary>3D Game Kit 还在（expected 存在）。false 表示已按 docs/license.md 的「再分发时要保留什么」整体移除，只查模块不再引用。</summary>
            public bool Present;
            public string ModuleId;
            public List<string> Scope;
            public List<string> OnDemand;
            public List<string> Prefixes;
            public HashSet<string> NotOnDemand;
            public Dictionary<string, int> Entries;
            public Dictionary<string, bool> IncludeInBuild;
            public Dictionary<string, bool> PackTogether;
            public int TotalEntries;
        }

        /// <summary>
        /// 读 expected 并自检：assertionScope/groups/totals 一致，moduleClosure 的 onDemand 与 notOnDemand 恰好覆盖
        /// assertionScope，组名匹配闭包前缀，旧组不在闭包里。expected 被改坏（少/多/旧组）时后面的 module/live
        /// 断言也会红，这里先给出直接原因。
        /// </summary>
        static GroupClosure LoadGroupClosure()
        {
            var closure = new GroupClosure
            {
                Present = false,
                ModuleId = GameKitModuleId,
                Scope = new List<string>(),
                OnDemand = new List<string>(),
                Prefixes = new List<string>(),
                NotOnDemand = new HashSet<string>(StringComparer.Ordinal),
                Entries = new Dictionary<string, int>(StringComparer.Ordinal),
                IncludeInBuild = new Dictionary<string, bool>(StringComparer.Ordinal),
                PackTogether = new Dictionary<string, bool>(StringComparer.Ordinal),
            };
            string path = Path.Combine(ProjectRoot, ExpectedGroupsPath);
            if (!File.Exists(path))
            {
                Check(true,
                    $"{ExpectedGroupsPath} 不存在：按 3D Game Kit 已整体移除处理，检查内容根、组/label 前缀和 {SharedShadersGroupName} 的框架 shader");
                return closure;
            }
            closure.Present = true;
            JObject root;
            try { root = JObject.Parse(File.ReadAllText(path)); }
            catch (Exception e)
            {
                Check(false, $"3D Game Kit expected 可解析：{e.Message}");
                return closure;
            }
            Check(root.Value<int?>("schemaVersion") == 3, "expected schemaVersion 为 3");
            JArray scope = root["assertionScope"] as JArray;
            Check(scope != null && scope.Count > 0, "expected assertionScope 非空");
            if (scope != null) closure.Scope.AddRange(scope.Select(token => (string)token));
            Check(closure.Scope.Count == closure.Scope.Distinct(StringComparer.Ordinal).Count(),
                "expected assertionScope 组名无重复");

            JObject groups = root["groups"] as JObject;
            Check(groups != null, "expected groups 块存在");
            int sum = 0;
            foreach (string name in closure.Scope)
            {
                JObject group = groups?[name] as JObject;
                Check(group != null, $"expected {name} 有 groups 块");
                if (group == null) continue;
                int entries = group.Value<int>("entries");
                sum += entries;
                closure.Entries[name] = entries;
                Check(entries > 0, $"expected {name} entries > 0");
                JObject schema = group["schema"] as JObject;
                bool include = schema != null && schema.Value<bool>("includeInBuild");
                bool pack = schema != null && schema.Value<bool>("bundleModePackTogether");
                closure.IncludeInBuild[name] = include;
                closure.PackTogether[name] = pack;
                Check(include, $"expected {name} includeInBuild=true");
                Check(pack, $"expected {name} bundleModePackTogether=true");
                Check(!string.IsNullOrEmpty((string)group["groupAssetSha256"]),
                    $"expected {name} 记录 groupAssetSha256");
            }
            closure.TotalEntries = sum;
            JObject totals = root["totals"] as JObject;
            Check(totals != null && totals.Value<int>("entries") == sum,
                "expected totals.entries 等于 assertionScope 各组之和");

            JObject module = root["moduleClosure"] as JObject;
            Check(module != null, "expected moduleClosure 块存在");
            if (module != null)
            {
                string moduleId = (string)module["moduleId"];
                Check(moduleId == GameKitModuleId, $"moduleClosure.moduleId 是 {GameKitModuleId}");
                JArray onDemand = module["onDemandGroups"] as JArray;
                if (onDemand != null) closure.OnDemand.AddRange(onDemand.Select(token => (string)token));
                Check(closure.OnDemand.Count > 0, "moduleClosure.onDemandGroups 非空");
                Check(closure.OnDemand.Count == closure.OnDemand.Distinct(StringComparer.Ordinal).Count(),
                    "moduleClosure.onDemandGroups 无重复");
                Check(closure.OnDemand.All(name => closure.Scope.Contains(name)),
                    "moduleClosure.onDemandGroups 都在 assertionScope 里");
                JObject notOnDemand = module["notOnDemand"] as JObject;
                if (notOnDemand != null)
                {
                    foreach (JProperty property in notOnDemand.Properties())
                        closure.NotOnDemand.Add(property.Name);
                }
                Check(closure.NotOnDemand.Count > 0, "moduleClosure.notOnDemand 非空");
                Check(!closure.OnDemand.Any(closure.NotOnDemand.Contains),
                    "moduleClosure 的 onDemand 和 notOnDemand 不重叠");
                Check(closure.Scope.All(name =>
                        closure.OnDemand.Contains(name) || closure.NotOnDemand.Contains(name)),
                    "assertionScope 的每组都归在 onDemand 或 notOnDemand");
                JArray prefixes = module["closureGroupPrefixes"] as JArray;
                if (prefixes != null) closure.Prefixes.AddRange(prefixes.Select(token => (string)token));
                Check(closure.Prefixes.Count > 0 &&
                      closure.Prefixes.All(prefix => !string.IsNullOrEmpty(prefix)),
                    "moduleClosure.closureGroupPrefixes 非空");
                Check(closure.Scope.All(name =>
                        closure.Prefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)) ||
                        closure.NotOnDemand.Contains(name)),
                    "assertionScope 的每组都匹配闭包前缀或是 notOnDemand");
                Check(!closure.Scope.Contains(LegacyGroupName) && !closure.OnDemand.Contains(LegacyGroupName),
                    $"旧组 {LegacyGroupName} 不在 expected 断言范围和 onDemand 里");
                Check(!closure.OnDemand.Contains("Shared_Shaders"),
                    "Shared_Shaders 不在 onDemand（框架常驻）");
            }
            return closure;
        }

        /// <summary>
        /// 在线产品必须包含 expected 的 onDemand 组；3D Game Kit 已整体移除（无 expected）时反过来断言产品不再引用模块。
        /// 这样只带框架层的工程或公开前的清理目录也能通过同一套测试。
        /// </summary>
        static void CheckOnlineGameKit(ResolutionResult result, GroupClosure closure, string product)
        {
            if (closure.Present)
            {
                Check(result.Plan != null && result.Plan.Modules.Enabled.Contains(closure.ModuleId) &&
                      closure.OnDemand.All(group => result.Plan.Groups.OnDemand.Contains(group)),
                    $"{product} 含 {closure.ModuleId} 的 {closure.OnDemand.Count} 个 expected 按需组");
            }
            else
            {
                if (result.Plan == null)
                {
                    Check(false, $"{product} 在 3D Game Kit 已移除时可解析");
                    return;
                }
                List<string> groups = result.Plan.Groups.OnDemand.Concat(result.Plan.Groups.Resident).ToList();
                Check(!result.Plan.Modules.Enabled.Contains(closure.ModuleId) &&
                      !groups.Contains(LegacyGroupName) &&
                      !groups.Any(name => RemovalGroupPrefixes.Any(prefix =>
                          name.StartsWith(prefix, StringComparison.Ordinal))),
                    $"{product} 在 3D Game Kit 已移除时不含 {closure.ModuleId}、旧组 {LegacyGroupName} 和 " +
                    $"{string.Join("/", RemovalGroupPrefixes)} 前缀的组");
            }
        }

        /// <summary>module JSON 的 onDemandGroups 必须和 expected 的 moduleClosure 完全一致（旧组/多组/少组都红）。</summary>
        static void VerifyModuleClosure(GroupClosure closure)
        {
            string path = Path.Combine(ProjectRoot, JunoFrameworkModuleCatalog.ModulesPath);
            JObject root;
            try { root = JObject.Parse(File.ReadAllText(path)); }
            catch (Exception e)
            {
                Check(false, $"JunoFrameworkModules.json 可解析：{e.Message}");
                return;
            }
            JObject module = (root["modules"] as JArray)?.OfType<JObject>()
                .FirstOrDefault(item => (string)item["id"] == closure.ModuleId);
            if (!closure.Present)
            {
                Check(module == null,
                    $"3D Game Kit 已移除时 JunoFrameworkModules.json 不含模块 {closure.ModuleId}");
                bool referenced = (root["products"] as JArray)?.OfType<JObject>().Any(product =>
                    (product["modules"] as JArray)?.Values<string>()
                        .Contains(closure.ModuleId, StringComparer.Ordinal) == true) == true;
                Check(!referenced, $"3D Game Kit 已移除时没有产品引用 {closure.ModuleId}");
                return;
            }
            Check(module != null, $"JunoFrameworkModules.json 找到模块 {closure.ModuleId}");
            if (module == null) return;
            List<string> declared = (module["onDemandGroups"] as JArray)?
                .Select(token => (string)token).ToList() ?? new List<string>();
            Check(declared.Count == declared.Distinct(StringComparer.Ordinal).Count(),
                $"{closure.ModuleId}.onDemandGroups 无重复");
            Check(new HashSet<string>(declared, StringComparer.Ordinal).SetEquals(closure.OnDemand),
                $"{closure.ModuleId}.onDemandGroups 与 expected moduleClosure 完全一致");
            Check(!declared.Contains(LegacyGroupName),
                $"{closure.ModuleId}.onDemandGroups 不含旧组 {LegacyGroupName}");
            Check(!declared.Contains("Shared_Shaders"),
                $"{closure.ModuleId}.onDemandGroups 不含 Shared_Shaders");
        }

        /// <summary>
        /// live Addressables 必须和 expected 逐组一致：组存在、条目数、IncludeInBuild、PackTogether、StaticContent=false；
        /// 闭包前缀下不能有 expected 之外的组（旧组 Shared_GameKit 或新拆出的多组）。
        /// </summary>
        static void VerifyLiveGroups(GroupClosure closure)
        {
            AddressableAssetSettings settings = AddressableAssetSettingsDefaultObject.Settings;
            Check(settings != null, "Addressables 设置可用");
            if (settings == null) return;
            Check(settings.FindGroup(LegacyGroupName) == null, $"旧组 {LegacyGroupName} 已从 Addressables 删除");
            if (!closure.Present)
            {
                VerifyRemoval(settings);
                return;
            }
            int liveScopeEntries = 0;
            foreach (string name in closure.Scope)
            {
                AddressableAssetGroup group = settings.FindGroup(name);
                Check(group != null, $"live Addressables 有组 {name}");
                if (group == null) continue;
                liveScopeEntries += group.entries.Count;
                Check(group.entries.Count == closure.Entries[name],
                    $"live {name} 条目数 {group.entries.Count} = expected {closure.Entries[name]}");
                BundledAssetGroupSchema schema = group.GetSchema<BundledAssetGroupSchema>();
                Check(schema != null, $"live {name} 有 BundledAssetGroupSchema");
                if (schema == null) continue;
                Check(schema.IncludeInBuild == closure.IncludeInBuild[name],
                    $"live {name} IncludeInBuild = expected {closure.IncludeInBuild[name]}");
                bool packTogether =
                    schema.BundleMode == BundledAssetGroupSchema.BundlePackingMode.PackTogether;
                Check(packTogether == closure.PackTogether[name],
                    $"live {name} BundleMode=PackTogether 与 expected 一致");
                ContentUpdateGroupSchema update = group.GetSchema<ContentUpdateGroupSchema>();
                Check(update != null && !update.StaticContent, $"live {name} StaticContent=false");
            }
            Check(liveScopeEntries == closure.TotalEntries,
                $"live assertionScope 条目总数 {liveScopeEntries} = expected totals {closure.TotalEntries}");
            List<string> strays = settings.groups
                .Where(group => group != null && !closure.Scope.Contains(group.Name) &&
                                closure.Prefixes.Any(prefix => group.Name.StartsWith(prefix, StringComparison.Ordinal)))
                .Select(group => group.Name).ToList();
            Check(strays.Count == 0,
                $"闭包前缀下没有 expected 之外的组" +
                (strays.Count == 0 ? "" : $"；多出 {string.Join(", ", strays)}"));
        }

        /// <summary>
        /// expected 不存在时的整体移除断言：内容根、GameKit/场景组前缀、关卡 label 都不能留，Shared_Shaders 必须还是 6 条框架 shader。
        /// 只删 expected/module、漏删组资产的局部移除在这里红。
        /// </summary>
        static void VerifyRemoval(AddressableAssetSettings settings)
        {
            Check(!Directory.Exists(Path.Combine(ProjectRoot, ContentRootPath)),
                $"3D Game Kit 内容根 {ContentRootPath} 已删除");
            List<string> leftoverGroups = settings.groups
                .Where(group => group != null && RemovalGroupPrefixes.Any(prefix =>
                    group.Name.StartsWith(prefix, StringComparison.Ordinal)))
                .Select(group => group.Name).ToList();
            Check(leftoverGroups.Count == 0,
                $"没有 {string.Join("/", RemovalGroupPrefixes)} 前缀的组残留" +
                (leftoverGroups.Count == 0 ? "" : $"；多出 {string.Join(", ", leftoverGroups)}"));
            List<string> leftoverLabels = settings.GetLabels()
                .Where(label => RemovalLabelPrefixes.Any(prefix =>
                    label.StartsWith(prefix, StringComparison.Ordinal)))
                .ToList();
            Check(leftoverLabels.Count == 0,
                $"没有 {string.Join("/", RemovalLabelPrefixes)} 前缀的 label 残留" +
                (leftoverLabels.Count == 0 ? "" : $"；多出 {string.Join(", ", leftoverLabels)}"));
            AddressableAssetGroup shaders = settings.FindGroup(SharedShadersGroupName);
            Check(shaders != null, $"{SharedShadersGroupName} 分组保留");
            if (shaders == null) return;
            List<string> keys = shaders.entries.Select(entry => entry.address).ToList();
            List<string> missing = FrameworkShaderKeys.Where(key => !keys.Contains(key)).ToList();
            Check(keys.Count == FrameworkShaderKeys.Length && missing.Count == 0,
                $"{SharedShadersGroupName} 保留 {FrameworkShaderKeys.Length} 条框架 shader" +
                (missing.Count == 0 ? "" : $"；缺 {string.Join(", ", missing)}") +
                (keys.Count == FrameworkShaderKeys.Length ? "" : $"；实际 {keys.Count} 条"));
            Check(!keys.Contains("Shader/TmpSdf"), $"{SharedShadersGroupName} 不含 GameKit 的 Shader/TmpSdf");
            List<string> loadingProblems = LiveGameKitLoadingRemovalProblems(settings);
            Check(loadingProblems.Count == 0,
                "3D Game Kit 整体移除后无加载界面残留（组件/catalog 映射/预制体/prefab key/生成物/离线产品）" +
                (loadingProblems.Count == 0 ? "" : "：" + string.Join("；", loadingProblems)));
        }

        /// <summary>移除分支检查的输入：3D Game Kit 与正式加载界面内容整体移除后，任一残留都让检查红。</summary>
        internal sealed class GameKitLoadingRemovalState
        {
            public bool ComponentExists;
            public bool CatalogExists;
            public bool PrefabExists;
            public bool AddressableKeyExists;
            public string AssetKeysText = "";
            public string ResourcePathsText = "";
            public bool OfflineProductDeclared;
            public bool OfflineProductInDevelopmentProducts;
        }

        internal static List<string> GameKitLoadingRemovalProblems(GameKitLoadingRemovalState state)
        {
            var problems = new List<string>();
            if (state == null) return problems;
            if (state.ComponentExists)
                problems.Add("GameKit 加载组件仍在：Assets/Scripts/Gameplay/GameKit/Presentation/GameKitLoadingInterface.cs");
            if (state.PrefabExists)
                problems.Add("GameKit 加载界面预制体仍在：Assets/Prefabs/GameKit/GameKitLoadingInterface.prefab");
            if (state.CatalogExists)
                problems.Add("GameKitLoadingCatalog 映射代码仍在：Assets/Scripts/Gameplay/GameKit/Presentation/GameKitLoadingCatalog.cs");
            if (state.AddressableKeyExists)
                problems.Add("Addressables 仍有 GameKit 加载界面 prefab key：UI/GameKitLoadingInterface");
            if (!string.IsNullOrEmpty(state.AssetKeysText) &&
                (state.AssetKeysText.Contains("UI_GameKitLoadingInterface") ||
                 state.AssetKeysText.Contains("GameKitLoadingInterface")))
                problems.Add("生成物 AssetKeys.cs 仍含 GameKit 加载界面 key");
            if (!string.IsNullOrEmpty(state.ResourcePathsText) &&
                (state.ResourcePathsText.Contains("Shared_GameKitUI") ||
                 state.ResourcePathsText.Contains("GameKitLoadingInterface")))
                problems.Add("生成物 JunoFrameworkResourcePaths.json 仍含 Shared_GameKitUI/GameKitLoadingInterface");
            if (state.OfflineProductDeclared)
                problems.Add("产品 offline-gamekit-windows 仍在 JunoFrameworkModules.json");
            if (state.OfflineProductInDevelopmentProducts)
                problems.Add("developmentProducts 仍含 offline-gamekit-windows");
            return problems;
        }

        internal static List<string> LiveGameKitLoadingRemovalProblems(AddressableAssetSettings settings)
        {
            var state = new GameKitLoadingRemovalState();
            state.ComponentExists = File.Exists(Path.Combine(ProjectRoot,
                "Assets/Scripts/Gameplay/GameKit/Presentation/GameKitLoadingInterface.cs"));
            state.CatalogExists = File.Exists(Path.Combine(ProjectRoot,
                "Assets/Scripts/Gameplay/GameKit/Presentation/GameKitLoadingCatalog.cs"));
            state.PrefabExists = File.Exists(Path.Combine(ProjectRoot,
                "Assets/Prefabs/GameKit/GameKitLoadingInterface.prefab"));
            if (settings != null)
            {
                state.AddressableKeyExists = settings.groups.Where(group => group != null)
                    .SelectMany(group => group.entries)
                    .Any(entry => entry != null && entry.address == "UI/GameKitLoadingInterface");
            }
            string assetKeys = Path.Combine(ProjectRoot, "Assets/Scripts/Game/Generated/AssetKeys.cs");
            if (File.Exists(assetKeys)) state.AssetKeysText = File.ReadAllText(assetKeys);
            string resourcePaths = Path.Combine(ProjectRoot, "ProjectSettings/JunoFrameworkResourcePaths.json");
            if (File.Exists(resourcePaths)) state.ResourcePathsText = File.ReadAllText(resourcePaths);
            string config = Path.Combine(ProjectRoot, JunoFrameworkModuleCatalog.ModulesPath);
            if (File.Exists(config))
            {
                try
                {
                    JObject root = JObject.Parse(File.ReadAllText(config));
                    state.OfflineProductDeclared = (root["products"] as JArray)?.OfType<JObject>()
                        .Any(item => (string)item["id"] == "offline-gamekit-windows") == true;
                    state.OfflineProductInDevelopmentProducts = (root["developmentProducts"] as JArray)?
                        .Values<string>().Contains("offline-gamekit-windows") == true;
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"{Tag} 读 JunoFrameworkModules.json 失败：{e.Message}");
                }
            }
            return GameKitLoadingRemovalProblems(state);
        }

        /// <summary>
        /// A5：Android Mono/Resources 的 l2-ads-off/on fixture。关：除 core 外没有模块、无 Ads 程序集/热更条目；
        /// 开：只多 game-ads，程序集/热更/探针都在；两者都不在 developmentProducts（最小 L2 产品只出 release）。
        /// </summary>
        static void AdsFixtures()
        {
            string config = Path.Combine(ProjectRoot, JunoFrameworkModuleCatalog.ModulesPath);

            ResolutionResult off = Resolve(config, "l2-ads-off", BuildTarget.Android, false);
            Check(off.Ok && off.Plan != null, "l2-ads-off 可解析");
            if (off.Plan != null)
            {
                Check(off.Plan.Product.Platform == "Android" && off.Plan.Product.ScriptingBackend == "Mono" &&
                      off.Plan.Product.Update == "Resources" && off.Plan.Product.Distribution == "Mobile" &&
                      !off.Plan.Product.OfflineGameplay &&
                      off.Plan.Tests.Profile == JunoFrameworkModuleCatalog.TestProfileFrameworkOnly,
                    "l2-ads-off 是 Android/Mono/Resources/Mobile/FrameworkOnly");
                Check(NonCoreModules(off.Plan).SequenceEqual(Array.Empty<string>()),
                    "l2-ads-off 除 core 外没有启用模块");
                Check(!off.Plan.Modules.Enabled.Contains("game-ads") &&
                      !off.Plan.Assemblies.Compile.Contains("JunoFramework.Game.Ads") &&
                      !off.Plan.HotUpdate.HotOrder.Any(h => h.Name == "JunoFramework.Game.Ads"),
                    "l2-ads-off 没有 Ads 程序集和热更条目");
                BuildPlanProbeModule offProbe = off.Plan.Probe.FirstOrDefault(probe => probe.Id == "game-ads");
                Check(offProbe != null && !offProbe.Enabled &&
                      offProbe.Assemblies.Contains("JunoFramework.Game.Ads") && offProbe.Namespaces.Count == 0 &&
                      offProbe.Types.SequenceEqual(new[] { "JunoFramework.Game.Ads.NativeAdService" }),
                    "l2-ads-off 的 Ads 探针 Enabled=false，只列模块私有实现类型");
                Check(!off.Plan.DevelopmentProducts.Contains("l2-ads-off"), "l2-ads-off 不在 developmentProducts");
                Check(off.Plan.NativePlugins.Count == 0, "l2-ads-off 没有原生插件");
            }

            ResolutionResult on = Resolve(config, "l2-ads-on", BuildTarget.Android, false);
            Check(on.Ok && on.Plan != null, "l2-ads-on 可解析");
            if (on.Plan != null)
            {
                Check(NonCoreModules(on.Plan).SequenceEqual(new[] { "game-ads" }),
                    "l2-ads-on 除 core 外只启用 game-ads");
                Check(on.Plan.Assemblies.Compile.Contains("JunoFramework.Game.Ads") &&
                      on.Plan.HotUpdate.HotOrder.Any(h => h.Name == "JunoFramework.Game.Ads" && !h.DevOnly),
                    "l2-ads-on 的 Ads 程序集在 compile 和 hotOrder（devOnly=false）里");
                BuildPlanProbeModule onProbe = on.Plan.Probe.FirstOrDefault(probe => probe.Id == "game-ads");
                Check(onProbe != null && onProbe.Enabled &&
                      onProbe.Assemblies.Contains("JunoFramework.Game.Ads") && onProbe.Namespaces.Count == 0 &&
                      onProbe.Types.SequenceEqual(new[] { "JunoFramework.Game.Ads.NativeAdService" }) &&
                      !onProbe.Types.Contains("JunoFramework.Game.Ads.IAdService") &&
                      !onProbe.Types.Contains("JunoFramework.Game.Ads.NoAdService"),
                    "l2-ads-on 的 Ads 探针 Enabled=true，probeTypes 不列 Contracts 契约");
                Check(!on.Plan.DevelopmentProducts.Contains("l2-ads-on"), "l2-ads-on 不在 developmentProducts");
                Check(on.Plan.NativePlugins.Count == 0, "l2-ads-on 没有原生插件");
            }
        }

        /// <summary>
        /// A6：Windows Mono/None 的 l2-login-only fixture。开：除 core 外只有共享模块 + game-login，
        /// Login 程序集在 compile/热更/探针里，能力 Server 由它提供；关：l2-appupdate-off（同等无 Login Windows release）
        /// 的探针 Enabled=false、程序集/热更里没有 Login。两者都不在 developmentProducts（最小 L2 产品只出 release）。
        /// </summary>
        static void LoginFixtures()
        {
            string config = Path.Combine(ProjectRoot, JunoFrameworkModuleCatalog.ModulesPath);

            ResolutionResult on = Resolve(config, "l2-login-only", BuildTarget.StandaloneWindows64, false);
            Check(on.Ok && on.Plan != null, "l2-login-only 可解析");
            if (on.Plan != null)
            {
                Check(on.Plan.Product.Platform == "StandaloneWindows64" && on.Plan.Product.ScriptingBackend == "Mono" &&
                      on.Plan.Product.Update == "None" && on.Plan.Product.Distribution == "Standalone" &&
                      !on.Plan.Product.OfflineGameplay &&
                      on.Plan.Tests.Profile == JunoFrameworkModuleCatalog.TestProfileFrameworkOnly,
                    "l2-login-only 是 Windows/Mono/None/Standalone/FrameworkOnly");
                Check(NonCoreModules(on.Plan).SequenceEqual(new[] { "game-login", "game-services", "protocol", "tables" }),
                    "l2-login-only 除 core 外只启用 game-login、game-services 和共享模块 protocol/tables");
                Check(on.Plan.Assemblies.Compile.Contains("JunoFramework.Game.Login") &&
                      on.Plan.HotUpdate.HotOrder.Any(h => h.Name == "JunoFramework.Game.Login" && !h.DevOnly),
                    "l2-login-only 的 Login 程序集在 compile 和 hotOrder（devOnly=false）里");
                Check(!on.Plan.Assemblies.Compile.Contains("JunoFramework.Game.Ads") &&
                      !on.Plan.HotUpdate.HotOrder.Any(h => h.Name == "JunoFramework.Game.Ads"),
                    "l2-login-only 没有 Ads 程序集和热更条目");
                BuildPlanProbeModule onProbe = on.Plan.Probe.FirstOrDefault(probe => probe.Id == "game-login");
                Check(onProbe != null && onProbe.Enabled &&
                      onProbe.Assemblies.Contains("JunoFramework.Game.Login") && onProbe.Namespaces.Count == 0 &&
                      onProbe.Types.SequenceEqual(new[]
                      {
                          "JunoFramework.Game.Login.NativeLoginSdk",
                          "JunoFramework.Game.Login.NetLoginService",
                          "JunoFramework.Game.Login.PlayerDataFeed",
                      }) &&
                      onProbe.Types.All(type => !type.Contains(".Contracts.")) &&
                      !onProbe.Types.Any(type => type.Contains("ILogin") || type.Contains("PlayerSession")),
                    "l2-login-only 的 Login 探针 Enabled=true，probeTypes 只列模块私有实现类型（不列 Contracts 契约）");
                Check(on.Plan.Tests.Capabilities.Contains("Server") &&
                      on.Plan.Defines.Contains("JUNOFRAMEWORK_TEST_CAP_SERVER"),
                    "l2-login-only 的 Server 能力由 game-login 单独提供，不要求 game-net");
                Check(!on.Plan.DevelopmentProducts.Contains("l2-login-only"), "l2-login-only 不在 developmentProducts");
            }

            ResolutionResult off = Resolve(config, "l2-appupdate-off", BuildTarget.StandaloneWindows64, false);
            Check(off.Ok && off.Plan != null, "l2-appupdate-off 可解析（无 Login 的 Windows release）");
            if (off.Plan != null)
            {
                Check(!off.Plan.Modules.Enabled.Contains("game-login") &&
                      !off.Plan.Assemblies.Compile.Contains("JunoFramework.Game.Login") &&
                      !off.Plan.HotUpdate.HotOrder.Any(h => h.Name == "JunoFramework.Game.Login"),
                    "l2-appupdate-off 没有 Login 模块、程序集和热更条目");
                BuildPlanProbeModule offProbe = off.Plan.Probe.FirstOrDefault(probe => probe.Id == "game-login");
                Check(offProbe != null && !offProbe.Enabled &&
                      offProbe.Assemblies.Contains("JunoFramework.Game.Login") &&
                      offProbe.Types.Contains("JunoFramework.Game.Login.NetLoginService"),
                    "l2-appupdate-off 的 Login 探针 Enabled=false，仍列模块私有实现类型（检查它们缺席）");
            }
        }

        /// <summary>
        /// A6：Windows Mono/None 的 l2-net-only fixture。开：除 core 外只有共享模块 + game-net，
        /// Net 程序集在 compile/热更/探针里，能力 Server 由它提供；共享模块（Protocol、Gameplay.Service）不是可选项，
        /// compile 和审计 expected 都必须带它们（N2）。l2-login-only 仍不带 Net，Net 探针 Enabled=false。
        /// hotOrder 的 Net 在 Login 之前（真实配置里两者同时开时先加载 Net）。两者都不在 developmentProducts。
        /// </summary>
        static void NetFixtures()
        {
            string config = Path.Combine(ProjectRoot, JunoFrameworkModuleCatalog.ModulesPath);

            ResolutionResult on = Resolve(config, "l2-net-only", BuildTarget.StandaloneWindows64, false);
            Check(on.Ok && on.Plan != null, "l2-net-only 可解析");
            if (on.Plan != null)
            {
                BuildPlan plan = on.Plan;
                Check(plan.Product.Platform == "StandaloneWindows64" && plan.Product.ScriptingBackend == "Mono" &&
                      plan.Product.Update == "None" && plan.Product.Distribution == "Standalone" &&
                      !plan.Product.OfflineGameplay &&
                      plan.Tests.Profile == JunoFrameworkModuleCatalog.TestProfileFrameworkOnly,
                    "l2-net-only 是 Windows/Mono/None/Standalone/FrameworkOnly");
                Check(NonCoreModules(plan).SequenceEqual(new[] { "game-net", "game-services", "protocol", "tables" }),
                    "l2-net-only 除 core 外只启用 game-net、game-services 和共享模块 protocol/tables");
                Check(plan.Assemblies.Compile.Contains("JunoFramework.Game.Net") &&
                      plan.Assemblies.Compile.Contains("JunoFramework.Protocol") &&
                      plan.Assemblies.Compile.Contains("JunoFramework.Gameplay.Service"),
                    "l2-net-only 的 compile 含 Net、Protocol 和共享的 Gameplay.Service");
                List<string> expected = BuildArtifactAudit.ExpectedAssemblies(plan, false);
                Check(expected.Contains("JunoFramework.Game.Net") && expected.Contains("JunoFramework.Protocol") &&
                      expected.Contains("JunoFramework.Gameplay.Service") &&
                      !expected.Contains("JunoFramework.Game.Login") && !expected.Contains("JunoFramework.Game.Ads"),
                    "l2-net-only 的审计 expected 含 Net/Protocol/Gameplay.Service，不含 Login/Ads");
                Check(BuildArtifactAudit.CompareManagedAssemblies(expected, expected, "l2-net-only-managed", "l2-net-only").Count == 0,
                    "l2-net-only expected/actual 一致时 0 UNEXPECTED/MISSING");
                List<string> missingShared = expected.Where(name => name != "JunoFramework.Gameplay.Service").ToList();
                Check(BuildArtifactAudit.CompareManagedAssemblies(expected, missingShared, "l2-net-only-managed", "l2-net-only")
                          .Any(issue => issue.RuleId == "BUILD-ARTIFACT-MISSING" &&
                                        issue.Message.Contains("JunoFramework.Gameplay.Service")),
                    "反例：l2-net-only 实际产物缺共享的 Gameplay.Service 必须 MISSING（共享模块不可裁）");
                Check(plan.HotUpdate.HotOrder.Any(h => h.Name == "JunoFramework.Game.Net" && !h.DevOnly),
                    "l2-net-only 的 Net 程序集在 hotOrder（devOnly=false）里");
                BuildPlanProbeModule onProbe = plan.Probe.FirstOrDefault(probe => probe.Id == "game-net");
                Check(onProbe != null && onProbe.Enabled &&
                      onProbe.Assemblies.SequenceEqual(new[] { "JunoFramework.Game.Net" }) && onProbe.Namespaces.Count == 0 &&
                      onProbe.Types.SequenceEqual(new[]
                      {
                          "JunoFramework.Game.Net.ConnectionWatcher",
                          "JunoFramework.Game.Net.GameConnection",
                          "JunoFramework.Game.Net.GameConnectionRunner",
                      }) &&
                      onProbe.Types.All(type => type.StartsWith("JunoFramework.Game.Net.", StringComparison.Ordinal)),
                    "l2-net-only 的 Net 探针 Enabled=true，只列模块私有实现类型");
                Check(plan.Tests.Capabilities.Contains("Server") && plan.Defines.Contains("JUNOFRAMEWORK_TEST_CAP_SERVER"),
                    "l2-net-only 的 Server 能力由 game-net 提供（N2：至少一个提供方）");
                Check(!plan.DevelopmentProducts.Contains("l2-net-only"), "l2-net-only 不在 developmentProducts");
            }

            ResolutionResult login = Resolve(config, "l2-login-only", BuildTarget.StandaloneWindows64, false);
            Check(login.Ok && login.Plan != null, "l2-login-only 仍可解析（共享模块口径不变）");
            if (login.Plan != null)
            {
                BuildPlan plan = login.Plan;
                Check(plan.Assemblies.Compile.Contains("JunoFramework.Protocol") &&
                      plan.Assemblies.Compile.Contains("JunoFramework.Gameplay.Service") &&
                      !plan.Assemblies.Compile.Contains("JunoFramework.Game.Net"),
                    "l2-login-only 的 compile 仍含共享 Protocol/Gameplay.Service，不含 Net");
                List<string> expected = BuildArtifactAudit.ExpectedAssemblies(plan, false);
                Check(expected.Contains("JunoFramework.Protocol") && expected.Contains("JunoFramework.Gameplay.Service") &&
                      !expected.Contains("JunoFramework.Game.Net"),
                    "l2-login-only 的审计 expected 带共享模块、不带 Net（缺席探针查它）");
                BuildPlanProbeModule loginProbe = plan.Probe.FirstOrDefault(probe => probe.Id == "game-net");
                Check(loginProbe != null && !loginProbe.Enabled &&
                      loginProbe.Assemblies.Contains("JunoFramework.Game.Net") &&
                      loginProbe.Types.Contains("JunoFramework.Game.Net.GameConnection"),
                    "l2-login-only 的 Net 探针 Enabled=false，仍列实现类型（检查缺席）");
            }

            ResolutionResult all = ResolveEditorAll(config);
            if (all.Ok && all.Plan != null)
            {
                int netIndex = all.Plan.HotUpdate.HotOrder.FindIndex(h => h.Name == "JunoFramework.Game.Net");
                int loginIndex = all.Plan.HotUpdate.HotOrder.FindIndex(h => h.Name == "JunoFramework.Game.Login");
                Check(netIndex >= 0 && loginIndex >= 0 && netIndex < loginIndex,
                    "hotOrder 里 JunoFramework.Game.Net 在 JunoFramework.Game.Login 之前");
            }
            else
            {
                Check(false, "editor-all 可解析（查 Net/Login 热更顺序）");
            }
        }

        static IEnumerable<string> NonCoreModules(BuildPlan plan) =>
            plan.Modules.Enabled.Where(id => id != JunoFrameworkModuleCatalog.CoreModuleId);

        /// <summary>
        /// development 只允许 JunoFrameworkModules.json 的 developmentProducts 列表里的 full 产品。
        /// 正例真实进入 BuildPlanScope（不是只看 JSON 字段）；负例检查 Enter 失败、ruleId/FailureRuleId
        /// 和“被拦时不改全局宏”。测试结束复位静态 FailureRuleId。
        /// </summary>
        static void DevelopmentProductsRule()
        {
            string config = Path.Combine(ProjectRoot, JunoFrameworkModuleCatalog.ModulesPath);

            bool gameKitPresent = File.Exists(Path.Combine(ProjectRoot, ExpectedGroupsPath));
            string[] allowed = gameKitPresent
                ? new[] { "offline-windows", "offline-gamekit-windows", "online-windows", "online-android", "online-webgl" }
                : new[] { "offline-windows", "online-windows", "online-android", "online-webgl" };
            BuildTarget[] allowedTargets = gameKitPresent
                ? new[]
                {
                    BuildTarget.StandaloneWindows64, BuildTarget.StandaloneWindows64, BuildTarget.StandaloneWindows64,
                    BuildTarget.Android, BuildTarget.WebGL,
                }
                : new[]
                {
                    BuildTarget.StandaloneWindows64, BuildTarget.StandaloneWindows64,
                    BuildTarget.Android, BuildTarget.WebGL,
                };
            for (int i = 0; i < allowed.Length; i++)
            {
                string id = allowed[i];
                NamedBuildTarget named = NamedBuildTarget.FromBuildTargetGroup(
                    BuildPipeline.GetBuildTargetGroup(allowedTargets[i]));
                string before = PlayerSettings.GetScriptingDefineSymbols(named) ?? "";
                try
                {
                    ResolutionResult result = Resolve(config, id, allowedTargets[i], false);
                    Check(result.Ok && result.Plan != null && result.Plan.DevelopmentProducts.Contains(id),
                        $"{id}：生产配置解析成功，且在 developmentProducts 里");
                    if (result.Plan == null) continue;

                    BuildPlanScope scope = BuildPlanScope.Enter(result.Plan, true, false, null,
                        out string problem, out string ruleId);
                    Check(scope != null && ruleId == null && BuildPlanScope.FailureRuleId == null,
                        $"{id}：development 真实进入 scope，ruleId 为空" +
                        (problem == null ? "" : $"（{problem}）"));
                    if (scope == null) continue;
                    scope.Dispose();
                    Check(scope.RestoreProblem == null &&
                          (PlayerSettings.GetScriptingDefineSymbols(named) ?? "") == before,
                        $"{id}：Dispose 后 RestoreProblem 为空、PlayerSettings 宏还原一致");
                }
                finally
                {
                    PlayerSettings.SetScriptingDefineSymbols(named, before);
                    AssetDatabase.SaveAssets();
                }
            }

            string[] blocked = { "l2-appupdate-off", "l2-appupdate-on" };
            NamedBuildTarget windows = NamedBuildTarget.FromBuildTargetGroup(
                BuildPipeline.GetBuildTargetGroup(BuildTarget.StandaloneWindows64));
            foreach (string id in blocked)
            {
                string before = PlayerSettings.GetScriptingDefineSymbols(windows) ?? "";
                BuildPlanScope scope = null;
                try
                {
                    ResolutionResult result = Resolve(config, id, BuildTarget.StandaloneWindows64, false);
                    Check(result.Ok && result.Plan != null && !result.Plan.DevelopmentProducts.Contains(id),
                        $"{id}：L2 fixture 可解析，且不在 developmentProducts 里");
                    if (result.Plan == null) continue;

                    scope = BuildPlanScope.Enter(result.Plan, true, false, null,
                        out string problem, out string ruleId);
                    Check(scope == null && ruleId == BuildPlanScope.DevFullOnlyRuleId &&
                          BuildPlanScope.FailureRuleId == BuildPlanScope.DevFullOnlyRuleId &&
                          problem != null && problem.Contains("developmentProducts"),
                        $"{id}：development 被 {BuildPlanScope.DevFullOnlyRuleId} 拦住（ruleId/FailureRuleId 一致）");
                    Check((PlayerSettings.GetScriptingDefineSymbols(windows) ?? "") == before,
                        $"{id}：被拦后 PlayerSettings 宏没有变化");
                }
                finally
                {
                    if (scope != null) scope.Dispose();
                    PlayerSettings.SetScriptingDefineSymbols(windows, before);
                    AssetDatabase.SaveAssets();
                }
            }

            // 静态 FailureRuleId 是上一次 Enter 的残留；空计划 Enter 在入口复位，不碰全局状态。
            BuildPlanScope.Enter(null, false, false, null, out _, out _);
            Check(BuildPlanScope.FailureRuleId == null, "测试结束 BuildPlanScope.FailureRuleId 已复位");
        }

        /// <summary>
        /// codeRules/hotOrder 的具体值是游戏 JSON 数据。用一份临时 fixture 证明“JSON 写什么，计划就是什么”，
        /// 这样只改游戏 JSON 时不需要动 Assets/Scripts/Editor/**（A5/A10）。
        /// </summary>
        static void CodeRulesAndHotOrderFixture()
        {
            JObject gameModule = Module("fixture-game");
            gameModule["hotAssemblies"] = Strings("Fixture.Hot", "Fixture.DevHot");
            JObject root = Config(BasicProduct("fixture-game"), gameModule);
            root["codeRules"] = new JObject
            {
                ["protocolFreeAssemblies"] = Strings("Fixture.ProtocolFree"),
                ["gameLayerFolder"] = "Assets/Scripts/FixtureGame/",
                ["gameLayerUntilSplit"] = Strings("Fixture.Tests"),
            };
            root["hotOrder"] = new JArray(
                new JObject { ["name"] = "Fixture.Hot", ["devOnly"] = false },
                new JObject { ["name"] = "Fixture.DevHot", ["devOnly"] = true });

            ResolutionResult result = Resolve(WriteConfig("fixture-coderules", root));
            Check(result.Ok && result.Plan.CodeRules.GameLayerFolder == "Assets/Scripts/FixtureGame/" &&
                  result.Plan.CodeRules.ProtocolFreeAssemblies.SequenceEqual(new[] { "Fixture.ProtocolFree" }) &&
                  result.Plan.CodeRules.GameLayerUntilSplit.SequenceEqual(new[] { "Fixture.Tests" }),
                "fixture：codeRules 写什么计划就是什么（不依赖生产 JSON 值）");
            List<BuildPlanHotEntry> fixtureHot = result.Plan.HotUpdate.HotOrder
                .Where(h => h.Name.StartsWith("Fixture.", StringComparison.Ordinal)).ToList();
            Check(fixtureHot.Select(h => h.Name).SequenceEqual(new[] { "Fixture.Hot", "Fixture.DevHot" }) &&
                  !fixtureHot[0].DevOnly && fixtureHot[1].DevOnly,
                "fixture：hotOrder 按 JSON 显式顺序和 DevOnly 进计划（不依赖生产 JSON 值）");

            // 负例：只改 JSON 里的顺序，计划必须跟着变（证明顺序是数据，不是框架常量）。
            JObject reversed = (JObject)root.DeepClone();
            reversed["hotOrder"] = new JArray(
                new JObject { ["name"] = "Fixture.DevHot", ["devOnly"] = true },
                new JObject { ["name"] = "Fixture.Hot", ["devOnly"] = false });
            ResolutionResult reversedResult = Resolve(WriteConfig("fixture-coderules-reversed", reversed));
            List<BuildPlanHotEntry> reversedHot = reversedResult.Plan?.HotUpdate?.HotOrder?
                .Where(h => h.Name.StartsWith("Fixture.", StringComparison.Ordinal)).ToList();
            Check(reversedResult.Ok && reversedHot != null &&
                  reversedHot.Select(h => h.Name).SequenceEqual(new[] { "Fixture.DevHot", "Fixture.Hot" }),
                "fixture 负例：只改 JSON 的 hotOrder 顺序，计划顺序跟着变");
        }

        static void DefaultOptionsRule()
        {
            var defaults = new ModuleResolveOptions();
            string expected = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            Check(Path.GetFullPath(defaults.ProjectRoot) == expected,
                "默认 ProjectRoot 是 Application.dataPath/..，不是进程 cwd");
            ResolutionResult result = ModuleResolver.ResolveProduct("offline-windows");
            Check(result.Ok && result.Plan != null && result.Plan.Product.Id == "offline-windows",
                "默认选项按工程根解析生产产品");
        }

        // ---- 规则正反例 ----

        static void MissingConfig()
        {
            ResolutionResult result = Resolve(Path.Combine(_dir, "not-there.json"));
            Check(!result.Ok && result.Plan == null && HasError(result, ResolutionRules.JsonMissing),
                "缺 JSON：MOD-JSON-MISSING，无 plan");
        }

        static void SchemaRules()
        {
            JObject oldVersion = BaseConfig();
            oldVersion["schemaVersion"] = 1;
            ResolutionResult version = Resolve(WriteConfig("schema-version", oldVersion));
            Check(HasError(version, ResolutionRules.Schema) && version.Plan == null &&
                  Messages(version).Contains("schemaVersion") && Messages(version).Contains("defaultProducts") &&
                  Messages(version).Contains("distribution"),
                "旧 schemaVersion 1：MOD-SCHEMA，给出去 defaultProducts/补 distribution 的迁移提示，无 plan");

            JObject legacyDefaults = BaseConfig();
            AddProduct(legacyDefaults, BasicProduct());
            legacyDefaults["defaultProducts"] = new JObject { ["windowsOffline"] = "offline-windows" };
            ResolutionResult defaults = Resolve(WriteConfig("schema-default-products", legacyDefaults));
            Check(HasError(defaults, ResolutionRules.Schema) && defaults.Plan == null &&
                  Messages(defaults).Contains("defaultProducts") &&
                  Messages(defaults).Contains("schemaVersion 2 迁移"),
                "schemaVersion 2 还写 defaultProducts：MOD-SCHEMA 指出旧字段和迁移说明，无 plan");

            JObject unknown = BaseConfig();
            unknown["unexpected"] = true;
            ResolutionResult unknownResult = Resolve(WriteConfig("schema-unknown", unknown));
            Check(HasError(unknownResult, ResolutionRules.Schema), "未知字段：MOD-SCHEMA");

            JObject module = Module("a");
            module["bogus"] = 1;
            ResolutionResult moduleResult = Resolve(WriteConfig("schema-module", Config(BasicProduct(), module)));
            Check(HasError(moduleResult, ResolutionRules.Schema), "模块未知字段：MOD-SCHEMA");

            // A-4：codeRules 缺块 = 框架空值（不报错）；坏字段/重复项照旧报 MOD-SCHEMA / MOD-DUPLICATE。
            ResolutionResult noRules = Resolve(WriteConfig("schema-no-coderules", Config(BasicProduct())));
            Check(noRules.Ok && noRules.Plan.CodeRules != null &&
                  noRules.Plan.CodeRules.ProtocolFreeAssemblies.Count == 0 &&
                  noRules.Plan.CodeRules.GameLayerFolder == "" &&
                  noRules.Plan.CodeRules.GameLayerUntilSplit.Count == 0,
                "codeRules 缺块 = 框架空值，不报错");

            JObject badRules = Config(BasicProduct());
            badRules["codeRules"] = new JObject { ["gameLayerFolder"] = "   " };
            ResolutionResult badRulesResult = Resolve(WriteConfig("schema-coderules-blank", badRules));
            Check(HasError(badRulesResult, ResolutionRules.Schema) && badRulesResult.Plan == null,
                "codeRules.gameLayerFolder 是空白字符串：MOD-SCHEMA，无 plan");

            JObject dupRules = Config(BasicProduct());
            dupRules["codeRules"] = new JObject
            {
                ["protocolFreeAssemblies"] = Strings("A", "A"),
                ["gameLayerUntilSplit"] = Strings("B", "B"),
            };
            ResolutionResult dupRulesResult = Resolve(WriteConfig("schema-coderules-duplicate", dupRules));
            Check(HasError(dupRulesResult, ResolutionRules.Duplicate),
                "codeRules 名单重复项：MOD-DUPLICATE");

            JObject unknownRules = Config(BasicProduct());
            unknownRules["codeRules"] = new JObject { ["unexpected"] = true };
            ResolutionResult unknownRulesResult = Resolve(WriteConfig("schema-coderules-unknown", unknownRules));
            Check(HasError(unknownRulesResult, ResolutionRules.Schema),
                "codeRules 未知字段：MOD-SCHEMA");

            JObject badPrefix = Config(BasicProduct());
            badPrefix["codeRules"] = new JObject { ["gameLayerFolder"] = "Scripts/Gameplay/" };
            Check(HasError(Resolve(WriteConfig("schema-coderules-prefix", badPrefix)), ResolutionRules.Schema),
                "codeRules.gameLayerFolder 不是 Assets/ 开头：MOD-SCHEMA");

            JObject badSuffix = Config(BasicProduct());
            badSuffix["codeRules"] = new JObject { ["gameLayerFolder"] = "Assets/Scripts/Gameplay" };
            Check(HasError(Resolve(WriteConfig("schema-coderules-suffix", badSuffix)), ResolutionRules.Schema),
                "codeRules.gameLayerFolder 不是 / 结尾：MOD-SCHEMA");

            JObject spaced = Config(BasicProduct());
            spaced["codeRules"] = new JObject { ["gameLayerFolder"] = "  Assets/Scripts/SpacedGame/  " };
            ResolutionResult spacedResult = Resolve(WriteConfig("schema-coderules-spaced", spaced));
            Check(spacedResult.Ok && spacedResult.Plan.CodeRules.GameLayerFolder == "Assets/Scripts/SpacedGame/",
                "codeRules.gameLayerFolder 前后空白会 trim 后再进计划");

            JObject dupCaps = Module("caps-module");
            dupCaps["providesCapabilities"] = Strings("Server", "Server");
            Check(HasError(Resolve(WriteConfig("schema-provides-duplicate", Config(BasicProduct("caps-module"), dupCaps))),
                    ResolutionRules.Duplicate),
                "模块 providesCapabilities 重复项：MOD-DUPLICATE");

            JObject blankCap = Module("caps-module");
            blankCap["providesCapabilities"] = Strings(" ");
            Check(HasError(Resolve(WriteConfig("schema-provides-blank", Config(BasicProduct("caps-module"), blankCap))),
                    ResolutionRules.Schema),
                "模块 providesCapabilities 空字符串：MOD-SCHEMA");

            string malformed = Path.Combine(_dir, "malformed.json");
            File.WriteAllText(malformed, "{ \"schemaVersion\": ");
            Check(HasError(Resolve(malformed), ResolutionRules.Schema), "JSON 语法错误：MOD-SCHEMA");
        }

        static void DistributionRules()
        {
            string[] invalid = { "99", "2", "Web, Mobile", " Standalone " };
            for (int i = 0; i < invalid.Length; i++)
            {
                ResolutionResult result = Resolve(WriteConfig("distribution-bad-" + i,
                    Config(Product("p", "StandaloneWindows64", invalid[i], "None", "Mono"))));
                Check(HasError(result, ResolutionRules.Schema) && result.Plan == null,
                    $"distribution \"{invalid[i]}\" 非法：MOD-SCHEMA，无 plan");
            }

            ResolutionResult standalone = Resolve(WriteConfig("distribution-standalone",
                Config(Product("p", "StandaloneWindows64", "Standalone", "None", "Mono"))));
            Check(standalone.Ok && standalone.Plan.Product.Distribution == "Standalone",
                "distribution Standalone 正常");
            ResolutionResult mobile = Resolve(WriteConfig("distribution-mobile",
                Config(Product("p", "Android", "Mobile", "CodeAndResources", "IL2CPP"))));
            Check(mobile.Ok && mobile.Plan.Product.Distribution == "Mobile",
                "distribution Mobile 正常");
            ResolutionResult web = Resolve(WriteConfig("distribution-web",
                Config(Product("p", "WebGL", "Web", "CodeAndResources", "IL2CPP"))));
            Check(web.Ok && web.Plan.Product.Distribution == "Web",
                "distribution Web 正常");
        }

        static void ProductFieldRules()
        {
            JObject noDistribution = Product("p", "StandaloneWindows64", null, "None", "Mono");
            ResolutionResult missingDistribution = Resolve(WriteConfig("product-missing-distribution", Config(noDistribution)));
            Check(HasError(missingDistribution, ResolutionRules.Schema) && missingDistribution.Plan == null &&
                  Messages(missingDistribution).Contains("distribution"),
                "产品缺 distribution：MOD-SCHEMA，无 plan（不再回退旧文件或平台默认）");

            JObject noUpdate = Product("p", "StandaloneWindows64", "Standalone", "None", "Mono");
            noUpdate.Remove("update");
            ResolutionResult missingUpdate = Resolve(WriteConfig("product-missing-update", Config(noUpdate)));
            Check(HasError(missingUpdate, ResolutionRules.Schema) && missingUpdate.Plan == null &&
                  Messages(missingUpdate).Contains("update"),
                "产品缺 update：MOD-SCHEMA，无 plan（不再默认 None）");

            ResolutionResult explicitFields = Resolve(WriteConfig("product-explicit-fields", Config(BasicProduct())));
            Check(explicitFields.Ok && explicitFields.Plan.Product.Distribution == "Standalone" &&
                  explicitFields.Plan.Product.Update == "None" &&
                  explicitFields.Plan.DistributionSource == "product",
                "显式 distribution/update 正常解析，distributionSource=product");

            JObject editorRoot = BaseConfig();
            AddProduct(editorRoot, BasicProduct());
            ResolutionResult editor = ResolveEditorAll(WriteConfig("product-editor-explicit", editorRoot));
            Check(editor.Ok && editor.Plan != null && editor.Plan.PlanKind == BuildPlan.EditorAllKind &&
                  editor.Plan.DistributionSource == null,
                "editor-all 不要求产品字段、distributionSource 为 null");
        }

        static void UnknownAndDuplicateRules()
        {
            ResolutionResult unknown = Resolve(WriteConfig("unknown-module", Config(BasicProduct("ghost"))));
            Check(HasError(unknown, ResolutionRules.Unknown) && unknown.Plan == null,
                "未定义模块：MOD-UNKNOWN，无 plan");

            JObject root = BaseConfig();
            AddProduct(root, BasicProduct());
            ((JArray)root["modules"]).Add(Module("a"));
            ((JArray)root["modules"]).Add(Module("a"));
            ResolutionResult duplicate = Resolve(WriteConfig("duplicate-module", root));
            Check(HasError(duplicate, ResolutionRules.Duplicate), "重复模块声明：MOD-DUPLICATE");

            ResolutionResult duplicateList = Resolve(WriteConfig("duplicate-list",
                Config(BasicProduct("a", "a"), Module("a"))));
            Check(HasError(duplicateList, ResolutionRules.Duplicate), "产品 modules 重复：MOD-DUPLICATE");

            JObject products = BaseConfig();
            AddProduct(products, BasicProduct());
            AddProduct(products, BasicProduct());
            ResolutionResult duplicateProduct = Resolve(WriteConfig("duplicate-product", products));
            Check(HasError(duplicateProduct, ResolutionRules.Duplicate), "重复产品：MOD-DUPLICATE");
        }

        static void DependencyRules()
        {
            JObject a = Module("a");
            a["requires"] = Strings("b");
            ResolutionResult missing = Resolve(WriteConfig("missing-dep", Config(BasicProduct("a"), a, Module("b"))));
            Check(HasError(missing, ResolutionRules.MissingDependency) && missing.Plan == null,
                "缺必需依赖：MOD-MISSING-DEP，无 plan");
            ResolutionResult satisfied = Resolve(WriteConfig("dep-ok", Config(BasicProduct("a", "b"), a, Module("b"))));
            Check(satisfied.Ok, "依赖显式启用后通过");

            JObject cycleA = Module("a");
            cycleA["requires"] = Strings("b");
            JObject cycleB = Module("b");
            cycleB["requires"] = Strings("a");
            ResolutionResult cycle = Resolve(WriteConfig("cycle", Config(BasicProduct("a", "b"), cycleA, cycleB)));
            Check(HasError(cycle, ResolutionRules.Cycle) && cycle.Plan == null,
                "依赖成环：MOD-CYCLE，无 plan");
        }

        static void ConflictRules()
        {
            JObject a = Module("a");
            a["conflicts"] = Strings("b");
            ResolutionResult conflict = Resolve(WriteConfig("conflict", Config(BasicProduct("a", "b"), a, Module("b"))));
            Check(HasError(conflict, ResolutionRules.Conflict) && conflict.Plan == null,
                "模块冲突：MOD-CONFLICT，无 plan");

            JObject resident = Module("a");
            resident["residentGroups"] = Strings("G");
            JObject onDemand = Module("b");
            onDemand["onDemandGroups"] = Strings("G");
            ResolutionResult groupConflict = Resolve(WriteConfig("group-conflict",
                Config(BasicProduct("a", "b"), resident, onDemand)));
            Check(HasError(groupConflict, ResolutionRules.Conflict), "分组层冲突：MOD-CONFLICT");

            ResolutionResult noConflict = Resolve(WriteConfig("conflict-ok", Config(BasicProduct("a"), a)));
            Check(noConflict.Ok, "未同时启用时不报冲突");
        }

        static void PlatformRules()
        {
            JObject androidOnly = Module("native");
            androidOnly["platforms"] = Strings("Android");
            ResolutionResult mismatch = Resolve(WriteConfig("platform", Config(BasicProduct("native"), androidOnly)));
            Check(HasError(mismatch, ResolutionRules.Platform) && mismatch.Plan == null,
                "模块平台不匹配：MOD-PLATFORM，无 plan");

            JObject windows = Module("native");
            windows["platforms"] = Strings("StandaloneWindows64");
            ResolutionResult match = Resolve(WriteConfig("platform-ok", Config(BasicProduct("native"), windows)));
            Check(match.Ok, "模块平台匹配时通过");
        }

        static void BuildTargetRule()
        {
            string path = WriteConfig("build-target", Config(BasicProduct()));
            ResolutionResult mismatch = Resolve(path, "p", BuildTarget.Android);
            Check(HasError(mismatch, ResolutionRules.BuildTarget) && mismatch.Plan == null,
                "产品平台≠-buildTarget：MOD-BUILD-TARGET，无 plan");
            ResolutionResult match = Resolve(path, "p", BuildTarget.StandaloneWindows64);
            Check(match.Ok, "-buildTarget 与产品平台一致时通过");
        }

        static void UpdateRules()
        {
            // ---- 三档合法组合矩阵：None / Resources / CodeAndResources ----
            ResolutionResult noneStandalone = Resolve(WriteConfig("update-none-standalone",
                Config(Product("p", "StandaloneWindows64", "Standalone", "None", "Mono"))));
            Check(noneStandalone.Ok && noneStandalone.Plan.Product.Update == "None" &&
                  noneStandalone.Plan.HotUpdate.Mode == "None",
                "None+Standalone+Mono 组合有效（offline-windows 档）");

            ResolutionResult resources = Resolve(WriteConfig("update-resources",
                Config(Product("p", "StandaloneWindows64", "Standalone", "Resources", "Mono"))));
            Check(resources.Ok, "Resources+Standalone+Mono 组合有效（online-windows 档）");

            string resourcesWebPath = WriteConfig("update-resources-web",
                Config(Product("test-windows-web", "StandaloneWindows64", "Web", "Resources", "Mono")));
            ResolutionResult resourcesWeb = Resolve(resourcesWebPath, "test-windows-web");
            Check(resourcesWeb.Ok &&
                  resourcesWeb.Plan.Product.Distribution == "Web" &&
                  resourcesWeb.Plan.Product.Update == "Resources" &&
                  resourcesWeb.Plan.HotUpdate.Mode == "Resources",
                "test-windows-web 形状 Resources+Web+Mono 组合有效");

            ResolutionResult resourcesMobile = Resolve(WriteConfig("update-resources-mobile",
                Config(Product("p", "Android", "Mobile", "Resources", "Mono"))));
            Check(resourcesMobile.Ok, "Resources+Mobile+Mono 组合有效");

            ResolutionResult il2cpp = Resolve(WriteConfig("update-il2cpp",
                Config(Product("p", "Android", "Mobile", "CodeAndResources", "IL2CPP"))));
            Check(il2cpp.Ok, "CodeAndResources+IL2CPP 组合有效（online-android 档）");
            Check(il2cpp.Plan != null && il2cpp.Plan.HotUpdate.HotOrder.Any(h => h.Name == "JunoFramework.Game.Hot"),
                "CodeAndResources 至少有 core 的框架热更程序集（不存在“无代码模块”的合法空集）");

            ResolutionResult codeWeb = Resolve(WriteConfig("update-code-web",
                Config(Product("p", "WebGL", "Web", "CodeAndResources", "IL2CPP"))));
            Check(codeWeb.Ok, "CodeAndResources+Web+IL2CPP 组合有效（online-webgl 档）");

            // ---- 非法组合：MOD-UPDATE / MOD-BACKEND / MOD-SCHEMA ----
            ResolutionResult noneWeb = Resolve(WriteConfig("update-none-web",
                Config(Product("p", "WebGL", "Web", "None", "Mono"))));
            Check(HasError(noneWeb, ResolutionRules.Update), "None+Web：MOD-UPDATE");

            ResolutionResult noneMobile = Resolve(WriteConfig("update-none-mobile",
                Config(Product("p", "Android", "Mobile", "None", "IL2CPP"))));
            Check(HasError(noneMobile, ResolutionRules.Update), "None+Mobile：MOD-UPDATE");

            ResolutionResult monoCode = Resolve(WriteConfig("update-code-mono",
                Config(Product("p", "StandaloneWindows64", "Standalone", "CodeAndResources", "Mono"))));
            Check(HasError(monoCode, ResolutionRules.Update), "CodeAndResources+Mono：MOD-UPDATE");

            ResolutionResult mobileCode = Resolve(WriteConfig("update-code-mobile-mono",
                Config(Product("p", "Android", "Mobile", "CodeAndResources", "Mono"))));
            Check(HasError(mobileCode, ResolutionRules.Update), "CodeAndResources+Mobile+Mono：MOD-UPDATE");

            ResolutionResult webglResourcesMono = Resolve(WriteConfig("update-webgl-resources-mono",
                Config(Product("p", "WebGL", "Web", "Resources", "Mono"))));
            Check(HasError(webglResourcesMono, ResolutionRules.Backend) &&
                  !HasError(webglResourcesMono, ResolutionRules.Update),
                "Resources+Web+WebGL+Mono：MOD-BACKEND（update 组合本身合法）");

            ResolutionResult unknownUpdate = Resolve(WriteConfig("update-unknown",
                Config(Product("p", "StandaloneWindows64", "Standalone", "LiveContent", "Mono"))));
            Check(HasError(unknownUpdate, ResolutionRules.Schema) && unknownUpdate.Plan == null,
                "未知 update 值：MOD-SCHEMA，无 plan");
        }

        static void SingleFieldUpdateRule()
        {
            JObject none = Product("p", "StandaloneWindows64", "Standalone", "None", "Mono");
            JObject resources = Product("p", "StandaloneWindows64", "Standalone", "Resources", "Mono");
            ResolutionResult noneResult = Resolve(WriteConfig("single-update-none", Config(none)));
            ResolutionResult resourcesResult = Resolve(WriteConfig("single-update-resources", Config(resources)));
            Check(noneResult.Ok && resourcesResult.Ok &&
                  noneResult.Plan.Product.Update == "None" &&
                  resourcesResult.Plan.Product.Update == "Resources" &&
                  noneResult.Plan.HotUpdate.Mode == "None" &&
                  resourcesResult.Plan.HotUpdate.Mode == "Resources",
                "同产品 update None/Resources：只有 update 与 hotUpdate.mode 不同");

            JObject nonePlan = JObject.Parse(noneResult.Plan.ToJson());
            JObject resourcesPlan = JObject.Parse(resourcesResult.Plan.ToJson());
            ((JObject)nonePlan["product"])["update"] = "same";
            ((JObject)resourcesPlan["product"])["update"] = "same";
            ((JObject)nonePlan["hotUpdate"])["mode"] = "same";
            ((JObject)resourcesPlan["hotUpdate"])["mode"] = "same";
            Check(JToken.DeepEquals(nonePlan, resourcesPlan),
                "同产品 update 单字段：归一化 update/hotUpdate.mode 后 BuildPlan 完全一致");
        }

        static void ProductMissingRule()
        {
            string path = WriteConfig("product-missing", Config(BasicProduct()));
            ResolutionResult missing = Resolve(path, "nope");
            Check(HasError(missing, ResolutionRules.ProductMissing) && missing.Plan == null,
                "未知产品：MOD-PRODUCT-MISSING，无 plan");
            ResolutionResult good = Resolve(path, "p");
            Check(good.Ok, "已知产品正常解析");
        }

        static void L3StripRule()
        {
            JObject module = Module("l3-module");
            module["l3Strip"] = true;
            module["residentGroups"] = Strings("Scene_L3");
            string path = WriteConfig("l3-strip", Config(BasicProduct("l3-module"), module));

            ResolutionResult stripped = Resolve(path, "p", null, true);
            Check(stripped.Ok && HasWarning(stripped, ResolutionRules.L3Strip) &&
                  !stripped.Plan.Modules.Enabled.Contains("l3-module") &&
                  !stripped.Plan.Groups.Resident.Contains("Scene_L3"),
                "L3 过滤：MOD-L3-STRIP warning，模块和分组被去掉");

            ResolutionResult full = Resolve(path, "p", null, false);
            Check(full.Ok && !HasWarning(full, ResolutionRules.L3Strip) &&
                  full.Plan.Modules.Enabled.Contains("l3-module") &&
                  full.Plan.Groups.Resident.Contains("Scene_L3"),
                "正常 Full 不过滤 l3Strip 模块");

            // A-4：能力过滤——提供能力的模块被 L3 剥掉时，能力、Tests.Capabilities 和 JUNOFRAMEWORK_TEST_CAP_* 一起消失。
            // Server 有两个提供模块（game-net / game-login），只剥掉 game-net 时能力保留；没登记的能力原样保留。
            // A-4/A10：能力→模块由模块自己的 providesCapabilities 声明（游戏 JSON），不是框架源码里的表。
            JObject scenes = Module("game-scenes");
            scenes["l3Strip"] = true;
            scenes["residentGroups"] = Strings("Scene_L3Caps");
            scenes["providesCapabilities"] = Strings("MainSceneContent", "RemoteContent");
            JObject net = Module("game-net");
            net["l3Strip"] = true;
            net["providesCapabilities"] = Strings("Server");
            JObject login = Module("game-login");
            login["providesCapabilities"] = Strings("Server");
            JObject capsProduct = BasicProduct("game-scenes", "game-net", "game-login");
            capsProduct["capabilities"] = Strings("MainSceneContent", "Server", "Custom");
            string capsPath = WriteConfig("l3-caps", Config(capsProduct, scenes, net, login));
            ResolutionResult capsStripped = Resolve(capsPath, "p", null, true);
            Check(capsStripped.Ok &&
                  !capsStripped.Plan.Tests.Capabilities.Contains("MainSceneContent") &&
                  capsStripped.Plan.Tests.Capabilities.Contains("Server") &&
                  capsStripped.Plan.Tests.Capabilities.Contains("Custom") &&
                  !capsStripped.Plan.Defines.Contains("JUNOFRAMEWORK_TEST_CAP_MAINSCENECONTENT") &&
                  capsStripped.Plan.Defines.Contains("JUNOFRAMEWORK_TEST_CAP_SERVER") &&
                  HasWarning(capsStripped, ResolutionRules.L3Strip),
                "L3 能力过滤：提供模块全被剥掉的能力一起滤掉（Tests/Defines），还有提供模块的能力保留，自定义能力不动");
            ResolutionResult capsFull = Resolve(capsPath, "p", null, false);
            Check(capsFull.Ok && capsFull.Plan.Tests.Capabilities.Contains("MainSceneContent") &&
                  capsFull.Plan.Tests.Capabilities.Contains("Server") &&
                  capsFull.Plan.Defines.Contains("JUNOFRAMEWORK_TEST_CAP_MAINSCENECONTENT"),
                "正常 Full 不滤能力");
        }

        static void NativeRule()
        {
            JObject missing = Module("native");
            missing["nativePlugins"] = new JArray(new JObject
            {
                ["path"] = "Assets/Plugins/NoSuchPlugin.dll",
                ["platforms"] = Strings("StandaloneWindows64"),
            });
            ResolutionResult bad = Resolve(WriteConfig("native-missing", Config(BasicProduct("native"), missing)));
            Check(HasError(bad, ResolutionRules.Native) && bad.Plan == null,
                "原生插件不存在：MOD-NATIVE，无 plan");

            JObject exists = Module("native");
            exists["nativePlugins"] = new JArray(new JObject
            {
                ["path"] = "Assets/Plugins/WebGL/JunoFrameworkSocket.jslib",
                ["platforms"] = Strings("StandaloneWindows64"),
            });
            ResolutionResult good = Resolve(WriteConfig("native-ok", Config(BasicProduct("native"), exists)));
            Check(good.Ok && good.Plan.NativePlugins.Count == 1, "原生插件存在时通过");
        }

        static void EditorAllRules()
        {
            string config = Path.Combine(ProjectRoot, JunoFrameworkModuleCatalog.ModulesPath);
            ResolutionResult all = ResolveEditorAll(config);
            Check(all.Plan != null && !all.Plan.IsProduct && all.Plan.Product == null &&
                  all.Plan.PlanKind == BuildPlan.EditorAllKind, "editor-all 是合成 profile，不是产品");
            // A-3 M2：能力新增 MainSceneContent（Audio/Screen 需要主场景内容）；editor-all 取所有产品能力的并集。
            Check(all.Plan.Tests.Profile == JunoFrameworkModuleCatalog.TestProfileFull &&
                  all.Plan.Tests.Capabilities.Count == 4 &&
                  all.Plan.Tests.Capabilities.Contains("Server") &&
                  all.Plan.Tests.Capabilities.Contains("RemoteContent") &&
                  all.Plan.Tests.Capabilities.Contains("HotUpdate") &&
                  all.Plan.Tests.Capabilities.Contains("MainSceneContent"),
                "editor-all 是 Full/All（Server/RemoteContent/HotUpdate/MainSceneContent）");
            Check(all.Plan.Modules.Enabled.Contains("game-gameplay") &&
                  all.Plan.Modules.Enabled.Contains("game-native") &&
                  all.Plan.Groups.OnDemand.Contains("Test") &&
                  all.Plan.HotUpdate.Mode == null && all.Plan.DistributionSource == null,
                "editor-all 有全部模块（含 Test 组）、没有 target/distribution/update");
            Check(!HasAny(all, ResolutionRules.ProductMissing), "editor-all 不报 MOD-PRODUCT-MISSING");

            ResolutionResult stripped = ResolveEditorAll(config, true);
            // Test 组归 tests-framework（框架测试内容，不标 l3Strip），所以 L3 下保留；
            // l3Strip 模块的分组剥离由 game-scenes 的 Scene_Login/Scene_Main 覆盖。
            Check(stripped.Plan != null && !stripped.Plan.Modules.Enabled.Contains("game-tests") &&
                  !stripped.Plan.Modules.Enabled.Contains("game-scenes") &&
                  stripped.Plan.Modules.Enabled.Contains("tests-framework") &&
                  !stripped.Plan.Groups.Resident.Contains("Scene_Login") &&
                  !stripped.Plan.Groups.Resident.Contains("Scene_Main") &&
                  stripped.Plan.Groups.OnDemand.Contains("Test") &&
                  !stripped.Plan.Tests.Capabilities.Contains("MainSceneContent") &&
                  !stripped.Plan.Tests.Capabilities.Contains("RemoteContent") &&
                  stripped.Plan.Tests.Capabilities.Contains("Server") &&
                  stripped.Plan.Tests.Capabilities.Contains("HotUpdate") &&
                  !stripped.Plan.Defines.Contains("JUNOFRAMEWORK_TEST_CAP_MAINSCENECONTENT"),
                "editor-all 在 L3 符号下去掉 l3Strip 模块、它的分组和它提供的能力；Test 组归框架测试模块、保留（Server/HotUpdate 保留）");

            ResolutionResult missing = ResolveEditorAll(Path.Combine(_dir, "editor-missing.json"));
            Check(missing.Plan != null && missing.Plan.PlanKind == BuildPlan.EditorAllKind &&
                  !missing.Plan.Modules.Enabled.Contains("game-gameplay") &&
                  HasError(missing, ResolutionRules.JsonMissing) &&
                  !HasAny(missing, ResolutionRules.ProductMissing),
                "editor-all 配置坏了返回框架默认快照，不抛异常");
        }

        static void CliRules()
        {
            string config = WriteConfig("cli-valid", Config(BasicProduct()));
            string plan = Path.Combine(_dir, "cli-plan.json");
            string raw = Path.Combine(_dir, "cli-raw.json");
            string report = Path.Combine(_dir, "cli-report.json");
            string[] args =
            {
                "-productId", "p",
                "-buildTarget", "StandaloneWindows64",
                "-planOut", plan,
                "-rawOut", raw,
                "-reportOut", report,
                "-modulesPath", config,
            };
            int exit = ProductBuildCli.Execute(args, out string reportPath);
            Check(exit == 0 && File.Exists(plan) && File.Exists(raw) && File.Exists(report),
                "CLI 成功：exit 0 且写 plan/raw/report");
            Check(reportPath == report, "CLI 报告路径");
            string rawHash = Sha256(raw);
            int exit2 = ProductBuildCli.Execute(args, out _);
            Check(exit2 == 0 && Sha256(raw) == rawHash, "CLI 双跑 raw SHA-256 相同");

            var reportJson = JObject.Parse(File.ReadAllText(report));
            Check((bool)reportJson["ok"] && (int)reportJson["exitCode"] == 0 &&
                  (bool)reportJson["planWritten"] && (bool)reportJson["rawWritten"],
                "CLI 成功报告字段");

            File.WriteAllText(plan, "stale");
            File.WriteAllText(raw, "stale");
            string failReport = Path.Combine(_dir, "cli-fail-report.json");
            string[] failArgs =
            {
                "-productId", "nope",
                "-buildTarget", "StandaloneWindows64",
                "-planOut", plan,
                "-rawOut", raw,
                "-reportOut", failReport,
                "-modulesPath", config,
            };
            int failExit = ProductBuildCli.Execute(failArgs, out _);
            Check(failExit == 1 && !File.Exists(plan) && !File.Exists(raw) && File.Exists(failReport),
                "CLI 失败：exit 1，删掉旧 plan/raw，仍写报告");
            var failJson = JObject.Parse(File.ReadAllText(failReport));
            Check(!(bool)failJson["ok"] && (int)failJson["exitCode"] == 1 &&
                  !(bool)failJson["planWritten"] &&
                  failJson["errors"].Any(e => (string)e["ruleId"] == ResolutionRules.ProductMissing),
                "CLI 失败报告带规则 ID，且声明没有 plan");
        }

        static void BuildCheckCounts()
        {
            BuildCheckTable table = BuildCheckDefinitions.Table;
            int rows = table.Specs.Sum(spec => spec.Bindings == null ? 0 : spec.Bindings.Length);
            int frozenSpecs = BuildCheckTableCheckTest.FrozenSpecCount;
            int frozenRows = BuildCheckTableCheckTest.FrozenRowCount;
            Check(table.Specs.Count == frozenSpecs && rows == frozenRows,
                $"现有检查表与冻结矩阵计数一致：{table.Specs.Count} spec / {rows} 行（冻结 {frozenSpecs} spec / {frozenRows} 行）");
            Check(table.Validate().Count == 0, "现有检查表校验无问题");
        }

        // ---- 辅助 ----

        static ResolutionResult Resolve(string configPath, string productId = "p", BuildTarget? target = null,
            bool stripL3 = false)
        {
            var options = new ModuleResolveOptions
            {
                ProjectRoot = ProjectRoot,
                ModulesPath = configPath,
                StripL3 = stripL3,
                ExpectedBuildTarget = target,
            };
            return ModuleResolver.ResolveProduct(productId, options);
        }

        static ResolutionResult ResolveEditorAll(string configPath, bool stripL3 = false)
        {
            var options = new ModuleResolveOptions
            {
                ProjectRoot = ProjectRoot,
                ModulesPath = configPath,
                StripL3 = stripL3,
            };
            return ModuleResolver.ResolveEditorAll(options);
        }

        static JObject BaseConfig(params JObject[] modules)
        {
            return new JObject
            {
                ["schemaVersion"] = JunoFrameworkModuleCatalog.SchemaVersion,
                ["modules"] = Objects(modules),
                ["products"] = new JArray(),
                // 框架热更顺序在 JunoFrameworkModuleCatalog 里；JSON 只列游戏自己的条目。
                ["hotOrder"] = new JArray(),
            };
        }

        static JObject Config(JObject product, params JObject[] modules)
        {
            JObject root = BaseConfig(modules);
            AddProduct(root, product);
            return root;
        }

        static JObject Product(string id, string platform, string distribution, string update, string backend,
            params string[] modules)
        {
            var product = new JObject
            {
                ["id"] = id,
                ["platform"] = platform,
                ["scriptingBackend"] = backend,
                ["update"] = update,
                ["offlineGameplay"] = false,
                ["testProfile"] = JunoFrameworkModuleCatalog.TestProfileFull,
                ["modules"] = Strings(modules),
                ["capabilities"] = new JArray(),
                ["expectedSkip"] = new JArray(),
            };
            if (distribution != null) product["distribution"] = distribution;
            return product;
        }

        static JObject BasicProduct(params string[] modules) =>
            Product("p", "StandaloneWindows64", "Standalone", "None", "Mono", modules);

        static JObject Module(string id) => new JObject { ["id"] = id };

        static void AddProduct(JObject root, JObject product) => ((JArray)root["products"]).Add(product);

        static JArray Strings(params string[] values)
        {
            var array = new JArray();
            foreach (string value in values) array.Add(value);
            return array;
        }

        static JArray Objects(params JObject[] values)
        {
            var array = new JArray();
            foreach (JObject value in values) array.Add(value);
            return array;
        }

        static string WriteConfig(string name, JObject root)
        {
            string path = Path.Combine(_dir, name + ".json");
            File.WriteAllText(path, root.ToString());
            return path;
        }

        static bool HasError(ResolutionResult result, string rule) =>
            result.Report.Errors.Any(issue => issue.RuleId == rule);

        static bool HasWarning(ResolutionResult result, string rule) =>
            result.Report.Warnings.Any(issue => issue.RuleId == rule);

        static string Messages(ResolutionResult result) =>
            string.Join("\n", result.Report.Errors.Select(issue => issue.Message + " " + issue.Suggestion)
                .Concat(result.Report.Warnings.Select(issue => issue.Message + " " + issue.Suggestion)));

        static bool HasAny(ResolutionResult result, string rule) =>
            HasError(result, rule) || HasWarning(result, rule);

        static bool IsSorted(List<string> values)
        {
            for (int i = 1; i < values.Count; i++)
            {
                if (string.CompareOrdinal(values[i - 1], values[i]) > 0) return false;
            }
            return true;
        }

        static string Sha256(string path)
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream stream = File.OpenRead(path))
            {
                byte[] hash = sha.ComputeHash(stream);
                var text = new StringBuilder(hash.Length * 2);
                foreach (byte value in hash) text.Append(value.ToString("x2"));
                return text.ToString();
            }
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
