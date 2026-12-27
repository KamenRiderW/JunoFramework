using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Build.Layout;
using UnityEditor.AddressableAssets.Settings;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 正反例：bundle 级 BuildLayout 数据源。默认 Run() 只跑合成夹具，覆盖两 bundle 共享隐式资产、diamond 多主机、
    /// bundle 环、嵌套显式 host/显式引用补边、隐式 host 回退、重复信息；再覆盖空/坏/旧/别平台/构建失败失效分支、
    /// BuildStart ±2 秒边界和 JSON 往返。例外（docs/modules/testing-and-dev-tools.md 的「编辑器检查与正反例」）：production-only 真实 BuildLayout
    /// 只由 RunCurrentLayout()/RunWithEvidence() 跑，核对 groups/bundles/explicit/other/builtin、重复信息和组级候选；
    /// 它依赖 TestOutput 冻结文件，作为 G5/G6 证据入口，不注册常驻 test.* 工具，也不放进默认 Run()。
    /// 该布局不含 Test；旧的 TestOutput/4b/s0/phase-a/buildlayout.json 是 Test-inclusive 历史夹具，不再当 production 期望值。
    /// red-on-empty：用空报告跑正例断言必须红，证明空结果过不了 expected 用例。
    /// </summary>
    public static class BundleDependencyCheckTest
    {
        const string Tag = "[BundleDependencyCheckTest]";
        const string RealLayoutPath = "TestOutput/round2-probe-interactive/probe-buildlayout.json";
        const string TempFolder = "Library/JunoFramework/4b/tests";
        const string FixtureShared = "Assets/Fixture/Shared.mat";
        static int _pass, _fail;
        static AddressableAssetSettings _settings;

        public static void Run()
        {
            _pass = _fail = 0;
            _settings = AddressableAssetSettingsDefaultObject.Settings;

            BundlePositiveCases();
            SameBundleNegativeCase();
            DiamondHostCase();
            BundleCycleCase();
            NestedExplicitHostCase();
            ImplicitHostFallbackCase();
            BundleOnlyHostCase();
            DuplicationCase();
            LayoutValidityCases();
            BuildStartBoundaryCases();
            JsonRoundTripCase();

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        /// <summary>只跑真实 4a BuildLayout 一节；G5/G6 证据入口之一。</summary>
        public static void RunCurrentLayout()
        {
            _pass = _fail = 0;
            _settings = AddressableAssetSettingsDefaultObject.Settings;
            RealLayoutCase();
            string summary = $"{Tag} CURRENT {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        /// <summary>失败注入：用空报告跑正例断言，期望 FAIL；证明这些 expected 用例不是空报告也能过。</summary>
        public static void RunRedOnEmpty()
        {
            _pass = _fail = 0;
            Debug.Log($"{Tag} RED-ON-EMPTY 开始：用空 bundle 报告跑正例断言，期望 FAIL。");
            AssertScatterPositive(EmptyDetails());
            AssertCyclePositive(EmptyDetails());
            AssertDuplicationPositive(EmptyDetails());
            string summary = $"{Tag} RED-ON-EMPTY {(_fail > 0 ? "CONFIRMED" : "NOT CONFIRMED")}: {_pass} PASS, {_fail} FAIL";
            if (_fail > 0) Debug.LogError(summary);
            else Debug.LogError($"{Tag} RED-ON-EMPTY NOT CONFIRMED: 空报告竟然通过了正例断言，这些用例无效。");
        }

        /// <summary>
        /// 跑完整正反例 + 真实 4a BuildLayout + red-on-empty + 导出合成 JSON，并把带 Tag 的控制台行写到 raw 日志。
        /// 这是 G5 证据入口；单独 Run()/RunCurrentLayout()/RunRedOnEmpty() 仍可在 MCP 里直接调用。
        /// </summary>
        public static string RunWithEvidence(string directory = null)
        {
            directory = string.IsNullOrEmpty(directory) ? "TestOutput" : directory;
            Directory.CreateDirectory(directory);
            var lines = new List<string>();
            Application.LogCallback handler = (condition, stackTrace, type) =>
            {
                if (condition != null && condition.Contains(Tag))
                    lines.Add($"[{type}] {condition}");
            };
            Application.logMessageReceived += handler;
            try
            {
                Run();
                RealLayoutCase();
                string aggregate =
                    $"{Tag} SYNTHETIC+REAL {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
                if (_fail == 0) Debug.Log(aggregate);
                else Debug.LogError(aggregate);
                RunRedOnEmpty();
                ExportSyntheticLayouts(Path.Combine(directory, "synthetic"));
            }
            finally
            {
                Application.logMessageReceived -= handler;
            }
            string logPath = Path.Combine(directory, "checktest.log");
            File.WriteAllText(logPath, string.Join("\n", lines) + "\n", new UTF8Encoding(true));
            Debug.Log($"{Tag} 证据日志写到 {logPath}（{lines.Count} 行）");
            return logPath;
        }

        /// <summary>把合成夹具写成 raw JSON（BuildLayout.WriteToFile），放证据目录；坏 JSON 直接写文本，缺失用例不写文件。</summary>
        public static string ExportSyntheticLayouts(string directory = null)
        {
            directory = string.IsNullOrEmpty(directory) ? "TestOutput/synthetic" : directory;
            Directory.CreateDirectory(directory);
            var written = new List<string>();

            void Write(string name, BuildLayout layout)
            {
                string path = Path.Combine(directory, name + ".json");
                layout.WriteToFile(path, true);
                written.Add(path);
            }

            Write("positive", PositiveLayout());
            Write("same-bundle-negative", SameBundleLayout());
            Write("diamond", DiamondLayout());
            Write("bundle-cycle", CycleLayout());
            Write("nested-explicit-host", NestedExplicitHostLayout());
            Write("implicit-host-fallback", ImplicitFallbackLayout());
            Write("bundle-only-host", BundleOnlyHostLayout());
            Write("duplicated", DuplicationLayout());
            Write("empty", EmptyLayout());
            Write("build-error", BuildErrorLayout());
            Write("old", OldLayout());
            Write("other-platform", OtherPlatformLayout());
            Write("unknown-build-start", UnknownBuildStartLayout());

            string bad = Path.Combine(directory, "bad.json");
            File.WriteAllText(bad, "{\"BuildTarget\": 19, \"Groups\": [");
            written.Add(bad);
            string missing = Path.Combine(directory, "missing-does-not-exist.json");
            written.Add(missing);

            string listing = string.Join("\n", written);
            Debug.Log($"{Tag} 合成 layout 已写出：\n{listing}");
            return listing;
        }

        /// <summary>
        /// 失败注入：这次不只追加模拟文本，而是让 RestoreFile 对一个真实快照（AddressablesConfig.dat）在改动目标文件前失败，
        /// 验证 Execute 确实返回 Ok=false、RestoreProblem 非空、restore-pending.json 保留；随后模拟域重载回调，
        /// 先注入一次恢复失败确认标记不被删，再正常恢复并删除标记、文件哈希回到构建前。
        /// 单独在 MCP 里调用（会跑一次专用分析构建），不并入 Run() 的常规用例。
        /// </summary>
        public static string RunRestoreFailureInjection(string directory = null)
        {
            directory = string.IsNullOrEmpty(directory)
                ? "TestOutput/round2-probe-restore-failure"
                : directory;
            Directory.CreateDirectory(directory);
            _pass = _fail = 0;
            const string restoreFileFailure = "Library/AddressablesConfig.dat";
            const string loadFailure = "模拟域重载恢复失败（测试注入）";
            var lines = new List<string>();
            BuildLayoutProbe.ProbeResult result = null;
            try
            {
                BuildLayoutProbe.RestoreFileFailureForTest = restoreFileFailure;
                result = BuildLayoutProbe.Execute(directory);
            }
            finally
            {
                BuildLayoutProbe.RestoreFileFailureForTest = null;
            }
            bool markerAfterExecute = File.Exists(BuildPaths.Resolve(BuildLayoutProbe.MarkerPath));
            string loadFailureResult;
            try
            {
                BuildLayoutProbe.RestoreFailureForTest = loadFailure;
                loadFailureResult = BuildLayoutProbe.RecoverOnLoadForTest();
            }
            finally
            {
                BuildLayoutProbe.RestoreFailureForTest = null;
            }
            bool markerAfterFailedLoad = File.Exists(BuildPaths.Resolve(BuildLayoutProbe.MarkerPath));
            string loadRecovery = BuildLayoutProbe.RecoverOnLoadForTest();
            bool markerAfterRecovery = File.Exists(BuildPaths.Resolve(BuildLayoutProbe.MarkerPath));
            string configHashAfterRecovery = BuildLayoutProbe.HashFileForTest(restoreFileFailure);

            Check(result != null, "恢复失败注入：Execute 必须返回结果");
            if (result != null)
            {
                Check(!result.Ok, "恢复失败注入：Ok 必须为 false");
                Check(!string.IsNullOrEmpty(result.RestoreProblem) &&
                      result.RestoreProblem.Contains(restoreFileFailure) &&
                      result.RestoreProblem.Contains("测试注入"),
                    "恢复失败注入：RestoreProblem 必须包含真实文件恢复失败原因");
                Check(result.SettingsHashBefore == result.SettingsHashAfter, "恢复失败注入：settings 哈希仍应恢复");
                Check(result.ContentStateHashBefore == result.ContentStateHashAfter, "恢复失败注入：working ContentState 哈希仍应恢复");
                Check(result.IntermediateContentStateHashBefore == result.IntermediateContentStateHashAfter,
                    "恢复失败注入：Addressables 中间 ContentState 仍应恢复");
                Check(result.TepHashBefore == result.TepHashAfter, "恢复失败注入：AddressablesBuildTEP.json 仍应恢复");
                Check(result.LegacyLayoutHashBefore == result.LegacyLayoutHashAfter, "恢复失败注入：legacy layout 仍应恢复");
                Check(result.SbpSettingsHashBefore == result.SbpSettingsHashAfter,
                    "恢复失败注入：ScriptableBuildPipeline.json 仍应恢复");
                Check(result.ProfileBefore == result.ProfileAfter, "恢复失败注入：profile 指纹仍应恢复");
                Check(result.BuildReportFilePathsBefore.SequenceEqual(result.BuildReportFilePathsAfter),
                    "恢复失败注入：BuildReportFilePaths 仍应恢复");
                Check(result.ServerDataExistedBefore == result.ServerDataExistsAfter,
                    "恢复失败注入：远程内容目录存在性应保持构建前状态");
                Check(result.ArchiveFolderExistedBefore == result.ArchiveFolderExistsAfter,
                    "恢复失败注入：ContentState/ 版本存档存在性应保持构建前状态");
                lines.Add($"Execute: Ok={result.Ok}; Problem={result.Problem}; RestoreProblem={result.RestoreProblem}");
                lines.Add($"AddressablesConfig before={result.AddressablesConfigHashBefore} afterExecute={result.AddressablesConfigHashAfter}");
                lines.Add("Events:");
                if (result.Events != null) lines.AddRange(result.Events);
            }
            Check(markerAfterExecute, "恢复失败注入：Execute 后必须保留 restore-pending.json");
            Check(!string.IsNullOrEmpty(loadFailureResult) && loadFailureResult.Contains(loadFailure),
                "恢复失败注入：模拟域重载回调必须返回注入的失败原因");
            Check(markerAfterFailedLoad, "恢复失败注入：域重载恢复失败后必须继续保留 marker");
            Check(loadRecovery == null, "恢复失败注入：后续域重载恢复必须成功（实际返回 " + (loadRecovery ?? "<null>") + "）");
            Check(!markerAfterRecovery, "恢复失败注入：域重载恢复成功后必须删除 marker");
            if (result != null)
                Check(configHashAfterRecovery == result.AddressablesConfigHashBefore,
                    "恢复失败注入：最终 AddressablesConfig.dat 哈希必须回到构建前");
            lines.Insert(0, $"marker afterExecute={markerAfterExecute} afterFailedLoad={markerAfterFailedLoad} " +
                            $"afterRecovery={markerAfterRecovery}");
            lines.Insert(1, $"loadFailure='{loadFailureResult}' loadRecovery='{loadRecovery ?? "<null>"}' " +
                            $"configAfterRecovery={configHashAfterRecovery}");

            string summary = $"{Tag} RESTORE-FAILURE {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
            lines.Insert(0, summary);
            File.WriteAllText(Path.Combine(directory, "restore-failure-injection.log"),
                string.Join("\n", lines) + "\n", new UTF8Encoding(true));
            return summary;
        }

        // ---- 夹具矩阵 ----

        static void BundlePositiveCases()
        {
            BundleDependencyScanDetails positive = Scan(PositiveLayout(), "positive");
            AssertScatterPositive(positive);
            Check(positive.LayoutStatus == BundleLayoutStatus.Valid && !positive.FellBackToGroupLevel,
                "bundle positive：layout 有效且没有回退");
            Check(positive.GroupCount == 2 && positive.GroupBundleCount == 2 && positive.BundleCount == 2,
                "bundle positive：2 个组、2 个 bundle");
            Check(positive.ExplicitAssetCount == 2 && positive.ImplicitAssetCount == 2,
                "bundle positive：显式/隐式资产各 2 个");
            Check(positive.HostFromReferencingAssetsCount == 2,
                "bundle positive：两个隐式资产都有 ReferencingAssets 主机");
            Check(positive.Result.AllHosts.TryGetValue(FixtureShared, out DependencyHost[] hosts) && hosts.Length == 2,
                "bundle positive：AllHosts 记录两个主机");
        }

        static void SameBundleNegativeCase()
        {
            BundleDependencyScanDetails same = Scan(SameBundleLayout(), "same-bundle");
            Check(same.PotentialScatterCount == 0, "同 bundle 负例：两个条目共享隐式资产不报散落");
            Check(same.Result.AllHosts.TryGetValue(FixtureShared, out DependencyHost[] hosts) && hosts.Length == 2,
                "同 bundle 负例：AllHosts 仍记录两个主机");
        }

        static void DiamondHostCase()
        {
            BundleDependencyScanDetails diamond = Scan(DiamondLayout(), "diamond");
            Check(diamond.PotentialScatterCount == 1, "diamond：两 bundle 的 4 个主机到达同一隐式资产，只报一条散落");
            DependencyFinding finding = diamond.Result.Findings.FirstOrDefault(item =>
                item.Kind == DependencyFindingKind.PotentialScatter && item.AssetPath == FixtureShared);
            Check(finding != null && finding.Hosts.Length == 4, "diamond：finding 记录全部 4 个主机");
            Check(finding != null && finding.Hosts.Select(host => host.Bundle).Distinct().Count() == 2,
                "diamond：4 个主机分属 2 个 bundle");
        }

        static void BundleCycleCase()
        {
            BundleDependencyScanDetails cycle = Scan(CycleLayout(), "cycle");
            AssertCyclePositive(cycle);
            Check(cycle.Result.BundleEdges.Length == 2, "bundle 环：A→B、B→A 两条边都记录");
            Check(cycle.Result.CycleBundles.Length == 2, "bundle 环：CycleBundles 记录两个 bundle");
            DependencyFinding finding = cycle.Result.Findings.FirstOrDefault(item => item.Kind == DependencyFindingKind.BundleCycle);
            Check(finding != null && finding.AssetPath.Contains("→") && finding.AssetPath.Contains("bundle_a") &&
                  finding.AssetPath.Contains("bundle_b"), "bundle 环：finding 写出环链");
        }

        static void NestedExplicitHostCase()
        {
            BundleDependencyScanDetails nested = Scan(NestedExplicitHostLayout(), "nested-explicit-host");
            Check(nested.LayoutStatus == BundleLayoutStatus.Valid, "嵌套显式 host：layout 有效");
            Check(nested.HostFromExplicitReferrerChainCount == 1,
                "嵌套显式 host：直接引用者没有 AddressableName 时沿显式引用图爬到有地址的主机");
            Check(nested.Result.AllHosts.TryGetValue("Assets/Fixture/NestedImplicit.mat", out DependencyHost[] hosts) &&
                  hosts.Length == 1 && hosts[0].Group == "Scene_A" && hosts[0].EntryAddress == "RootA" &&
                  hosts[0].Bundle == "bundle_a",
                "嵌套显式 host：主机是外层的 RootA，不是中间依赖资产");
            Check(nested.ExplicitExternalReferenceCount == 1 && nested.ExplicitInternalReferenceCount == 1,
                "嵌套显式 host：Internal/ExternallyReferencedAssets 都被遍历");
            Check(nested.BundleEdgeCount == 1 && nested.Result.BundleEdges.Contains(("bundle_a", "bundle_b")),
                "嵌套显式 host：即使 BundleDependencies 为空，ExternallyReferencedAssets 也补出 A→B 边");
        }

        static void ImplicitHostFallbackCase()
        {
            BundleDependencyScanDetails fallback = Scan(ImplicitFallbackLayout(), "implicit-fallback");
            Check(fallback.LayoutStatus == BundleLayoutStatus.Valid, "隐式 host 回退：layout 有效");
            Check(fallback.HostFromBundleExplicitFallbackCount == 1,
                "隐式 host 回退：没有 ReferencingAssets 时用 bundle 的显式资产地址");
            Check(fallback.Result.AllHosts.TryGetValue("Assets/Fixture/ImplicitOnly.mat", out DependencyHost[] hosts) &&
                  hosts.Length == 2, "隐式 host 回退：AllHosts 记录 bundle 内两个显式资产");
        }

        static void BundleOnlyHostCase()
        {
            BundleDependencyScanDetails bundleOnly = Scan(BundleOnlyHostLayout(), "bundle-only");
            Check(bundleOnly.HostFromBundleOnlyCount == 1, "bundle-only host：记录 bundle 本身");
            Check(bundleOnly.Result.AllHosts.TryGetValue("Assets/Fixture/BundleOnly.mat", out DependencyHost[] hosts) &&
                  hosts.Length == 1 && hosts[0].Bundle == "bundle_a" && hosts[0].EntryAddress == "bundle_a",
                "bundle-only host：Group/EntryAddress/Bundle 都指向 bundle");
        }

        static void DuplicationCase()
        {
            BundleDependencyScanDetails duplicated = Scan(DuplicationLayout(), "duplicated");
            AssertDuplicationPositive(duplicated);
            Check(duplicated.DuplicatedAssetCount == 1 && duplicated.DuplicatedObjectCount == 1,
                "duplicated：一个重复资源、一个重复对象");
            DependencyFinding finding = duplicated.Result.Findings.FirstOrDefault(item =>
                item.Kind == DependencyFindingKind.BundleDuplicationInfo);
            Check(finding != null && finding.AssetPath == "Assets/Fixture/Duplicated.mat",
                "duplicated：BundleDuplicationInfo 指向解析后的资源路径");
            Check(finding != null && finding.SuggestedGroup == "check.duplicates" && finding.Hosts.Length == 2,
                "duplicated：建议 check.duplicates，涉及两个 bundle");
            Check(duplicated.Result.Findings.All(item => item.Kind != DependencyFindingKind.PotentialScatter),
                "duplicated：不把布局重复信息当成潜在散落");
        }

        static void LayoutValidityCases()
        {
            BundleDependencyScanDetails empty = Scan(EmptyLayout(), "empty");
            Check(empty.LayoutStatus == BundleLayoutStatus.Empty && empty.FellBackToGroupLevel,
                "空 layout：判定 Empty 并回退组级");
            Check(empty.Result != null && empty.Result.Source == DataSourceKind.GroupApproximation &&
                  !string.IsNullOrEmpty(empty.Result.FallbackReason), "空 layout：报告标注组级近似和回退原因");

            BundleDependencyScanDetails buildError = Scan(BuildErrorLayout(), "build-error");
            Check(buildError.LayoutStatus == BundleLayoutStatus.BuildError && buildError.FellBackToGroupLevel,
                "构建失败 layout：判定 BuildError 并回退");

            BundleDependencyScanDetails otherPlatform = Scan(OtherPlatformLayout(), "other-platform");
            Check(otherPlatform.LayoutStatus == BundleLayoutStatus.PlatformMismatch && otherPlatform.FellBackToGroupLevel,
                "别平台 layout：判定 PlatformMismatch 并回退");

            BundleDependencyScanDetails old = Scan(OldLayout(), "old", DateTime.Now);
            Check(old.LayoutStatus == BundleLayoutStatus.Stale && old.FellBackToGroupLevel,
                "旧 layout：BuildStart 早于构建开始时判定 Stale 并回退");
            Check(old.StalenessChecked, "旧 layout：记录这次确实检查了时效");

            BundleDependencyScanDetails unknown = Scan(UnknownBuildStartLayout(), "unknown-build-start");
            Check(unknown.LayoutStatus == BundleLayoutStatus.UnknownBuildStart && unknown.FellBackToGroupLevel,
                "缺 BuildStart：判定 UnknownBuildStart 并回退，不冒充真实结果");

            string badPath = Path.Combine(TempFolder, "bad-layout.json");
            Directory.CreateDirectory(TempFolder);
            File.WriteAllText(badPath, "{\"BuildTarget\": 19, \"Groups\": [");
            BundleDependencyScanDetails bad = new BundleDependencyDataSource().ScanDetails(_settings, null, badPath);
            Check(bad.LayoutStatus == BundleLayoutStatus.Unreadable && bad.FellBackToGroupLevel,
                "坏 layout 文件：ReadFull 失败，判定 Unreadable 并回退");

            string missingPath = Path.Combine(TempFolder, "missing-layout-" + Guid.NewGuid().ToString("N") + ".json");
            BundleDependencyScanDetails missing = new BundleDependencyDataSource().ScanDetails(_settings, null, missingPath);
            Check(missing.LayoutStatus == BundleLayoutStatus.Missing && missing.FellBackToGroupLevel,
                "缺失 layout 文件：判定 Missing 并回退");

            LogFallback("empty", empty);
            LogFallback("build-error", buildError);
            LogFallback("other-platform", otherPlatform);
            LogFallback("old", old);
            LogFallback("unknown-build-start", unknown);
            LogFallback("bad-file", bad);
            LogFallback("missing-file", missing);
        }

        static void LogFallback(string name, BundleDependencyScanDetails details)
        {
            Debug.Log($"{Tag} FALLBACK {name} status={details.LayoutStatus} fellBack={details.FellBackToGroupLevel} " +
                      $"stalenessChecked={details.StalenessChecked} layoutStart={details.LayoutBuildStart:O} " +
                      $"layoutTarget={details.LayoutBuildTarget} reason={details.FallbackReason}");
        }

        /// <summary>
        /// BuildStart 的 2 秒容差边界：布局时间正好早 2 秒仍算本次构建，早 3 秒判旧；晚于构建开始也接受。
        /// 用整秒时间戳（BuildLayout.BuildStart 只序列化到秒）。
        /// </summary>
        static void BuildStartBoundaryCases()
        {
            var buildStartedAt = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Local);
            BundleDependencyScanDetails exact = Scan(AtBuildStart(buildStartedAt.AddSeconds(-2)),
                "build-start-minus-2", buildStartedAt);
            Check(exact.LayoutStatus == BundleLayoutStatus.Valid && !exact.FellBackToGroupLevel,
                "BuildStart 边界：正好早 2 秒仍算本次构建");

            BundleDependencyScanDetails stale = Scan(AtBuildStart(buildStartedAt.AddSeconds(-3)),
                "build-start-minus-3", buildStartedAt);
            Check(stale.LayoutStatus == BundleLayoutStatus.Stale && stale.FellBackToGroupLevel,
                "BuildStart 边界：早 3 秒判 Stale 并回退");

            BundleDependencyScanDetails future = Scan(AtBuildStart(buildStartedAt.AddSeconds(1)),
                "build-start-plus-1", buildStartedAt);
            Check(future.LayoutStatus == BundleLayoutStatus.Valid && !future.FellBackToGroupLevel,
                "BuildStart 边界：晚于构建开始 1 秒仍接受");
        }

        static BuildLayout AtBuildStart(DateTime buildStart)
        {
            BuildLayout layout = PositiveLayout();
            layout.BuildStart = buildStart;
            return layout;
        }

        static void JsonRoundTripCase()
        {
            Directory.CreateDirectory(TempFolder);
            string path = Path.Combine(TempFolder, "roundtrip-" + Guid.NewGuid().ToString("N") + ".json");
            PositiveLayout().WriteToFile(path, true);
            BuildLayout opened = BuildLayout.Open(path, true, true);
            bool read = opened != null && opened.ReadFull();
            Check(read && opened.Groups.Count == 2, "JSON 往返：WriteToFile 后 Open/ReadFull 成功且组数一致");
            if (!read || opened == null)
                return;
            BundleDependencyScanDetails scanned = new BundleDependencyDataSource().ScanLayout(_settings, opened,
                path, null, null, false, applyPlanFilter: false);
            AssertScatterPositive(scanned);
            opened.Close();
        }

        static void RealLayoutCase()
        {
            Check(File.Exists(RealLayoutPath), $"真实 4a BuildLayout 存在：{RealLayoutPath}");
            if (!File.Exists(RealLayoutPath)) return;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            BundleDependencyScanDetails real = new BundleDependencyDataSource().ScanDetails(_settings, null, RealLayoutPath);
            watch.Stop();
            Debug.Log($"{Tag} REAL {BundleDependencyReportText.Summary(real)}");
            foreach (DependencyFinding finding in real.Result.Findings)
                Debug.Log($"{Tag} REAL FINDING {DependencyReportText.Describe(finding)}");
            foreach (DependencyExclusion exclusion in real.Exclusions)
                Debug.Log($"{Tag} REAL EXCLUDED {DependencyReportText.Describe(exclusion)}");

            Check(real.LayoutStatus == BundleLayoutStatus.Valid && !real.FellBackToGroupLevel,
                "真实 layout：BuildLayout.Open + ReadFull + 有效性检查通过");
            Check(real.Result.Source == DataSourceKind.BuildLayout && real.Result.BuildTarget == "StandaloneWindows64",
                "真实 layout：数据源是构建产物，平台 Windows");
            // production-only：Test 组仍作为空元数据组出现在 BuildLayout，但不贡献任何 bundle/资产。
            Check(real.GroupCount == 18 && real.GroupBundleCount == 16 && real.BuiltInBundleCount == 1 &&
                  real.BundleCount == 17, "真实 layout：18 个组名 / 16 个组内 bundle / 1 builtin / 合计 17");
            Check(real.ExplicitAssetCount == 742 && real.ImplicitAssetCount == 467,
                "真实 layout：742 个显式资产、467 个隐式资产（Test 的 17/45 已排除）");
            Check(real.BuiltInExplicitAssetCount == 0 && real.BuiltInImplicitAssetCount == 1,
                "真实 layout：builtin bundle 0 显式、1 隐式");
            Check(real.DuplicatedAssetCount == 1 && real.DuplicatedObjectCount == 4,
                "真实 layout：DuplicatedAssets 1 个资源 / 4 个对象（Test 的重复已消失）");
            Check(real.BundleEdgeCount == 26 && real.BundleCycleCount == 0,
                "真实 layout：恰好 26 条 bundle 边，没有 bundle 环");
            Check(real.ExplicitExternalReferenceCount == 873 && real.ExplicitInternalReferenceCount == 660,
                "真实 layout：ExternallyReferencedAssets 873 条、InternalReferencedExplicitAssets 660 条被遍历");
            Check(real.HostFromExplicitReferrerChainCount == 0,
                "真实 layout：所有 ReferencingAssets 直接带地址，不需要沿显式引用链上爬");
            Debug.Log($"{Tag} REAL REFS external={real.ExplicitExternalReferenceCount} " +
                      $"internal={real.ExplicitInternalReferenceCount} chainHost={real.HostFromExplicitReferrerChainCount} " +
                      $"edges={real.BundleEdgeCount}");
            Check(real.Result.GroupModes.TryGetValue("Test", out GroupBundleMode testMode) &&
                  testMode == GroupBundleMode.PackSeparately,
                "真实 layout：Test 空组仍在 GroupModes（PackSeparately），但下面断言其 bundle/资产为 0");
            InspectGroupContent(RealLayoutPath, "Test", out int testBundles, out int testExplicit, out int testImplicit);
            Check(testBundles == 0 && testExplicit == 0 && testImplicit == 0,
                $"真实 layout：Test 组 bundle/显式/隐式必须为 0/0/0（实际 {testBundles}/{testExplicit}/{testImplicit}）");

            // 3 个组级候选：bundle 级不应报散落，但仍要在 AllHosts 里留证据。
            AssertCandidateNotScatter(real, "Assets/ThirdParty/3DGameKit/Art/Textures/Effects/ground_noise.png",
                expectedHosts: 1);
            AssertCandidateNotScatter(real, "Assets/ThirdParty/3DGameKit/Art/Textures/Environment/Ground/WaterMoss_Albedo.tif",
                expectedHosts: 1);
            AssertCandidateNotScatter(real,
                "Packages/com.unity.render-pipelines.universal/Runtime/Materials/Lit.mat", expectedHosts: 142);
            DependencyFinding builtinDuplication = real.Result.Findings.FirstOrDefault(item =>
                item.Kind == DependencyFindingKind.BundleDuplicationInfo &&
                item.AssetPath == "Resources/unity_builtin_extra");
            Check(builtinDuplication != null && builtinDuplication.Hosts.Length == 5 &&
                  builtinDuplication.SuggestedGroup == "check.duplicates",
                "真实 layout：Resources/unity_builtin_extra 的重复信息覆盖 5 个场景 bundle");
            Check(real.Result.Findings.All(item => item.Kind != DependencyFindingKind.BundleDuplicationInfo ||
                                                   item.AssetPath !=
                                                   "Packages/com.unity.render-pipelines.universal/Runtime/Materials/Lit.mat"),
                "真实 layout：Test 排除后 Lit.mat 不再出现在重复信息里");

            Check(real.BudgetStatus == ContentBudgetStatus.Loaded, "真实 layout：预算配置加载成功");
            Check(real.BudgetWatchedBundleCount == 1 && real.BudgetWatchedBytes == 232878005 &&
                  real.BudgetWarnings.Count == 1 && real.BudgetWarnings[0].Group == "Shared_GameKit",
                "真实 layout：Shared_GameKit bundle 232878005 B 超过 80 MiB，只警告不阻断");
            Check(!string.IsNullOrEmpty(real.BudgetPatchPrefixNote) &&
                  real.BudgetPatchPrefixNote.Contains("Patch_") &&
                  real.BudgetPatchPrefixNote.Contains("源组"),
                "真实 layout：记录 Patch_ 不命中源组前缀的预算口径");
            Check(real.BudgetSummary.Contains("超阈值 1 个"), "真实 layout：预算摘要包含超阈值数量");
            Debug.Log($"{Tag} REAL 耗时 {watch.Elapsed.TotalSeconds:F2} s；LayoutPath={real.LayoutPath}");
        }

        /// <summary>核对真实 layout 里某个组的 bundle/显式/隐式计数；Test 被排除时 BuildLayout 仍保留空组元数据。</summary>
        static void InspectGroupContent(string layoutPath, string groupName, out int bundles, out int explicitAssets,
            out int implicitAssets)
        {
            bundles = explicitAssets = implicitAssets = 0;
            BuildLayout layout = null;
            try
            {
                layout = BuildLayout.Open(layoutPath, true, false);
                if (layout == null || !layout.ReadFull())
                    throw new InvalidOperationException("核对分组时打不开 " + layoutPath);
                var groups = new List<BuildLayout.Group>(layout.Groups ?? new List<BuildLayout.Group>());
                if (layout.DefaultGroup != null && !groups.Any(group => ReferenceEquals(group, layout.DefaultGroup)))
                    groups.Add(layout.DefaultGroup);
                foreach (BuildLayout.Group group in groups)
                {
                    if (group == null || !string.Equals(group.Name, groupName, StringComparison.Ordinal)) continue;
                    bundles += group.Bundles?.Count ?? 0;
                    foreach (BuildLayout.Bundle bundle in group.Bundles ?? new List<BuildLayout.Bundle>())
                    {
                        if (bundle?.Files == null) continue;
                        foreach (BuildLayout.File file in bundle.Files)
                        {
                            if (file == null) continue;
                            explicitAssets += file.Assets?.Count ?? 0;
                            implicitAssets += file.OtherAssets?.Count ?? 0;
                        }
                    }
                }
            }
            finally
            {
                layout?.Close();
            }
        }

        static void AssertCandidateNotScatter(BundleDependencyScanDetails details, string path, int expectedHosts)
        {
            Check(details.Result.Findings.All(item => item.Kind != DependencyFindingKind.PotentialScatter ||
                                                      item.AssetPath != path),
                $"真实 layout：{path} 在 bundle 级不报潜在散落（候选只是组级近似）");
            Check(details.Result.AllHosts.TryGetValue(path, out DependencyHost[] hosts) &&
                  hosts.Length == expectedHosts,
                $"真实 layout：{path} 仍在 AllHosts 里保留 {expectedHosts} 个主机证据");
        }

        // ---- 断言 ----

        static void Check(bool condition, string message)
        {
            if (condition)
            {
                _pass++;
                return;
            }
            _fail++;
            Debug.LogError($"{Tag} FAIL {message}");
        }

        static void AssertScatterPositive(BundleDependencyScanDetails details)
        {
            Check(details != null && details.PotentialScatterCount == 1,
                "bundle positive：恰好一条潜在散落");
            DependencyFinding finding = details?.Result?.Findings.FirstOrDefault(item =>
                item.Kind == DependencyFindingKind.PotentialScatter && item.AssetPath == FixtureShared);
            Check(finding != null && finding.Hosts.Length == 2 &&
                  finding.Hosts.Select(host => host.Bundle).Distinct().Count() == 2,
                "bundle positive：finding 带两个不同 bundle 的主机");
            Check(finding != null && !string.IsNullOrEmpty(finding.SuggestedGroup) &&
                  finding.DataSource == "构建产物（BuildLayout）",
                "bundle positive：带建议目标组和数据源标注");
        }

        static void AssertCyclePositive(BundleDependencyScanDetails details)
        {
            Check(details != null && details.BundleCycleCount >= 1,
                "bundle 环：至少一个环");
            Check(details?.Result?.Findings.Any(item => item.Kind == DependencyFindingKind.BundleCycle) == true,
                "bundle 环：产出 BundleCycle finding");
        }

        static void AssertDuplicationPositive(BundleDependencyScanDetails details)
        {
            Check(details != null && details.BundleDuplicationInfoCount == 1,
                "duplicated：恰好一条 BundleDuplicationInfo");
            Check(details?.Result?.Findings.Any(item => item.Kind == DependencyFindingKind.BundleDuplicationInfo) == true,
                "duplicated：找不到重复信息 finding 就红");
        }

        static BundleDependencyScanDetails EmptyDetails() => new BundleDependencyScanDetails
        {
            Result = new DependencyScanResult
            {
                Findings = Array.Empty<DependencyFinding>(),
                AllHosts = new Dictionary<string, DependencyHost[]>(),
            },
            LayoutStatus = BundleLayoutStatus.Valid,
        };

        // ---- 合成 layout ----

        static BundleDependencyScanDetails Scan(BuildLayout layout, string name, DateTime? buildStartedAt = null) =>
            new BundleDependencyDataSource().ScanLayout(_settings, layout, "<synthetic:" + name + ">",
                buildStartedAt, null, false, applyPlanFilter: false);

        static BuildLayout NewLayout(string error = "")
        {
            var layout = new BuildLayout
            {
                BuildTarget = EditorUserBuildSettings.activeBuildTarget,
                BuildStart = DateTime.Now,
                BuildError = error,
                UnityVersion = "check-test",
                PackageVersion = "check-test",
            };
            return layout;
        }

        static FxGroup Group(BuildLayout layout, string name, string packing = "PackTogether")
        {
            FxGroup existing = layout.Groups.Where(item => item.Name == name)
                .Select(item => new FxGroup { Group = item }).FirstOrDefault();
            if (existing != null) return existing;
            var group = new BuildLayout.Group { Name = name, PackingMode = packing };
            layout.Groups.Add(group);
            return new FxGroup { Group = group };
        }

        static FxBundle Bundle(FxGroup group, string name)
        {
            var bundle = new BuildLayout.Bundle { Name = name, Group = group.Group };
            group.Group.Bundles.Add(bundle);
            var file = new BuildLayout.File { Name = name + ".file", Bundle = bundle };
            bundle.Files.Add(file);
            return new FxBundle { Group = group.Group, Bundle = bundle, File = file };
        }

        static BuildLayout.ExplicitAsset Explicit(FxBundle bundle, string path, string address, string guid = null,
            bool addressable = true)
        {
            var asset = new BuildLayout.ExplicitAsset
            {
                AssetPath = path,
                AddressableName = addressable ? (string.IsNullOrEmpty(address) ? path : address) : "",
                Guid = guid ?? GuidFor(path),
                Bundle = bundle.Bundle,
                File = bundle.File,
            };
            bundle.File.Assets.Add(asset);
            return asset;
        }

        static BuildLayout.DataFromOtherAsset Implicit(FxBundle bundle, string path, params BuildLayout.ExplicitAsset[] refs)
        {
            var asset = new BuildLayout.DataFromOtherAsset
            {
                AssetPath = path,
                AssetGuid = GuidFor(path),
                File = bundle.File,
            };
            if (refs != null) asset.ReferencingAssets.AddRange(refs);
            bundle.File.OtherAssets.Add(asset);
            return asset;
        }

        static void Duplication(BuildLayout layout, string path, params BuildLayout.File[] files)
        {
            var data = new BuildLayout.AssetDuplicationData { AssetGuid = GuidFor(path) };
            data.DuplicatedObjects.Add(new BuildLayout.ObjectDuplicationData
            {
                LocalIdentifierInFile = 100,
                IncludedInBundleFiles = files.ToList(),
            });
            layout.DuplicatedAssets.Add(data);
        }

        static string GuidFor(string path)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(path));
                var builder = new StringBuilder(32);
                for (int i = 0; i < 16; i++) builder.Append(hash[i].ToString("x2"));
                return builder.ToString();
            }
        }

        static BuildLayout PositiveLayout()
        {
            BuildLayout layout = NewLayout();
            FxBundle a = Bundle(Group(layout, "Scene_A"), "bundle_a");
            FxBundle b = Bundle(Group(layout, "Scene_B"), "bundle_b");
            var ea = Explicit(a, "Assets/Fixture/A.prefab", "A");
            var eb = Explicit(b, "Assets/Fixture/B.prefab", "B");
            Implicit(a, FixtureShared, ea);
            Implicit(b, FixtureShared, eb);
            return layout;
        }

        static BuildLayout SameBundleLayout()
        {
            BuildLayout layout = NewLayout();
            FxBundle a = Bundle(Group(layout, "Scene_A"), "bundle_a");
            var e1 = Explicit(a, "Assets/Fixture/A1.prefab", "A1");
            var e2 = Explicit(a, "Assets/Fixture/A2.prefab", "A2");
            Implicit(a, FixtureShared, e1, e2);
            return layout;
        }

        static BuildLayout DiamondLayout()
        {
            BuildLayout layout = NewLayout();
            FxBundle a = Bundle(Group(layout, "Scene_A"), "bundle_a");
            FxBundle b = Bundle(Group(layout, "Scene_B"), "bundle_b");
            var a1 = Explicit(a, "Assets/Fixture/A1.prefab", "A1");
            var a2 = Explicit(a, "Assets/Fixture/A2.prefab", "A2");
            var b1 = Explicit(b, "Assets/Fixture/B1.prefab", "B1");
            var b2 = Explicit(b, "Assets/Fixture/B2.prefab", "B2");
            Implicit(a, FixtureShared, a1, a2);
            Implicit(b, FixtureShared, b1, b2);
            return layout;
        }

        static BuildLayout CycleLayout()
        {
            BuildLayout layout = NewLayout();
            FxBundle a = Bundle(Group(layout, "Scene_A"), "bundle_a");
            FxBundle b = Bundle(Group(layout, "Scene_B"), "bundle_b");
            Explicit(a, "Assets/Fixture/A.prefab", "A");
            Explicit(b, "Assets/Fixture/B.prefab", "B");
            a.Bundle.DependentBundles.Add(b.Bundle);
            b.Bundle.DependentBundles.Add(a.Bundle);
            return layout;
        }

        static BuildLayout NestedExplicitHostLayout()
        {
            BuildLayout layout = NewLayout();
            FxBundle a = Bundle(Group(layout, "Scene_A"), "bundle_a");
            FxBundle b = Bundle(Group(layout, "Scene_B"), "bundle_b");
            BuildLayout.ExplicitAsset rootA = Explicit(a, "Assets/Fixture/RootA.prefab", "RootA");
            BuildLayout.ExplicitAsset nestedB = Explicit(b, "Assets/Fixture/NestedB.mat", "", addressable: false);
            BuildLayout.ExplicitAsset deepD = Explicit(b, "Assets/Fixture/DeepD.mat", "", addressable: false);
            // A 跨 bundle 引用 B；B 同 bundle 引用 D；隐式数据只直接记录 D。主机应沿显式引用图爬到 RootA。
            rootA.ExternallyReferencedAssets.Add(nestedB);
            nestedB.InternalReferencedExplicitAssets.Add(deepD);
            Implicit(b, "Assets/Fixture/NestedImplicit.mat", deepD);
            return layout;
        }

        static BuildLayout ImplicitFallbackLayout()
        {
            BuildLayout layout = NewLayout();
            FxBundle a = Bundle(Group(layout, "Scene_A"), "bundle_a");
            Explicit(a, "Assets/Fixture/A1.prefab", "A1");
            Explicit(a, "Assets/Fixture/A2.prefab", "A2");
            Implicit(a, "Assets/Fixture/ImplicitOnly.mat");
            return layout;
        }

        static BuildLayout BundleOnlyHostLayout()
        {
            BuildLayout layout = NewLayout();
            FxBundle a = Bundle(Group(layout, "Scene_A"), "bundle_a");
            Implicit(a, "Assets/Fixture/BundleOnly.mat");
            return layout;
        }

        static BuildLayout DuplicationLayout()
        {
            BuildLayout layout = NewLayout();
            FxBundle a = Bundle(Group(layout, "Scene_A"), "bundle_a");
            FxBundle b = Bundle(Group(layout, "Scene_B"), "bundle_b");
            Explicit(a, "Assets/Fixture/Duplicated.mat", "Duplicated", GuidFor("Assets/Fixture/Duplicated.mat"));
            Duplication(layout, "Assets/Fixture/Duplicated.mat", a.File, b.File);
            return layout;
        }

        static BuildLayout EmptyLayout() => NewLayout();

        static BuildLayout BuildErrorLayout()
        {
            BuildLayout layout = PositiveLayout();
            layout.BuildError = "synthetic build failure";
            return layout;
        }

        static BuildLayout OldLayout()
        {
            BuildLayout layout = PositiveLayout();
            layout.BuildStart = DateTime.Now.AddHours(-1);
            return layout;
        }

        static BuildLayout OtherPlatformLayout()
        {
            BuildLayout layout = PositiveLayout();
            layout.BuildTarget = EditorUserBuildSettings.activeBuildTarget == BuildTarget.Android
                ? BuildTarget.StandaloneWindows64
                : BuildTarget.Android;
            return layout;
        }

        static BuildLayout UnknownBuildStartLayout()
        {
            BuildLayout layout = PositiveLayout();
            // 不设置 BuildStart：BuildStartTime 为空，public BuildStart 返回 DateTime.MinValue。
            var reset = new BuildLayout
            {
                BuildTarget = layout.BuildTarget,
                BuildError = "",
                UnityVersion = layout.UnityVersion,
                PackageVersion = layout.PackageVersion,
            };
            foreach (BuildLayout.Group group in layout.Groups) reset.Groups.Add(group);
            return reset;
        }

        sealed class FxGroup
        {
            public BuildLayout.Group Group;
        }

        sealed class FxBundle
        {
            public BuildLayout.Group Group;
            public BuildLayout.Bundle Bundle;
            public BuildLayout.File File;
        }
    }
}
