using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEngine;
using Layer = JunoFramework.EditorTools.AssetConventions.ContentLayer;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 正反例：Addressables 依赖报告（组级 provider + 记录级解析器）。
    /// 默认 Run() 只跑合成夹具（不碰真实分组、不依赖 TestOutput），覆盖潜在散落、同组共享、主机 diamond/长链、
    /// Shared 环、过滤 near-miss、Packages/ 运行时资产、建议目标组、数据源标注和近似受限。
    /// 例外（docs/modules/testing-and-dev-tools.md 的「编辑器检查与正反例」）：当前工程真实 Addressables 设置只由 RunCurrentContent() 跑并打印排除清单；
    /// 它依赖当前工程真实内容，作为 G5/G6 证据入口，不注册常驻 test.* 工具，也不放进默认 Run()。
    /// red-on-empty：用空结果跑正例断言必须红，证明“空报告”过不了这些 expected 用例。
    /// guard-negative：独立的空排除清单/有环夹具，证明 CurrentContent 的两条 guard 都会红；不放进默认 Run()。
    /// </summary>
    public static class DependencyReportCheckTest
    {
        const string Tag = "[DependencyReportCheckTest]";
        static int _pass, _fail;

        public static void Run()
        {
            _pass = _fail = 0;

            ScatterCases();
            BuildBoundaryCases();
            HostCases();
            CycleCases();
            FilterCases();
            RuntimePackageCases();
            SuggestedGroupCases();
            SourceAndLimitCases();

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        /// <summary>只跑当前工程真实 provider 的组级扫描；先预热一次，正式扫描仍受 2 s 断言约束。</summary>
        public static void RunCurrentContent()
        {
            _pass = _fail = 0;
            // 域重载后的冷 AssetDatabase 首扫可能超过 2 s（G6 实测 2.12 s），不是产品运行状态；
            // 预热一次后，CurrentContent 的正式扫描仍必须 ≤ 2 s，门槛不放宽。
            DependencyScanDetails warmup =
                AddressablesDependencyReport.ScanGroupLevelDetails(AddressableAssetSettingsDefaultObject.Settings);
            Debug.Log($"{Tag} WARMUP 组级扫描 {warmup.Result.DurationSeconds:F2} s（不参与 2 s 断言）");
            CurrentContent();
            string summary = $"{Tag} CURRENT {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        /// <summary>
        /// 独立负例：空排除清单让 Exclusions guard 红；有环夹具让 CycleGroups guard 红。
        /// 这是“guard 自己会失败”的证据，不改变 RunRedOnEmpty 的语义和计数。
        /// </summary>
        public static void RunGuardNegativeCases()
        {
            _pass = _fail = 0;
            Debug.Log($"{Tag} GUARD-NEGATIVE 开始：两个负例应各让一条 guard 红。");

            AssertCurrentContentGuards(new DependencyScanDetails
            {
                Result = new DependencyScanResult(),
            });

            AssertCurrentContentGuards(new DependencyScanDetails
            {
                Result = new DependencyScanResult { CycleGroups = new[] { "Group_A", "Group_B" } },
                Exclusions = new[]
                {
                    new DependencyExclusion { AssetPath = "Assets/Probe.prefab", Reason = "probe" },
                },
            });

            string summary = $"{Tag} GUARD-NEGATIVE {(_pass == 2 && _fail == 2 ? "CONFIRMED" : "NOT CONFIRMED")}: {_pass} PASS, {_fail} FAIL";
            Debug.LogError(summary);
        }

        /// <summary>
        /// 失败注入：让解析器返回空结果，再跑正例断言。expected 用例必须红；把这条日志作为 red-on-empty 证据。
        /// 正常 Run() 不调用它。
        /// </summary>
        public static void RunRedOnEmpty()
        {
            _pass = _fail = 0;
            Debug.Log($"{Tag} RED-ON-EMPTY 开始：用空解析结果跑正例断言，期望 FAIL。");
            AssertScatter(new DependencyResolution());
            AssertCycles(new DependencyResolution());
            AssertFilterExclusions(new DependencyResolution(), full: false);
            string summary = $"{Tag} RED-ON-EMPTY {(_fail > 0 ? "CONFIRMED" : "NOT CONFIRMED")}: {_pass} PASS, {_fail} FAIL";
            if (_fail > 0) Debug.LogError(summary);
            else Debug.LogError($"{Tag} RED-ON-EMPTY NOT CONFIRMED: 空报告竟然通过了正例断言，这些用例无效。");
        }

        // ---- 夹具矩阵 ----

        static void ScatterCases()
        {
            // 正例：组 A/B 各一个主机引用同一非 Addressable 材质。
            DependencyResolution positive = new Fixture()
                .Root("Scene_A", "Assets/Fixture/A.prefab", "Scene/A", "Assets/Fixture/Shared.mat")
                .Root("Scene_B", "Assets/Fixture/B.prefab", "Scene/B", "Assets/Fixture/Shared.mat")
                .Resolve();
            AssertScatter(positive);

            // 同组负例 + 同一主机组去重：同组两个条目共享不报，AllHosts 仍记录两个主机。
            DependencyResolution sameGroup = new Fixture()
                .Root("Scene_A", "Assets/Fixture/A1.prefab", "Scene/A1", "Assets/Fixture/Same.mat")
                .Root("Scene_A", "Assets/Fixture/A2.prefab", "Scene/A2", "Assets/Fixture/Same.mat")
                .Resolve();
            Check(!HasFinding(sameGroup, DependencyFindingKind.PotentialScatter, "Assets/Fixture/Same.mat"),
                "同组负例：同组多个条目引用同一资源不报散落");
            Check(sameGroup.AllHosts.TryGetValue("Assets/Fixture/Same.mat", out DependencyHost[] sameHosts) &&
                  sameHosts.Length == 2, "同组负例：AllHosts 仍记录同组的两个主机（只是不报 finding）");

            // 节点组负例：Shared_*/Common 只参与组边/环，不算散落主机；只有生产组才计入。
            DependencyResolution nodeHost = new Fixture()
                .Root("Scene_A", "Assets/Fixture/NodeHostScene.prefab", "Scene/NodeHostScene",
                    "Assets/Fixture/NodeHost.mat")
                .NodeRoot("Shared_A", "Assets/Fixture/NodeHostShared.prefab", "Shared/NodeHostShared",
                    "Assets/Fixture/NodeHost.mat")
                .NodeRoot("Common", "Assets/Fixture/NodeHostCommon.prefab", "Common/NodeHostCommon",
                    "Assets/Fixture/NodeHost.mat")
                .Resolve();
            Check(!HasFinding(nodeHost, DependencyFindingKind.PotentialScatter, "Assets/Fixture/NodeHost.mat"),
                "节点组负例：Shared_*/Common 作为图节点不算散落主机");
            Check(nodeHost.AllHosts.TryGetValue("Assets/Fixture/NodeHost.mat", out DependencyHost[] nodeHosts) &&
                  nodeHosts.Length == 1 && nodeHosts[0].Group == "Scene_A",
                "节点组负例：AllHosts 只记录生产组 Scene_A 一个主机");

            // 边界负例：依赖本身是 Shared 组的显式条目时，不算“散落”（设计约定）；但跨组边仍要记。
            DependencyResolution boundary = new Fixture()
                .Root("Scene_A", "Assets/Fixture/BoundaryA.prefab", "Scene/BoundaryA",
                    "Assets/Fixture/BoundaryShared.prefab")
                .Root("Scene_B", "Assets/Fixture/BoundaryB.prefab", "Scene/BoundaryB",
                    "Assets/Fixture/BoundaryShared.prefab")
                .NodeRoot("Shared_X", "Assets/Fixture/BoundaryShared.prefab", "Shared/BoundaryShared")
                .Resolve();
            Check(!HasFinding(boundary, DependencyFindingKind.PotentialScatter, "Assets/Fixture/BoundaryShared.prefab"),
                "边界负例：Shared 组的显式条目被两个生产组引用也不算散落");
            Check(boundary.GroupEdges.Contains(("Scene_A", "Shared_X")) &&
                  boundary.GroupEdges.Contains(("Scene_B", "Shared_X")),
                "边界负例：跨组引用仍记一条组边");
        }

        static void BuildBoundaryCases()
        {
            // 缺失脚本引用：GetDependencies(false) 会跟随，但构建会剥掉组件；用递归集合过滤，只保留真实边。
            string[] directWithMissing =
                { "Assets/Fixture/Valid.mat", "Assets/Fixture/MissingScript.ogg" };
            string[] recursiveWithoutMissing =
                { "Assets/Fixture/Parent.prefab", "Assets/Fixture/Valid.mat" };
            Check(GroupDependencyDataSource.KeepResolvedDependencies(directWithMissing, recursiveWithoutMissing)
                    .SequenceEqual(new[] { "Assets/Fixture/Valid.mat" }),
                "缺失脚本引用：只在缺失脚本字段出现的直接边被丢弃");
            Check(GroupDependencyDataSource.KeepResolvedDependencies(
                        new[] { "Assets/Fixture/Valid.mat" },
                        new[] { "Assets/Fixture/Parent.prefab", "Assets/Fixture/Valid.mat" })
                    .SequenceEqual(new[] { "Assets/Fixture/Valid.mat" }),
                "缺失脚本引用：递归集合里也有的有效边保留");
            Check(GroupDependencyDataSource.KeepResolvedDependencies(
                    new[] { "Assets/Fixture/Valid.mat" }, null)
                    .SequenceEqual(new[] { "Assets/Fixture/Valid.mat" }),
                "缺失脚本引用：递归查询失败时保守保留直接依赖");

            // 场景实例 prefab：资产本身只作穿透边，不报“两个场景各带一份”；内容依赖仍按两个场景主机记录。
            DependencyResolution instance = new Fixture()
                .Root("Scene_A", "Assets/Fixture/SceneA.unity", "Scene/A", "Assets/Fixture/Instance.prefab")
                .Root("Scene_B", "Assets/Fixture/SceneB.unity", "Scene/B", "Assets/Fixture/Instance.prefab")
                .Link("Assets/Fixture/Instance.prefab", "Assets/Fixture/Instance.mat")
                .PassThrough("Assets/Fixture/SceneA.unity", "Assets/Fixture/Instance.prefab")
                .PassThrough("Assets/Fixture/SceneB.unity", "Assets/Fixture/Instance.prefab")
                .Resolve();
            Check(!HasFinding(instance, DependencyFindingKind.PotentialScatter, "Assets/Fixture/Instance.prefab") &&
                  !instance.AllHosts.ContainsKey("Assets/Fixture/Instance.prefab"),
                "场景实例 prefab：prefab 资产本身不算两个场景各带一份，也不记 host");
            DependencyFinding instanceContent =
                Finding(instance, DependencyFindingKind.PotentialScatter, "Assets/Fixture/Instance.mat");
            Check(instanceContent != null && instanceContent.Hosts.Length == 2 &&
                  HostGroups(instanceContent) == "Scene_A,Scene_B",
                "场景实例 prefab：内容依赖仍归属两个场景主机，没有被穿透吞掉");
        }

        static void AssertScatter(DependencyResolution resolution)
        {
            DependencyFinding scatter = Finding(resolution, DependencyFindingKind.PotentialScatter, "Assets/Fixture/Shared.mat");
            Check(scatter != null, "潜在散落正例：A/B 两组各一个主机引用同一非 Addressable 材质要报");
            Check(scatter != null && scatter.Hosts.Length == 2 && HostGroups(scatter) == "Scene_A,Scene_B",
                "潜在散落正例：两个主机分属 A/B 两个不同生产组");
            Check(scatter != null && scatter.Hosts.All(host => host.EntryAddress == "Scene/A" || host.EntryAddress == "Scene/B"),
                "潜在散落正例：只记生产根，BFS 中间资产不算主机");
            Check(scatter != null && scatter.SuggestedGroup == "Shared_Material",
                "潜在散落正例：按需层材质建议 Shared_<Domain>");
            Check(scatter != null && !string.IsNullOrEmpty(scatter.DataSource), "潜在散落正例：finding 标注数据源");
            Check(resolution.Findings.Count(finding => finding.Kind == DependencyFindingKind.PotentialScatter) == 1,
                "潜在散落正例：同一依赖只报一条");
        }

        static void HostCases()
        {
            // 不同组主机才报：A 组两个条目 + B 组一个条目 → 三个主机、两个主机组。
            DependencyResolution dedup = new Fixture()
                .Root("Scene_A", "Assets/Fixture/A1.prefab", "Scene/A1", "Assets/Fixture/Dedup.mat")
                .Root("Scene_A", "Assets/Fixture/A2.prefab", "Scene/A2", "Assets/Fixture/Dedup.mat")
                .Root("Scene_B", "Assets/Fixture/B1.prefab", "Scene/B1", "Assets/Fixture/Dedup.mat")
                .Resolve();
            DependencyFinding finding = Finding(dedup, DependencyFindingKind.PotentialScatter, "Assets/Fixture/Dedup.mat");
            Check(finding != null && finding.Hosts.Length == 3, "不同组主机才报：三个主机条目全部记录");
            Check(finding != null && HostGroups(finding) == "Scene_A,Scene_B", "不同组主机才报：主机组去重后是两个");
            Check(finding != null && finding.Hosts.Select(host => host.Group + "/" + host.EntryAddress)
                    .SequenceEqual(new[] { "Scene_A/Scene/A1", "Scene_A/Scene/A2", "Scene_B/Scene/B1" }),
                "不同组主机才报：主机按组/地址固定排序");

            // host diamond/长链：多条路径到达同一依赖，主机仍是两个根；中间资产的主机也记录。
            DependencyResolution chain = new Fixture()
                .Root("Scene_A", "Assets/Fixture/RootA.prefab", "Scene/A", "Assets/Fixture/X.asset")
                .Root("Scene_B", "Assets/Fixture/RootB.prefab", "Scene/B", "Assets/Fixture/Chain.mat")
                .Link("Assets/Fixture/X.asset", "Assets/Fixture/Y1.asset", "Assets/Fixture/Y2.asset")
                .Link("Assets/Fixture/Y1.asset", "Assets/Fixture/Chain.mat")
                .Link("Assets/Fixture/Y2.asset", "Assets/Fixture/Y3.asset")
                .Link("Assets/Fixture/Y3.asset", "Assets/Fixture/Chain.mat")
                .Resolve();
            DependencyFinding chainFinding = Finding(chain, DependencyFindingKind.PotentialScatter, "Assets/Fixture/Chain.mat");
            Check(chainFinding != null && chainFinding.Hosts.Length == 2 && HostGroups(chainFinding) == "Scene_A,Scene_B",
                "host diamond/长链：两条路径到达同一依赖，两个根都记为主机");
            Check(chainFinding != null && chainFinding.Hosts.All(host => host.EntryAddress == "Scene/A" || host.EntryAddress == "Scene/B"),
                "host diamond/长链：中间非 Addressable 资产不算主机");
            Check(chain.AllHosts.TryGetValue("Assets/Fixture/X.asset", out DependencyHost[] intermediate) &&
                  intermediate.Length == 1 && intermediate[0].EntryAddress == "Scene/A",
                "host diamond/长链：中间资产的主机也记录");
        }

        static void CycleCases()
        {
            DependencyResolution shared = new Fixture()
                .NodeRoot("Shared_A", "Assets/Fixture/SharedA.prefab", "Shared/A", "Assets/Fixture/SharedB.prefab")
                .NodeRoot("Shared_B", "Assets/Fixture/SharedB.prefab", "Shared/B", "Assets/Fixture/SharedA.prefab")
                .Resolve();
            AssertCycles(shared);
            Check(shared.Findings.All(finding => finding.Kind != DependencyFindingKind.PotentialScatter),
                "跨组环：Addressable 条目之间不算潜在散落");

            DependencyResolution sharedProduction = new Fixture()
                .NodeRoot("Shared_C", "Assets/Fixture/SharedC.prefab", "Shared/C", "Assets/Fixture/SceneC.prefab")
                .Root("Scene_C", "Assets/Fixture/SceneC.prefab", "Scene/C", "Assets/Fixture/SharedC.prefab")
                .Resolve();
            Check(sharedProduction.CycleGroups.SequenceEqual(new[] { "Scene_C", "Shared_C" }),
                "跨组环：Shared→生产→Shared 也报环");
            DependencyFinding mixedCycle = sharedProduction.Findings.FirstOrDefault(finding =>
                finding.Kind == DependencyFindingKind.CrossGroupCycle);
            Check(mixedCycle != null && HostGroups(mixedCycle) == "Scene_C",
                "跨组环：Shared 节点不算主机，环上只列生产组 Scene_C");

            DependencyResolution ab = new Fixture()
                .Root("Scene_A", "Assets/Fixture/RootA.prefab", "Scene/A", "Assets/Fixture/RootB.prefab")
                .Root("Scene_B", "Assets/Fixture/RootB.prefab", "Scene/B", "Assets/Fixture/RootA.prefab")
                .Resolve();
            Check(ab.CycleGroups.SequenceEqual(new[] { "Scene_A", "Scene_B" }), "跨组环：A→B→A 报环");
            Check(ab.GroupEdges.Length == 2, "跨组环：组边按 (From,To) 去重后两条");
        }

        static void AssertCycles(DependencyResolution resolution)
        {
            Check(resolution.CycleGroups.SequenceEqual(new[] { "Shared_A", "Shared_B" }),
                "跨组环：Shared↔Shared 的两个组都出现在 CycleGroups");
            DependencyFinding cycle = resolution.Findings.FirstOrDefault(finding =>
                finding.Kind == DependencyFindingKind.CrossGroupCycle);
            Check(cycle != null, "跨组环：Shared 组作为图节点也要报环");
            Check(cycle != null && cycle.Hosts.Length == 0,
                "跨组环：finding 不把 Shared 图节点算主机");
        }

        static void FilterCases()
        {
            string[] paths =
            {
                "Assets/Fixture/Script.cs",
                "Assets/Editor/EditorAsset.asset",
                "Assets/Fixture/Editor Resources/EditorOnly.asset",
                "Assets/Resources/Config.asset",
                "Assets/Test/Test.mat",
                "Assets/Textures/UI/Atlases/Common.spriteatlas",
                "Assets/Textures/UI/Icon.png",
                "Assets/Fonts/FontMaterial.mat",
                "Resources/unity_builtin_extra",
                "Packages/com.unity.fixture/Editor/EditorThing.asset",
            };
            var fixture = new Fixture();
            for (int index = 0; index < paths.Length; index++)
            {
                fixture.Root("Scene_A", $"Assets/Fixture/FilterA{index}.prefab", $"Scene/A/Filter{index}", paths[index]);
                fixture.Root("Scene_B", $"Assets/Fixture/FilterB{index}.prefab", $"Scene/B/Filter{index}", paths[index]);
            }

            DependencyResolution filtered = fixture.Resolve();
            AssertFilterExclusions(filtered);
            Check(ReasonOf(filtered, "Assets/Fixture/Script.cs") == "脚本（随代码程序集，不是 Addressables 资源）",
                "过滤 near-miss：.cs 的排除原因");
            Check(ReasonOf(filtered, "Assets/Editor/EditorAsset.asset") == "Editor-only 资源",
                "过滤 near-miss：Editor-only 的排除原因");
            Check(ReasonOf(filtered, "Assets/Resources/Config.asset") == "Resources 目录（随包，不归 Addressables 管）",
                "过滤 near-miss：Resources 的排除原因");
            Check(ReasonOf(filtered, "Assets/Test/Test.mat") == "Test 文件夹",
                "过滤 near-miss：Test 文件夹的排除原因");
            Check(ReasonOf(filtered, "Assets/Textures/UI/Icon.png") == "图集成员（已由图集打包）",
                "过滤 near-miss：图集成员的排除原因");
            Check(ReasonOf(filtered, "Assets/Fonts/FontMaterial.mat") == "字体依赖",
                "过滤 near-miss：字体依赖的排除原因");
            Check(ReasonOf(filtered, "Resources/unity_builtin_extra") == "Unity 内置资源（不在 Assets/ 或 Packages/ 下）",
                "过滤 near-miss：Unity 内置资源的排除原因");

            DependencyResolution all = fixture.Resolve(includeAll: true);
            Check(all.Findings.Count(finding => finding.Kind == DependencyFindingKind.PotentialScatter) == paths.Length,
                "--all：被默认过滤的候选全部可见");
            Check(all.Exclusions.Count == 0, "--all：跳过过滤时不生成排除清单");
        }

        static void AssertFilterExclusions(DependencyResolution resolution, bool full = true)
        {
            // red-on-empty 只保留判别性断言：空结果下“0 finding”和“每条排除有原因”天然为真，
            // 不能证明过滤用例有效，所以不放进失败注入。
            if (full)
            {
                Check(resolution.Findings.Length == 0,
                    "过滤 near-miss：脚本/Editor-only/Resources/Test/图集/字体/内置默认都不报");
            }
            Check(resolution.Exclusions.Count == 10, "过滤 near-miss：十条被过滤的候选都进排除清单");
            if (full)
            {
                Check(resolution.Exclusions.All(exclusion => !string.IsNullOrEmpty(exclusion.Reason)),
                    "过滤 near-miss：每条排除都带原因");
            }
        }

        static void RuntimePackageCases()
        {
            const string Shader = "Packages/com.unity.render-pipelines.universal/Shaders/Lit.shader";
            DependencyResolution package = new Fixture()
                .Root("Scene_A", "Assets/Fixture/PackageA.prefab", "Scene/A", Shader)
                .Root("Scene_B", "Assets/Fixture/PackageB.prefab", "Scene/B", Shader)
                .Resolve();
            DependencyFinding finding = Finding(package, DependencyFindingKind.PotentialScatter, Shader);
            Check(finding != null, "Packages/ 运行时资产正例：两个生产组引用同一运行时 shader 要报（不被过度过滤）");
            Check(finding != null && finding.SuggestedGroup == "Shared_Shaders",
                "Packages/ 运行时资产正例：Shader 建议 Shared_Shaders");
        }

        static void SuggestedGroupCases()
        {
            DependencyResolution suggestions = new Fixture()
                .Root("UI", "Assets/Fixture/UiRoot.prefab", "UI/Root", "Assets/Fixture/UiMat.mat")
                .Root("UI_Common", "Assets/Fixture/UiCommonRoot.prefab", "UI/CommonRoot", "Assets/Fixture/UiMat.mat")
                .Root("Scene_A", "Assets/Fixture/SceneARoot.prefab", "Scene/A",
                    "Assets/Fixture/Color.shader", "Assets/Fixture/OnDemandMat.mat", "Assets/Fixture/Cross.mat")
                .Root("Scene_B", "Assets/Fixture/SceneBRoot.prefab", "Scene/B",
                    "Assets/Fixture/Color.shader", "Assets/Fixture/OnDemandMat.mat")
                .Root("Scene_Resident", "Assets/Fixture/ResidentRoot.prefab", "Resident/Root",
                    "Assets/Fixture/ResidentMat.mat", "Assets/Fixture/Cross.mat")
                .Root("Config", "Assets/Fixture/ConfigRoot.prefab", "Config/Root", "Assets/Fixture/ResidentMat.mat")
                .Layer("UI", Layer.Resident).Layer("UI_Common", Layer.Resident)
                .Layer("Scene_Resident", Layer.Resident).Layer("Config", Layer.Resident)
                .Layer("Scene_A", Layer.OnDemand).Layer("Scene_B", Layer.OnDemand)
                .Resolve();

            Check(Suggestion(suggestions, "Assets/Fixture/UiMat.mat") == "UI_Common",
                "建议目标组：UI+UI_Common → UI_Common");
            Check(Suggestion(suggestions, "Assets/Fixture/Color.shader") == "Shared_Shaders",
                "建议目标组：Shader → Shared_Shaders");
            Check(Suggestion(suggestions, "Assets/Fixture/ResidentMat.mat") == "Common",
                "建议目标组：全部主机常驻的 Material → Common");
            Check(Suggestion(suggestions, "Assets/Fixture/OnDemandMat.mat") == "Shared_Material",
                "建议目标组：同层按需 Material → Shared_<Domain>");
            Check(Suggestion(suggestions, "Assets/Fixture/Cross.mat") == "无法判断",
                "建议目标组：跨层 → 无法判断");
        }

        static void SourceAndLimitCases()
        {
            DependencyResolution limited = new Fixture()
                .Root("Scene_A", "Assets/Fixture/LimitedA.prefab", "Scene/A", "Assets/Fixture/Limited.mat")
                .Root("Scene_B", "Assets/Fixture/LimitedB.prefab", "Scene/B", "Assets/Fixture/Limited.mat")
                .Mode("Scene_A", GroupBundleMode.PackSeparately)
                .Resolve();
            DependencyResolution byLabel = new Fixture()
                .Root("Scene_A", "Assets/Fixture/LabelRoot.prefab", "Scene/Label", "Assets/Fixture/Label.mat")
                .Root("Scene_B", "Assets/Fixture/LabelOther.prefab", "Scene/LabelOther", "Assets/Fixture/Label.mat")
                .Mode("Scene_A", GroupBundleMode.PackTogetherByLabel)
                .Resolve();
            Check(HasFinding(limited, DependencyFindingKind.GroupApproximationLimited, "Scene_A"),
                "多 bundle 组：PackSeparately 的生产组标组级近似受限");
            Check(HasFinding(byLabel, DependencyFindingKind.GroupApproximationLimited, "Scene_A"),
                "多 bundle 组：PackTogetherByLabel 的生产组也标受限");
            Check(!HasFinding(limited, DependencyFindingKind.GroupApproximationLimited, "Scene_B"),
                "多 bundle 组：PackTogether 的生产组不标受限");
            Check(HasFinding(limited, DependencyFindingKind.PotentialScatter, "Assets/Fixture/Limited.mat"),
                "多 bundle 组：受限时组级散落仍然报告（近似）");

            DependencyScanResult empty = new EmptyProvider().Scan(null, new DependencyScanRequest());
            Check(empty.Source == DataSourceKind.GroupApproximation && empty.Findings.Length == 0,
                "数据源标注：空 provider 返回空报告，但仍标注组级近似");
            Check(!string.IsNullOrEmpty(empty.BuildTarget), "数据源标注：BuildTarget 非空");
            Check(empty.DurationSeconds >= 0, "数据源标注：DurationSeconds 已记录");

            DependencyScanResult noSettings = new GroupDependencyDataSource().Scan(null, new DependencyScanRequest());
            Check(noSettings.Findings.Length == 0, "Addressables 设置为空：返回空报告、不抛异常");
        }

        static void CurrentContent()
        {
            DependencyScanDetails details =
                AddressablesDependencyReport.ScanGroupLevelDetails(AddressableAssetSettingsDefaultObject.Settings);
            DependencyScanResult result = details.Result;
            Debug.Log($"{Tag} CURRENT {DependencyReportText.Summary(details)}");
            foreach (DependencyFinding finding in result.Findings)
                Debug.Log($"{Tag} CURRENT FINDING {DependencyReportText.Describe(finding)}");
            foreach (DependencyExclusion exclusion in details.Exclusions)
                Debug.Log($"{Tag} CURRENT EXCLUDED {DependencyReportText.Describe(exclusion)}");

            Check(result.Source == DataSourceKind.GroupApproximation, "当前内容：数据源是组级近似");
            Check(result.DurationSeconds <= 2.0, $"当前内容：组级扫描 {result.DurationSeconds:F2} s（目标 ≤ 2 s）");
            Check(details.GroupCount > 0 && details.EntryCount > 0,
                $"当前内容：扫到 {details.GroupCount} 个分组、{details.EntryCount} 个条目");
            // A1 的确定性口径：当前内容的组级潜在散落固定清单（逐条 path|主机组|建议目标组），
            // 新增/减少/主机组变化都让本测试失败。原 Scene_Level02 分组移除后，Level 2 场景组只剩
            // Scene_Level02Full，不再有两场景组共享依赖的散落候选；只剩 6 条既有 Level 1 场景候选
            // （Scene_Level01/Scene_Level01Full/Scene_Level01Slice 等）+ 1 条既有跨组环（见下方 8 个 CycleGroups 断言）。
            // 实测自 TestOutput/s4-5/g5/checktest/dependency-report-scopechange-actual.txt。
            const string ExpectedScatterTable =
@"Assets/ThirdParty/3DGameKit/Art/Materials/Environment/Rock/Distant_Terrain_01_Mat.mat|Scene_Level01,Scene_Level01Full,Scene_Level01Slice|Shared_Material
Assets/ThirdParty/3DGameKit/Art/Textures/Environment/Rock/DistantTerrain_Albedo.tif|Scene_Level01,Scene_Level01Full,Scene_Level01Slice|Shared_Texture
Assets/ThirdParty/3DGameKit/Art/Textures/Environment/Rock/DistantTerrain_MetallicSmooth.tif|Scene_Level01,Scene_Level01Full,Scene_Level01Slice|Shared_Texture
Assets/ThirdParty/3DGameKit/Art/Textures/Environment/Rock/DistantTerrain_Normal.tif|Scene_Level01,Scene_Level01Full,Scene_Level01Slice|Shared_Texture
Assets/ThirdParty/3DGameKit/Art/Textures/Environment/Rock/RockDetailMedium_Normal.tif|Scene_Level01,Scene_Level01Full,Scene_Level01Slice|Shared_Texture
Assets/ThirdParty/3DGameKit/Audio/Sfx/Long/Teleporter_Loop_Stereo_01.ogg|Scene_Level01,Scene_Level01Full|Shared_Audio";
            var expectedScatter = ExpectedScatterTable
                .Split('\n')
                .Select(line => line.Trim())
                .Where(line => line.Length > 0)
                .Select(line => line.Split('|'))
                .Select(parts => (Path: parts[0], Hosts: parts[1], Suggested: parts[2]))
                .ToArray();
            DependencyFinding[] scatter = result.Findings
                .Where(finding => finding.Kind == DependencyFindingKind.PotentialScatter)
                .OrderBy(finding => finding.AssetPath, StringComparer.Ordinal)
                .ToArray();
            Check(result.Findings.Length == expectedScatter.Length + 1 && scatter.Length == expectedScatter.Length,
                $"当前内容：保留清单固定 {expectedScatter.Length} 条潜在散落 + 1 条跨组环（实际 finding={result.Findings.Length}、潜在散落={scatter.Length}）");
            foreach ((string Path, string Hosts, string Suggested) expected in expectedScatter)
            {
                DependencyFinding finding = scatter.FirstOrDefault(value => value.AssetPath == expected.Path);
                Check(finding != null && HostGroups(finding) == expected.Hosts &&
                      finding.SuggestedGroup == expected.Suggested,
                    $"当前内容：保留项 {expected.Path} 的主机组={expected.Hosts}、建议目标组={expected.Suggested}");
            }
            DependencyFinding[] nonScatter = result.Findings
                .Where(finding => finding.Kind != DependencyFindingKind.PotentialScatter)
                .ToArray();
            Check(nonScatter.Length == 1 && nonScatter[0].Kind == DependencyFindingKind.CrossGroupCycle &&
                  nonScatter[0].AssetPath == "Assets/ThirdParty/3DGameKit/Art/Animations/Animators/Interactables/SwitchStanding.controller" &&
                  HostGroups(nonScatter[0]) == "Scene_Level01",
                "当前内容：保留清单除潜在散落外只有 1 条既有跨组环（SwitchStanding.controller ← Scene_Level01），0 组级近似受限");
            Check(details.RemovedMissingScriptDependencyEdgeCount == 0,
                $"当前内容：已丢弃 {details.RemovedMissingScriptDependencyEdgeCount} 条缺失脚本序列化依赖边（完整关清理后无缺失脚本边）");
            Check(details.PassThroughDependencyEdgeCount > 0,
                $"当前内容：已识别 {details.PassThroughDependencyEdgeCount} 条场景实例 prefab 穿透边");
            Check(details.Exclusions.All(exclusion => !string.IsNullOrEmpty(exclusion.Reason)),
                "当前内容：排除清单每条都有原因");
            AssertCurrentContentGuards(details, 8);
            Check(SortedCycleGroups(details.Result.CycleGroups) ==
                  "Scene_Level01,Shared_GameKitAnim,Shared_GameKitChar,Shared_GameKitEnvRock,Shared_GameKitEnvStone,Shared_GameKitEnvVeg,Shared_GameKitMisc,Shared_GameKitProp",
                "当前内容：跨组环成员固定为 8 个（Scene_Level01 + 7 个共享组）：" + SortedCycleGroups(details.Result.CycleGroups));
        }

        /// <summary>当前内容的排除清单/跨组环 guard；RunGuardNegativeCases 用合成 details 证明它们会红。</summary>
        static void AssertCurrentContentGuards(DependencyScanDetails details, int expectedCycles = 0)
        {
            Check(details.Exclusions.Count > 0,
                $"当前内容：排除清单非空（{details.Exclusions.Count} 条），默认过滤规则确实生效");
            Check(details.Result.CycleGroups.Length == expectedCycles,
                $"当前内容：跨组环 {expectedCycles} 个（实际 {details.Result.CycleGroups.Length}）");
        }

        static string SortedCycleGroups(string[] groups) =>
            string.Join(",", (groups ?? Array.Empty<string>()).Distinct(StringComparer.Ordinal).OrderBy(group => group, StringComparer.Ordinal));

        // ---- 辅助 ----

        static DependencyFinding Finding(DependencyResolution resolution, DependencyFindingKind kind, string assetPath) =>
            resolution.Findings.FirstOrDefault(finding => finding.Kind == kind && finding.AssetPath == assetPath);

        static bool HasFinding(DependencyResolution resolution, DependencyFindingKind kind, string assetPath) =>
            Finding(resolution, kind, assetPath) != null;

        static string HostGroups(DependencyFinding finding) =>
            string.Join(",", finding.Hosts.Select(host => host.Group).Distinct(StringComparer.Ordinal)
                .OrderBy(group => group, StringComparer.Ordinal));

        static string Suggestion(DependencyResolution resolution, string assetPath) =>
            resolution.Findings.FirstOrDefault(finding =>
                finding.Kind == DependencyFindingKind.PotentialScatter && finding.AssetPath == assetPath)?.SuggestedGroup;

        static string ReasonOf(DependencyResolution resolution, string assetPath) =>
            resolution.Exclusions.FirstOrDefault(exclusion => exclusion.AssetPath == assetPath)?.Reason;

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

        /// <summary>记录级夹具：路径/依赖/边界/分层/打包方式都在内存里，不碰 AssetDatabase 和真实分组。</summary>
        sealed class Fixture
        {
            public readonly Dictionary<string, string> Boundary = new Dictionary<string, string>(StringComparer.Ordinal);
            public readonly List<DependencyRoot> Roots = new List<DependencyRoot>();
            public readonly List<DependencyRoot> NodeRoots = new List<DependencyRoot>();
            public readonly Dictionary<string, string[]> Dependencies = new Dictionary<string, string[]>(StringComparer.Ordinal);
            public readonly Dictionary<string, HashSet<string>> PassThroughEdges =
                new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            public readonly Dictionary<string, GroupBundleMode> Modes = new Dictionary<string, GroupBundleMode>(StringComparer.Ordinal);
            public readonly Dictionary<string, Layer> Layers = new Dictionary<string, Layer>(StringComparer.Ordinal);

            public Fixture Root(string group, string path, string address, params string[] dependencies)
            {
                Boundary[path] = group;
                Roots.Add(new DependencyRoot { Group = group, AssetPath = path, EntryAddress = address });
                Dependencies[path] = dependencies ?? Array.Empty<string>();
                if (!Modes.ContainsKey(group)) Modes[group] = GroupBundleMode.PackTogether;
                return this;
            }

            public Fixture Link(string path, params string[] dependencies)
            {
                Dependencies[path] = dependencies ?? Array.Empty<string>();
                return this;
            }

            /// <summary>场景实例 prefab 的资产边：不记 host，但仍遍历它的内容依赖。</summary>
            public Fixture PassThrough(string parentPath, params string[] dependencies)
            {
                if (!PassThroughEdges.TryGetValue(parentPath, out HashSet<string> edges))
                    PassThroughEdges.Add(parentPath, edges = new HashSet<string>(StringComparer.Ordinal));
                foreach (string dependency in dependencies ?? Array.Empty<string>()) edges.Add(dependency);
                return this;
            }

            /// <summary>只参与组边/环、不算主机的节点入口；真实 provider 用它传 Shared_*/Common 等分组。</summary>
            public Fixture NodeRoot(string group, string path, string address, params string[] dependencies)
            {
                Boundary[path] = group;
                NodeRoots.Add(new DependencyRoot { Group = group, AssetPath = path, EntryAddress = address });
                Dependencies[path] = dependencies ?? Array.Empty<string>();
                if (!Modes.ContainsKey(group)) Modes[group] = GroupBundleMode.PackTogether;
                return this;
            }

            public Fixture Layer(string group, Layer layer)
            {
                Layers[group] = layer;
                return this;
            }

            public Fixture Mode(string group, GroupBundleMode mode)
            {
                Modes[group] = mode;
                return this;
            }

            public DependencyResolution Resolve(bool includeAll = false) =>
                new DependencyResolver().Resolve(new DependencyScanInput
                {
                    Dependencies = Dependencies,
                    Roots = Roots,
                    NodeRoots = NodeRoots,
                    PassThroughDependencies = PassThroughEdges,
                    Boundary = Boundary,
                    GroupModes = Modes,
                    LayerOf = group => Layers.TryGetValue(group, out Layer layer)
                        ? layer
                        : AssetConventions.ContentLayer.OnDemand,
                    IncludeAll = includeAll,
                });
        }

        /// <summary>失败注入用的空 provider：报告是空的，但仍然带数据源标注。</summary>
        sealed class EmptyProvider : IDependencyDataSource
        {
            public DependencyScanResult Scan(AddressableAssetSettings settings, DependencyScanRequest request) =>
                new DependencyScanResult
                {
                    Source = DataSourceKind.GroupApproximation,
                    BuildTarget = EditorUserBuildSettings.activeBuildTarget.ToString(),
                    GeneratedAt = DateTime.Now,
                    DurationSeconds = 0,
                };
        }
    }
}
