using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 「资源完备矩阵」的正反例。覆盖 7 主状态/5 发现、guard、expected 漂移、注册表边界、默认材质（内存场景 +
    /// 扫描结果到红/报告的映射）和当前内容计数。
    /// 菜单 JunoFramework/自检工具/正反例：资源完备矩阵；最后一行是 PASS / FAIL 数，raw 日志写 TestOutput/CheckTests/（可用 CheckTestEvidence.UseOutputRoot 作用域重定向）。
    /// 当前内容的红色项另行处理，不在本测试里修；这里只断言“分类/计数/报告契约”本身。
    /// </summary>
    public static class ResourceMatrixCheckTest
    {
        const string Tag = "[ResourceMatrixCheckTest]";
        const string EvidencePath = "TestOutput/CheckTests/test.resource-matrix.log";
        const string FixtureRoot = "Assets/FixtureRoot";
        // 覆盖分母的固定名称/顺序；少一个 Add(...) 或改名都必须让测试红。
        const string ExpectedCoverageNames =
            "groups,raw-entries,asset-entries,pseudo-entries,empty-groups,test-entries,content-files,content-include," +
            "content-generated,unresolved-guids,expected-groups,expected-entries,items-addressable-entries," +
            "items-empty-groups,items-content-files,items-unresolved-guids";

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
                CoreStates();
                ReportOnlyStatesDoNotFail();
                Guards();
                RegistryBoundaries();
                SummaryDimensions();
                RawBoundaryInjections();
                ExpectedDrift();
                DefaultMaterialScene();
                DefaultMaterialFindingMapping();
                ImportExcludedFile();
                CurrentContent();
            }
            catch (Exception e)
            {
                Check(false, "意外的异常：" + e);
            }

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        static void Check(bool ok, string message)
        {
            if (ok)
            {
                _pass++;
                Debug.Log($"{Tag} PASS {message}");
            }
            else
            {
                _fail++;
                Debug.LogError($"{Tag} FAIL {message}");
            }
        }

        static void CoreStates()
        {
            MatrixInput input = SyntheticInput(withUnknown: true, withUngrouped: true, withDefaultRed: true);
            MatrixReport report = ResourceMatrixCore.Build(input);

            Check(report.Items.Count == 13, $"7 主状态 fixture 条目数 {report.Items.Count}，期望 13");
            Check(report.Count(MatrixPrimaryState.Excluded) == 6, $"excluded {report.Count(MatrixPrimaryState.Excluded)}，期望 6");
            Check(report.Count(MatrixPrimaryState.Orphan) == 1, $"orphan {report.Count(MatrixPrimaryState.Orphan)}，期望 1");
            Check(report.Count(MatrixPrimaryState.Ungrouped) == 1, $"ungrouped {report.Count(MatrixPrimaryState.Ungrouped)}，期望 1");
            Check(report.Count(MatrixPrimaryState.PresentUnreferenced) == 1,
                $"present-unreferenced {report.Count(MatrixPrimaryState.PresentUnreferenced)}，期望 1");
            Check(report.Count(MatrixPrimaryState.Ok) == 2, $"ok {report.Count(MatrixPrimaryState.Ok)}，期望 2");
            Check(report.Count(MatrixPrimaryState.KnownMissing) == 1, $"known-missing {report.Count(MatrixPrimaryState.KnownMissing)}，期望 1");
            Check(report.Count(MatrixPrimaryState.UnknownMissing) == 1,
                $"unknown-missing {report.Count(MatrixPrimaryState.UnknownMissing)}，期望 1");
            Check(report.RedItemCount == 3, $"红主条目 {report.RedItemCount}，期望 3（orphan/ungrouped/unknown-missing）");
            Check(report.RedFindingCount == 1, $"红发现 {report.RedFindingCount}，期望 1（默认材质）");
            Check(!report.Pass, "7 主状态 fixture 有红项，总体应 FAIL");
            Check(report.Unresolved.KnownMissing == 1 && report.Unresolved.Excluded == 1 &&
                  report.Unresolved.UnknownMissing == 1, "未解析 GUID 分类计数不对");
            Check(report.Registry.Entries == 2 && report.RegistryEntries.Count == 2, "注册表 2 条应全部出现在报告里");
            Check(report.Registry.Ledger.TryGetValue("missing-assets.md", out int ledgerRows) && ledgerRows == 2,
                "ledger 行数应为 2");
            Check(report.Addressables.PseudoEntries == 2 && report.Addressables.EmptyGroups == 1 &&
                  report.Addressables.TestEntries == 1, "Addressables 汇总（pseudo/empty/Test）不对");
            Check(report.ContentRoots.Count == 1 && report.ContentRoots[0].Files == 4 &&
                  report.ContentRoots[0].Include == 2 && report.ContentRoots[0].Generated == 1,
                "内容根汇总（文件/登记/生成）不对");
            CheckCoverageDenominators(report, "7 主状态 fixture ");
            Check(report.Problems.Count == 0, "fixture 不应有问题：" + string.Join("；", report.Problems));

            string json = report.ToJson();
            Check(json == report.ToJson(), "同一输入两次 JSON 输出应字节一致");
            Check(MatrixReport.StateOrder.All(state => json.Contains("\"state\": \"" + MatrixReport.StateName(state) + "\"")),
                "JSON 应包含 7 个主状态");
            Check(json.Contains("\"registryEntries\"") &&
                  json.Contains("\"ledgerFile\": \"missing-assets.md\"") &&
                  json.Contains("\"ledgerRow\": 1"), "JSON 应包含注册表明细");
            Check(report.ToMarkdown().Contains("## 主状态（7）") && report.ToMarkdown().Contains("## 正交发现（5）"),
                "Markdown 应包含 7 主状态和 5 发现两节");
            Check(report.Meta.LabelCount == 1 && report.Labels.Count == 1 && json.Contains("\"labelCount\": 1"),
                $"meta.labelCount {report.Meta.LabelCount} / labels {report.Labels.Count}，期望 1（JSON 也要写对）");
        }

        static void ReportOnlyStatesDoNotFail()
        {
            MatrixInput input = SyntheticInput(withUnknown: false, withUngrouped: false, withDefaultRed: false);
            MatrixReport report = ResourceMatrixCore.Build(input);

            Check(report.RedItemCount == 0, $"只报告 fixture 红主条目 {report.RedItemCount}，期望 0");
            Check(report.RedFindingCount == 0, $"只报告 fixture 红发现 {report.RedFindingCount}，期望 0");
            Check(report.Pass, "known-missing/excluded/present-unreferenced/budget/duplicate 只报告，总体应 PASS：" +
                               string.Join("；", report.Problems));
            Check(report.Count(MatrixPrimaryState.KnownMissing) == 1 &&
                  report.Count(MatrixPrimaryState.Excluded) == 6 &&
                  report.Count(MatrixPrimaryState.PresentUnreferenced) == 1 &&
                  report.Count(MatrixPrimaryState.Ok) == 2,
                "只报告 fixture 的状态计数不对");
            Check(report.Findings.Any(finding => finding.Kind == MatrixFindingKind.DefaultMaterial && finding.Status == "report" &&
                                                 finding.Items.Count == 2), "null 材质槽 2 条应作为 report 出现");
            Check(report.Findings.Any(finding => finding.Kind == MatrixFindingKind.ImportError && finding.Status == "not-run"),
                "import-error 在 preflight 应标 not-run");
            Check(report.Findings.Any(finding => finding.Kind == MatrixFindingKind.BudgetWarning && finding.Status == "not-run"),
                "budget-warning pre-build 应标 not-run");
            Check(report.Findings.Any(finding => finding.Kind == MatrixFindingKind.DuplicateCandidate && finding.Status == "report"),
                "duplicate-candidate 应只报告");
        }

        static void Guards()
        {
            MatrixReport empty = ResourceMatrixCore.Build(new MatrixInput());
            Check(!empty.Pass && empty.Problems.Any(problem => problem.StartsWith("EMPTY-INPUT", StringComparison.Ordinal)),
                "空报告必须 FAIL（EMPTY-INPUT guard）");

            MatrixInput coverage = SyntheticInput(withUnknown: false, withUngrouped: false, withDefaultRed: false);
            coverage.Coverage.Groups = 99;
            MatrixReport coverageReport = ResourceMatrixCore.Build(coverage);
            Check(!coverageReport.Pass &&
                  coverageReport.Problems.Any(problem => problem.StartsWith("COVERAGE-groups", StringComparison.Ordinal)),
                "覆盖分母声明 99 组、实际 4 组时必须 FAIL");

            MatrixInput lost = SyntheticInput(withUnknown: false, withUngrouped: false, withDefaultRed: false);
            lost.Coverage.ContentFiles = 99;
            MatrixReport lostReport = ResourceMatrixCore.Build(lost);
            Check(!lostReport.Pass &&
                  lostReport.Problems.Any(problem => problem.StartsWith("COVERAGE-content-files", StringComparison.Ordinal)),
                "内容根文件声明 99、实际 3 时必须 FAIL（丢行 guard）");
        }

        static void RegistryBoundaries()
        {
            MatrixReport noRoot = ResourceMatrixCore.Build(MinimalInput(withPresentRoot: false, registryPresent: false));
            Check(noRoot.Pass && !noRoot.Problems.Any(problem => problem.StartsWith("REGISTRY-", StringComparison.Ordinal)),
                "无内容根 = N/A：不应要求 known-missing 注册表，矩阵应 PASS：" + string.Join("；", noRoot.Problems));

            MatrixInput removedRoot = MinimalInput(withPresentRoot: false, registryPresent: false);
            removedRoot.ContentRoots.Add(new MatrixContentRootInput { Root = FixtureRoot, Present = false });
            MatrixReport removedReport = ResourceMatrixCore.Build(removedRoot);
            Check(removedReport.Pass &&
                  !removedReport.Problems.Any(problem => problem.StartsWith("REGISTRY-", StringComparison.Ordinal)),
                "内容根被移除（Present=false）= N/A：同样不应要求注册表");

            MatrixReport missing = ResourceMatrixCore.Build(MinimalInput(withPresentRoot: true, registryPresent: false));
            Check(!missing.Pass &&
                  missing.Problems.Any(problem => problem.StartsWith("REGISTRY-MISSING", StringComparison.Ordinal)),
                "内容根存在但 known-missing.json 缺失：必须 REGISTRY-MISSING 且 FAIL");

            MatrixInput stale = MinimalInput(withPresentRoot: true, registryPresent: true);
            stale.Registry.Entries.Add(new MatrixRegistryEntry
            {
                Guid = "not-a-guid", Kind = "asset", Bucket = "weird", Owner = "", Trigger = "",
                LedgerFile = "missing-assets.md", LedgerRow = 1,
            });
            stale.Registry.Entries.Add(new MatrixRegistryEntry
            {
                Guid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Kind = "asset", Bucket = "missing-asset",
                Owner = "S4", Trigger = "下一次 3D 导入", LedgerFile = "missing-assets.md", LedgerRow = 2,
            });
            stale.Registry.Entries.Add(new MatrixRegistryEntry
            {
                Guid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Kind = "asset", Bucket = "missing-asset",
                Owner = "S4", Trigger = "下一次 3D 导入", LedgerFile = "missing-assets.md", LedgerRow = 2,
            });
            MatrixReport staleReport = ResourceMatrixCore.Build(stale);
            foreach (string prefix in new[]
                     {
                         "REGISTRY-GUID", "REGISTRY-BUCKET", "REGISTRY-OWNER", "REGISTRY-TRIGGER",
                         "REGISTRY-DUPLICATE-GUID", "REGISTRY-LEDGER-DUPLICATE",
                     })
            {
                Check(staleReport.Problems.Any(problem => problem.StartsWith(prefix, StringComparison.Ordinal)),
                    $"坏注册表必须报 {prefix}：{string.Join("；", staleReport.Problems)}");
            }
            Check(!staleReport.Pass, "坏注册表必须让矩阵 FAIL");
        }

        /// <summary>
        /// “内容根 × 组 × 资产类别”汇总：内容根要有 excluded 细分的 7 状态分布，组要有 7 状态和类别，
        /// 顶层类别按状态/内容根/分组聚合；JSON 和 Markdown 同源，空输入不抛异常。
        /// </summary>
        static void SummaryDimensions()
        {
            MatrixReport report = ResourceMatrixCore.Build(
                SyntheticInput(withUnknown: true, withUngrouped: true, withDefaultRed: true));
            MatrixContentRootSummary root = report.ContentRoots.Single();
            Check(root.States.Count == 7 && root.States.Values.Sum() == 4,
                $"内容根 7 状态分布 {DescribeStates(root.States)}，总和应为 4");
            Check(root.Excluded == 1 && root.ExcludedReasons.TryGetValue("generated", out int generated) &&
                  generated == 1 && root.ExcludedReasons.Values.Sum() == 1,
                $"内容根 excluded 应为 1（generated 1）：excluded={root.Excluded}，细分={DescribeStates(root.ExcludedReasons)}");
            Check(root.Ungrouped == 1 && root.PresentUnreferenced == 1 && root.Ok == 1,
                $"内容根 ungrouped/present-unreferenced/ok = {root.Ungrouped}/{root.PresentUnreferenced}/{root.Ok}，期望 1/1/1");
            Check(root.Categories.TryGetValue("material", out int rootMaterials) && rootMaterials == 3 &&
                  root.Categories.TryGetValue("shader", out int rootShaders) && rootShaders == 1,
                $"内容根类别 material=3、shader=1 不对：{DescribeStates(root.Categories)}");

            MatrixGroupSummary main = report.GroupSummaries.Single(group => group.Name == "Main");
            Check(main.States.Count == 7 && main.States["ok"] == 1 && main.States["orphan"] == 1,
                $"Main 组 7 状态分布不对：{DescribeStates(main.States)}");
            Check(main.Categories.TryGetValue("material", out int mainMaterials) && mainMaterials == 1,
                $"Main 组类别 material 应为 1：{DescribeStates(main.Categories)}");
            MatrixGroupSummary empty = report.GroupSummaries.Single(group => group.Name == "Empty");
            Check(empty.EntryCount == 0 && empty.States["excluded"] == 1 && empty.Categories.Count == 0,
                "空组也要有状态分布：excluded=1，且没有资产类别");

            Check(string.Join(",", report.Categories.Select(category => category.Category)) == "material,shader",
                $"顶层类别顺序/集合不对：{string.Join(",", report.Categories.Select(category => category.Category))}");
            MatrixCategorySummary material = report.Categories.Single(category => category.Category == "material");
            Check(material.Total == 5 && material.States.Values.Sum() == 5 &&
                  material.States["ok"] == 2 && material.States["excluded"] == 1 &&
                  material.States["present-unreferenced"] == 1 && material.States["ungrouped"] == 1,
                $"material 类别合计/状态分布不对：total={material.Total}，{DescribeStates(material.States)}");
            Check(material.Roots.TryGetValue(FixtureRoot, out int materialRoots) && materialRoots == 3 &&
                  material.Groups.TryGetValue("Main", out int materialMain) && materialMain == 1 &&
                  material.Groups.TryGetValue("Test", out int materialTest) && materialTest == 1,
                $"material 类别按内容根/分组拆分不对：roots={DescribeStates(material.Roots)}，groups={DescribeStates(material.Groups)}");

            string json = report.ToJson();
            Check(json.Contains("\"excludedReasons\"") && json.Contains("\"categories\"") &&
                  json.Contains("\"states\""), "JSON 应写内容根 excluded 细分、类别和 7 状态分布");
            string markdown = report.ToMarkdown();
            Check(markdown.Contains("## 内容根状态") && markdown.Contains("## 资产类别（2）") &&
                  markdown.Contains("| 分组 | 条目 | 主状态（7） | 类别 | 说明 |"),
                "Markdown 应有内容根状态、资产类别和带 7 状态的组表");

            MatrixReport emptyReport = ResourceMatrixCore.Build(new MatrixInput());
            Check(emptyReport.Categories.Count == 0 && emptyReport.GroupSummaries.Count == 0 &&
                  emptyReport.ContentRoots.Count == 0, "空输入不应生成汇总行");
            Check(emptyReport.ToJson().Contains("\"categories\": []") &&
                  emptyReport.ToMarkdown().Contains("## 资产类别（0）") &&
                  emptyReport.ToMarkdown().Contains("无（没有带资产路径的条目）"),
                "空/缺失数据时 JSON 和 Markdown 也要有稳定的空段");
        }

        /// <summary>
        /// 采集边界注入：只用 ResourceMatrixCollectors 的原始事实入口（Addressables 原始条目、内容根原文、
        /// 文本 GUID、expected 原文、默认材质扫描结果）造坏数据，再走生产同一条 Build → 报告；
        /// 断言 orphan/ungrouped/unknown-missing/default-material/expected-drift 各自红且能定位。
        /// </summary>
        static void RawBoundaryInjections()
        {
            var input = new MatrixInput();
            var addressables = new ResourceMatrixCollectors.RawAddressables { Labels = { "Boot" } };
            addressables.Groups.Add(new ResourceMatrixCollectors.RawAddressablesGroup
            {
                Name = "Main", EntryCount = 2, HasBundledSchema = true, HasContentUpdateSchema = true,
            });
            addressables.Entries.Add(new ResourceMatrixCollectors.RawAddressablesEntry
            {
                Group = "Main", Guid = "11111111111111111111111111111111", Address = "Main/Ok",
                AssetPath = FixtureRoot + "/Art/Ok.mat", Labels = { "Boot" },
            });
            addressables.Entries.Add(new ResourceMatrixCollectors.RawAddressablesEntry
            {
                Group = "Main", Guid = "22222222222222222222222222222222", Address = "Main/Missing",
                AssetPath = FixtureRoot + "/Art/Missing.mat",
            });
            ResourceMatrixCollectors.ApplyAddressables(addressables,
                path => path == FixtureRoot + "/Art/Ok.mat", input);

            var rawRoot = new ResourceMatrixCollectors.RawContentRoot
            {
                Root = FixtureRoot,
                Present = true,
                ImportListPath = FixtureRoot + "/import-list.md",
                ImportListText = "files: 1 included\n" +
                                 "| source_path | a | b | c | d | include | e | f | dest_path | i |\n" +
                                 "| src/Ok.mat | a | b | c | d | yes | e | f | Art/Ok.mat | i |\n",
                GeneratedPath = "ArtSource/FixtureRoot/generated-files.json",
                GeneratedText = "{\"contentRoot\":\"" + FixtureRoot + "\",\"entries\":[]}",
            };
            rawRoot.Files.AddRange(new[] { "Art/Ok.mat", "Art/Extra.mat" });
            ResourceMatrixCollectors.ContentRootMap map =
                ResourceMatrixCollectors.ApplyContentRoot(rawRoot, input);
            input.Coverage.ContentFiles = map.Files;
            input.Coverage.ContentInclude = map.Include;
            input.Coverage.ContentGenerated = map.Generated;

            const string unknownGuid = "cccccccccccccccccccccccccccccccc";
            ResourceMatrixCollectors.ApplyUnresolved(new[]
            {
                new ResourceMatrixCollectors.RawTextFile
                {
                    RelativePath = FixtureRoot + "/Art/Ok.mat",
                    Text = $"m_Script: {{fileID: 11500000, guid: {unknownGuid}, type: 3}}",
                },
            }, guid => "", input);
            input.Registry = new MatrixRegistryInput { Present = true };

            ResourceMatrixCollectors.ApplyExpected(new[]
            {
                new ResourceMatrixCollectors.RawExpectedFile
                {
                    Path = "ArtSource/FixtureRoot/addressables-expected.json",
                    Exists = true,
                    Text = "{\"schemaVersion\":3,\"assertionScope\":[\"Main\"]," +
                           "\"moduleClosure\":{\"closureGroupPrefixes\":[\"Main\"]}," +
                           "\"groups\":{\"Main\":{\"entries\":3}},\"totals\":{\"entries\":3}}",
                },
            }, input);
            ResourceMatrixCollectors.ApplyDefaultMaterial(SyntheticDefaultScan(withNonNullDefault: true), input);

            MatrixReport report = ResourceMatrixCore.Build(input);
            MatrixItem orphan = report.Items.SingleOrDefault(item => item.State == MatrixPrimaryState.Orphan);
            Check(orphan != null && orphan.Red && orphan.Address == "Main/Missing",
                $"原始 Addressables 里的不存在路径必须映射成 orphan/红 且定位到 Main/Missing：{orphan?.State} {orphan?.Address}");
            MatrixItem ungrouped = report.Items.SingleOrDefault(item => item.State == MatrixPrimaryState.Ungrouped);
            Check(ungrouped != null && ungrouped.Red && ungrouped.RelativePath == "Art/Extra.mat",
                $"内容根原始文件里未登记的文件必须映射成 ungrouped/红 且定位到 Art/Extra.mat：{ungrouped?.RelativePath}");
            MatrixItem unknown = report.Items.SingleOrDefault(item => item.State == MatrixPrimaryState.UnknownMissing);
            Check(unknown != null && unknown.Red && unknown.Guid == unknownGuid,
                $"原始文本里的未登记 GUID 必须映射成 unknown-missing/红 且定位到 {unknownGuid}：{unknown?.Guid}");
            Check(report.Findings.Any(finding => finding.Kind == MatrixFindingKind.DefaultMaterial &&
                                                 finding.Red && finding.Status == "fail" &&
                                                 finding.Items.Any(item => item.Contains("Fixture.unity"))),
                "原始默认材质扫描结果必须映射成 default-material 红/fail 且带对象路径");
            MatrixFinding drift = report.Findings.Single(finding => finding.Kind == MatrixFindingKind.ExpectedDrift);
            Check(drift.Red && drift.Status == "fail" &&
                  drift.Items.Any(item => item.Contains("Main") && item.Contains("expected 3") && item.Contains("live 2")),
                "原始 expected 原文必须映射成 expected-drift 红 且定位到 Main 的 3 vs 2 差异：" +
                string.Join("；", drift.Items));
            Check(report.RedItemCount == 3 && report.RedFindingCount == 2 && !report.Pass,
                $"注入后应恰好 3 个红主条目 + 2 个红发现：条目 {report.RedItemCount}，发现 {report.RedFindingCount}");
            Check(report.Problems.Any(problem => problem.StartsWith("COVERAGE-content-files", StringComparison.Ordinal)),
                "未登记文件也应触发覆盖分母 guard，不能静默丢行：" + string.Join("；", report.Problems));
            string orphanPath = FixtureRoot + "/Art/Missing.mat";
            Check(report.Items.Any(item => item.State == MatrixPrimaryState.Orphan) &&
                  report.ToJson().Contains("Main/Missing") && report.ToJson().Contains(orphanPath) &&
                  report.ToMarkdown().Contains(orphanPath),
                $"报告 JSON 应带 address 和 path，Markdown 应带 path：json-address={report.ToJson().Contains("Main/Missing")}；json-path={report.ToJson().Contains(orphanPath)}；md-path={report.ToMarkdown().Contains(orphanPath)}");
        }

        static void ExpectedDrift()
        {
            MatrixInput input = SyntheticInput(withUnknown: false, withUngrouped: false, withDefaultRed: false);
            input.Expected.Groups[0].Entries = 3;
            input.Expected.TotalEntries = 3;
            input.Coverage.ExpectedEntries = 3;
            MatrixReport report = ResourceMatrixCore.Build(input);
            MatrixFinding drift = report.Findings.Single(finding => finding.Kind == MatrixFindingKind.ExpectedDrift);
            Check(drift.Red && drift.Status == "fail" && drift.Items.Count == 1, "expected 3 条 vs live 1 条应红（expected-drift）");
            Check(!report.Expected.Matched && !report.Pass, "expected 漂移时 Matched=false 且总体 FAIL");
            Check(drift.Items[0].Contains("Main"), "expected-drift 明细应指出组名");
            Check(drift.Channels.Count == 4 &&
                  drift.Channels.Any(channel => channel.Contains("expected=") &&
                                                channel.Contains(ResourcePathManifestCore.CodeExpected)) &&
                  drift.Channels.Any(channel => channel.Contains("AssetKeys=") &&
                                                channel.Contains(ResourcePathManifestCore.CodeKeys)) &&
                  drift.Channels.Any(channel => channel.Contains("AssetLabels=") &&
                                                channel.Contains(ResourcePathManifestCore.CodeLabels)) &&
                  drift.Channels.Any(channel => channel.Contains("JunoFrameworkResourcePaths=") &&
                                                channel.Contains(ResourcePathManifestCore.CodeManifest)),
                "expected-drift finding 必须列出四维 EXPD 通道：" + string.Join("；", drift.Channels));
            Check(drift.Summary.Contains("四维") && report.ToJson().Contains(ResourcePathManifestCore.CodeKeys) &&
                  report.ToMarkdown().Contains("expected-drift 四维通道"),
                "JSON/Markdown 都要写出 expected-drift 的四维通道（不能只暗示 expected 一维）");
        }

        static void DefaultMaterialScene()
        {
            Scene original = SceneManager.GetActiveScene();
            Scene scene = default;
            Material defaultMaterial = null;
            Material texturedMaterial = null;
            Texture2D texture = null;
            try
            {
                scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                var gameObject = new GameObject("DefaultMatRenderer");
                SceneManager.MoveGameObjectToScene(gameObject, scene);
                var renderer = gameObject.AddComponent<MeshRenderer>();
                Shader urpLit = Shader.Find("Universal Render Pipeline/Lit");
                Check(urpLit != null, "应能在 Editor 里找到 Universal Render Pipeline/Lit shader");

                defaultMaterial = new Material(urpLit) { name = "Lit" };
                defaultMaterial.SetColor("_BaseColor", new Color(0.5f, 0.5f, 0.5f, 1f));
                Check(DefaultMaterialRules.IsDefaultLit(defaultMaterial), "Lit + 无 _BaseMap + _BaseColor.r=0.5 应判默认材质");
                Check(!DefaultMaterialRules.IsDefaultLit(null), "null 材质不算非空默认材质");

                texture = new Texture2D(1, 1);
                texturedMaterial = new Material(urpLit) { name = "Lit" };
                texturedMaterial.SetColor("_BaseColor", new Color(0.5f, 0.5f, 0.5f, 1f));
                texturedMaterial.SetTexture("_BaseMap", texture);
                Check(!DefaultMaterialRules.IsDefaultLit(texturedMaterial), "有 _BaseMap 的 Lit 不算默认材质");

                renderer.sharedMaterials = new[] { null, defaultMaterial, texturedMaterial };
                DefaultMaterialRules.SceneScan scan = DefaultMaterialRules.ScanScene(scene);
                Check(scan.Renderers == 1 && scan.Slots == 3, $"内存场景 renderer/slot 数 {scan.Renderers}/{scan.Slots}，期望 1/3");
                Check(scan.NonNullDefault == 1, $"非空默认 Lit 槽 {scan.NonNullDefault}，期望 1");
                Check(scan.NullSlots == 1, $"null 材质槽 {scan.NullSlots}，期望 1");
                Check(scan.DefaultItems.Count == 1 && scan.DefaultItems[0].Contains("DefaultMatRenderer"),
                    "默认材质明细应带对象路径");
                Check(scan.NullItems.Count == 1 && scan.NullItems[0].Contains("= null"), "null 槽明细应标 = null");
            }
            catch (Exception e)
            {
                Check(false, "默认材质内存场景 fixture 异常：" + e);
            }
            finally
            {
                if (scene.IsValid() && scene.isLoaded) EditorSceneManager.CloseScene(scene, true);
                if (original.IsValid() && original.isLoaded) SceneManager.SetActiveScene(original);
                if (defaultMaterial != null) Object.DestroyImmediate(defaultMaterial);
                if (texturedMaterial != null) Object.DestroyImmediate(texturedMaterial);
                if (texture != null) Object.DestroyImmediate(texture);
            }
        }

        /// <summary>
        /// 证明“DefaultMaterialRules.ScanResult -> MatrixFindingInput -> ResourceMatrixCore.Build”这条映射本身：
        /// 红标志必须由 NonNullDefault 派生，不能靠 fixture 自带；改坏红映射或删掉 finding 都必须让本方法红。
        /// </summary>
        static void DefaultMaterialFindingMapping()
        {
            List<MatrixFindingInput> redFindings =
                ResourceMatrixScanner.BuildDefaultMaterialFindings(SyntheticDefaultScan(withNonNullDefault: true));
            MatrixFindingInput redInput = redFindings.SingleOrDefault(finding =>
                finding.Kind == MatrixFindingKind.DefaultMaterial && finding.Red);
            Check(redInput != null && redInput.Status == "fail" && redInput.Items.Count == 1,
                "NonNullDefault=1 必须映射成 default-material 红/fail，且红明细 1 条");
            Check(redFindings.Any(finding => !finding.Red && finding.Status == "report" && finding.Items.Count == 0),
                "NonNullDefault=1 且 null 槽 0 时，报告 finding 应为 0 条");

            MatrixInput redMatrix = SyntheticInput(withUnknown: false, withUngrouped: false, withDefaultRed: false);
            redMatrix.Findings.RemoveAll(finding => finding.Kind == MatrixFindingKind.DefaultMaterial);
            redMatrix.Findings.AddRange(redFindings);
            MatrixReport redReport = ResourceMatrixCore.Build(redMatrix);
            Check(redReport.RedFindingCount == 1 && !redReport.Pass &&
                  redReport.Findings.Any(finding => finding.Kind == MatrixFindingKind.DefaultMaterial &&
                                                    finding.Red && finding.Status == "fail" && finding.Items.Count == 1),
                "默认材质红映射送入 ResourceMatrixCore.Build 后必须红/fail 且总体 FAIL");

            List<MatrixFindingInput> reportFindings =
                ResourceMatrixScanner.BuildDefaultMaterialFindings(SyntheticDefaultScan(withNonNullDefault: false));
            Check(reportFindings.All(finding => !finding.Red) &&
                  reportFindings.Any(finding => finding.Status == "report" && finding.Items.Count == 2) &&
                  reportFindings.Any(finding => finding.Status == "pass" && finding.Items.Count == 0),
                "NonNullDefault=0 时必须只有报告：null 槽 report 2 条、非空默认 pass 0 条");

            MatrixInput reportMatrix = SyntheticInput(withUnknown: false, withUngrouped: false, withDefaultRed: false);
            reportMatrix.Findings.RemoveAll(finding => finding.Kind == MatrixFindingKind.DefaultMaterial);
            reportMatrix.Findings.AddRange(reportFindings);
            MatrixReport okReport = ResourceMatrixCore.Build(reportMatrix);
            Check(okReport.RedFindingCount == 0 && okReport.Pass,
                "默认材质只报告时不应让矩阵 FAIL：" + string.Join("；", okReport.Problems));
        }

        static void ImportExcludedFile()
        {
            MatrixInput input = MinimalInput(withPresentRoot: true, registryPresent: true);
            input.ContentRoots[0].Files.Add(new MatrixContentFileInput
            {
                Root = FixtureRoot,
                RelativePath = "Art/ImportExcluded.mat",
                Path = FixtureRoot + "/Art/ImportExcluded.mat",
                InImportList = false,
                ImportExcluded = true,
            });
            MatrixReport report = ResourceMatrixCore.Build(input);
            MatrixItem excluded = report.Items.SingleOrDefault(item => item.RelativePath == "Art/ImportExcluded.mat");
            Check(excluded != null && excluded.State == MatrixPrimaryState.Excluded && excluded.Reason == "import-excluded",
                $"import-list include=no 的文件应为 excluded/import-excluded（实际 {excluded?.State}/{excluded?.Reason}）");
            Check(report.Count(MatrixPrimaryState.Ungrouped) == 0 && report.Pass,
                "import-excluded 是报告状态，不应变成 ungrouped 红");
        }

        static void CurrentContent()
        {
            string before = Fingerprint();
            ResourceMatrixScanner.ScanResult scan = ResourceMatrixScanner.Scan();
            string after = Fingerprint();
            MatrixReport report = scan.Report;

            Check(scan.ActiveSceneBefore == scan.ActiveSceneAfter && scan.SceneCountBefore == scan.SceneCountAfter,
                $"场景应恢复：前 {scan.SceneCountBefore} 个 active={scan.ActiveSceneBefore}；后 {scan.SceneCountAfter} 个 active={scan.ActiveSceneAfter}");
            Check(before == after, "矩阵扫描不应改 Assets/ProjectSettings/Packages（路径/大小/修改时间指纹一致）");
            // 本仓库（框架-only）：没有 3DGameKit 内容根/expected；余下合成检查不变，当前内容走框架-only 口径。
            if (!Directory.Exists(Path.Combine(Application.dataPath, "ThirdParty/3DGameKit")))
            {
                CurrentContentFrameworkOnly(report, scan);
                return;
            }
            Check(report.Addressables.Groups == 28, $"Addressables 组 {report.Addressables.Groups}，期望 28");
            Check(report.Addressables.RawEntries == 958, $"Addressables 原始条目 {report.Addressables.RawEntries}，期望 958");
            Check(report.Addressables.AssetEntries == 956, $"Addressables 资产条目 {report.Addressables.AssetEntries}，期望 956");
            Check(report.Addressables.PseudoEntries == 2, $"Addressables 伪条目 {report.Addressables.PseudoEntries}，期望 2");
            Check(report.Addressables.EmptyGroups == 3, $"空组 {report.Addressables.EmptyGroups}，期望 3");
            Check(report.Addressables.TestEntries == 19, $"Test 组条目 {report.Addressables.TestEntries}，期望 19");
            Check(report.Items.Count(item => item.Kind == MatrixItemKind.EmptyGroup && item.Reason == "empty") == 3,
                "空组应以 excluded/empty 出现在主条目里");
            Check(report.Items.Count(item => item.Reason == "test-only") == 19, "Test 组条目应以 excluded/test-only 出现");
            Check(report.Items.Count(item => item.Kind == MatrixItemKind.AddressableEntry && item.Reason == "built-in") == 2,
                "Built In Data 的 2 个伪条目应以 excluded/built-in 出现");
            Check(report.Items.Count(item => item.Kind == MatrixItemKind.UnresolvedGuid && item.Reason == "built-in") == 3,
                "3 个内置伪 GUID 应以 excluded/built-in 出现");

            MatrixContentRootSummary root = report.ContentRoots.SingleOrDefault(value => value.Root == "Assets/ThirdParty/3DGameKit");
            Check(root != null && root.Files == 2158, $"内容根文件 {root?.Files}，期望 2158");
            Check(root != null && root.Include == 2126, $"内容根登记文件 {root?.Include}，期望 2126");
            Check(root != null && root.Generated == 32, $"内容根生成文件 {root?.Generated}，期望 32");
            Check(root != null && root.Ungrouped == 0, $"内容根 ungrouped {root?.Ungrouped}，期望 0");
            Check(root != null && root.States.Count == 7 && root.States.Values.Sum() == 2158,
                $"内容根 7 状态分布总和 {root?.States.Values.Sum()}，期望 2158");
            Check(root != null && root.Excluded == 32 && root.ExcludedReasons.Values.Sum() == 32 &&
                  root.ExcludedReasons.TryGetValue("generated", out int generated22) && generated22 == 22 &&
                  root.ExcludedReasons.TryGetValue("authored", out int authored6) && authored6 == 6 &&
                  root.ExcludedReasons.TryGetValue("converted", out int converted2) && converted2 == 2 &&
                  root.ExcludedReasons.TryGetValue("allowed-extra", out int allowed2) && allowed2 == 2,
                $"内容根 excluded 32 = generated 22 / authored 6 / converted 2 / allowed-extra 2 不对：excluded={root?.Excluded}，{DescribeStates(root?.ExcludedReasons)}");
            Check(root != null && root.PresentUnreferenced == 700 && root.Ok == 1426 &&
                  root.PresentUnreferenced + root.Ok == 2126,
                $"内容根 present-unreferenced {root?.PresentUnreferenced} + ok {root?.Ok} 应等于 2126");
            Check(root != null && root.Categories.Values.Sum() == 2158,
                $"内容根类别合计 {root?.Categories.Values.Sum()}，期望 2158");
            Check(report.GroupSummaries.Count == 28 &&
                  report.GroupSummaries.Sum(group => group.States.Values.Sum()) == 961,
                $"28 个分组的状态分布总和 {report.GroupSummaries.Sum(group => group.States.Values.Sum())}，期望 961（958 条目 + 3 空组）");
            Check(report.GroupSummaries.All(group => group.States.Count == 7),
                "每个分组都必须有完整 7 状态分布");
            int pathItems = report.Items.Count(item => !string.IsNullOrEmpty(item.Path));
            Check(report.Categories.Count > 0 && report.Categories.Sum(category => category.Total) == pathItems &&
                  report.Categories.All(category => category.States.Values.Sum() == category.Total),
                $"资产类别合计 {report.Categories.Sum(category => category.Total)}，应等于带路径条目 {pathItems}，且类别内状态和一致");
            Check(report.Categories.Any(category => category.Category == "prefab") &&
                  report.Categories.Any(category => category.Category == "texture") &&
                  report.Categories.Any(category => category.Category == "scene"),
                "资产类别维度应至少包含 prefab/texture/scene：" +
                string.Join(",", report.Categories.Select(category => category.Category)));

            Check(report.Unresolved.Total == 185, $"未解析 GUID {report.Unresolved.Total}，期望 185");
            Check(report.Unresolved.KnownMissing == 166, $"known-missing {report.Unresolved.KnownMissing}，期望 166");
            Check(report.Unresolved.Excluded == 19, $"excluded 未解析 {report.Unresolved.Excluded}，期望 19");
            Check(report.Unresolved.UnknownMissing == 0, $"unknown-missing {report.Unresolved.UnknownMissing}，期望 0");
            Check(report.Unresolved.ScriptContext == 55 && report.Unresolved.AssetContext == 132 &&
                  report.Unresolved.BothContext == 2, "未解析上下文计数应为脚本 55 / 资产 132 / both 2");
            Check(report.Meta.TextFiles == 560, $"大小写不敏感文本文件 {report.Meta.TextFiles}，期望 560（覆盖生成器的 556 + 4 个 camelCase）");
            Check(report.Meta.ReferencedGuids == 1461, $"引用 GUID {report.Meta.ReferencedGuids}，期望 1461");
            Check(report.Meta.LabelCount == 12 && report.Labels.Count == 12,
                $"meta.labelCount {report.Meta.LabelCount} / labels {report.Labels.Count}，期望 12");

            Check(report.Count(MatrixPrimaryState.Orphan) == 0, $"当前内容 orphan {report.Count(MatrixPrimaryState.Orphan)}，期望 0");
            Check(report.Count(MatrixPrimaryState.Ungrouped) == 0, $"当前内容 ungrouped {report.Count(MatrixPrimaryState.Ungrouped)}，期望 0");
            Check(report.Count(MatrixPrimaryState.UnknownMissing) == 0,
                $"当前内容 unknown-missing {report.Count(MatrixPrimaryState.UnknownMissing)}，期望 0");
            Check(report.Count(MatrixPrimaryState.KnownMissing) == 166,
                $"当前内容 known-missing {report.Count(MatrixPrimaryState.KnownMissing)}，期望 166");
            Check(report.Items.Count == 3304, $"当前内容主条目 {report.Items.Count}，期望 3304（958 + 3 + 2158 + 185）");
            Check(!report.HasRed, $"当前内容不应有红主状态/红发现：主状态 {report.RedItemCount}、发现 {report.RedFindingCount}");

            Check(report.Expected.Groups == 14 && report.Expected.Entries == 893 && report.Expected.Matched,
                $"expected {report.Expected.Groups}/{report.Expected.Entries}，matched={report.Expected.Matched}，期望 14/893 且一致");
            MatrixFinding expectedFinding = report.Findings.Single(finding =>
                finding.Kind == MatrixFindingKind.ExpectedDrift);
            Check(expectedFinding.Channels.Count == 4 &&
                  expectedFinding.Channels.Any(channel => channel.Contains(ResourcePathManifestCore.CodeExpected)) &&
                  expectedFinding.Channels.Any(channel => channel.Contains(ResourcePathManifestCore.CodeKeys)) &&
                  expectedFinding.Channels.Any(channel => channel.Contains(ResourcePathManifestCore.CodeLabels)) &&
                  expectedFinding.Channels.Any(channel => channel.Contains(ResourcePathManifestCore.CodeManifest)),
                "当前内容的 expected-drift finding 也要列全四维通道：" +
                string.Join("；", expectedFinding.Channels));
            Check(report.Registry.Entries == 290 && report.RegistryEntries.Count == 290 &&
                  report.RegistryEntries.Select(entry => entry.Guid).Distinct(StringComparer.Ordinal).Count() == 290,
                $"注册表 {report.Registry.Entries} 条，期望 290 条唯一 GUID 且全部输出");
            Check(report.Registry.Ledger.TryGetValue("missing-assets.md", out int assets) && assets == 85 &&
                  report.Registry.Ledger.TryGetValue("missing-scripts.md", out int scripts) && scripts == 123 &&
                  report.Registry.Ledger.TryGetValue("missing-scripts-supplemental.md", out int supplemental) && supplemental == 16,
                "ledger 应为 85 / 123 / 16");
            Check(report.Registry.ExcludedReference == 20 && report.Registry.KnownGapAsset == 43 &&
                  report.Registry.KnownGapScript == 7, "excluded-reference 20、known-gap 43+7 不对");
            Check(report.RegistryEntries.Count(entry => entry.LedgerFile == "missing-assets.md") == 85 &&
                  report.RegistryEntries.Count(entry => entry.LedgerFile == "missing-scripts.md") == 123 &&
                  report.RegistryEntries.Count(entry => entry.LedgerFile == "missing-scripts-supplemental.md") == 16,
                "注册表明细应逐条输出 85 / 123 / 16 个 ledger 行");
            Check(report.RegistryEntries.Count(entry => entry.Bucket == "built-in") == 3 &&
                  report.RegistryEntries.Count(entry => entry.Bucket == "unreferenced") == 2 &&
                  report.RegistryEntries.Count(entry => entry.Bucket == "excluded-reference") == 20,
                "注册表明细的 built-in 3 / unreferenced 2 / excluded-reference 20 不对");
            var knownGaps = report.RegistryEntries.Where(entry => entry.Bucket == "known-gap").ToList();
            Check(knownGaps.Count == 50 && knownGaps.All(entry =>
                    !string.IsNullOrEmpty(entry.Owner) && !string.IsNullOrEmpty(entry.Trigger)),
                "known-gap 50 条（7 脚本 + 43 资产）应全部带 owner/trigger");
            Check(report.Registry.UnresolvedCovered == 185, $"注册表覆盖未解析 {report.Registry.UnresolvedCovered}，期望 185");
            Check(report.Items.Count(item => item.Kind == MatrixItemKind.ContentFile &&
                                             item.Sources.Any(source => source.EndsWith(".unity", StringComparison.Ordinal))) > 0,
                "逐资产清单应带场景来源（场景引用例外可复查）");
            Check(report.Items.Count(item => item.Kind == MatrixItemKind.ContentFile &&
                                             item.Sources.Any(source => source.EndsWith(".prefab", StringComparison.Ordinal))) > 0,
                "逐资产清单应带预制体来源");

            CheckCoverageDenominators(report, "当前内容");
            Check(report.Problems.Count == 0, "当前内容不应有扫描问题：" + string.Join("；", report.Problems));

            DefaultMaterialRules.ScanResult material = scan.DefaultMaterials;
            Check(material != null && material.NonNullDefault == 0,
                $"当前内容非空默认 Lit 槽 {material?.NonNullDefault}，期望 0");
            Check(material != null && material.NullSlots == 449, $"当前内容 null 材质槽 {material?.NullSlots}，期望 449");
            DefaultMaterialRules.SceneScan level1 = material?.Scenes.SingleOrDefault(value => value.Path.EndsWith("/Level1.unity", StringComparison.Ordinal));
            DefaultMaterialRules.SceneScan level2 = material?.Scenes.SingleOrDefault(value => value.Path.EndsWith("/Level2.unity", StringComparison.Ordinal));
            Check(level1 != null && level1.NonNullDefault == 0 && level1.NullSlots == 127,
                $"Level1 默认/ null = {level1?.NonNullDefault}/{level1?.NullSlots}，期望 0/127");
            Check(level2 != null && level2.NonNullDefault == 0 && level2.NullSlots == 113,
                $"Level2 默认/ null = {level2?.NonNullDefault}/{level2?.NullSlots}，期望 0/113");
            Check(scan.SceneSet.Count == 9,
                $"显式场景集 {scan.SceneSet.Count}，期望 9（Build Settings、Addressables 场景组与内容根场景的合并集合）");
            var defaultFindings = report.Findings
                .Where(finding => finding.Kind == MatrixFindingKind.DefaultMaterial).ToList();
            Check(defaultFindings.Count == 2,
                $"当前内容 default-material findings {defaultFindings.Count}，期望 2（非空默认 pass + null 槽 report）");
            Check(defaultFindings.All(finding => !finding.Red),
                "当前内容不应有红默认材质 finding（非空默认 0）");
            MatrixFinding nullReport = defaultFindings.SingleOrDefault(finding =>
                !finding.Red && finding.Status == "report");
            Check(nullReport != null && nullReport.Items.Count == 449,
                $"当前内容 default-material report finding 的 null 槽 {nullReport?.Items.Count}，期望 449");
            Check(defaultFindings.Any(finding => !finding.Red && finding.Status == "pass" &&
                                                 finding.Items.Count == 0),
                "当前内容非空默认 pass finding 应为 0 条");

            var duplicateItems = report.Findings
                .Where(finding => finding.Kind == MatrixFindingKind.DuplicateCandidate)
                .SelectMany(finding => finding.Items).ToList();
            Check(duplicateItems.Count == 6, $"重复候选 {duplicateItems.Count}，期望 6（既有 Level 1 场景的组级潜在散落信号）");
            Check(duplicateItems.Any(item => item.Contains("Distant_Terrain_01_Mat") && item.Contains("Scene_Level01")) &&
                  duplicateItems.Any(item => item.Contains("Teleporter_Loop_Stereo_01.ogg")) &&
                  duplicateItems.All(item => !item.Contains("Scene_Level02Full")),
                "重复候选应为既有 Level 1 场景项（Distant_Terrain_01_Mat、Teleporter_Loop_Stereo_01.ogg 等），且不含 Scene_Level02Full");
            MatrixValidatorIssue ui = report.Validators.SingleOrDefault(validator => validator.Name == "ui-assets");
            MatrixValidatorIssue audio = report.Validators.SingleOrDefault(validator => validator.Name == "audio");
            Check(ui != null && ui.Status == "not-run" && ui.Detail.Contains("preflight.ui-assets"),
                "UI 校验器应标 not-run; see preflight.ui-assets");
            Check(audio != null && audio.Status == "not-run" && audio.Detail.Contains("preflight.audio"),
                "音频校验器应标 not-run; see preflight.audio");
            Check(report.Findings.Any(finding => finding.Kind == MatrixFindingKind.BudgetWarning &&
                                                 finding.Summary.Contains("pre-build N/A")),
                "预算应为 pre-build N/A");
            Check(report.Findings.Any(finding => finding.Kind == MatrixFindingKind.ImportError &&
                                                 finding.Status == "not-run" &&
                                                 finding.Summary.Contains("4 条 / 3 shader")),
                "import-error 应标 not-run 并带 known-shader-errors 4 条 / 3 shader");
            string currentJson = report.ToJson();
            Check(currentJson == report.ToJson(), "当前内容报告同一对象两次 JSON 输出应字节一致");
            Check(currentJson.Contains("\"labelCount\": 12"), "JSON meta.labelCount 应为 12（当前内容 12 个 label）");

            Debug.Log($"{Tag} 当前内容：判定={(report.Pass ? "PASS" : "FAIL")}；" +
                      $"状态 {string.Join("、", MatrixReport.StateOrder.Select(state => MatrixReport.StateName(state) + "=" + report.Count(state)))}；" +
                      $"Problems={report.Problems.Count}；Validators=" +
                      string.Join("、", report.Validators.Select(validator => validator.Name + ":" + validator.Status)));
            Check(report.Pass, "当前内容的报告状态不应让矩阵 FAIL；出现红项说明内容/注册表需要单独修复");
        }

        /// <summary>本仓库（框架-only）当前内容：无内容根/expected，组/标签与 Test 夹具按移除后口径核对，不应有红项。</summary>
        static void CurrentContentFrameworkOnly(MatrixReport report, ResourceMatrixScanner.ScanResult scan)
        {
            Check(report.Addressables.Groups == 15 && report.GroupSummaries.Count == 15,
                $"框架-only Addressables 组 {report.Addressables.Groups}，期望 15");
            Check(report.Groups.All(group => !group.Name.Contains("GameKit") &&
                                              !group.Name.StartsWith("Scene_Level", StringComparison.Ordinal)),
                "框架-only 不应保留 GameKit/Level 场景分组：" + string.Join(",", report.Groups.Select(group => group.Name)));
            Check(report.Labels.Count == 8 && report.Labels.Contains("Preload_Test") &&
                  report.Labels.All(label => !label.StartsWith("Preload_Level", StringComparison.Ordinal)),
                $"框架-only 标签 {report.Labels.Count}，期望 8 且保留 Preload_Test、无 Preload_Level*");
            Check(report.Groups.Any(group => group.Name == "Test") &&
                  report.Items.Any(item => item.Kind == MatrixItemKind.AddressableEntry &&
                                            item.Group == "Test" && item.Address == "Test/TestLoadingInterface") &&
                  report.Items.Any(item => item.Kind == MatrixItemKind.AddressableEntry &&
                                            item.Group == "Test" && item.Address == "Test/LoadingInterfaceFixture"),
                "Test 组应保留 Test/TestLoadingInterface 与 Test/LoadingInterfaceFixture");
            Check(report.ContentRoots.Count == 0, $"框架-only 内容根 {report.ContentRoots.Count}，期望 0");
            Check(!report.Expected.Present && report.Expected.Groups == 0 && report.Expected.Entries == 0 &&
                  !report.Expected.Matched, $"框架-only expected 应为 N/A（present={report.Expected.Present}）");
            MatrixFinding expectedFinding = report.Findings.Single(finding =>
                finding.Kind == MatrixFindingKind.ExpectedDrift);
            Check(expectedFinding.Status == "not-run" && !expectedFinding.Red &&
                  expectedFinding.Channels.Count == 4 &&
                  expectedFinding.Channels.Any(channel => channel.Contains(ResourcePathManifestCore.CodeExpected)) &&
                  expectedFinding.Channels.Any(channel => channel.Contains(ResourcePathManifestCore.CodeKeys)) &&
                  expectedFinding.Channels.Any(channel => channel.Contains(ResourcePathManifestCore.CodeLabels)) &&
                  expectedFinding.Channels.Any(channel => channel.Contains(ResourcePathManifestCore.CodeManifest)),
                "框架-only expected-drift 应 not-run、不红，并仍列全四维通道：" + string.Join("；", expectedFinding.Channels));
            Check(report.Registry.Entries == 0 && report.RegistryEntries.Count == 0,
                $"框架-only 无内容根时注册表应为 0（实际 {report.Registry.Entries}）");
            Check(report.Items.All(item =>
                    !(item.Key ?? "").Contains("GameKit") && !(item.Group ?? "").Contains("GameKit") &&
                    !(item.Address ?? "").Contains("GameKit") && !(item.Path ?? "").Contains("3DGameKit") &&
                    !(item.Path ?? "").Contains("GameKit/")),
                "框架-only 条目不应引用 GameKit 路径");
            Check(report.Items.Count(item => item.Kind == MatrixItemKind.AddressableEntry) > 0,
                "框架-only 仍应有 Addressables 条目");
            CheckCoverageDenominators(report, "框架-only 当前内容");
            Check(report.Problems.Count == 0, "框架-only 当前内容不应有扫描问题：" + string.Join("；", report.Problems));
            DefaultMaterialRules.ScanResult material = scan.DefaultMaterials;
            Check(material != null && material.NonNullDefault == 0,
                $"框架-only 非空默认 Lit 槽 {material?.NonNullDefault}，期望 0");
            Check(report.Findings.Where(finding => finding.Kind == MatrixFindingKind.DefaultMaterial)
                      .All(finding => !finding.Red), "框架-only 不应有红默认材质 finding");
            Debug.Log($"{Tag} 框架-only 当前内容：判定={(report.Pass ? "PASS" : "FAIL")}；" +
                      $"组 {report.Addressables.Groups}；条目 {report.Items.Count}；Problems={report.Problems.Count}");
            Check(report.Pass, "框架-only 当前内容的报告状态不应让矩阵 FAIL：" + string.Join("；", report.Problems));
        }

        static string Fingerprint()
        {
            var builder = new StringBuilder();
            foreach (string root in new[] { "Assets", "ProjectSettings", "Packages" })
            {
                string full = Path.GetFullPath(Path.Combine(Application.dataPath, "..", root));
                if (!Directory.Exists(full)) continue;
                foreach (string file in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories)
                             .OrderBy(path => path, StringComparer.Ordinal))
                {
                    var info = new FileInfo(file);
                    builder.Append(file.Substring(full.Length).Replace('\\', '/'))
                        .Append('|').Append(info.Length)
                        .Append('|').Append(info.LastWriteTimeUtc.Ticks)
                        .Append('\n');
                }
            }
            return builder.ToString();
        }

        static void CheckCoverageDenominators(MatrixReport report, string label)
        {
            string names = string.Join(",", report.Coverage.Select(check => check.Name));
            Check(report.Coverage.Count == 16, $"{label}覆盖分母应固定 16 项，实际 {report.Coverage.Count}");
            Check(names == ExpectedCoverageNames, $"{label}覆盖分母名称/顺序不对：{names}");
            Check(report.Coverage.All(check => check.Ok), $"{label}覆盖分母应全部一致：" +
                string.Join("；", report.Coverage.Where(check => !check.Ok)
                    .Select(check => $"{check.Name} {check.Declared}/{check.Observed}")));
        }

        /// <summary>注册表边界 fixture 的最小输入：一个可解析条目 + 可选的内容根；不含 expected/coverage。</summary>
        static MatrixInput MinimalInput(bool withPresentRoot, bool registryPresent)
        {
            var input = new MatrixInput
            {
                Groups = { new MatrixGroupInput { Name = "Main", EntryCount = 1 } },
                Entries =
                {
                    new MatrixEntryInput
                    {
                        Group = "Main",
                        Guid = "11111111111111111111111111111111",
                        Address = "Main/Ok",
                        AssetPath = FixtureRoot + "/Art/Registered.mat",
                        Resolves = true,
                    },
                },
                Registry = new MatrixRegistryInput { Present = registryPresent },
            };
            if (withPresentRoot)
            {
                input.ContentRoots.Add(new MatrixContentRootInput
                {
                    Root = FixtureRoot,
                    Present = true,
                    Files =
                    {
                        new MatrixContentFileInput
                        {
                            Root = FixtureRoot,
                            RelativePath = "Art/Registered.mat",
                            Path = FixtureRoot + "/Art/Registered.mat",
                            InImportList = true,
                            Reachable = true,
                        },
                    },
                });
            }
            return input;
        }

        /// <summary>合成 DefaultMaterialRules.ScanResult：1 个非空默认槽（红）或 2 个 null 槽（只报告）。</summary>
        static DefaultMaterialRules.ScanResult SyntheticDefaultScan(bool withNonNullDefault)
        {
            var scene = new DefaultMaterialRules.SceneScan
            {
                Path = "Assets/Fixture.unity",
                Renderers = 1,
                Slots = withNonNullDefault ? 1 : 2,
                NonNullDefault = withNonNullDefault ? 1 : 0,
                NullSlots = withNonNullDefault ? 0 : 2,
            };
            if (withNonNullDefault)
            {
                scene.DefaultItems.Add("Assets/Fixture.unity :: Renderer[0] [MeshRenderer] 槽 0 = Lit");
            }
            else
            {
                scene.NullItems.Add("Assets/Fixture.unity :: Renderer[0] [MeshRenderer] 槽 0 = null");
                scene.NullItems.Add("Assets/Fixture.unity :: Renderer[0] [MeshRenderer] 槽 1 = null");
            }
            var result = new DefaultMaterialRules.ScanResult();
            result.Scenes.Add(scene);
            return result;
        }

        static string DescribeStates(Dictionary<string, int> counts) =>
            counts == null || counts.Count == 0
                ? "无"
                : string.Join("、", counts.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => $"{pair.Key}={pair.Value}"));

        static MatrixInput SyntheticInput(bool withUnknown, bool withUngrouped, bool withDefaultRed)
        {
            var input = new MatrixInput
            {
                Groups =
                {
                    new MatrixGroupInput { Name = "Main", EntryCount = withUnknown ? 2 : 1 },
                    new MatrixGroupInput { Name = "Empty", EntryCount = 0 },
                    new MatrixGroupInput { Name = "Test", EntryCount = 1, IsTest = true },
                    new MatrixGroupInput { Name = "Built In Data", EntryCount = 2, IsBuiltIn = true },
                },
                Entries =
                {
                    new MatrixEntryInput
                    {
                        Group = "Main", Guid = "11111111111111111111111111111111", Address = "Main/Ok",
                        AssetPath = FixtureRoot + "/Art/Registered.mat", Resolves = true,
                    },
                    new MatrixEntryInput
                    {
                        Group = "Test", Guid = "33333333333333333333333333333333", Address = "Test/Only",
                        AssetPath = FixtureRoot + "/Art/Registered.mat", Resolves = true,
                    },
                    new MatrixEntryInput
                    {
                        Group = "Built In Data", Guid = "EditorSceneList", Address = "EditorSceneList",
                        Resolves = true, IsPseudo = true,
                    },
                    new MatrixEntryInput
                    {
                        Group = "Built In Data", Guid = "Resources", Address = "Resources",
                        Resolves = true, IsPseudo = true,
                    },
                },
                ContentRoots =
                {
                    new MatrixContentRootInput
                    {
                        Root = FixtureRoot,
                        Present = true,
                        Files =
                        {
                            new MatrixContentFileInput
                            {
                                Root = FixtureRoot, RelativePath = "Art/Registered.mat",
                                Path = FixtureRoot + "/Art/Registered.mat", InImportList = true, Reachable = true,
                            },
                            new MatrixContentFileInput
                            {
                                Root = FixtureRoot, RelativePath = "Art/Unreferenced.mat",
                                Path = FixtureRoot + "/Art/Unreferenced.mat", InImportList = true, Reachable = false,
                            },
                            new MatrixContentFileInput
                            {
                                Root = FixtureRoot, RelativePath = "Art/Generated.hlsl",
                                Path = FixtureRoot + "/Art/Generated.hlsl", InImportList = false, GeneratedKind = "generated",
                            },
                        },
                    },
                },
                Registry = new MatrixRegistryInput
                {
                    Present = true,
                    Entries =
                    {
                        new MatrixRegistryEntry
                        {
                            Guid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Kind = "asset", Bucket = "missing-asset",
                            Owner = "S4", Trigger = "下一次 3D 导入", Reason = "fixture known",
                            LedgerFile = "missing-assets.md", LedgerRow = 1, AssetContext = true,
                        },
                        new MatrixRegistryEntry
                        {
                            Guid = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", Kind = "asset", Bucket = "excluded-reference",
                            Owner = "not-applicable", Trigger = "not-applicable", Reason = "fixture excluded",
                            LedgerFile = "missing-assets.md", LedgerRow = 2, AssetContext = true,
                        },
                    },
                },
                Expected = new MatrixExpectedInput
                {
                    Present = true,
                    GroupCount = 1,
                    TotalEntries = withUnknown ? 2 : 1,
                    Groups = { new MatrixExpectedGroup { Name = "Main", Entries = withUnknown ? 2 : 1 } },
                    LiveEntries = { ["Main"] = withUnknown ? 2 : 1 },
                },
                Findings =
                {
                    new MatrixFindingInput
                    {
                        Kind = MatrixFindingKind.ImportError, Red = false, Status = "not-run",
                        Summary = "preflight 不产生（full 检查单独运行）", Items = new List<string>(),
                    },
                    new MatrixFindingInput
                    {
                        Kind = MatrixFindingKind.BudgetWarning, Red = false, Status = "not-run",
                        Summary = "pre-build N/A（没有 BuildLayout）", Items = new List<string>(),
                    },
                    new MatrixFindingInput
                    {
                        Kind = MatrixFindingKind.DuplicateCandidate, Red = false, Status = "report",
                        Summary = "PotentialScatter 1（只报告）", Items = new List<string> { "潜在散落 Assets/Fixture.mat" },
                    },
                },
                Validators =
                {
                    new MatrixValidatorIssue { Name = "fixture-validator", Status = "pass", Detail = "ok" },
                    new MatrixValidatorIssue { Name = "ui-assets", Status = "not-run", Detail = "not-run; see preflight.ui-assets" },
                    new MatrixValidatorIssue { Name = "audio", Status = "not-run", Detail = "not-run; see preflight.audio" },
                },
                Coverage = new MatrixCoverageInput
                {
                    Groups = 4,
                    RawEntries = withUnknown ? 5 : 4,
                    AssetEntries = withUnknown ? 3 : 2,
                    PseudoEntries = 2,
                    EmptyGroups = 1,
                    TestEntries = 1,
                    ContentFiles = 3,
                    ContentInclude = 2,
                    ContentGenerated = 1,
                    UnresolvedGuids = withUnknown ? 3 : 2,
                    ExpectedGroups = 1,
                    ExpectedEntries = withUnknown ? 2 : 1,
                },
                Meta = new MatrixScanMeta { TextFiles = 1, ReferencedGuids = 3, DependencyRoots = 1, SceneCount = 1 },
                Labels = new List<string> { "Fixture" },
            };
            // 默认材质 finding 由扫描器同款映射从合成 ScanResult 生成，不再手工塞 Red 标志。
            input.Findings.AddRange(ResourceMatrixScanner.BuildDefaultMaterialFindings(SyntheticDefaultScan(withDefaultRed)));
            if (withUnknown)
            {
                input.Entries.Add(new MatrixEntryInput
                {
                    Group = "Main", Guid = "22222222222222222222222222222222", Address = "Main/Orphan",
                    AssetPath = "", Resolves = false,
                });
                input.Unresolved.Add(new MatrixUnresolvedInput
                {
                    Guid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", ScriptContext = true,
                    ReferencedBy = new List<string> { "Art/Registered.mat" },
                });
                input.Unresolved.Add(new MatrixUnresolvedInput
                {
                    Guid = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", AssetContext = true,
                    ReferencedBy = new List<string> { "Art/Registered.mat" },
                });
                input.Unresolved.Add(new MatrixUnresolvedInput
                {
                    Guid = "cccccccccccccccccccccccccccccccc", AssetContext = true,
                    ReferencedBy = new List<string> { "Art/Unreferenced.mat" },
                });
            }
            else
            {
                input.Unresolved.Add(new MatrixUnresolvedInput
                {
                    Guid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", ScriptContext = true,
                    ReferencedBy = new List<string> { "Art/Registered.mat" },
                });
                input.Unresolved.Add(new MatrixUnresolvedInput
                {
                    Guid = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", AssetContext = true,
                    ReferencedBy = new List<string> { "Art/Registered.mat" },
                });
            }

            if (withUngrouped)
            {
                input.ContentRoots[0].Files.Add(new MatrixContentFileInput
                {
                    Root = FixtureRoot, RelativePath = "Art/Extra.mat",
                    Path = FixtureRoot + "/Art/Extra.mat", InImportList = false,
                });
                input.Coverage.ContentFiles = 4;
            }
            return input;
        }
    }
}
