using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using JunoFramework.Game.HotUpdate;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.Build;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 正反例。
    /// 结果看 [BuildIntegrationCheckTest] 日志（最后一行是 PASS / FAIL 数）。
    /// - M1：产品计划分组是唯一来源；计划外的分组被识别/临时排除并还原。
    /// - M2：update=Resources/None 时即使 IL2CPP，代码清单也是 builtin、不生成热更代码。
    /// - M3：WebGL+Mono、Windows backend 不一致在出包前被拦。
    /// - M4：从项目外 cwd 启动时路径仍按项目根解析。
    /// - M5：产物审计按 backend 选必需文件，Android ABI 跟实际设置走。
    /// - M6：写宏/Android 设置失败会回滚；写后读回不一致也能发现。
    /// </summary>
    public static class BuildIntegrationCheckTest
    {
        const string Tag = "[BuildIntegrationCheckTest]";
        const string TempRoot = "Temp/JunoFramework/BuildIntegrationCheckTest";
        const string BackupRoot = "Backups/Temp/JunoFramework/BuildIntegrationCheckTest";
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
                CheckPathsOutsideCwd();
                CheckPlanGroupsSingleSource();
                CheckUpdateSemantics();
                CheckHotAssemblyDevOnlyFilter();
                CheckBackendRules();
                CheckArtifactRules();
                CheckAndroidManifestConditional();
                CheckDefineRollback();
                CheckAndroidRollback();
                CheckBackupDottedFolder();
            }
            catch (Exception e)
            {
                Fail($"测试自身异常：{e}");
            }
            finally
            {
                BuildPlanScope.DefineFailureForTest = null;
                ProductBuildRunner.AndroidSettingsScope.SetFailureForTest = null;
                Cleanup();
            }
            Debug.Log($"{Tag} 完成：PASS {_pass} / FAIL {_fail}");
            return _fail == 0
                ? $"{Tag} PASS {_pass} / FAIL 0"
                : $"{Tag} PASS {_pass} / FAIL {_fail}；失败：{string.Join("；", _failed)}";
        }

        static void CheckPathsOutsideCwd()
        {
            string before = Directory.GetCurrentDirectory();
            string temp = BuildPaths.Resolve(TempRoot + "/cwd");
            Directory.CreateDirectory(temp);
            string decoySettings = Path.Combine(temp, "ProjectSettings");
            Directory.CreateDirectory(decoySettings);
            File.WriteAllText(Path.Combine(decoySettings, "JunoFrameworkAppUpdate.json"),
                "{\"platforms\":[{\"platform\":\"StandaloneWindows64\",\"minVersion\":\"9.9.9\",\"latestVersion\":\"9.9.9\",\"updateUrl\":\"https://example.test\"}]}");
            try
            {
                Directory.SetCurrentDirectory(temp);
                string resolved = BuildPaths.Resolve("ContentState/example/addressables_content_state.bin");
                Check(resolved == Path.GetFullPath(Path.Combine(BuildPaths.ProjectRoot, "ContentState/example/addressables_content_state.bin")),
                    $"M4 从项目外 cwd 启动时相对路径仍按项目根解析（cwd={temp}）");
                Check(BuildPaths.Relative(resolved) == "ContentState/example/addressables_content_state.bin",
                    "M4 项目内路径显示回项目根相对路径");
                Check(BuildPaths.Exists("Assets/Scripts/Editor/Build/BuildPaths.cs"),
                    "M4 项目外 cwd 下 Exists 仍能找到 Assets 里的文件");

                // 清 PlayerDataCache：显示保持项目相对路径；IO 按项目根解析（相对测试根也走项目根），不是 cwd。
                string projectRootSlash = BuildPaths.ProjectRoot.Replace('\\', '/');
                bool oldSkip = PlayerBuild.SkipClearPlayerDataCacheForTest;
                Action<string> oldBefore = PlayerBuild.BeforeClearPlayerDataCacheForTest;
                string oldRoot = PlayerBuild.PlayerDataCacheRootForTest;
                try
                {
                    PlayerBuild.SkipClearPlayerDataCacheForTest = false;
                    PlayerBuild.PlayerDataCacheRootForTest = null;
                    PlayerBuild.BeforeClearPlayerDataCacheForTest = _ => throw new IOException("probe");
                    bool cleared = PlayerBuild.ClearPlayerDataCache(BuildTarget.StandaloneWindows64, out string cacheProblem);
                    string expectedDisplay = Path.Combine("Library", "PlayerDataCache", "Win64").Replace('\\', '/');
                    Check(!cleared && cacheProblem != null && cacheProblem.Contains(expectedDisplay)
                          && !cacheProblem.Contains(projectRootSlash) && !cacheProblem.Contains(BuildPaths.ProjectRoot),
                        $"显示路径 项目外 cwd 下 ClearPlayerDataCache 的失败提示保持相对 {expectedDisplay}（{cacheProblem}）");

                    string relCacheRoot = BuildPaths.Relative(BuildPaths.Resolve(TempRoot + "/cache-root"));
                    string relCacheDir = relCacheRoot + "/Win64";
                    string fullCacheDir = BuildPaths.Resolve(relCacheDir);
                    Directory.CreateDirectory(fullCacheDir);
                    File.WriteAllText(Path.Combine(fullCacheDir, "stale.bin"), "stale");
                    string hookArg = null;
                    PlayerBuild.BeforeClearPlayerDataCacheForTest = folder => hookArg = folder;
                    PlayerBuild.PlayerDataCacheRootForTest = relCacheRoot;
                    bool clearedRelative = PlayerBuild.ClearPlayerDataCache(BuildTarget.StandaloneWindows64, out string relProblem);
                    Check(clearedRelative && !Directory.Exists(fullCacheDir) && hookArg == relCacheDir,
                        $"M4 项目外 cwd 下 ClearPlayerDataCache 按项目根清相对测试根（cleared={clearedRelative}, problem={relProblem}, hookArg={hookArg}）");
                }
                finally
                {
                    PlayerBuild.SkipClearPlayerDataCacheForTest = oldSkip;
                    PlayerBuild.BeforeClearPlayerDataCacheForTest = oldBefore;
                    PlayerBuild.PlayerDataCacheRootForTest = oldRoot;
                }

                // AppUpdateSettings：读项目根的 ProjectSettings/JunoFrameworkAppUpdate.json，不吃 cwd 下的诱饵文件；写相对目录也落项目根。
                var policy = AppUpdateSettings.PolicyFor(BuildTarget.StandaloneWindows64, out string policyProblem);
                Check(policyProblem == null && string.IsNullOrEmpty(policy.minVersion),
                    $"M4 项目外 cwd 下 AppUpdateSettings.PolicyFor 读项目根配置、不吃 cwd 诱饵（minVersion='{policy.minVersion}', problem={policyProblem}）");
                string relativeRemote = BuildPaths.Relative(BuildPaths.Resolve(TempRoot + "/cwd-remote"));
                string written = AppUpdateSettings.WriteFile(relativeRemote, BuildTarget.StandaloneWindows64);
                Check(File.Exists(BuildPaths.Resolve(relativeRemote + "/app_version.json"))
                      && !File.Exists(Path.Combine(temp, relativeRemote + "/app_version.json")),
                    $"M4 项目外 cwd 下 AppUpdateSettings.WriteFile 写到项目根（返回 {written}）");

                // PatchManifestBuild：远程产物按项目根找，不看 cwd；显示/报告保持相对路径（不出现绝对项目根）。
                var addressable = AddressableAssetSettingsDefaultObject.Settings;
                if (addressable == null)
                {
                    Fail("M4 找不到 Addressables 设置，跳过 PatchManifestBuild 检查");
                }
                else
                {
                    string remote = AppUpdateSettings.RemoteBuildFolder(addressable);
                    string manifestDisplay = PatchManifestBuild.ManifestPathFor(remote);
                    string archive = FindContentStateArchive(addressable) ?? BuildPaths.Relative(BuildPaths.Resolve(TempRoot + "/missing-archive.bin"));
                    if (!File.Exists(BuildPaths.Resolve(manifestDisplay)))
                    {
                        var problems = PatchManifestBuild.Verify(addressable, archive, out _);
                        Check(problems.Count > 0 && problems[0].Contains(manifestDisplay)
                              && !problems[0].Contains(projectRootSlash) && !problems[0].Contains(BuildPaths.ProjectRoot),
                            $"显示路径 项目外 cwd 下 PatchManifestBuild.Verify 的“没有 manifest”提示保持相对 {manifestDisplay}（{problems.FirstOrDefault()}）");
                    }
                    else
                    {
                        var problems = PatchManifestBuild.Verify(addressable, archive, out string summary);
                        bool summaryOk = !string.IsNullOrEmpty(summary) && summary.StartsWith(manifestDisplay + "：", StringComparison.Ordinal)
                                         && !summary.Contains(projectRootSlash) && !summary.Contains(BuildPaths.ProjectRoot);
                        bool summaryUnavailable = string.IsNullOrEmpty(summary);
                        Check(summaryOk || (summaryUnavailable && problems.Count > 0
                                            && !problems.Any(p => p.Contains(projectRootSlash) || p.Contains(BuildPaths.ProjectRoot))),
                            $"显示路径 项目外 cwd 下 PatchManifestBuild.Verify 的 summary 保持相对 {manifestDisplay}（实际 {(summary ?? string.Join(" | ", problems))}）");
                    }

                    string dupRootRel = BuildPaths.Relative(BuildPaths.Resolve(TempRoot + "/dup-bundles"));
                    Directory.CreateDirectory(BuildPaths.Resolve(dupRootRel + "/a"));
                    Directory.CreateDirectory(BuildPaths.Resolve(dupRootRel + "/b"));
                    File.WriteAllBytes(BuildPaths.Resolve(dupRootRel + "/a/x.bundle"), new byte[] { 1 });
                    File.WriteAllBytes(BuildPaths.Resolve(dupRootRel + "/b/x.bundle"), new byte[] { 1 });
                    List<PatchManifest.PatchBundle> dupBundles = null;
                    string dupProblem;
                    try
                    {
                        (dupBundles, dupProblem) = PatchManifestBuild.ResolveBundles(new[] { "x.bundle" }, dupRootRel);
                    }
                    catch (Exception e)
                    {
                        dupProblem = "EXCEPTION: " + e.Message;
                    }
                    Check(dupBundles == null && dupProblem != null && dupProblem.Contains(dupRootRel + "/")
                          && !dupProblem.Contains(projectRootSlash) && !dupProblem.Contains(BuildPaths.ProjectRoot),
                        $"显示路径 项目外 cwd 下 PatchManifestBuild.ResolveBundles 重名包提示保持相对路径（{dupProblem}）");

                    string catalogRel = BuildPaths.Relative(BuildPaths.Resolve(TempRoot + "/read-catalog/catalog_9.9.9.json"));
                    Directory.CreateDirectory(Path.GetDirectoryName(BuildPaths.Resolve(catalogRel)));
                    File.WriteAllText(BuildPaths.Resolve(catalogRel), "{\"m_InternalIds\":[\"http://example.test/a.bundle\"]}");
                    var (relNames, relProblem) = PatchManifestBuild.ReadRemoteBundleNames(catalogRel);
                    Check(relProblem == null && relNames != null && relNames.Count == 1 && relNames[0] == "a.bundle",
                        $"显示路径 项目外 cwd 下 PatchManifestBuild.ReadRemoteBundleNames 按项目根读相对调用路径（{relProblem ?? "ok"}）");
                }

                // CodeBuild.ExtractStripped：裁剪后的随包 DLL 解压到项目根的 Library/JunoFramework/CodeArchive/<target>。
                string archiveDir = BuildPaths.Resolve(TempRoot + "/extract-archive");
                string zipSource = BuildPaths.Resolve(TempRoot + "/extract-zip-src");
                Directory.CreateDirectory(zipSource);
                File.WriteAllText(Path.Combine(zipSource, "dummy.dll"), "dummy");
                Directory.CreateDirectory(archiveDir);
                ZipFile.CreateFromDirectory(zipSource, Path.Combine(archiveDir, "stripped-aot.zip"));
                MethodInfo extract = typeof(CodeBuild).GetMethod("ExtractStripped", BindingFlags.NonPublic | BindingFlags.Static);
                BuildTarget probeTarget = (BuildTarget)999001;
                string extracted = null;
                try
                {
                    extracted = extract != null ? (string)extract.Invoke(null, new object[] { archiveDir, probeTarget }) : null;
                    string expectedCodeArchive = BuildPaths.Resolve($"Library/JunoFramework/CodeArchive/{probeTarget}");
                    Check(extract != null && extracted == expectedCodeArchive && File.Exists(Path.Combine(expectedCodeArchive, "dummy.dll")),
                        $"M4 项目外 cwd 下 CodeBuild.ExtractStripped 解压到项目根的 Library/JunoFramework/CodeArchive/{probeTarget}（实际 {extracted}）");
                }
                finally
                {
                    if (!string.IsNullOrEmpty(extracted) && Directory.Exists(extracted)) Directory.Delete(extracted, true);
                }

                // 文本表缓存与源文件哈希：按项目根读，哈希键保持项目相对路径。
                TextTableCache.Invalidate();
                Check(string.IsNullOrEmpty(TextTableCache.Error),
                    $"M4 项目外 cwd 下 TextTableCache 读到项目根的文本表（{TextTableCache.Error}）");
                var tableHashes = TableConverter.SourceHashes();
                Check(tableHashes.Count > 0 && tableHashes.Keys.Any(k => k.StartsWith("Tables/", StringComparison.Ordinal))
                      && tableHashes.Keys.All(k => k.StartsWith("Tables/", StringComparison.Ordinal) || k == AssetConventions.LubanDll),
                    $"M4 项目外 cwd 下 TableConverter.SourceHashes 按项目根读 Tables/ 和 Luban.dll（{tableHashes.Count} 个，键保持项目相对）");
                var protoHashes = ProtocolPipeline.SourceHashes();
                Check(protoHashes.Count > 0 && protoHashes.Keys.Any(k => k.StartsWith("Protocol/", StringComparison.Ordinal))
                      && protoHashes.Keys.All(k => k.StartsWith("Protocol/", StringComparison.Ordinal) || k == ProtocolPipeline.ProtocPath),
                    $"M4 项目外 cwd 下 ProtocolPipeline.SourceHashes 按项目根读 Protocol/ 和 protoc（{protoHashes.Count} 个，键保持项目相对）");

                // 显示路径：错误文本/回滚提示保持相对显示（IO 走项目根，但显示不出现绝对项目根）。
                var protoMissing = ProtocolPipeline.Run("Protocol-missing-display",
                    BuildPaths.Relative(BuildPaths.Resolve(TempRoot + "/proto-work")), new HashSet<string>());
                Check(protoMissing.Errors.Count == 1 && protoMissing.Errors[0] == "找不到协议目录 Protocol-missing-display",
                    $"显示路径 项目外 cwd 下 ProtocolPipeline 错误文本保持调用方传入的相对路径（{protoMissing.Errors.FirstOrDefault()}）");

                string rbDir = TempRoot + "/m1-rollback";
                string rbFile = rbDir + "/out/New.txt";
                var rbChanges = new List<string>();
                var rbTransaction = new ContentFileTransaction(rbDir + "/staging", rbDir + "/backup");
                TableConverter.PlanFile(rbTransaction, rbFile, new byte[] { 1, 2 }, rbChanges);
                rbTransaction.Stage();
                rbTransaction.Apply();
                string rollbackProblem;
                Action<string> oldRestore = TableConverter.BeforeRestoreForTest;
                try
                {
                    TableConverter.BeforeRestoreForTest = _ => throw new IOException("boom");
                    rollbackProblem = rbTransaction.Rollback();
                }
                finally
                {
                    TableConverter.BeforeRestoreForTest = oldRestore;
                }
                Check(rollbackProblem != null && rollbackProblem.Contains(rbDir + "/backup") && rollbackProblem.Contains(rbFile)
                      && !rollbackProblem.Contains(projectRootSlash) && !rollbackProblem.Contains(BuildPaths.ProjectRoot),
                    $"显示路径 项目外 cwd 下 TableConverter 回滚提示保持相对路径（{rollbackProblem}）");
            }
            finally
            {
                Directory.SetCurrentDirectory(before);
            }
        }

        static string FindContentStateArchive(AddressableAssetSettings settings)
        {
            string target = EditorUserBuildSettings.activeBuildTarget.ToString();
            string profile = settings.profileSettings.GetProfileName(settings.activeProfileId);
            string root = BuildPaths.Resolve("ContentState/" + target + "/" + profile);
            if (!Directory.Exists(root)) return null;
            string version = PlayerSettings.bundleVersion;
            foreach (string dir in Directory.GetDirectories(root).OrderBy(d => d, StringComparer.Ordinal))
            {
                string candidate = Path.Combine(dir, version, AssetConventions.ContentStateFileName);
                if (File.Exists(candidate)) return candidate;
            }
            return null;
        }

        static void CheckPlanGroupsSingleSource()
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
            {
                Fail("M1 找不到 Addressables 设置，跳过分组检查");
                return;
            }
            var usable = settings.groups
                .Where(g => g != null && g.GetSchema<BundledAssetGroupSchema>() != null &&
                            g.GetSchema<ContentUpdateGroupSchema>() != null)
                .ToList();
            if (usable.Count < 2)
            {
                Fail("M1 可用的 Addressables 分组少于 2 个，无法构造计划内/外对照");
                return;
            }
            string local = usable[0].Name;
            string resident = usable[1].Name;
            var groups = new BuildPlanGroups
            {
                Local = new List<string> { local },
                Resident = new List<string> { resident },
                OnDemand = new List<string>(),
            };

            var standalone = ContentDistribution.Plan(settings, AssetConventions.DistributionMode.Standalone, groups);
            Check(standalone.Count == 2 && standalone.All(p => p.Group.Name == local || p.Group.Name == resident),
                "M1 产品路径只取计划内分组（不构建全部 settings.groups）");
            Check(standalone.All(p => p.InPackage),
                "M1 单机式下计划内 local/resident 都进包");
            var mobile = ContentDistribution.Plan(settings, AssetConventions.DistributionMode.Mobile, groups);
            Check(mobile.Single(p => p.Group.Name == local).InPackage &&
                  mobile.Single(p => p.Group.Name == resident).InPackage,
                "M1 移动式下 local/resident 进包");
            var web = ContentDistribution.Plan(settings, AssetConventions.DistributionMode.Web, groups);
            Check(web.Single(p => p.Group.Name == local).InPackage &&
                  !web.Single(p => p.Group.Name == resident).InPackage,
                "M1 网页式下只有 local 进包，resident 远程");
            // 计划外分组用确定的探针计划构造：只把 local 放进计划，resident 一定在计划外。
            // 不依赖项目当前恰好有计划外分组，配置变化时也不会把"未测试"计成 PASS（G6-S7）。
            var outsideProbe = new BuildPlanGroups
            {
                Local = new List<string> { local },
                Resident = new List<string>(),
                OnDemand = new List<string>(),
            };
            List<string> outside = ContentDistribution.OutsidePlan(settings, outsideProbe);
            Check(outside.Contains(resident),
                $"M1 计划外分组被识别出来（探针计划只含 {local}；计划外：{string.Join("、", outside)}）");

            Check(ContentDistribution.Check(settings, EditorUserBuildSettings.activeBuildTarget,
                    AssetConventions.DistributionMode.Standalone, groups, out string problem),
                $"M1 计划内分组齐全时 Check 通过{(problem != null ? "：" + problem : "")}");
            var renamed = new BuildPlanGroups
            {
                Local = new List<string> { local + "_renamed" },
                Resident = new List<string>(),
                OnDemand = new List<string>(),
            };
            Check(!ContentDistribution.Check(settings, EditorUserBuildSettings.activeBuildTarget,
                      AssetConventions.DistributionMode.Standalone, renamed, out string missing) &&
                  missing != null && missing.Contains("_renamed"),
                "M1 分组改名/删除（计划名不存在）被 Check 拦下");

            // 临时排除/还原用同一个探针计划：resident 必须被排除，Dispose 后回到进入 scope 时的值。
            // 进入前若它本来不参与构建，先临时置 true，让"排除"有可观察的变化；原值在 finally 恢复。
            var outsideGroup = usable.First(g => g.Name == resident);
            var outsideSchema = outsideGroup.GetSchema<BundledAssetGroupSchema>();
            bool before = outsideSchema.IncludeInBuild;
            try
            {
                if (!before) outsideSchema.IncludeInBuild = true;
                bool entry = outsideSchema.IncludeInBuild;
                using (AddressablesBuild.ExcludeGroupsNotInPlan(settings, outsideProbe))
                    Check(!outsideSchema.IncludeInBuild,
                        $"M1 计划外分组 {outsideGroup.Name} 构建期间 IncludeInBuild=false");
                Check(outsideSchema.IncludeInBuild == entry,
                    $"M1 计划外分组 {outsideGroup.Name} 构建后 IncludeInBuild 还原到进入 scope 时的 {entry}");
            }
            finally
            {
                if (outsideSchema.IncludeInBuild != before)
                {
                    outsideSchema.IncludeInBuild = before;
                    EditorUtility.SetDirty(outsideSchema);
                    AssetDatabase.SaveAssets();
                }
            }
        }

        static void CheckUpdateSemantics()
        {
            var resources = Plan("Android", "IL2CPP", BuildPlanScope.UpdateResources);
            var code = Plan("Android", "IL2CPP", BuildPlanScope.UpdateCodeAndResources);
            var none = Plan("StandaloneWindows64", "Mono", BuildPlanScope.UpdateNone);
            Check(CodeBuild.CodeHotUpdatableForPlan(resources) == false,
                "M2 Resources+IL2CPP 不允许代码热更");
            Check(CodeBuild.CodeHotUpdatableForPlan(code) == true,
                "M2 CodeAndResources 允许代码热更");
            Check(CodeBuild.CodeHotUpdatableForPlan(none) == false,
                "M2 None 不允许代码热更");
            Check(CodeBuild.CodeBuiltinForPlan(resources, BuildTarget.Android),
                "M2 Resources+IL2CPP 代码清单 builtin=true（随包，不生成热更 DLL）");
            Check(!CodeBuild.CodeBuiltinForPlan(code, BuildTarget.Android),
                "M2 CodeAndResources 代码清单 builtin=false（从 Code 分组加载）");
            Check(CodeBuild.CodeBuiltinForPlan(null, BuildTarget.StandaloneWindows64),
                "M2 旧入口无计划时 Windows Mono 仍 builtin=true");
        }

        static void CheckBackendRules()
        {
            Check(ProductBuildRunner.BackendProblem("Mono", BuildTarget.WebGL, "IL2CPP") != null,
                "M3 WebGL+Mono 被拦（即使当前设置是 IL2CPP）");
            Check(ProductBuildRunner.BackendProblem("IL2CPP", BuildTarget.WebGL, "IL2CPP") == null,
                "M3 WebGL+IL2CPP 通过");
            Check(ProductBuildRunner.BackendProblem("Mono", BuildTarget.StandaloneWindows64, "IL2CPP") != null,
                "M3 Windows 计划 Mono、实际 IL2CPP 被拦");
            Check(ProductBuildRunner.BackendProblem("IL2CPP", BuildTarget.StandaloneWindows64, "Mono") != null,
                "M3 Windows 计划 IL2CPP、实际 Mono 被拦");
            Check(ProductBuildRunner.BackendProblem("Mono", BuildTarget.StandaloneWindows64, "Mono") == null,
                "M3 Windows 计划/实际 Mono 通过");
            Check(ModuleResolver.UnsupportedBackendProblem(BuildTarget.WebGL, "Mono") != null,
                "M5 Resolver 拒绝 WebGL+Mono");
            Check(ModuleResolver.UnsupportedBackendProblem(BuildTarget.WebGL, "IL2CPP") == null,
                "M5 Resolver 接受 WebGL+IL2CPP");
        }

        static void CheckArtifactRules()
        {
            var arm64 = BuildArtifactAudit.AndroidAbis(AndroidArchitecture.ARM64);
            Check(arm64.SequenceEqual(new[] { "arm64-v8a" }), "M5 Android ARM64 → arm64-v8a");
            var both = BuildArtifactAudit.AndroidAbis(AndroidArchitecture.ARMv7 | AndroidArchitecture.ARM64);
            Check(both.Contains("armeabi-v7a") && both.Contains("arm64-v8a"),
                "M5 Android ARMv7+ARM64 两个 ABI 都要求");
            var monoLibs = BuildArtifactAudit.RequiredAndroidLibraries("Mono", "arm64-v8a");
            Check(monoLibs.Any(lib => lib.EndsWith("libmonobdwgc")) && !monoLibs.Contains("lib/arm64-v8a/libil2cpp.so"),
                "M5 Android Mono 要求 libmonobdwgc，不要求 libil2cpp");
            Check(BuildArtifactAudit.AndroidLibraryPresent(
                    new[] { "lib/arm64-v8a/libmonobdwgc-2.0.so" },
                    "lib/arm64-v8a/libmonobdwgc"),
                "M5 libmonobdwgc 带版本后缀也能认出来");
            var il2cppLibs = BuildArtifactAudit.RequiredAndroidLibraries("IL2CPP", "arm64-v8a");
            Check(il2cppLibs.Contains("lib/arm64-v8a/libil2cpp.so") &&
                  !il2cppLibs.Any(lib => lib.EndsWith("libmonobdwgc")),
                "M5 Android IL2CPP 要求 libil2cpp，不要求 libmonobdwgc");

            string root = BuildPaths.Resolve(TempRoot + "/windows");
            try
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
                Directory.CreateDirectory(root);
                string exe = Path.Combine(root, "Test.exe");
                File.WriteAllBytes(exe, new byte[] { 1 });
                File.WriteAllBytes(Path.Combine(root, "UnityPlayer.dll"), new byte[] { 2 });
                string data = Path.Combine(root, "Test_Data");
                Directory.CreateDirectory(data);
                string managed = Path.Combine(data, "Managed");
                Directory.CreateDirectory(managed);
                File.WriteAllText(Path.Combine(managed, "x.dll"), "x");
                var mono = Plan("StandaloneWindows64", "Mono", BuildPlanScope.UpdateNone);
                Check(BuildArtifactAudit.Audit(BuildTarget.StandaloneWindows64, exe, mono,
                        out _, out _, out var monoProblems),
                    $"M5 Windows Mono 产物（有 Managed/）审计通过{(monoProblems.Count > 0 ? "：" + string.Join("；", monoProblems) : "")}");
                Directory.Delete(managed, true);
                Check(!BuildArtifactAudit.Audit(BuildTarget.StandaloneWindows64, exe, mono,
                        out _, out _, out _),
                    "M5 Windows Mono 缺 Managed/ 被审计判失败");

                File.WriteAllText(Path.Combine(root, "GameAssembly.dll"), "il2cpp");
                var il2cpp = Plan("StandaloneWindows64", "IL2CPP", BuildPlanScope.UpdateResources);
                Check(BuildArtifactAudit.Audit(BuildTarget.StandaloneWindows64, exe, il2cpp,
                        out _, out _, out var il2cppProblems),
                    $"M5 Windows IL2CPP 产物（GameAssembly.dll、无 Managed/）审计通过{(il2cppProblems.Count > 0 ? "：" + string.Join("；", il2cppProblems) : "")}");
                Directory.CreateDirectory(managed);
                File.WriteAllText(Path.Combine(managed, "x.dll"), "x");
                Check(!BuildArtifactAudit.Audit(BuildTarget.StandaloneWindows64, exe, il2cpp,
                        out _, out _, out _),
                    "M5 Windows IL2CPP 包里出现 Managed/ 被审计判失败");
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        /// <summary>
        /// A5：Android 合并清单的三项原生检查按模块 owner 条件化（plan §4.2/§10.1）。
        /// game-native 启用时缺任一项报 MOD-NATIVE；同样清单在 game-native 关闭时跳过（不是把检查删掉）。
        /// 纯数据，不依赖 Android 真机/构建。
        /// </summary>
        static void CheckAndroidManifestConditional()
        {
            var nativePlan = Plan("Android", "Mono", BuildPlanScope.UpdateResources);
            nativePlan.Modules = new BuildPlanModules { Enabled = new List<string> { "core", "game-native" } };
            var adsPlan = Plan("Android", "Mono", BuildPlanScope.UpdateResources);
            adsPlan.Modules = new BuildPlanModules { Enabled = new List<string> { "core", "game-ads" } };
            const string missing = "<manifest package=\"check.test\" />";
            const string complete =
                "<activity android:name=\"com.junoframework.sdk.JunoFrameworkSdkActivity\" />" +
                "<uses-permission android:name=\"android.permission.INTERNET\" />" +
                "<application android:networkSecurityConfig=\"@xml/network_security_config\">";

            Check(BuildArtifactAudit.RequiresNativeAndroidChecks(nativePlan) &&
                  !BuildArtifactAudit.RequiresNativeAndroidChecks(adsPlan),
                "A5 审计条件化：只有启用 game-native 的计划才要求 Android 原生三项");

            string nativeProblem = BuildArtifactAudit.NativeAndroidManifestProblem(nativePlan, missing, "check-test");
            Check(nativeProblem != null && nativeProblem.StartsWith("MOD-NATIVE") &&
                  nativeProblem.Contains("JunoFrameworkSdkActivity") && nativeProblem.Contains("INTERNET 权限") &&
                  nativeProblem.Contains("networkSecurityConfig"),
                "反例 3：game-native 启用 + 合并清单缺三项 → MOD-NATIVE（三项齐全）");

            Check(BuildArtifactAudit.NativeAndroidManifestProblem(adsPlan, missing, "check-test") == null,
                "反例 4：game-native 关闭 + 同样清单 → 不报三项（检查被条件化，不是删掉）");

            Check(BuildArtifactAudit.NativeAndroidManifestProblem(nativePlan, complete, "check-test") == null,
                "正例：game-native 启用且三项都在 → 0 issue");

            Check(AndroidBackKeyBuild.IncludeSdkLibraryForPlan(nativePlan) &&
                  !AndroidBackKeyBuild.IncludeSdkLibraryForPlan(adsPlan) &&
                  AndroidBackKeyBuild.IncludeSdkLibraryForPlan(null),
                "A5 原生库条件化：只有启用 game-native 的 Android 包带 JunoFrameworkSdk.androidlib，旧入口（无计划）保持带上");

            Check(ProductBuildRunner.AndroidSettingsScope.ArchitecturesForBackend("Mono") == AndroidArchitecture.ARMv7 &&
                  ProductBuildRunner.AndroidSettingsScope.ArchitecturesForBackend("IL2CPP") == AndroidArchitecture.ARM64,
                "A5 Android Mono 选 ARMv7（Unity 2022.3 Mono 只有 armeabi-v7a），IL2CPP 选 ARM64");
        }

        /// <summary>
        /// BuildPlanScope.HotAssembliesForBuild 直接按 plan.hotOrder 过滤 DevOnly。
        /// 正例：开发包（development=true）包含 DevOnly；反例：正式包（false）不包含。
        /// </summary>
        static void CheckHotAssemblyDevOnlyFilter()
        {
            var target = EditorUserBuildSettings.activeBuildTarget;
            var plan = Plan(target.ToString(), "Mono", BuildPlanScope.UpdateNone);
            plan.HotUpdate = new BuildPlanHotUpdate
            {
                HotOrder = new List<BuildPlanHotEntry>
                {
                    new BuildPlanHotEntry { Name = "Integration.Hot", DevOnly = false },
                    new BuildPlanHotEntry { Name = "Integration.DevHot", DevOnly = true },
                },
            };
            var scope = BuildPlanScope.Enter(plan, false, false, null, out string problem);
            Check(scope != null, $"A-4 hotOrder：进入产品 scope{(problem != null ? "：" + problem : "")}");
            if (scope == null) return;
            try
            {
                var release = BuildPlanScope.HotAssembliesForBuild(false);
                var development = BuildPlanScope.HotAssembliesForBuild(true);
                Check(release.SequenceEqual(new[] { "Integration.Hot" }),
                    $"A-4 hotOrder 反例：正式包只含非 DevOnly（{string.Join(", ", release)}）");
                Check(development.SequenceEqual(new[] { "Integration.Hot", "Integration.DevHot" }),
                    $"A-4 hotOrder 正例：开发包按计划顺序含 DevOnly（{string.Join(", ", development)}）");
            }
            finally
            {
                scope.Dispose();
            }
            Check(BuildPlanScope.Current == null, "A-4 hotOrder：scope 释放后 Current 为空");
        }

        static void CheckDefineRollback()
        {
            var target = EditorUserBuildSettings.activeBuildTarget;
            var named = NamedBuildTarget.FromBuildTargetGroup(BuildPipeline.GetBuildTargetGroup(target));
            string before = PlayerSettings.GetScriptingDefineSymbols(named) ?? "";
            string define = "JUNOFRAMEWORK_PRODUCT_INTEGRATION_CHECK_" + DateTime.UtcNow.Ticks;
            var plan = Plan(target.ToString(), "Mono", BuildPlanScope.UpdateNone);
            plan.Defines = new List<string> { define };
            try
            {
                BuildPlanScope.DefineFailureForTest = step =>
                {
                    if (step == 1) throw new InvalidOperationException("模拟写后读回失败");
                };
                var failedAfterWrite = BuildPlanScope.Enter(plan, false, false, null, out string problemAfterWrite);
                Check(failedAfterWrite == null && problemAfterWrite != null && problemAfterWrite.Contains("模拟写后读回失败"),
                    "M6 写宏后读回失败时 Enter 返回失败");
                Check((PlayerSettings.GetScriptingDefineSymbols(named) ?? "") == before,
                    "M6 写宏后读回失败已还原 PlayerSettings 宏");

                BuildPlanScope.DefineFailureForTest = step =>
                {
                    if (step == 0) throw new InvalidOperationException("模拟写前失败");
                };
                var failedBeforeWrite = BuildPlanScope.Enter(plan, false, false, null, out string problemBeforeWrite);
                Check(failedBeforeWrite == null && problemBeforeWrite != null && problemBeforeWrite.Contains("模拟写前失败"),
                    "M6 写宏前失败时 Enter 返回失败");
                Check((PlayerSettings.GetScriptingDefineSymbols(named) ?? "") == before,
                    "M6 写宏前失败后 PlayerSettings 宏不变");

                BuildPlanScope.DefineFailureForTest = null;
                var ok = BuildPlanScope.Enter(plan, false, false, null, out string okProblem);
                Check(ok != null, $"M6 正常进入 scope{(okProblem != null ? "：" + okProblem : "")}");
                if (ok != null)
                {
                    Check((PlayerSettings.GetScriptingDefineSymbols(named) ?? "").Contains(define),
                        "M6 正常进入 scope 写入产品宏");
                    ok.Dispose();
                    Check((PlayerSettings.GetScriptingDefineSymbols(named) ?? "") == before,
                        "M6 Dispose 后 PlayerSettings 宏恢复");
                }
            }
            finally
            {
                BuildPlanScope.DefineFailureForTest = null;
            }
        }

        sealed class FakeAndroidStore : ProductBuildRunner.IAndroidSettingsStore
        {
            ScriptingImplementation _backend;
            AndroidArchitecture _architectures;
            bool _appBundle;

            public bool IgnoreWrites;
            public ScriptingImplementation Backend
            {
                get => _backend;
                set { if (!IgnoreWrites) _backend = value; }
            }
            public AndroidArchitecture Architectures
            {
                get => _architectures;
                set { if (!IgnoreWrites) _architectures = value; }
            }
            public bool BuildAppBundle
            {
                get => _appBundle;
                set { if (!IgnoreWrites) _appBundle = value; }
            }

            public FakeAndroidStore(ScriptingImplementation backend, AndroidArchitecture architectures, bool appBundle)
            {
                _backend = backend;
                _architectures = architectures;
                _appBundle = appBundle;
            }
        }

        static void CheckAndroidRollback()
        {
            var plan = Plan("Android", "IL2CPP", BuildPlanScope.UpdateResources);
            var store = new FakeAndroidStore(ScriptingImplementation.Mono2x, AndroidArchitecture.ARMv7, true);
            try
            {
                ProductBuildRunner.AndroidSettingsScope.SetFailureForTest = step =>
                {
                    if (step == 1) throw new InvalidOperationException("模拟设架构失败");
                };
                var report = new ResolutionReport();
                var failed = ProductBuildRunner.AndroidSettingsScope.ApplyIfNeeded(BuildTarget.Android, plan, report, store);
                Check(failed == null && report.HasErrors, "M6 Android setter 间异常时 scope 返回失败");
                Check(store.Backend == ScriptingImplementation.Mono2x &&
                      store.Architectures == AndroidArchitecture.ARMv7 && store.BuildAppBundle,
                    "M6 Android 已改的 backend 在异常后立即逆序还原（三项都回快照）");

                ProductBuildRunner.AndroidSettingsScope.SetFailureForTest = null;
                var ignoring = new FakeAndroidStore(ScriptingImplementation.Mono2x, AndroidArchitecture.ARMv7, true)
                {
                    IgnoreWrites = true,
                };
                var readbackReport = new ResolutionReport();
                var readback = ProductBuildRunner.AndroidSettingsScope.ApplyIfNeeded(BuildTarget.Android, plan,
                    readbackReport, ignoring);
                Check(readback != null && readbackReport.HasErrors,
                    "M6 Android 写后读回不是期望值时报告错误（R4 三项都核对）");
                Check(readbackReport.Errors.Any(issue => issue.RuleId == ProductBuildRunner.BackendRule) &&
                      readbackReport.Errors.Any(issue => issue.RuleId == "BUILD-ANDROID-ARCH") &&
                      readbackReport.Errors.Any(issue => issue.RuleId == "BUILD-ANDROID-BUNDLE"),
                    "M6 Android backend/架构/APK 三项读回失败都有明确规则 ID");
                readback?.Dispose();
            }
            finally
            {
                ProductBuildRunner.AndroidSettingsScope.SetFailureForTest = null;
            }
        }

        static void CheckBackupDottedFolder()
        {
            string source = BuildPaths.Resolve(TempRoot + "/dotted/Builds/v1.0/Release");
            string backup = BuildPaths.Resolve(BackupRoot + "/dotted/Builds/v1.0/Release");
            try
            {
                if (Directory.Exists(source)) Directory.Delete(source, true);
                if (Directory.Exists(backup)) Directory.Delete(backup, true);
                Directory.CreateDirectory(source);
                File.WriteAllText(Path.Combine(source, "a.txt"), "x");
                string message = BuildBackups.BackupPlayer(source, isFolder: true);
                Check(message != null && Directory.Exists(backup),
                    "M4/R9 带点的目录按目录备份（不靠 Path.HasExtension 猜）");
                Check(!Directory.Exists(source), "R9 备份后原目录已挪走");
            }
            finally
            {
                if (Directory.Exists(backup)) Directory.Delete(backup, true);
            }
        }

        static BuildPlan Plan(string platform, string backend, string update) => new BuildPlan
        {
            PlanKind = BuildPlan.ProductKind,
            Product = new BuildPlanProduct
            {
                Id = "integration-check",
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
                string backup = BuildPaths.Resolve(BackupRoot);
                if (Directory.Exists(backup)) Directory.Delete(backup, true);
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
}
