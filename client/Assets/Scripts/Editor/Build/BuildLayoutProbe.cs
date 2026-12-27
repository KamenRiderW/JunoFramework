using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Build;
using UnityEditor.AddressableAssets.Build.Layout;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
using UnityEngine;
using UnityEngine.AddressableAssets;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 专用分析构建：按 online-windows 计划（BuildPlanScope）用 BuildPlayerContent 生成 BuildLayout。
    /// 不调 AddressablesBuild.FullBuild，因此不写 ContentState/ 版本存档、PatchManifest、ReleaseInfo。
    /// 构建前把 working ContentState、Addressables 中间 ContentState（Library/com.unity.addressables/&lt;platform&gt;/
    /// addressables_content_state.bin）、AddressablesBuildTEP.json、legacy layout、AddressablesConfig.dat、
    /// ScriptableBuildPipeline.json、AddressableAssetSettings.asset（含 profile 定义和 BuildReportFilePaths）和 profile 值
    /// 备份到 Library/JunoFramework/4b/probe/；用临时 profile 把 Local/Remote 产物和 ContentState 都指到 probe 目录；
    /// 构建完恢复并核对 SHA-256。Test 组按产品正式口径显式排除（IncludeInBuild=false，finally 还原），
    /// 计划外分组用 AddressablesBuild.ExcludeGroupsNotInPlan 排除，并断言构建前后实际分组集合。
    /// 有意保留的脏路径只有时间戳 BuildReports/ 和 Probe 临时目录，记录在 ProbeResult.AllowedDirtyPaths。
    /// 中途崩溃时 restore-pending.json 留到下次入口恢复；编辑器域重载后由 InitializeOnLoadMethod 自动恢复（RecoverOnLoad）。
    /// 入口：batchmode -executeMethod JunoFramework.EditorTools.BuildLayoutProbe.Run [-probeEvidence 目录]；MCP 调 Execute。
    /// </summary>
    public static class BuildLayoutProbe
    {
        public const string Tag = "[BuildLayoutProbe]";
        public const string ProbeFolder = "Library/JunoFramework/4b/probe";
        public const string DefaultEvidenceFolder = "TestOutput/probe";
        public const string DefaultBatchmodeEvidenceFolder = "TestOutput/round2-probe-batchmode";
        public const string MarkerPath = ProbeFolder + "/restore-pending.json";
        public const string BuildReportsFolder = "Library/com.unity.addressables/BuildReports";
        public const string ProductId = "online-windows";
        const string LegacyLayoutPath = "Library/com.unity.addressables/buildlayout.json";
        const string AddressablesConfigPath = "Library/AddressablesConfig.dat";
        const string SbpSettingsPath = "ProjectSettings/ScriptableBuildPipeline.json";
        const string SettingsAssetPath = "Assets/AddressableAssetsData/AddressableAssetSettings.asset";
        const string WorkingContentStatePath = "Library/JunoFramework/ContentState";
        const string TepPath = "Library/com.unity.addressables/AddressablesBuildTEP.json";
        const string ProfileNamePrefix = "4b-probe-";
        static readonly List<string> _events = new List<string>();

        /// <summary>
        /// 测试钩子：非空时在真实恢复完成后追加一条模拟恢复失败，用于验证 Execute 的失败上报路径
        /// （Ok=false、RestoreProblem 非空、保留 restore-pending.json）。正常运行为 null。
        /// </summary>
        internal static string RestoreFailureForTest;

        /// <summary>
        /// 测试钩子：等于某个快照的 RelativePath 时，RestoreFile 在改动目标文件前返回模拟失败，
        /// 用来验证“真实恢复失败 → 标记保留 → 下次入口/域重载恢复”。正常运行为 null。
        /// </summary>
        internal static string RestoreFileFailureForTest;

        [Serializable]
        public sealed class ProbeResult
        {
            public bool Ok;
            public string Problem;
            public string RestoreProblem;
            public string EvidenceDirectory;
            public string LayoutPath;
            public string Summary;
            public string BuildTarget;
            public bool BatchMode;
            public string ProductId;
            public string PlanGroups;
            public string[] ExpectedSettingsGroups = Array.Empty<string>();
            public string[] ExpectedLayoutGroups = Array.Empty<string>();
            public string[] IncludedSettingsGroups = Array.Empty<string>();
            public string[] ExcludedGroups = Array.Empty<string>();
            public string[] LayoutGroups = Array.Empty<string>();
            public string[] LayoutGroupsWithBundles = Array.Empty<string>();
            public int TestBundleCount;
            public int TestExplicitAssetCount;
            public int TestImplicitAssetCount;
            public string[] BackedUpPaths = Array.Empty<string>();
            public string[] AllowedDirtyPaths = Array.Empty<string>();
            public string LayoutBuildTarget;
            public string LayoutBuildStart;
            public string BuildStartedAt;
            public string ProfileBefore;
            public string ProfileAfter;
            public string SettingsHashBefore;
            public string SettingsHashAfter;
            public string ContentStateHashBefore;
            public string ContentStateHashAfter;
            public string IntermediateContentStatePath;
            public string IntermediateContentStateHashBefore;
            public string IntermediateContentStateHashAfter;
            public string TepHashBefore;
            public string TepHashAfter;
            public string LegacyLayoutHashBefore;
            public string LegacyLayoutHashAfter;
            public string AddressablesConfigHashBefore;
            public string AddressablesConfigHashAfter;
            public string SbpSettingsHashBefore;
            public string SbpSettingsHashAfter;
            public string[] BuildReportFilePathsBefore = Array.Empty<string>();
            public string[] BuildReportFilePathsAfter = Array.Empty<string>();
            public int BuildReportFileCountBefore;
            public int BuildReportFileCountAfter;
            public int GroupCount;
            public int GroupBundleCount;
            public int BuiltInBundleCount;
            public int BundleCount;
            public int ExplicitAssetCount;
            public int ImplicitAssetCount;
            public int BuiltInExplicitAssetCount;
            public int BuiltInImplicitAssetCount;
            public int DuplicatedAssetCount;
            public int DuplicatedObjectCount;
            public int BundleEdgeCount;
            public int BundleCycleCount;
            public int PotentialScatterCount;
            public int BundleDuplicationInfoCount;
            public string LayoutStatus;
            public string FallbackReason;
            public string BudgetSummary;
            public string BudgetPatchPrefixNote;
            public string ContentBudgetReportLines;
            public bool ServerDataExistedBefore;
            public bool ServerDataExistsAfter;
            public bool ArchiveFolderExistedBefore;
            public bool ArchiveFolderExistsAfter;
            public string[] Events = Array.Empty<string>();
        }

        [Serializable]
        sealed class FileSnapshot
        {
            public string RelativePath;
            public bool Existed;
            public string BackupName;
            public string Hash;
        }

        [Serializable]
        sealed class DirectorySnapshot
        {
            public string RelativePath;
            public bool Existed;
            public string BackupName;
            public string Hash;
            public int FileCount;
        }

        [Serializable]
        sealed class ProbeBackup
        {
            public string CreatedUtc;
            public string BackupDirectory;
            public string ActiveProfileId;
            public string TempProfileId;
            public string ContentStateBuildPath;
            public string ContentStateCustomPath;
            public string ContentStateVariableName;
            public bool GenerateBuildLayout;
            public bool AutoOpenAddressablesReport;
            public int BuildLayoutReportFileFormat;
            public List<string> BuildReportFilePaths = new List<string>();
            public List<FileSnapshot> Files = new List<FileSnapshot>();
            public List<DirectorySnapshot> Directories = new List<DirectorySnapshot>();
        }

        /// <summary>
        /// batchmode 入口：成功 exit 0，失败 exit 1；编辑器内调用只执行、不退出。
        /// 证据目录优先取命令行 -probeEvidence &lt;目录&gt;，否则 batchmode 用 DefaultBatchmodeEvidenceFolder、编辑器用 DefaultEvidenceFolder。
        /// </summary>
        public static void Run()
        {
            string requested = CommandLineValue("-probeEvidence");
            string evidence = string.IsNullOrWhiteSpace(requested)
                ? (Application.isBatchMode ? DefaultBatchmodeEvidenceFolder : DefaultEvidenceFolder)
                : requested;
            Debug.Log($"{Tag} Run 入口：batchmode={Application.isBatchMode}，证据目录={evidence}。");
            ProbeResult result = Execute(evidence);
            Debug.Log($"{Tag} Run 结果：Ok={result.Ok}，Problem={result.Problem ?? "<none>"}，" +
                      $"RestoreProblem={result.RestoreProblem ?? "<none>"}。");
            if (Application.isBatchMode)
                EditorApplication.Exit(result.Ok ? 0 : 1);
        }

        /// <summary>MCP/测试入口。任何失败都先恢复再返回 Ok=false；恢复失败在 RestoreProblem 里单独列出。</summary>
        public static ProbeResult Execute(string evidenceDirectory = null)
        {
            _events.Clear();
            var result = new ProbeResult { BatchMode = Application.isBatchMode, ProductId = ProductId };
            string projectRoot = BuildPaths.ProjectRoot;
            string evidenceDir = BuildPaths.Resolve(string.IsNullOrEmpty(evidenceDirectory) ? DefaultEvidenceFolder : evidenceDirectory);
            result.EvidenceDirectory = BuildPaths.Relative(evidenceDir);
            Directory.CreateDirectory(evidenceDir);

            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
                return Fail(result, evidenceDir, "找不到 Addressables 设置，Probe 不开始。");
            if (EditorApplication.isCompiling || EditorApplication.isUpdating)
                return Fail(result, evidenceDir, "编辑器正在编译/导入，Probe 不开始。");
            if (BuildPlanScope.Current != null)
                return Fail(result, evidenceDir, $"已有产品构建在执行（{BuildPlanScope.Current.ProductId}），Probe 不并发。");

            string recovery = RecoverPending();
            if (recovery != null)
                return Fail(result, evidenceDir, "上次 Probe 的恢复标记还在，先恢复失败：" + recovery);

            BuildTarget target = EditorUserBuildSettings.activeBuildTarget;
            result.BuildTarget = target.ToString();
            result.ServerDataExistedBefore = Directory.Exists(BuildPaths.Resolve("ServerData"));
            result.ArchiveFolderExistedBefore = Directory.Exists(BuildPaths.Resolve(AssetConventions.ContentStateArchiveFolder));

            // M1：Probe 必须走命名产品的计划，而不是把所有设置里的组都编进去。
            // online-windows 明确包含 Test，但正式产物不应含 Test；BuildPlanScope 只负责宏/原生插件，
            // Test 和计划外组由下面的显式排除负责。解析失败就不开始构建。
            ResolutionResult resolution = ModuleResolver.ResolveProduct(ProductId,
                new ModuleResolveOptions { ExpectedBuildTarget = target });
            if (!resolution.Ok || resolution.Plan == null)
                return Fail(result, evidenceDir, "产品计划解析失败：" +
                    string.Join("；", resolution.Report.Errors.Select(issue => $"[{issue.RuleId}] {issue.Message}")));
            BuildPlan plan = resolution.Plan;
            if (plan.Product == null ||
                !string.Equals(plan.Product.Platform, target.ToString(), StringComparison.Ordinal))
                return Fail(result, evidenceDir,
                    $"产品 {ProductId} 的平台 {plan.Product?.Platform} 与当前构建平台 {target} 不一致。");
            List<string> planGroups = ContentDistribution.PlanGroupNames(plan.Groups);
            string[] expectedSettingsGroups = planGroups
                .Where(name => !string.Equals(name, AssetConventions.TestGroup, StringComparison.Ordinal))
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();
            // Addressables 的 BuildLayout 会保留设置里所有组的元数据（包括本次 IncludeInBuild=false 的 Test），
            // 所以 layout 的组名集合是计划组 + Built In Data；Test 是否真的没进包要看它的 bundle/asset 计数。
            string[] expectedLayoutGroups = planGroups
                .Concat(new[] { AssetConventions.BuiltInGroup })
                .Distinct(StringComparer.Ordinal)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();
            result.PlanGroups = string.Join(",", planGroups.OrderBy(name => name, StringComparer.Ordinal));
            result.ExpectedSettingsGroups = expectedSettingsGroups;
            result.ExpectedLayoutGroups = expectedLayoutGroups;
            result.IntermediateContentStatePath = BuildPaths.Relative(IntermediateContentStatePath());

            string backupDir = BuildPaths.Resolve($"{ProbeFolder}/backup-{DateTime.UtcNow:yyyyMMddHHmmssfff}");
            ProbeBackup backup = Snapshot(settings, backupDir);
            result.BackedUpPaths = backup.Files.Select(snapshot => snapshot.RelativePath)
                .Concat(backup.Directories.Select(snapshot => snapshot.RelativePath))
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
            result.AllowedDirtyPaths = new[]
            {
                BuildReportsFolder + "/（每次构建新增的时间戳 buildlayout_*.json，不还原）",
                ProbeFolder + "/（Probe 备份与临时分析产物，不还原）",
            };
            result.ProfileBefore = ProfileFingerprint(settings);
            result.SettingsHashBefore = HashFile(SettingsAssetPath);
            result.ContentStateHashBefore = HashDirectory(WorkingContentStatePath);
            result.IntermediateContentStateHashBefore = HashFile(result.IntermediateContentStatePath);
            result.TepHashBefore = HashFile(TepPath);
            result.LegacyLayoutHashBefore = HashFile(LegacyLayoutPath);
            result.AddressablesConfigHashBefore = HashFile(AddressablesConfigPath);
            result.SbpSettingsHashBefore = HashFile(SbpSettingsPath);
            result.BuildReportFilePathsBefore = ProjectConfigData.BuildReportFilePaths.ToArray();
            result.BuildReportFileCountBefore = CountFiles(BuildReportsFolder);
            WriteMarker(backup);
            LogEvent($"备份写到 {BuildPaths.Relative(backupDir)}；settings={Short(result.SettingsHashBefore)} " +
                     $"contentState={Short(result.ContentStateHashBefore)} intermediate={Short(result.IntermediateContentStateHashBefore)} " +
                     $"tep={Short(result.TepHashBefore)} legacy={Short(result.LegacyLayoutHashBefore)} " +
                     $"config={Short(result.AddressablesConfigHashBefore)} sbp={Short(result.SbpSettingsHashBefore)} " +
                     $"buildReports={result.BuildReportFileCountBefore} 个文件/{result.BuildReportFilePathsBefore.Length} 条记录。");

            string tempProfileId = null;
            IDisposable distribution = null;
            IDisposable planExclusion = null;
            IDisposable testExclusion = null;
            BuildPlanScope scope = null;
            ProbeBackup restoreBackup = backup;
            try
            {
                scope = BuildPlanScope.Enter(plan, false, true, null, out string scopeProblem);
                if (scope == null)
                    throw new InvalidOperationException("进入产品构建作用域失败：" + scopeProblem);
                if (scope.Target != target)
                    throw new InvalidOperationException(
                        $"产品 {ProductId} 的目标平台是 {scope.Target}，与当前平台 {target} 不一致。");
                result.ProductId = scope.ProductId;
                LogEvent($"进入产品构建作用域：product={scope.ProductId} target={scope.Target} " +
                         $"distribution={scope.Distribution}；计划分组={result.PlanGroups}。");

                string modeName = AssetConventions.DistributionName(scope.Distribution);
                string probeRoot = $"{ProbeFolder}/{target}/analysis";
                string localBuild = probeRoot + "/local";
                string remoteBuild = probeRoot + "/remote";
                string contentState = probeRoot + "/contentstate";
                Directory.CreateDirectory(BuildPaths.Resolve(contentState));

                tempProfileId = settings.profileSettings.AddProfile(
                    ProfileNamePrefix + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff"), settings.activeProfileId);
                if (string.IsNullOrEmpty(tempProfileId))
                    throw new InvalidOperationException("创建临时 profile 失败。");
                backup.TempProfileId = tempProfileId;
                WriteMarker(backup);
                settings.activeProfileId = tempProfileId;
                settings.profileSettings.SetValue(tempProfileId, AssetConventions.LocalBuildPath, localBuild);
                settings.profileSettings.SetValue(tempProfileId, AssetConventions.LocalLoadPath,
                    "http://127.0.0.1:59338/4b-probe/[BuildTarget]");
                settings.profileSettings.SetValue(tempProfileId, AssetConventions.RemoteBuildPath, remoteBuild);
                settings.profileSettings.SetValue(tempProfileId, AssetConventions.RemoteLoadPath,
                    "http://127.0.0.1:59338/4b-probe/[BuildTarget]");
                SetPrivateString(settings, "m_ContentStateBuildPath", contentState);
                SetPrivateString(settings, "m_CustomContentStateBuildPath", contentState);
                SetPrivateString(settings, "m_ContentStateBuildPathProfileVariableName", "");
                EditorUtility.SetDirty(settings);
                AssetDatabase.SaveAssetIfDirty(settings);
                LogEvent($"临时 profile={tempProfileId}（{ProfileFingerprint(settings)}），分发方式={modeName}；" +
                         $"Local/Remote/ContentState 都指向 {ProbeFolder}/{target}/analysis。");

                bool oldGenerate = ProjectConfigData.GenerateBuildLayout;
                bool oldAutoOpen = GetAutoOpen();
                var oldFormat = ProjectConfigData.BuildLayoutReportFileFormat;
                ProjectConfigData.GenerateBuildLayout = true;
                ProjectConfigData.BuildLayoutReportFileFormat = ProjectConfigData.ReportFileFormat.JSON;
                SetAutoOpen(false);
                LogEvent($"ProjectConfigData：GenerateBuildLayout {oldGenerate}→true，ReportFileFormat {oldFormat}→JSON，AutoOpen {oldAutoOpen}→false。");

                // M1：计划外分组按 BuildPlan 排除；Test 单独显式排除（当前 profile 不是 Production，
                // AddressablesBuild.ExcludeTestGroupForProduction 不会动手）。两者都在 finally 还原。
                List<string> outsidePlan = ContentDistribution.OutsidePlan(settings, plan.Groups);
                planExclusion = AddressablesBuild.ExcludeGroupsNotInPlan(settings, plan.Groups);
                testExclusion = ExcludeTestGroup(settings);
                var excluded = new List<string>(outsidePlan);
                BundledAssetGroupSchema testSchema = settings.FindGroup(AssetConventions.TestGroup)
                    ?.GetSchema<BundledAssetGroupSchema>();
                if (testSchema != null && !testSchema.IncludeInBuild)
                    excluded.Add(AssetConventions.TestGroup);
                result.ExcludedGroups = excluded.Distinct(StringComparer.Ordinal)
                    .OrderBy(name => name, StringComparer.Ordinal).ToArray();
                result.IncludedSettingsGroups = IncludedSettingsGroups(settings);
                if (!result.IncludedSettingsGroups.SequenceEqual(expectedSettingsGroups, StringComparer.Ordinal))
                    throw new InvalidOperationException(
                        $"构建前实际参与构建的 settings 分组与产品计划不一致：实际 [{string.Join(",", result.IncludedSettingsGroups)}]；" +
                        $"期望 [{string.Join(",", expectedSettingsGroups)}]。");
                LogEvent($"构建分组：计划={result.PlanGroups}；实际参与={string.Join(",", result.IncludedSettingsGroups)}；" +
                         $"排除={string.Join(",", result.ExcludedGroups)}。");

                var layoutBefore = ExistingLayoutNames();
                distribution = ContentDistribution.Apply(settings, scope.Distribution);
                DateTime buildStartedAt = DateTime.Now;
                result.BuildStartedAt = buildStartedAt.ToString("O");
                LogEvent($"开始 BuildPlayerContent（不调 FullBuild）；buildStartedAt={buildStartedAt:O}。");
                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                AddressableAssetSettings.BuildPlayerContent(out AddressablesPlayerBuildResult buildResult);
                stopwatch.Stop();
                LogEvent($"BuildPlayerContent 结束，耗时 {stopwatch.Elapsed.TotalSeconds:F1} s。");
                if (buildResult == null)
                    throw new InvalidOperationException("BuildPlayerContent 没有返回构建结果。");
                if (!string.IsNullOrEmpty(buildResult.Error))
                    throw new InvalidOperationException("BuildPlayerContent 失败：" + buildResult.Error);

                result.ContentBudgetReportLines = AddressablesBuild.ContentBudgetReport(buildResult, target);
                string layoutPath = FindGeneratedLayout(layoutBefore, buildStartedAt, out string layoutProblem);
                if (layoutPath == null)
                    throw new InvalidOperationException(layoutProblem ?? "构建后找不到新的 buildlayout_*.json。");
                result.LayoutPath = BuildPaths.Relative(layoutPath);
                File.Copy(layoutPath, Path.Combine(evidenceDir, "probe-buildlayout.json"), true);
                LogEvent($"新 BuildLayout：{result.LayoutPath}；已复制到证据目录。");

                var details = new BundleDependencyDataSource().ScanDetails(settings, buildStartedAt, layoutPath);
                FillResult(result, details);
                if (details.LayoutStatus != BundleLayoutStatus.Valid || details.FellBackToGroupLevel)
                    throw new InvalidOperationException($"Probe 生成的 BuildLayout 没通过有效性检查：{details.LayoutStatus}；{details.FallbackReason}");
                result.LayoutGroups = details.Result.GroupModes.Keys
                    .OrderBy(name => name, StringComparer.Ordinal).ToArray();
                if (!result.LayoutGroups.SequenceEqual(expectedLayoutGroups, StringComparer.Ordinal))
                    throw new InvalidOperationException(
                        $"构建后 BuildLayout 组名与产品计划不一致：实际 [{string.Join(",", result.LayoutGroups)}]；" +
                        $"期望 [{string.Join(",", expectedLayoutGroups)}]。");
                InspectGroupContent(layoutPath, AssetConventions.TestGroup,
                    out int testBundles, out int testExplicit, out int testImplicit, out string[] groupsWithBundles);
                result.TestBundleCount = testBundles;
                result.TestExplicitAssetCount = testExplicit;
                result.TestImplicitAssetCount = testImplicit;
                result.LayoutGroupsWithBundles = groupsWithBundles;
                if (testBundles != 0 || testExplicit != 0 || testImplicit != 0)
                    throw new InvalidOperationException(
                        $"{AssetConventions.TestGroup} 组没有被真正排除：bundle={testBundles} 显式={testExplicit} 隐式={testImplicit}。");
                LogEvent($"构建后 BuildLayout 分组核对通过：组名 {result.LayoutGroups.Length} 个（含空的 " +
                         $"{AssetConventions.TestGroup} 元数据组）；有 bundle 的组=[{string.Join(",", groupsWithBundles)}]；" +
                         $"{AssetConventions.TestGroup} bundle/显式/隐式=0/0/0。");
            }
            catch (Exception exception)
            {
                result.Problem = exception.Message;
                LogEvent("Probe 失败：" + exception);
            }
            finally
            {
                try
                {
                    distribution?.Dispose();
                }
                catch (Exception exception)
                {
                    AppendRestoreProblem(result, "分发方式还原失败：" + exception.Message);
                    LogEvent("分发方式还原失败：" + exception);
                }
                distribution = null;
                try
                {
                    testExclusion?.Dispose();
                }
                catch (Exception exception)
                {
                    AppendRestoreProblem(result, $"{AssetConventions.TestGroup} 组 IncludeInBuild 还原失败：" + exception.Message);
                    LogEvent($"{AssetConventions.TestGroup} 组还原失败：" + exception);
                }
                testExclusion = null;
                try
                {
                    planExclusion?.Dispose();
                }
                catch (Exception exception)
                {
                    AppendRestoreProblem(result, "计划外分组 IncludeInBuild 还原失败：" + exception.Message);
                    LogEvent("计划外分组还原失败：" + exception);
                }
                planExclusion = null;
                try
                {
                    scope?.Dispose();
                    if (scope != null && !string.IsNullOrEmpty(scope.RestoreProblem))
                        AppendRestoreProblem(result, "BuildPlanScope：" + scope.RestoreProblem);
                }
                catch (Exception exception)
                {
                    AppendRestoreProblem(result, "BuildPlanScope 退出失败：" + exception.Message);
                    LogEvent("BuildPlanScope 退出失败：" + exception);
                }
                scope = null;

                string restoreProblem = Restore(restoreBackup, tempProfileId);
                if (!string.IsNullOrEmpty(restoreProblem))
                    AppendRestoreProblem(result, restoreProblem);
                result.ProfileAfter = ProfileFingerprint(AddressableAssetSettingsDefaultObject.Settings);
                result.SettingsHashAfter = HashFile(SettingsAssetPath);
                result.ContentStateHashAfter = HashDirectory(WorkingContentStatePath);
                result.IntermediateContentStateHashAfter = HashFile(result.IntermediateContentStatePath);
                result.TepHashAfter = HashFile(TepPath);
                result.LegacyLayoutHashAfter = HashFile(LegacyLayoutPath);
                result.AddressablesConfigHashAfter = HashFile(AddressablesConfigPath);
                result.SbpSettingsHashAfter = HashFile(SbpSettingsPath);
                result.BuildReportFilePathsAfter = ProjectConfigData.BuildReportFilePaths.ToArray();
                result.BuildReportFileCountAfter = CountFiles(BuildReportsFolder);
                result.ServerDataExistsAfter = Directory.Exists(BuildPaths.Resolve("ServerData"));
                result.ArchiveFolderExistsAfter = Directory.Exists(BuildPaths.Resolve(AssetConventions.ContentStateArchiveFolder));

                CheckRestored(result, "settings", result.SettingsHashBefore, result.SettingsHashAfter, SettingsAssetPath);
                CheckRestored(result, "working ContentState", result.ContentStateHashBefore, result.ContentStateHashAfter, WorkingContentStatePath);
                CheckRestored(result, "Addressables 中间 ContentState", result.IntermediateContentStateHashBefore,
                    result.IntermediateContentStateHashAfter, result.IntermediateContentStatePath);
                CheckRestored(result, "AddressablesBuildTEP.json", result.TepHashBefore, result.TepHashAfter, TepPath);
                CheckRestored(result, "legacy layout", result.LegacyLayoutHashBefore, result.LegacyLayoutHashAfter, LegacyLayoutPath);
                CheckRestored(result, "AddressablesConfig.dat", result.AddressablesConfigHashBefore,
                    result.AddressablesConfigHashAfter, AddressablesConfigPath);
                CheckRestored(result, "ScriptableBuildPipeline.json", result.SbpSettingsHashBefore,
                    result.SbpSettingsHashAfter, SbpSettingsPath);
                if (!result.BuildReportFilePathsBefore.SequenceEqual(result.BuildReportFilePathsAfter, StringComparer.Ordinal))
                    AppendRestoreProblem(result,
                        $"ProjectConfigData.BuildReportFilePaths 没恢复：构建前 {result.BuildReportFilePathsBefore.Length} 条，" +
                        $"构建后 {result.BuildReportFilePathsAfter.Length} 条。");
                if (result.ProfileBefore != result.ProfileAfter)
                    AppendRestoreProblem(result, $"profile 还原不一致：构建前 {result.ProfileBefore}；构建后 {result.ProfileAfter}。");
                if (!result.ServerDataExistedBefore && result.ServerDataExistsAfter)
                    AppendRestoreProblem(result, "Probe 创建了 ServerData/：远程产物没有完全指向 probe 目录。");
                if (!result.ArchiveFolderExistedBefore && result.ArchiveFolderExistsAfter)
                    AppendRestoreProblem(result, $"Probe 创建了 {AssetConventions.ContentStateArchiveFolder}/ 版本存档：不应调用 FullBuild。");
                if (string.IsNullOrEmpty(result.RestoreProblem))
                    DeleteMarker();
                else
                    LogEvent("恢复仍有问题，restore-pending.json 保留，下次入口或域重载会自动再尝试恢复。");
                if (string.IsNullOrEmpty(result.Problem) && string.IsNullOrEmpty(result.RestoreProblem))
                    result.Ok = true;
                result.Events = _events.ToArray();
                WriteEvidence(result, evidenceDir);
            }
            return result;
        }

        /// <summary>有 restore-pending.json 时按备份清单恢复；成功返回 null，失败返回原因。没有标记也返回 null。</summary>
        public static string RecoverPending()
        {
            string marker = BuildPaths.Resolve(MarkerPath);
            if (!File.Exists(marker)) return null;
            try
            {
                ProbeBackup backup = JsonUtility.FromJson<ProbeBackup>(File.ReadAllText(marker));
                if (backup == null || string.IsNullOrEmpty(backup.BackupDirectory))
                    return "restore-pending.json 读不出备份位置。";
                string problem = Restore(backup, backup.TempProfileId);
                if (!string.IsNullOrEmpty(problem)) return problem;
                DeleteMarker();
                Debug.Log($"{Tag} 已恢复上次未完成的 Probe 备份：{backup.BackupDirectory}");
                return null;
            }
            catch (Exception exception)
            {
                return "恢复 restore-pending.json 失败：" + exception.Message;
            }
        }

        /// <summary>
        /// M3：域重载/编辑器启动后自动恢复上次未完成的 Probe。没有标记时什么都不做；
        /// 编译/导入中则等下一次 delayCall；batchmode 不在加载时恢复（Run/Execute 入口自己先恢复，避免和构建抢状态）。
        /// 恢复失败时保留 restore-pending.json 并记录错误，绝不静默删除标记。
        /// </summary>
        [InitializeOnLoadMethod]
        static void ScheduleRecoverOnLoad()
        {
            EditorApplication.delayCall += () => RecoverOnLoad();
        }

        internal static string RecoverOnLoad()
        {
            if (Application.isBatchMode) return null;
            if (EditorApplication.isCompiling || EditorApplication.isUpdating)
            {
                EditorApplication.delayCall += () => RecoverOnLoad();
                return null;
            }
            if (!File.Exists(BuildPaths.Resolve(MarkerPath))) return null;
            string problem = RecoverPending();
            if (string.IsNullOrEmpty(problem))
                Debug.Log($"{Tag} 编辑器加载后发现上次未完成的 Probe，已自动恢复并删除 restore-pending.json。");
            else
                Debug.LogError($"{Tag} 编辑器加载后自动恢复失败，restore-pending.json 保留：" + problem);
            return problem;
        }

        /// <summary>
        /// 测试入口：模拟域重载后的恢复回调，返回恢复失败原因；成功或无标记为 null。
        /// 测试同步执行时 Unity 可能正在编译，真实的 <see cref="RecoverOnLoad"/> 会延后；这里走同一恢复主体但不看忙标志，
        /// 以便确定性地验证 marker 保留/删除。真实加载路径的延后行为由编辑器日志单独核对。
        /// </summary>
        internal static string RecoverOnLoadForTest()
        {
            if (Application.isBatchMode) return null;
            if (!File.Exists(BuildPaths.Resolve(MarkerPath))) return null;
            string problem = RecoverPending();
            if (string.IsNullOrEmpty(problem))
                Debug.Log($"{Tag} （测试模拟域重载）已恢复上次未完成的 Probe 并删除 restore-pending.json。");
            else
                Debug.LogError($"{Tag} （测试模拟域重载）恢复失败，restore-pending.json 保留：" + problem);
            return problem;
        }

        static ProbeBackup Snapshot(AddressableAssetSettings settings, string backupDir)
        {
            Directory.CreateDirectory(BuildPaths.Resolve(backupDir));
            var backup = new ProbeBackup
            {
                CreatedUtc = DateTime.UtcNow.ToString("O"),
                BackupDirectory = BuildPaths.Relative(backupDir),
                ActiveProfileId = settings.activeProfileId,
                ContentStateBuildPath = GetPrivateString(settings, "m_ContentStateBuildPath"),
                ContentStateCustomPath = GetPrivateString(settings, "m_CustomContentStateBuildPath"),
                ContentStateVariableName = GetPrivateString(settings, "m_ContentStateBuildPathProfileVariableName"),
                GenerateBuildLayout = ProjectConfigData.GenerateBuildLayout,
                AutoOpenAddressablesReport = GetAutoOpen(),
                BuildLayoutReportFileFormat = (int)ProjectConfigData.BuildLayoutReportFileFormat,
                BuildReportFilePaths = new List<string>(ProjectConfigData.BuildReportFilePaths),
            };
            foreach (string relative in new[]
                     {
                         LegacyLayoutPath, AddressablesConfigPath, SbpSettingsPath, SettingsAssetPath,
                         IntermediateContentStatePath(), TepPath,
                     }.Distinct(StringComparer.Ordinal))
            {
                string full = BuildPaths.Resolve(relative);
                var snapshot = new FileSnapshot
                {
                    RelativePath = relative,
                    Existed = File.Exists(full),
                    Hash = File.Exists(full) ? HashFile(full) : "<missing>",
                };
                if (snapshot.Existed)
                {
                    snapshot.BackupName = "files/" + backup.Files.Count + Path.GetExtension(relative);
                    string dest = Path.Combine(BuildPaths.Resolve(backupDir), snapshot.BackupName);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest));
                    File.Copy(full, dest, true);
                }
                backup.Files.Add(snapshot);
            }
            foreach (string relative in new[] { WorkingContentStatePath })
            {
                string full = BuildPaths.Resolve(relative);
                var snapshot = new DirectorySnapshot
                {
                    RelativePath = relative,
                    Existed = Directory.Exists(full),
                    Hash = Directory.Exists(full) ? HashDirectory(full) : "<missing>",
                };
                if (snapshot.Existed)
                {
                    snapshot.BackupName = "dirs/" + backup.Directories.Count;
                    string dest = Path.Combine(BuildPaths.Resolve(backupDir), snapshot.BackupName);
                    CopyDirectory(full, dest);
                    snapshot.FileCount = Directory.GetFiles(full, "*", SearchOption.AllDirectories).Length;
                }
                backup.Directories.Add(snapshot);
            }
            return backup;
        }

        /// <summary>Addressables 构建实际读写的中间 ContentState（受平台子目录影响，不跟 ContentStateBuildPath 走）。</summary>
        static string IntermediateContentStatePath() =>
            Addressables.LibraryPath + PlatformMappingService.GetPlatformPathSubFolder() + "/addressables_content_state.bin";

        /// <summary>
        /// Probe 显式排除 Test：当前 profile 不是 Production 时 ExcludeTestGroupForProduction 不生效，
        /// 这里不依赖 profile 名，直接设 IncludeInBuild=false，返回的 IDisposable 在 finally 恢复。
        /// </summary>
        static IDisposable ExcludeTestGroup(AddressableAssetSettings settings)
        {
            BundledAssetGroupSchema schema = settings.FindGroup(AssetConventions.TestGroup)
                ?.GetSchema<BundledAssetGroupSchema>();
            if (schema == null || !schema.IncludeInBuild) return null;
            schema.IncludeInBuild = false;
            EditorUtility.SetDirty(schema);
            AssetDatabase.SaveAssetIfDirty(schema);
            Debug.Log($"{Tag} Probe 显式排除 {AssetConventions.TestGroup} 组（IncludeInBuild=false，finally 还原）。");
            return new RestoreAction(() =>
            {
                schema.IncludeInBuild = true;
                EditorUtility.SetDirty(schema);
                AssetDatabase.SaveAssetIfDirty(schema);
            });
        }

        static string[] IncludedSettingsGroups(AddressableAssetSettings settings) =>
            settings.groups
                .Where(group => group != null &&
                                group.GetSchema<BundledAssetGroupSchema>()?.IncludeInBuild == true)
                .Select(group => group.Name)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();

        static int CountFiles(string path)
        {
            string full = BuildPaths.Resolve(path);
            return Directory.Exists(full)
                ? Directory.GetFiles(full, "*", SearchOption.AllDirectories).Length
                : 0;
        }

        static string Restore(ProbeBackup backup, string tempProfileId)
        {
            var problems = new List<string>();
            string backupRoot = BuildPaths.Resolve(backup.BackupDirectory);
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings != null)
            {
                try
                {
                    if (!string.IsNullOrEmpty(backup.ActiveProfileId))
                        settings.activeProfileId = backup.ActiveProfileId;
                    if (!string.IsNullOrEmpty(tempProfileId) &&
                        settings.profileSettings.GetProfileName(tempProfileId) != null)
                        settings.profileSettings.RemoveProfile(tempProfileId);
                    SetPrivateString(settings, "m_ContentStateBuildPath", backup.ContentStateBuildPath);
                    SetPrivateString(settings, "m_CustomContentStateBuildPath", backup.ContentStateCustomPath);
                    SetPrivateString(settings, "m_ContentStateBuildPathProfileVariableName", backup.ContentStateVariableName);
                    EditorUtility.SetDirty(settings);
                    AssetDatabase.SaveAssetIfDirty(settings);
                }
                catch (Exception exception)
                {
                    problems.Add("恢复 profile/ContentState 路径：" + exception.Message);
                }
            }
            try
            {
                ProjectConfigData.GenerateBuildLayout = backup.GenerateBuildLayout;
                ProjectConfigData.BuildLayoutReportFileFormat =
                    (ProjectConfigData.ReportFileFormat)backup.BuildLayoutReportFileFormat;
                SetAutoOpen(backup.AutoOpenAddressablesReport);
                // BuildPlayerContent 会把新 layout 追加到 Build Reports 窗口列表；Probe 也不应留下这条记录。
                ProjectConfigData.ClearBuildReportFilePaths();
                foreach (string path in backup.BuildReportFilePaths ?? new List<string>())
                    ProjectConfigData.AddBuildReportFilePath(path);
            }
            catch (Exception exception)
            {
                problems.Add("恢复 ProjectConfigData：" + exception.Message);
            }

            foreach (FileSnapshot snapshot in backup.Files)
            {
                string problem = RestoreFile(snapshot, backupRoot);
                if (problem != null) problems.Add(problem);
            }
            foreach (DirectorySnapshot snapshot in backup.Directories)
            {
                string problem = RestoreDirectory(snapshot, backupRoot);
                if (problem != null) problems.Add(problem);
            }

            if (!string.IsNullOrEmpty(RestoreFailureForTest))
                problems.Add(RestoreFailureForTest);

            string settingsPath = BuildPaths.Resolve(SettingsAssetPath);
            if (File.Exists(settingsPath))
            {
                try
                {
                    AssetDatabase.ImportAsset(SettingsAssetPath, ImportAssetOptions.ForceUpdate);
                    AssetDatabase.SaveAssets();
                }
                catch (Exception exception)
                {
                    problems.Add("重新导入 AddressableAssetSettings.asset：" + exception.Message);
                }
            }
            return problems.Count == 0 ? null : string.Join("；", problems);
        }

        static string RestoreFile(FileSnapshot snapshot, string backupRoot)
        {
            string full = BuildPaths.Resolve(snapshot.RelativePath);
            string backup = string.IsNullOrEmpty(snapshot.BackupName)
                ? null
                : Path.Combine(backupRoot, snapshot.BackupName);
            if (!string.IsNullOrEmpty(RestoreFileFailureForTest) &&
                string.Equals(snapshot.RelativePath, RestoreFileFailureForTest, StringComparison.Ordinal))
                return $"{snapshot.RelativePath} 恢复失败（测试注入，未改动目标文件）。";
            try
            {
                bool exists = File.Exists(full);
                string current = exists ? HashFile(full) : "<missing>";
                if (current == snapshot.Hash) return null;
                if (snapshot.Existed)
                {
                    if (backup == null || !File.Exists(backup))
                        return $"{snapshot.RelativePath} 的备份文件不存在。";
                    Directory.CreateDirectory(Path.GetDirectoryName(full));
                    File.Copy(backup, full, true);
                }
                else if (exists)
                {
                    File.Delete(full);
                }
                string after = File.Exists(full) ? HashFile(full) : "<missing>";
                return after == snapshot.Hash
                    ? null
                    : $"{snapshot.RelativePath} 恢复后哈希 {Short(after)} 不等于原值 {Short(snapshot.Hash)}。";
            }
            catch (Exception exception)
            {
                return $"{snapshot.RelativePath} 恢复失败：{exception.Message}";
            }
        }

        static string RestoreDirectory(DirectorySnapshot snapshot, string backupRoot)
        {
            string full = BuildPaths.Resolve(snapshot.RelativePath);
            string backup = string.IsNullOrEmpty(snapshot.BackupName) ? null : Path.Combine(backupRoot, snapshot.BackupName);
            try
            {
                bool exists = Directory.Exists(full);
                string current = exists ? HashDirectory(full) : "<missing>";
                if (current == snapshot.Hash) return null;
                if (!IsSafeRestoreDirectory(full))
                    return $"{snapshot.RelativePath} 不在允许恢复的 Library 目录下，拒绝删除重建。";
                if (exists) Directory.Delete(full, true);
                if (snapshot.Existed)
                {
                    if (backup == null || !Directory.Exists(backup))
                        return $"{snapshot.RelativePath} 的备份目录不存在。";
                    CopyDirectory(backup, full);
                }
                string after = Directory.Exists(full) ? HashDirectory(full) : "<missing>";
                return after == snapshot.Hash
                    ? null
                    : $"{snapshot.RelativePath} 恢复后哈希 {Short(after)} 不等于原值 {Short(snapshot.Hash)}。";
            }
            catch (Exception exception)
            {
                return $"{snapshot.RelativePath} 恢复失败：{exception.Message}";
            }
        }

        static bool IsSafeRestoreDirectory(string full)
        {
            string allowed = Path.GetFullPath(BuildPaths.Resolve("Library"));
            string path = Path.GetFullPath(full);
            return path.StartsWith(allowed + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        static void WriteMarker(ProbeBackup backup)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(BuildPaths.Resolve(MarkerPath)));
            File.WriteAllText(BuildPaths.Resolve(MarkerPath), JsonUtility.ToJson(backup, true), new UTF8Encoding(true));
        }

        static void DeleteMarker()
        {
            string marker = BuildPaths.Resolve(MarkerPath);
            if (File.Exists(marker)) File.Delete(marker);
        }

        static void FillResult(ProbeResult result, BundleDependencyScanDetails details)
        {
            result.Summary = BundleDependencyReportText.Summary(details);
            result.LayoutStatus = details.LayoutStatus.ToString();
            result.FallbackReason = details.FallbackReason;
            result.LayoutBuildTarget = details.LayoutBuildTarget;
            result.LayoutBuildStart = details.LayoutBuildStart.ToString("O");
            result.GroupCount = details.GroupCount;
            result.GroupBundleCount = details.GroupBundleCount;
            result.BuiltInBundleCount = details.BuiltInBundleCount;
            result.BundleCount = details.BundleCount;
            result.ExplicitAssetCount = details.ExplicitAssetCount;
            result.ImplicitAssetCount = details.ImplicitAssetCount;
            result.BuiltInExplicitAssetCount = details.BuiltInExplicitAssetCount;
            result.BuiltInImplicitAssetCount = details.BuiltInImplicitAssetCount;
            result.DuplicatedAssetCount = details.DuplicatedAssetCount;
            result.DuplicatedObjectCount = details.DuplicatedObjectCount;
            result.BundleEdgeCount = details.BundleEdgeCount;
            result.BundleCycleCount = details.BundleCycleCount;
            result.PotentialScatterCount = details.PotentialScatterCount;
            result.BundleDuplicationInfoCount = details.BundleDuplicationInfoCount;
            result.BudgetSummary = details.BudgetSummary;
            result.BudgetPatchPrefixNote = details.BudgetPatchPrefixNote;
            LogEvent("bundle 级摘要：" + result.Summary);
        }

        static string FindGeneratedLayout(HashSet<string> before, DateTime buildStartedAt, out string problem)
        {
            problem = null;
            string dir = BuildPaths.Resolve(BuildReportsFolder);
            if (!Directory.Exists(dir))
            {
                problem = $"构建后没有 {BuildReportsFolder}/ 目录，BuildLayout 没生成。";
                return null;
            }
            var candidates = Directory.GetFiles(dir, "buildlayout_*.json")
                .Where(path => !before.Contains(Path.GetFileName(path)) ||
                               File.GetLastWriteTimeUtc(path) >= buildStartedAt.ToUniversalTime().AddSeconds(-2))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .ThenByDescending(Path.GetFileName, StringComparer.Ordinal)
                .ToList();
            if (candidates.Count == 0)
            {
                problem = "构建后没有新的 buildlayout_*.json（检查 GenerateBuildLayout/BuildLayoutReportFileFormat）。";
                return null;
            }
            string path = candidates[0];
            BuildLayout header = BuildLayout.Open(path, true, false);
            try
            {
                if (header == null)
                {
                    problem = $"新 BuildLayout 打不开：{path}";
                    return null;
                }
                if (header.BuildTarget != EditorUserBuildSettings.activeBuildTarget)
                {
                    problem = $"新 BuildLayout 的平台是 {header.BuildTarget}，不是当前平台。";
                    return null;
                }
                if (header.BuildStart < buildStartedAt.AddSeconds(-BundleDependencyDataSource.BuildStartToleranceSeconds))
                {
                    problem = $"新 BuildLayout 的 BuildStart={header.BuildStart:O} 早于本次构建开始 {buildStartedAt:O}。";
                    return null;
                }
            }
            finally
            {
                header?.Close();
            }
            return path;
        }

        /// <summary>
        /// 额外解析一次 layout，核对指定组是否真的没有 bundle/显式/隐式资产（BuildLayout 会保留空组元数据，
        /// 只看组名会把 IncludeInBuild=false 的 Test 误判成“仍在构建”）。同时记录有 bundle 的组名。
        /// </summary>
        static void InspectGroupContent(string layoutPath, string groupName, out int bundles, out int explicitAssets,
            out int implicitAssets, out string[] groupsWithBundles)
        {
            bundles = explicitAssets = implicitAssets = 0;
            var withBundles = new List<string>();
            BuildLayout layout = null;
            try
            {
                layout = BuildLayout.Open(layoutPath, true, false);
                if (layout == null || !layout.ReadFull())
                    throw new InvalidOperationException($"核对分组时打不开 BuildLayout：{layoutPath}。");
                var groups = new List<BuildLayout.Group>(layout.Groups ?? new List<BuildLayout.Group>());
                if (layout.DefaultGroup != null && !groups.Any(group => ReferenceEquals(group, layout.DefaultGroup)))
                    groups.Add(layout.DefaultGroup);
                foreach (BuildLayout.Group group in groups)
                {
                    if (group == null) continue;
                    int groupBundles = group.Bundles?.Count ?? 0;
                    if (groupBundles > 0 && !withBundles.Contains(group.Name)) withBundles.Add(group.Name);
                    if (!string.Equals(group.Name, groupName, StringComparison.Ordinal)) continue;
                    bundles += groupBundles;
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
                if ((layout.BuiltInBundles?.Count ?? 0) > 0 && !withBundles.Contains(AssetConventions.BuiltInGroup))
                    withBundles.Add(AssetConventions.BuiltInGroup);
            }
            finally
            {
                layout?.Close();
            }
            withBundles.Sort(StringComparer.Ordinal);
            groupsWithBundles = withBundles.ToArray();
        }

        static HashSet<string> ExistingLayoutNames()
        {
            string dir = BuildPaths.Resolve(BuildReportsFolder);
            return Directory.Exists(dir)
                ? new HashSet<string>(Directory.GetFiles(dir, "buildlayout_*.json").Select(Path.GetFileName), StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
        }

        static ProbeResult Fail(ProbeResult result, string evidenceDir, string problem)
        {
            result.Ok = false;
            result.Problem = problem;
            result.Events = _events.Count == 0 ? new[] { problem } : _events.Concat(new[] { problem }).ToArray();
            LogEvent(problem);
            WriteEvidence(result, evidenceDir);
            return result;
        }

        static void AppendProblem(ProbeResult result, string problem)
        {
            result.Problem = string.IsNullOrEmpty(result.Problem) ? problem : result.Problem + "；" + problem;
        }

        static void AppendRestoreProblem(ProbeResult result, string problem)
        {
            result.RestoreProblem = string.IsNullOrEmpty(result.RestoreProblem)
                ? problem
                : result.RestoreProblem + "；" + problem;
        }

        static void CheckRestored(ProbeResult result, string name, string before, string after, string path)
        {
            if (before == after) return;
            string problem = $"{name} 没恢复到构建前（{Short(before)} → {Short(after)}，{path}）。";
            result.RestoreProblem = string.IsNullOrEmpty(result.RestoreProblem)
                ? problem
                : result.RestoreProblem + "；" + problem;
        }

        static string ProfileFingerprint(AddressableAssetSettings settings)
        {
            if (settings == null) return "<no settings>";
            string id = settings.activeProfileId;
            string name = settings.profileSettings.GetProfileName(id);
            return $"{id}/{name};" +
                   $"{AssetConventions.LocalBuildPath}={settings.profileSettings.GetValueByName(id, AssetConventions.LocalBuildPath)};" +
                   $"{AssetConventions.LocalLoadPath}={settings.profileSettings.GetValueByName(id, AssetConventions.LocalLoadPath)};" +
                   $"{AssetConventions.RemoteBuildPath}={settings.profileSettings.GetValueByName(id, AssetConventions.RemoteBuildPath)};" +
                   $"{AssetConventions.RemoteLoadPath}={settings.profileSettings.GetValueByName(id, AssetConventions.RemoteLoadPath)}";
        }

        static void WriteEvidence(ProbeResult result, string evidenceDir)
        {
            Directory.CreateDirectory(evidenceDir);
            File.WriteAllText(Path.Combine(evidenceDir, "probe-result.json"), JsonUtility.ToJson(result, true),
                new UTF8Encoding(true));
            File.WriteAllText(Path.Combine(evidenceDir, "probe.log"), string.Join("\n", result.Events ?? Array.Empty<string>()) + "\n",
                new UTF8Encoding(true));
        }

        static void LogEvent(string message)
        {
            string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}";
            _events.Add(line);
            Debug.Log($"{Tag} {message}");
        }

        static string Short(string hash) =>
            string.IsNullOrEmpty(hash) || hash.Length <= 12 ? hash : hash.Substring(0, 12);

        /// <summary>测试用：按 Probe 的路径解析与 SHA-256 口径核对恢复结果。</summary>
        internal static string HashFileForTest(string path) => HashFile(path);

        static string HashFile(string path)
        {
            string full = BuildPaths.Resolve(path);
            if (!File.Exists(full)) return "<missing>";
            using (var sha = SHA256.Create())
            using (var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                return ToHex(sha.ComputeHash(stream));
        }

        static string HashDirectory(string path)
        {
            string full = BuildPaths.Resolve(path);
            if (!Directory.Exists(full)) return "<missing>";
            using (var sha = SHA256.Create())
            {
                foreach (string file in Directory.GetFiles(full, "*", SearchOption.AllDirectories)
                             .OrderBy(item => item, StringComparer.Ordinal))
                {
                    string relative = Path.GetRelativePath(full, file).Replace('\\', '/');
                    byte[] nameBytes = Encoding.UTF8.GetBytes(relative + "\n");
                    sha.TransformBlock(nameBytes, 0, nameBytes.Length, null, 0);
                    using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        byte[] buffer = new byte[81920];
                        int read;
                        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                            sha.TransformBlock(buffer, 0, read, null, 0);
                    }
                }
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return ToHex(sha.Hash);
            }
        }

        static string ToHex(byte[] bytes)
        {
            var builder = new StringBuilder(bytes.Length * 2);
            foreach (byte value in bytes) builder.Append(value.ToString("x2"));
            return builder.ToString();
        }

        static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (string file in Directory.GetFiles(source))
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), true);
            foreach (string dir in Directory.GetDirectories(source))
                CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
        }

        static string GetPrivateString(object target, string field)
        {
            FieldInfo info = target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic);
            return info?.GetValue(target) as string ?? "";
        }

        static void SetPrivateString(object target, string field, string value)
        {
            FieldInfo info = target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic);
            if (info == null) throw new InvalidOperationException($"找不到字段 {field}。");
            info.SetValue(target, value ?? "");
        }

        static PropertyInfo AutoOpenProperty => typeof(ProjectConfigData).GetProperty(
            "AutoOpenAddressablesReport", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

        static bool GetAutoOpen() => (bool)(AutoOpenProperty?.GetValue(null) ?? false);

        static void SetAutoOpen(bool value) => AutoOpenProperty?.SetValue(null, value);

        static string CommandLineValue(string name)
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int index = 0; index < args.Length - 1; index++)
                if (string.Equals(args[index], name, StringComparison.OrdinalIgnoreCase))
                    return args[index + 1];
            return null;
        }

        sealed class RestoreAction : IDisposable
        {
            Action _action;

            public RestoreAction(Action action) => _action = action;

            public void Dispose()
            {
                _action?.Invoke();
                _action = null;
            }
        }
    }
}
