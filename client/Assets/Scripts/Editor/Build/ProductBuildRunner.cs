using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.HostingServices;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace JunoFramework.EditorTools
{
    /// <summary>产品构建/补丁的输入（菜单和 batchmode CLI 共用）。</summary>
    public sealed class ProductBuildOptions
    {
        public string ProductId;
        public BuildTarget? ExpectedBuildTarget;
        public bool Development;
        public bool LocalTest;
        public string Output;
        public string PlanOut;
        public string RawOut;
        public string ReportOut;
        public ModuleResolveOptions ResolveOptions;
    }

    /// <summary>产品构建/补丁的结果：CLI 报告和菜单日志都从这里取。</summary>
    public sealed class ProductBuildResult
    {
        public string Operation = "build";
        public string ProductId;
        public bool Ok;
        public int ExitCode => Ok ? 0 : 1;
        public BuildPlan Plan;
        public BuildReport BuildReport;
        public string OutputPath;
        public string PlanPath;
        public string RawPath;
        public string ReportPath;
        public string BaselineDir;
        public string ArtifactManifestPath;
        public string PatchManifestPath;
        public double DurationSeconds;
        public List<BuildArtifactAudit.Artifact> Artifacts = new List<BuildArtifactAudit.Artifact>();
        public ResolutionReport Report = new ResolutionReport();
    }

    /// <summary>
    /// 产品构建编排（菜单 + batchmode CLI，plan §4.2）。
    /// 解析产品 → 校验 Unity 活动平台 == plan.Product.Platform（不等 MOD-BUILD-TARGET 即停，不跑 Preflight/Addressables/CodeBuild）
    /// → 写 raw/plan → 进入 BuildPlanScope（拒绝并发）→ Android 设置单所有者快照/还原 → PlayerBuild.Build（唯一编排者）
    /// → 产物基本完整性/清单 → 还原并核对。失败时删除 stale plan/raw，只留 status=failed 的报告。
    /// .Patch 用 BuildLocalRelease 留下的基线（或已有 Production 存档）跑 AddressablesBuild.ContentUpdate；
    /// 子命令只有 Build/Patch；不提供 .Preflight（完整 Preflight 只在 PlayerBuild.Build 内跑）。
    /// </summary>
    public static class ProductBuildRunner
    {
        public const string BaselineRoot = "Library/JunoFramework/Baselines";

        /// <summary>产品计划的 scriptingBackend 与实际 Unity 设置不一致。</summary>
        internal const string BackendRule = "BUILD-BACKEND";

        public static ProductBuildResult Build(ProductBuildOptions options) => Run(options, patch: false);
        public static ProductBuildResult Patch(ProductBuildOptions options) => Run(options, patch: true);

        static ProductBuildResult Run(ProductBuildOptions options, bool patch)
        {
            var watch = Stopwatch.StartNew();
            var result = new ProductBuildResult
            {
                Operation = patch ? "patch" : "build",
                ProductId = options?.ProductId,
                PlanPath = options?.PlanOut,
                RawPath = options?.RawOut,
                ReportPath = options?.ReportOut,
            };
            try
            {
                RunCore(options ?? new ProductBuildOptions(), patch, result);
            }
            catch (Exception e)
            {
                result.Report.AddError("BUILD-EXCEPTION", $"产品{(patch ? "补丁" : "构建")}出现未捕获异常：{e}");
            }
            result.DurationSeconds = watch.Elapsed.TotalSeconds;
            result.Ok = result.Ok && !result.Report.HasErrors;
            if (!result.Ok) DeleteOutputs(options);
            LogResult(result);
            return result;
        }

        static void RunCore(ProductBuildOptions options, bool patch, ProductBuildResult result)
        {
            // N3：每次构建/补丁开始先清掉上一次的 CodeBuild 恢复结果，校验早退时不会把旧问题带进这次报告。
            CodeBuild.ClearLastRestoreProblem();
            if (!Validate(options, patch, result)) return;

            DeleteOutputs(options);
            ResolutionResult resolution;
            try
            {
                var resolveOptions = Clone(options.ResolveOptions);
                resolveOptions.ExpectedBuildTarget = options.ExpectedBuildTarget;
                resolution = ModuleResolver.ResolveProduct(options.ProductId, resolveOptions);
            }
            catch (Exception e)
            {
                result.Report.AddError("MOD-SCHEMA", $"解析产品 {options.ProductId} 时出现异常：{e.Message}");
                return;
            }
            CopyIssues(resolution.Report, result.Report);
            if (!resolution.Ok || resolution.Plan == null)
            {
                result.Report.AddError("MOD-PRODUCT-MISSING", $"产品 {options.ProductId} 解析失败，不能构建。");
                return;
            }
            var plan = resolution.Plan;
            result.Plan = plan;
            if (!plan.IsProduct || plan.Product == null)
            {
                result.Report.AddError("MOD-PRODUCT-MISSING", $"{plan.PlanKind} 不是产品计划，不能出包（editor-all 是 Editor 合成 profile）。");
                return;
            }
            if (!BuildPlanScope.TryParseTarget(plan.Product.Platform, out BuildTarget target))
            {
                result.Report.AddError(ResolutionRules.BuildTarget,
                    $"产品 {plan.Product.Id} 的 platform \"{plan.Product.Platform}\" 不是有效 BuildTarget。");
                return;
            }
            if (options.ExpectedBuildTarget.HasValue && options.ExpectedBuildTarget.Value != target)
            {
                result.Report.AddError(ResolutionRules.BuildTarget,
                    $"产品 {plan.Product.Id} 的平台是 {target}，命令给的 -buildTarget 是 {options.ExpectedBuildTarget.Value}；两者必须相等。");
                return;
            }
            var active = EditorUserBuildSettings.activeBuildTarget;
            if (active != target)
            {
                result.Report.AddError(ResolutionRules.BuildTarget,
                    $"产品 {plan.Product.Id} 的平台是 {target}，Unity 活动平台是 {active}；" +
                    $"先切换平台（{JunoFrameworkTools.SwitchMenuFor(target)}），等导入/编译结束再构建。runner 不自动切平台，也不在错误平台跑检查/构建。");
                return;
            }
            if (patch && options.Development)
            {
                result.Report.AddError("BUILD-PATCH-DEVELOPMENT", "补丁构建（ContentUpdate）只对正式包；不能带 -development。");
                return;
            }
            // 产品计划声明的 backend 必须和实际 Unity 设置一致，且要在写 plan / Preflight / Addressables / CodeBuild 之前停。
            // Android 的 backend 由 runner 的单所有者 scope 设置，设置后再核对；Windows/WebGL 这里先核对（WebGL 只能是 IL2CPP）。
            string actualBackend = target == BuildTarget.Android
                ? null
                : BackendName(PlayerSettings.GetScriptingBackend(
                    NamedBuildTarget.FromBuildTargetGroup(BuildPipeline.GetBuildTargetGroup(target))));
            string backendProblem = BackendProblem(plan.Product.ScriptingBackend, target, actualBackend);
            if (backendProblem != null)
            {
                result.Report.AddError(BackendRule, backendProblem);
                return;
            }

            // 先写 raw/canonical：解析成功且平台/后端检查通过后才算有效的构建输入。
            try
            {
                if (!string.IsNullOrWhiteSpace(options.RawOut))
                    ProductBuildCli.WriteAtomic(options.RawOut, resolution.RawPlan.ToJson());
                if (!string.IsNullOrWhiteSpace(options.PlanOut))
                    ProductBuildCli.WriteAtomic(options.PlanOut, plan.ToJson());
            }
            catch (Exception e)
            {
                result.Report.AddError("BUILD-PLAN-WRITE", $"写 raw/plan 失败：{e.Message}");
                return;
            }

            BuildPlanScope scope = null;
            AndroidSettingsScope android = null;
            AddressablesHostingScope hosting = null;
            try
            {
                // N1：把这次产品构建实际使用的 modulesPath/projectRoot 注入检查上下文（BuildCheckContext/构建期能力检查）。
                BuildCheckContext.PushProductResolveOptions(options.ResolveOptions);
                scope = BuildPlanScope.Enter(plan, options.Development, options.LocalTest, options.Output,
                    out string scopeProblem, out string scopeRuleId);
                if (scope == null)
                {
                    // plan §4.11：development 白名单失败用 BUILD-DEV-FULL-ONLY（唯一执行点在 BuildPlanScope），
                    // 其它 scope 失败仍是统一的 BUILD-SCOPE。
                    result.Report.AddError(string.IsNullOrEmpty(scopeRuleId) ? "BUILD-SCOPE" : scopeRuleId,
                        scopeProblem ?? "进入 BuildPlanScope 失败。");
                    return;
                }
                LogPlan(scope);
                // Android 的 backend/ARM64/buildAppBundle 由 runner 单所有者快照/设置/还原（原 EnsureAndroidSettings 收进来）。
                android = AndroidSettingsScope.ApplyIfNeeded(target, plan, result.Report);
                // Addressables 在 profile/分组变化时会按当前 profile 重算 Hosting Service 目录并落盘；
                // 这不是产品计划的一部分，构建/补丁结束必须还原（E-11 状态回基线）。
                hosting = AddressablesHostingScope.Capture();
                if (result.Report.HasErrors) return;
                if (patch) RunPatch(options, scope, result);
                else RunBuild(options, scope, result);
            }
            finally
            {
                // N1：注入的解析选项只覆盖这次产品构建；先清掉，检查/菜单回到默认路径。
                BuildCheckContext.PopProductResolveOptions();
                // G6-S17：逆序释放；任何一项恢复失败都要汇总成 BUILD-RESTORE，让构建/CLI 以失败结束。
                // 逐个 try：一个 Dispose 出异常不能跳过后面两项的还原。
                if (hosting != null)
                {
                    try { hosting.Dispose(); }
                    catch (Exception e) { AddRestoreException(result.Report, "Addressables Hosting Service 目录", e); }
                    AddRestoreProblem(result.Report, "Addressables Hosting Service 目录", hosting.RestoreProblem);
                }
                if (android != null)
                {
                    try { android.Dispose(); }
                    catch (Exception e) { AddRestoreException(result.Report, "Android 设置", e); }
                    AddRestoreProblem(result.Report, "Android 设置", android.RestoreProblem);
                }
                if (scope != null)
                {
                    try { scope.Dispose(); }
                    catch (Exception e) { AddRestoreException(result.Report, "PlayerSettings 宏", e); }
                    AddRestoreProblem(result.Report, "PlayerSettings 宏", scope.RestoreProblem);
                }
            }
        }

        /// <summary>G6-S17：恢复失败的统一出口（规则 ID 固定 BUILD-RESTORE，CLI 报告/退出码都据此失败）。</summary>
        static void AddRestoreProblem(ResolutionReport report, string what, string problem)
        {
            if (string.IsNullOrEmpty(problem)) return;
            report.AddError("BUILD-RESTORE",
                $"{what}还原失败：{problem}。检查被改过的设置/文件，不要带着临时值构建或提交。");
        }

        static void AddRestoreException(ResolutionReport report, string what, Exception e) =>
            report.AddError("BUILD-RESTORE",
                $"{what}释放/还原时抛出异常：{e.Message}。检查被改过的设置/文件，不要带着临时值构建或提交。");

        /// <summary>
        /// N3：CodeBuild 的恢复失败（清理生成的代码文件 / Development 勾选 / HybridCLR 设置）不再从 using 里抛出，
        /// 而是在 PlayerBuild 返回后由这里汇总成 BUILD-RESTORE，让产品构建/CLI 以失败结束。
        /// </summary>
        internal static void AddCodeBuildRestoreProblem(ResolutionReport report)
        {
            string problem = CodeBuild.LastRestoreProblem;
            if (string.IsNullOrEmpty(problem)) return;
            report.AddError("BUILD-RESTORE",
                $"CodeBuild 状态还原失败：{problem}。检查 HybridCLR 设置、Development 勾选和生成的代码文件，不要带着临时值构建或提交。");
        }

        static bool Validate(ProductBuildOptions options, bool patch, ProductBuildResult result)
        {
            if (string.IsNullOrWhiteSpace(options.ProductId))
            {
                result.Report.AddError(ResolutionRules.ProductMissing,
                    patch ? "缺少 productId；ProductBuildCli.Patch 必须指定产品。" : "缺少 productId；ProductBuildCli.Build 必须指定产品。");
                return false;
            }
            if (patch && !string.IsNullOrWhiteSpace(options.Output))
            {
                // 补丁不产生安装包；-output 对 Patch 没有意义，直接拒绝，避免误以为会重出包。
                result.Report.AddError("BUILD-PATCH-OUTPUT", "Patch 不出安装包，不能带 -output。");
                return false;
            }
            return true;
        }

        /// <summary>把 PlayerSettings 的 backend 归一成产品计划里的写法；其它值原样返回（便于报错）。</summary>
        internal static string BackendName(ScriptingImplementation backend) => backend switch
        {
            ScriptingImplementation.Mono2x => "Mono",
            ScriptingImplementation.IL2CPP => "IL2CPP",
            _ => backend.ToString(),
        };

        /// <summary>
        /// 产品计划 backend 与平台/实际设置的规则（单独拆出来给正反例）：
        /// - 只接受 Mono/IL2CPP；
        /// - WebGL 只能是 IL2CPP；
        /// - 其它平台 actualBackend 不为 null 时必须和计划相等（Android 传 null：等 scope 设置后再核对）。
        /// 返回 null 表示通过。
        /// </summary>
        internal static string BackendProblem(string planned, BuildTarget target, string actualBackend)
        {
            if (planned != "Mono" && planned != "IL2CPP")
                return $"产品计划 scriptingBackend=\"{planned}\" 不认识；只能是 Mono 或 IL2CPP。";
            if (target == BuildTarget.WebGL && planned != "IL2CPP")
                return "WebGL 只能用 IL2CPP；产品计划写的是 Mono。把 scriptingBackend 改成 IL2CPP（代码热更/资源更新都要求）。";
            if (target != BuildTarget.Android && actualBackend != null && actualBackend != planned)
                return $"产品计划 scriptingBackend={planned}，但 Unity 当前 {target} 的 backend 是 {actualBackend}；" +
                       "先改 Player Settings 的 Scripting Backend（或改产品计划），两者一致才能出包。runner 不自动改 Windows/WebGL 的后端。";
            return null;
        }

        static void RunBuild(ProductBuildOptions options, BuildPlanScope scope, ProductBuildResult result)
        {
            // G6-S17：PlayerBuild 在 finally 里还原 activeProfile / Frame Timing Stats 失败时只记日志；
            // 这里在调用前后核对，失败同样汇总为 BUILD-RESTORE，让产品构建/CLI 失败退出。
            var settingsBefore = AddressableAssetSettingsDefaultObject.Settings;
            string profileBefore = settingsBefore?.activeProfileId;
            bool frameTimingBefore = PlayerSettings.enableFrameTimingStats;
            BuildReport report;
            try
            {
                report = options.LocalTest
                    ? PlayerBuild.BuildLocalRelease(scope.Target, scope.OfflineGameplay, scope.OutputOverride,
                        dir => SaveBaseline(scope, dir, result))
                    : PlayerBuild.Build(scope.Target, options.Development, localTest: false,
                        offline: scope.OfflineGameplay, outputOverride: scope.OutputOverride);
            }
            catch (Exception e)
            {
                result.Report.AddError("BUILD-EXCEPTION", $"PlayerBuild 出错：{e.Message}");
                return;
            }
            finally
            {
                VerifyPlayerBuildRestore(settingsBefore, profileBefore, frameTimingBefore, result.Report);
                // N3：CodeBuild.Session 的 using 在 PlayerBuild 里释放；恢复失败汇总成 BUILD-RESTORE。
                AddCodeBuildRestoreProblem(result.Report);
            }
            if (report == null)
            {
                result.Report.AddError("BUILD-FAILED", "PlayerBuild 返回失败（原因见上面的 [Build] 日志）。");
                return;
            }
            result.BuildReport = report;
            result.OutputPath = report.summary.outputPath;
            if (report.summary.result != BuildResult.Succeeded)
            {
                result.Report.AddError("BUILD-FAILED",
                    $"PlayerBuild 结果 {report.summary.result}，{report.summary.totalErrors} 个错误。");
                return;
            }

            var artifacts = new List<BuildArtifactAudit.Artifact>();
            bool audited = BuildArtifactAudit.Audit(scope.Target, result.OutputPath, scope.Plan,
                out artifacts, out var warnings, out var problems);
            foreach (string warning in warnings) result.Report.AddWarning("BUILD-ARTIFACT", warning);
            if (!audited)
            {
                foreach (string problem in problems) result.Report.AddError("BUILD-ARTIFACT", problem);
                IsolateFailedBuild(scope, result);
                return;
            }

            // plan §4.2：模式化 expected/actual；失败按规则 ID 报错、隔离整个输出、CLI exit 1、不写成功清单。
            BuildArtifactAudit.ManagedAssemblyAuditResult managed =
                BuildArtifactAudit.AuditManagedAssemblies(scope.Plan, scope.Target, result.OutputPath,
                    options.Development);
            foreach (BuildArtifactAudit.AuditIssue issue in managed.Issues)
            {
                if (string.IsNullOrEmpty(issue.Path)) result.Report.AddError(issue.RuleId, issue.Message);
                else result.Report.AddError(issue.RuleId, issue.Message, issue.Path);
            }
            if (!managed.Ok)
            {
                IsolateFailedBuild(scope, result);
                return;
            }

            result.Artifacts = artifacts;
            result.ArtifactManifestPath = BuildArtifactAudit.WriteManifest(scope.Target, result.OutputPath, scope.Plan, artifacts);
            if (result.ArtifactManifestPath == null)
            {
                result.Report.AddError("BUILD-ARTIFACT", "产物清单没有写成（原因见日志）。");
                return;
            }
            // 按产品的发布根：正式包/ReleaseLocal 把 catalog 引用的远程产物复制到
            // ServerData/Release/<product>/<platform>/，写构建清单给 content_sign.py 交叉核对。
            // 开发包/update=None 不生成；暂存区仍是 ServerData/Production/<platform>/。
            if (!ContentSigningBuild.TryPublishRelease(scope, result, out string releaseProblem))
            {
                result.Report.AddError("BUILD-RELEASE", releaseProblem ?? "发布暂存没有写成（原因见日志）。");
                return;
            }
            result.Ok = true;
            Debug.Log($"[Build] 产品构建完成：product={scope.ProductId} platform={scope.Target} " +
                      $"output={result.OutputPath} 构建 {report.summary.totalTime.TotalSeconds:F0} 秒；产物清单 {result.ArtifactManifestPath}");
        }

        /// <summary>审计失败：把整个输出移出 Builds/（plan §4.2），报告里记新路径；隔离失败也记一条，提醒人工检查。</summary>
        static void IsolateFailedBuild(BuildPlanScope scope, ProductBuildResult result)
        {
            string isolated = BuildArtifactAudit.IsolateFailedOutput(scope.ProductId, scope.Target, result.OutputPath);
            if (isolated != null)
            {
                result.Report.AddWarning("BUILD-ARTIFACT",
                    $"审计失败的产物已隔离到 {isolated}；这次不写成功清单。");
                result.OutputPath = isolated;
                return;
            }
            result.Report.AddError("BUILD-ARTIFACT",
                "审计失败且产物隔离失败（原因见日志）；请人工检查输出目录，别把它当成可发布包。");
        }

        /// <summary>
        /// G6-S17：核对 PlayerBuild 调用前后的 activeProfile / Frame Timing Stats（PlayerBuild 自己只打印日志）。
        /// 不一致时汇总为 BUILD-RESTORE；单独拆出来给正反例。
        /// </summary>
        internal static void VerifyPlayerBuildRestore(AddressableAssetSettings settingsBefore, string profileBefore,
            bool frameTimingBefore, ResolutionReport report)
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings ?? settingsBefore;
            if (settings != null && settings.activeProfileId != profileBefore)
                report.AddError("BUILD-RESTORE",
                    $"Addressables activeProfile 还原失败：应为 {profileBefore}，实际 {settings.activeProfileId}。" +
                    "检查 ProjectSettings/AddressableAssetsData 下的设置，不要提交临时值。");
            if (PlayerSettings.enableFrameTimingStats != frameTimingBefore)
                report.AddError("BUILD-RESTORE",
                    $"Frame Timing Stats 还原失败：应为 {frameTimingBefore}，实际 {PlayerSettings.enableFrameTimingStats}。");
        }

        static void RunPatch(ProductBuildOptions options, BuildPlanScope scope, ProductBuildResult result)
        {
            // update=None 的产品没有远程内容/补丁通道，不能跑 Patch。
            if (scope.Update == BuildPlanScope.UpdateNone)
            {
                result.Report.AddError("BUILD-PATCH-UPDATE",
                    $"产品 {scope.ProductId} 的 update=None（完全离线，没有远程 catalog/补丁），不能做补丁构建。" +
                    "要热更先用 update=Resources/CodeAndResources 完整构建并发布版本。");
                return;
            }
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
            {
                result.Report.AddError("BUILD-PATCH", "找不到 Addressables 设置。");
                return;
            }
            string profileId = settings.profileSettings.GetProfileId(AssetConventions.ProductionProfile);
            if (string.IsNullOrEmpty(profileId))
            {
                result.Report.AddError("BUILD-PATCH", $"找不到 {AssetConventions.ProductionProfile} profile。");
                return;
            }
            string version = settings.PlayerBuildVersion;
            // 项目内路径统一按项目根解析：batchmode 从别处启动时 cwd 不是项目根。
            string archive = BuildPaths.Resolve(AddressablesBuild.ArchivePath(scope.Target.ToString(), AssetConventions.ProductionProfile,
                scope.Distribution, version));
            string archiveDir = Path.GetDirectoryName(archive).Replace('\\', '/');
            bool realArchive = File.Exists(archive);
            Dictionary<string, byte[]> archiveBefore = null;
            string baselineDir = null;
            if (!realArchive)
            {
                baselineDir = FindBaseline(scope.Plan, scope.Target, scope.Distribution, version, out var meta, out string baselineProblem);
                if (baselineDir == null)
                {
                    result.Report.AddError("BUILD-PATCH-BASELINE",
                        $"没有可用的发版存档（{archive}），也没有本地测试正式包的基线：{baselineProblem}\n" +
                        "先跑 ProductBuildCli.Build -localTest 出一次基线，再跑 Patch。");
                    return;
                }
                result.BaselineDir = baselineDir;
                archiveBefore = PlayerBuild.SnapshotFolder(archiveDir);
                try
                {
                    if (Directory.Exists(archiveDir)) Directory.Delete(archiveDir, true);
                    CopyDirectory(baselineDir, archiveDir, skipFileName: BaselineMetaFileName);
                    if (!File.Exists(archive))
                        throw new FileNotFoundException($"基线里没有 {AssetConventions.ContentStateFileName}。", archive);
                    Debug.Log($"[Build] 补丁构建：已把本地测试基线 {baselineDir} 放回 {archive}。");
                }
                catch (Exception e)
                {
                    RestoreFolderSafe(archiveDir, archiveBefore);
                    result.Report.AddError("BUILD-PATCH-BASELINE", $"准备发版存档失败：{e.Message}");
                    return;
                }
            }

            string loadPathBefore = settings.profileSettings.GetValueByName(profileId, AssetConventions.RemoteLoadPath);
            string previousProfile = settings.activeProfileId;
            var httpBefore = PlayerSettings.insecureHttpOption;
            try
            {
                settings.activeProfileId = profileId;
                settings.profileSettings.SetValue(profileId, AssetConventions.RemoteLoadPath, PlayerBuild.LocalReleaseLoadPath);
                PlayerSettings.insecureHttpOption = InsecureHttpOption.AlwaysAllowed;
                bool ok = AddressablesBuild.ContentUpdate(offline: scope.AddressablesOffline);
                if (!ok)
                {
                    result.Report.AddError("BUILD-PATCH", "Addressables 热更构建失败（原因见上面的 [Build] 日志）。");
                    return;
                }
                string remoteFolder = settings.profileSettings.EvaluateString(settings.activeProfileId,
                    settings.profileSettings.GetValueByName(settings.activeProfileId, AssetConventions.RemoteBuildPath));
                result.PatchManifestPath = PatchManifestBuild.ManifestPathFor(remoteFolder);
                if (!File.Exists(BuildPaths.Resolve(result.PatchManifestPath)))
                {
                    result.Report.AddError("BUILD-PATCH",
                        $"热更构建完成，但补丁清单没有写成：{result.PatchManifestPath}");
                    return;
                }
                result.Artifacts = ListFiles(remoteFolder);
                if (result.Artifacts.Count == 0)
                {
                    result.Report.AddError("BUILD-PATCH", $"远程产物文件夹是空的：{remoteFolder}");
                    return;
                }
                result.OutputPath = remoteFolder;
                result.Ok = true;
                Debug.Log($"[Build] 补丁构建完成：product={scope.ProductId} platform={scope.Target} " +
                          $"remote={remoteFolder} manifest={result.PatchManifestPath}");
            }
            catch (Exception e)
            {
                result.Report.AddError("BUILD-PATCH", $"补丁构建出错：{e.Message}");
            }
            finally
            {
                // 逆序还原：HTTP → profile 的 Remote.LoadPath / activeProfile → 存档文件夹。
                string restoreProblem = null;
                try
                {
                    settings.profileSettings.SetValue(profileId, AssetConventions.RemoteLoadPath, loadPathBefore);
                    settings.activeProfileId = previousProfile;
                    PlayerSettings.insecureHttpOption = httpBefore;
                    EditorUtility.SetDirty(settings);
                    AssetDatabase.SaveAssetIfDirty(settings);
                    AssetDatabase.SaveAssets();
                }
                catch (Exception e)
                {
                    restoreProblem = e.Message;
                }
                // 只有这次确实动过存档文件夹才还原/报“已还原”；用已有发版存档时它没被改，说“未改动”。
                bool archiveTouched = archiveBefore != null || (!realArchive && Directory.Exists(archiveDir));
                if (archiveTouched)
                {
                    try
                    {
                        RestoreFolderSafe(archiveDir, archiveBefore);
                    }
                    catch (Exception e)
                    {
                        restoreProblem = restoreProblem == null ? e.Message : restoreProblem + "；" + e.Message;
                    }
                }
                VerifyPatchRestore(settings, profileId, loadPathBefore, previousProfile, httpBefore, restoreProblem,
                    archiveTouched, result.Report);
                // N3：补丁的 CodeBuild.Session（AddressablesBuild.ContentUpdate 里）已释放，恢复失败同样汇总。
                AddCodeBuildRestoreProblem(result.Report);
            }
        }

        static void VerifyPatchRestore(AddressableAssetSettings settings, string profileId, string loadPathBefore,
            string previousProfile, InsecureHttpOption httpBefore, string restoreProblem, bool archiveRestored,
            ResolutionReport report)
        {
            var problems = new List<string>();
            if (restoreProblem != null) problems.Add(restoreProblem);
            if (settings.activeProfileId != previousProfile)
                problems.Add($"activeProfile 应为 {previousProfile}，实际 {settings.activeProfileId}");
            if (PlayerSettings.insecureHttpOption != httpBefore)
                problems.Add($"insecureHttpOption 应为 {httpBefore}，实际 {PlayerSettings.insecureHttpOption}");
            string nowLoadPath = settings.profileSettings.GetValueByName(profileId, AssetConventions.RemoteLoadPath);
            if (nowLoadPath != loadPathBefore)
                problems.Add($"{AssetConventions.ProductionProfile} 的 {AssetConventions.RemoteLoadPath} 应为 {loadPathBefore}，实际 {nowLoadPath}");
            try
            {
                string saved = File.ReadAllText(BuildPaths.Resolve(AssetDatabase.GetAssetPath(settings)));
                if (!saved.Contains($"m_Value: {loadPathBefore}"))
                    problems.Add($"磁盘上的 AddressableAssetSettings.asset 里没有还原后的 {AssetConventions.RemoteLoadPath}（应为 {loadPathBefore}）");
            }
            catch (Exception e)
            {
                problems.Add($"核对 AddressableAssetSettings.asset 失败：{e.Message}");
            }
            if (problems.Count == 0)
            {
                Debug.Log($"[Build] 补丁构建状态还原核对：activeProfile={previousProfile}、HTTP={httpBefore}、Remote.LoadPath={loadPathBefore}、" +
                          (archiveRestored ? "存档已还原。" : "存档未改动（用的是已有发版存档）。"));
                return;
            }
            foreach (string problem in problems)
                report.AddError("BUILD-RESTORE", $"补丁构建状态还原失败：{problem}。检查 ProjectSettings/AddressableAssetSettings.asset 和 ContentState/，不要提交临时值。");
        }

        static void SaveBaseline(BuildPlanScope scope, string archiveDir, ProductBuildResult result)
        {
            if (!Directory.Exists(archiveDir))
                throw new DirectoryNotFoundException($"本地测试正式包的存档文件夹不存在：{archiveDir}");
            // 项目内路径统一按项目根解析；基线在 Library/ 下，被清掉后要重出。
            string dir = BuildPaths.Resolve(BaselineDir(scope.Plan));
            string temp = dir + ".tmp";
            string old = dir + ".old";
            try
            {
                if (Directory.Exists(temp)) Directory.Delete(temp, true);
                if (Directory.Exists(old)) Directory.Delete(old, true);
                CopyDirectory(archiveDir, temp);
                var settings = AddressableAssetSettingsDefaultObject.Settings;
                var meta = new BaselineMeta
                {
                    productId = scope.ProductId,
                    platform = scope.Target.ToString(),
                    distribution = scope.Distribution.ToString(),
                    profile = AssetConventions.ProductionProfile,
                    version = settings != null ? settings.PlayerBuildVersion : "",
                    archiveFolder = archiveDir,
                };
                File.WriteAllText(Path.Combine(temp, BaselineMetaFileName),
                    JsonUtility.ToJson(meta, true) + "\n", new System.Text.UTF8Encoding(false));
                // R7：先备齐新基线，再换进去；换入中途失败把旧基线挪回来，不能先删旧基线导致上一份丢失。
                bool hadOld = Directory.Exists(dir);
                if (hadOld) Directory.Move(dir, old);
                try
                {
                    Directory.Move(temp, dir);
                }
                catch
                {
                    if (hadOld && !Directory.Exists(dir) && Directory.Exists(old)) Directory.Move(old, dir);
                    throw;
                }
                if (Directory.Exists(old)) Directory.Delete(old, true);
                result.BaselineDir = dir;
                Debug.Log($"[Build] 本地测试正式包基线：{dir}（product={meta.productId} platform={meta.platform} " +
                          $"distribution={meta.distribution} version={meta.version}）");
            }
            catch (Exception e)
            {
                if (Directory.Exists(temp))
                {
                    try { Directory.Delete(temp, true); }
                    catch { }
                }
                throw new IOException($"保存本地测试正式包基线失败（{dir}）：{e.Message}", e);
            }
        }

        static string FindBaseline(BuildPlan plan, BuildTarget target, AssetConventions.DistributionMode distribution,
            string version, out BaselineMeta meta, out string problem)
        {
            meta = null;
            problem = null;
            string dir = BuildPaths.Resolve(BaselineDir(plan, version));
            string metaPath = Path.Combine(dir, BaselineMetaFileName);
            if (!File.Exists(metaPath))
            {
                problem = $"没有基线 {dir}（先跑 -localTest 的 Build；基线放在 Library/，被清掉后要重出）。";
                return null;
            }
            try
            {
                meta = JsonUtility.FromJson<BaselineMeta>(File.ReadAllText(metaPath));
            }
            catch (Exception e)
            {
                problem = $"基线元数据读不了（{metaPath}）：{e.Message}";
                return null;
            }
            if (meta == null)
            {
                problem = $"基线元数据是空的（{metaPath}）。";
                return null;
            }
            if (meta.productId != plan.Product.Id || meta.platform != target.ToString() ||
                meta.distribution != distribution.ToString() || meta.version != version)
            {
                problem = $"基线不匹配：{meta.productId}/{meta.platform}/{meta.distribution}/{meta.version}，" +
                          $"这次是 {plan.Product.Id}/{target}/{distribution}/{version}；重新出一次 -localTest 基线。";
                return null;
            }
            if (!File.Exists(Path.Combine(dir, AssetConventions.ContentStateFileName)))
            {
                problem = $"基线里没有 {AssetConventions.ContentStateFileName}（{dir}）。";
                return null;
            }
            return dir;
        }

        static string BaselineDir(BuildPlan plan) =>
            $"{BaselineRoot}/{plan.Product.Id}/{AddressableAssetSettingsDefaultObject.Settings?.PlayerBuildVersion}";

        static string BaselineDir(BuildPlan plan, string version) => $"{BaselineRoot}/{plan.Product.Id}/{version}";

        const string BaselineMetaFileName = "baseline.json";

        [Serializable]
        sealed class BaselineMeta
        {
            public string productId;
            public string platform;
            public string distribution;
            public string profile;
            public string version;
            public string archiveFolder;
        }

        static List<BuildArtifactAudit.Artifact> ListFiles(string folder)
        {
            var artifacts = new List<BuildArtifactAudit.Artifact>();
            if (string.IsNullOrEmpty(folder)) return artifacts;
            string fullFolder = BuildPaths.Resolve(folder);
            if (!Directory.Exists(fullFolder)) return artifacts;
            string shownRoot = folder.Replace('\\', '/').TrimEnd('/');
            foreach (string file in Directory.GetFiles(fullFolder, "*", SearchOption.AllDirectories)
                         .OrderBy(path => path, StringComparer.Ordinal))
            {
                string relative = file.Substring(fullFolder.Length).TrimStart('/', '\\').Replace('\\', '/');
                artifacts.Add(new BuildArtifactAudit.Artifact
                {
                    Path = shownRoot + "/" + relative,
                    Kind = "patch-content",
                    Size = new FileInfo(file).Length,
                    Sha256 = BuildArtifactAudit.HashFile(file),
                });
            }
            return artifacts;
        }

        static void CopyDirectory(string source, string destination, string skipFileName = null)
        {
            Directory.CreateDirectory(destination);
            foreach (string dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destination, dir.Substring(source.Length).TrimStart('/', '\\')));
            foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                string relative = file.Substring(source.Length).TrimStart('/', '\\');
                if (skipFileName != null && Path.GetFileName(relative) == skipFileName) continue;
                string target = Path.Combine(destination, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target) ?? destination);
                File.Copy(file, target, true);
            }
        }

        static void RestoreFolderSafe(string folder, Dictionary<string, byte[]> snapshot)
        {
            try
            {
                PlayerBuild.RestoreFolder(folder, snapshot);
            }
            catch (Exception e)
            {
                Debug.LogError($"[Build] 还原存档文件夹失败（{folder}）：{e.Message}");
                throw;
            }
        }

        static ModuleResolveOptions Clone(ModuleResolveOptions options)
        {
            options = options ?? new ModuleResolveOptions();
            return new ModuleResolveOptions
            {
                ProjectRoot = options.ProjectRoot,
                ModulesPath = options.ModulesPath,
                StripL3 = options.StripL3,
                ExpectedBuildTarget = options.ExpectedBuildTarget,
            };
        }

        static void CopyIssues(ResolutionReport source, ResolutionReport target)
        {
            foreach (var issue in source.Errors)
                target.AddError(issue.RuleId, issue.Message, issue.ModulePath, issue.Suggestion);
            foreach (var issue in source.Warnings)
                target.AddWarning(issue.RuleId, issue.Message, issue.ModulePath, issue.Suggestion);
        }

        static void DeleteOutputs(ProductBuildOptions options)
        {
            if (options == null) return;
            Delete(options.PlanOut);
            Delete(options.RawOut);
        }

        static void Delete(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                // G6-S19：CLI 输出路径统一按项目根解析，batchmode 的 cwd 不可靠。
                string full = BuildPaths.Resolve(path);
                if (File.Exists(full)) File.Delete(full);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Build] 删除失败的计划 {path}：{e.Message}");
            }
        }

        static void LogPlan(BuildPlanScope scope)
        {
            var plan = scope.Plan;
            Debug.Log($"[Build] BuildPlan product={plan.Product.Id} platform={plan.Product.Platform} " +
                      $"backend={plan.Product.ScriptingBackend} update={plan.Product.Update} " +
                      $"distribution={plan.Product.Distribution} offlineGameplay={plan.Product.OfflineGameplay} " +
                      $"testProfile={plan.Product.TestProfile}");
            Debug.Log($"[Build] BuildPlan defines={Names(plan.Defines)}");
            Debug.Log($"[Build] BuildPlan modules=enabled[{Names(plan.Modules.Enabled)}] closure[{Names(plan.Modules.Closure)}] " +
                      $"assemblies=compile[{Names(plan.Assemblies.Compile)}] optional[{Names(plan.Assemblies.Optional)}]");
            Debug.Log($"[Build] BuildPlan groups=local[{Names(plan.Groups.Local)}] resident[{Names(plan.Groups.Resident)}] " +
                      $"onDemand[{Names(plan.Groups.OnDemand)}]");
            Debug.Log($"[Build] BuildPlan hotOrder={Names(plan.HotUpdate.HotOrder.Select(entry => entry.Name + (entry.DevOnly ? "(dev)" : "")))} " +
                      $"tests capabilities[{Names(plan.Tests.Capabilities)}] expectedSuites[{Names(plan.Tests.ExpectedSuites)}] " +
                      $"expectedSkip[{Names(plan.Tests.ExpectedSkip)}]");
            if (plan.NativePlugins.Count == 0) Debug.Log("[Build] Native plugins: 无");
            else
                foreach (var plugin in plan.NativePlugins)
                    Debug.Log($"[Build] Native plugins: {plugin.Path}（platforms={Names(plugin.Platforms)}，owner={plugin.Owner}）");
        }

        static string Names(IEnumerable<string> values)
        {
            var list = values?.ToList() ?? new List<string>();
            return list.Count == 0 ? "无" : string.Join(",", list);
        }

        static void LogResult(ProductBuildResult result)
        {
            foreach (var issue in result.Report.Errors)
                Debug.LogError($"[Build] 产品{ (result.Operation == "patch" ? "补丁" : "构建") }失败：{issue.RuleId}: {issue.Message}");
            foreach (var issue in result.Report.Warnings)
                Debug.LogWarning($"[Build] 产品{ (result.Operation == "patch" ? "补丁" : "构建") }提示：{issue.RuleId}: {issue.Message}");
            Debug.Log($"[Build] 产品{ (result.Operation == "patch" ? "补丁" : "构建") }结果：product={result.ProductId} " +
                      $"ok={result.Ok} exit={result.ExitCode} 用时 {result.DurationSeconds:F1} 秒");
        }

        /// <summary>
        /// 菜单入口：按菜单自己显式绑定的产品 id 走同一套 runner（无 productId 的 PlayerBuild.Build 不再用于产品构建）。
        /// 产品不存在时由 Resolver 列出已声明的产品 id。
        /// </summary>
        public static ProductBuildResult BuildFromMenu(string productId, BuildTarget target, bool development, bool localTest)
        {
            if (string.IsNullOrWhiteSpace(productId))
            {
                const string problem = "出包菜单没有绑定产品 id；检查 JunoFrameworkTools 的 Build 调用。";
                Debug.LogError($"[Build] 出包中止：{problem}");
                return new ProductBuildResult
                {
                    ProductId = null,
                    Report = MakeReport(ResolutionRules.ProductMissing, problem),
                };
            }
            Debug.Log($"[Build] 出包菜单绑定产品：{JunoFrameworkTools.PlatformName(target)} → {productId}");
            return Build(new ProductBuildOptions
            {
                ProductId = productId,
                ExpectedBuildTarget = target,
                Development = development,
                LocalTest = localTest,
            });
        }

        static ResolutionReport MakeReport(string ruleId, string message)
        {
            var report = new ResolutionReport();
            report.AddError(ruleId, message);
            return report;
        }

        /// <summary>
        /// Addressables Hosting Service 目录的快照/还原：Addressables 在 profile/分组变化时会按当前 profile
        /// 重算 ContentRoot 并落盘，ProductBuildRunner 构建/补丁结束把它还原到进入时的值（E-11 状态回基线）。
        /// 只动 ContentRoot，不改端口/是否运行；原本运行中的服务会先停再按原目录启动。
        /// G6-S17：逐服务 try/catch，收集所有失败（首个失败不跳过后续）；RestoreProblem 由 runner 汇总成 BUILD-RESTORE。
        /// </summary>
        internal sealed class AddressablesHostingScope : IDisposable
        {
            /// <summary>一个 Hosting Service 的目录还原口（真实构建包装 Addressables 服务；失败注入测试用替身）。</summary>
            internal interface IServiceRoots
            {
                string Key { get; }

                /// <summary>把目录还原成快照；返回是否真的改过。失败时抛异常。</summary>
                bool Restore(IReadOnlyList<string> wanted);
            }

            sealed class AddressablesServiceRoots : IServiceRoots
            {
                readonly IHostingService _service;

                public AddressablesServiceRoots(IHostingService service)
                {
                    _service = service;
                    Key = service.DescriptiveName ?? "#" + service.InstanceId;
                }

                public string Key { get; }

                public bool Restore(IReadOnlyList<string> wanted)
                {
                    var current = _service.HostingServiceContentRoots;
                    if (current != null && current.SequenceEqual(wanted)) return false;
                    bool wasRunning = _service.IsHostingServiceRunning;
                    if (wasRunning) _service.StopHostingService();
                    current?.Clear();
                    if (current != null) current.AddRange(wanted);
                    if (wasRunning) _service.StartHostingService();
                    return true;
                }
            }

            readonly List<IServiceRoots> _services;
            readonly Dictionary<string, List<string>> _roots = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            readonly Action _save;
            bool _disposed;

            AddressablesHostingScope(List<IServiceRoots> services, Action save)
            {
                _services = services;
                _save = save;
            }

            /// <summary>Dispose 后为 null 表示还原并落盘成功；否则是所有失败项的汇总。</summary>
            internal string RestoreProblem { get; private set; }

            public static AddressablesHostingScope Capture()
            {
                try
                {
                    var settings = AddressableAssetSettingsDefaultObject.Settings;
                    if (settings == null || settings.HostingServicesManager == null) return null;
                    var services = new List<IServiceRoots>();
                    var scope = new AddressablesHostingScope(services, () =>
                    {
                        // 即使内存里的目录没变也要落盘：Addressables 在构建中可能把按当前 profile 重算的目录写进
                        // ProjectSettings，随后又只在内存里恢复；不保存会把错误目录留在文件里（E-11 状态回基线）。
                        EditorUtility.SetDirty(settings);
                        AssetDatabase.SaveAssets();
                    });
                    foreach (var service in settings.HostingServicesManager.HostingServices)
                    {
                        if (service == null) continue;
                        var roots = new AddressablesServiceRoots(service);
                        services.Add(roots);
                        scope._roots[roots.Key] = new List<string>(service.HostingServiceContentRoots ?? new List<string>());
                    }
                    return scope;
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[Build] Addressables Hosting Service 目录快照失败，构建后无法核对：{e.Message}");
                    return null;
                }
            }

            /// <summary>测试用：用替身服务和 save 构造，不碰真实 Addressables 设置。</summary>
            internal static AddressablesHostingScope CreateForTest(IEnumerable<IServiceRoots> services,
                IReadOnlyDictionary<string, List<string>> roots, Action save)
            {
                var scope = new AddressablesHostingScope(services.ToList(), save);
                foreach (var pair in roots) scope._roots[pair.Key] = new List<string>(pair.Value);
                return scope;
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                var problems = new List<string>();
                var changed = new List<string>();
                foreach (var service in _services)
                {
                    if (!_roots.TryGetValue(service.Key, out var wanted)) continue;
                    try
                    {
                        if (service.Restore(wanted))
                            changed.Add($"{service.Key}=[{string.Join(";", wanted)}]");
                    }
                    catch (Exception e)
                    {
                        problems.Add($"{service.Key}：{e.Message}");
                    }
                }
                // 落盘单独 try：服务还原失败不能跳过保存，保存失败也不能盖掉服务失败。
                try
                {
                    _save?.Invoke();
                }
                catch (Exception e)
                {
                    problems.Add($"保存 Addressables 设置：{e.Message}");
                }
                RestoreProblem = problems.Count == 0 ? null : string.Join("；", problems);
                if (RestoreProblem != null)
                    Debug.LogError($"[Build] Addressables Hosting Service 目录还原失败：{RestoreProblem}");
                else if (changed.Count > 0)
                    Debug.Log($"[Build] Addressables Hosting Service 目录还原：{string.Join("、", changed)}");
            }
        }

        /// <summary>Android 设置的读写口：真实构建用 PlayerSettings，正反例用测试替身。</summary>
        internal interface IAndroidSettingsStore
        {
            ScriptingImplementation Backend { get; set; }
            AndroidArchitecture Architectures { get; set; }
            bool BuildAppBundle { get; set; }
        }

        sealed class PlayerSettingsAndroidStore : IAndroidSettingsStore
        {
            public ScriptingImplementation Backend
            {
                get => PlayerSettings.GetScriptingBackend(NamedBuildTarget.Android);
                set => PlayerSettings.SetScriptingBackend(NamedBuildTarget.Android, value);
            }

            public AndroidArchitecture Architectures
            {
                get => PlayerSettings.Android.targetArchitectures;
                set => PlayerSettings.Android.targetArchitectures = value;
            }

            public bool BuildAppBundle
            {
                get => EditorUserBuildSettings.buildAppBundle;
                set => EditorUserBuildSettings.buildAppBundle = value;
            }
        }

        /// <summary>
        /// Android 设置的唯一所有者（plan §4.2）：构建前快照 backend/ARM64/buildAppBundle，按产品设置，Dispose 还原并核对。
        /// 原 PlayerBuild.EnsureAndroidSettings 永久改设置的行为移到这里。
        /// 第一个 setter 之前就置 changed，setter 之间抛异常立即逆序还原；还原和设置后都核对三项（R4）。
        /// </summary>
        internal sealed class AndroidSettingsScope : IDisposable
        {
            readonly IAndroidSettingsStore _store;
            readonly ScriptingImplementation _backend;
            readonly AndroidArchitecture _architectures;
            readonly bool _appBundle;
            ScriptingImplementation _wantedBackend;
            AndroidArchitecture _wantedArchitectures;
            bool _changed;
            bool _disposed;

            /// <summary>测试用：第 0/1/2 个 setter（backend/架构/APK）前抛异常；正常构建为 null。</summary>
            internal static Action<int> SetFailureForTest;

            AndroidSettingsScope(IAndroidSettingsStore store)
            {
                _store = store;
                _backend = store.Backend;
                _architectures = store.Architectures;
                _appBundle = store.BuildAppBundle;
            }

            internal static AndroidSettingsScope ApplyIfNeeded(BuildTarget target, BuildPlan plan, ResolutionReport report) =>
                ApplyIfNeeded(target, plan, report, null);

            internal static AndroidSettingsScope ApplyIfNeeded(BuildTarget target, BuildPlan plan, ResolutionReport report,
                IAndroidSettingsStore store)
            {
                if (target != BuildTarget.Android) return null;
                var scope = new AndroidSettingsScope(store ?? new PlayerSettingsAndroidStore());
                try
                {
                    scope.Apply(plan, report);
                    return scope;
                }
                catch (Exception e)
                {
                    string restore = scope.RestoreNow();
                    report.AddError(BackendRule, $"Android 设置失败：{e.Message}");
                    if (restore != null)
                        report.AddError("BUILD-RESTORE",
                            $"Android 设置回滚失败：{restore}。检查 PlayerSettings / EditorUserBuildSettings，不要带着临时值构建。");
                    return null;
                }
            }

            void Apply(BuildPlan plan, ResolutionReport report)
            {
                _wantedBackend = plan.Product.ScriptingBackend == "Mono"
                    ? ScriptingImplementation.Mono2x
                    : ScriptingImplementation.IL2CPP;
                // Unity 2022.3 的 Android Mono 只有 armeabi-v7a（AndroidPlayer/Variations/mono/Release/Libs 只有这一种）；
                // 给 Mono 设 ARM64 时 BuildPlayer 会报 "Target architecture not specified"。IL2CPP 保持 ARM64。
                _wantedArchitectures = ArchitecturesForBackend(plan.Product.ScriptingBackend);
                var changes = new List<string>();
                if (_store.Backend != _wantedBackend)
                {
                    _changed = true; // 先记再写：写一半/读回失败也必须走还原
                    SetFailureForTest?.Invoke(0);
                    _store.Backend = _wantedBackend;
                    changes.Add($"脚本后端 = {_wantedBackend}");
                }
                if (_store.Architectures != _wantedArchitectures)
                {
                    _changed = true;
                    SetFailureForTest?.Invoke(1);
                    _store.Architectures = _wantedArchitectures;
                    changes.Add($"目标架构 = {_wantedArchitectures}");
                }
                if (_store.BuildAppBundle)
                {
                    _changed = true;
                    SetFailureForTest?.Invoke(2);
                    _store.BuildAppBundle = false; // 本地测试装 APK；上架用 AAB 时再改
                    changes.Add("出 APK（不是 AAB）");
                }
                if (_changed) Debug.Log("[Build] Android 设置（ProductBuildRunner 所有者，构建后还原）：" + string.Join("、", changes));
                Verify(report);
            }

            /// <summary>产品 backend 对应的 Android 目标架构（Unity 2022.3 的 Mono 只有 armeabi-v7a；CheckTest 用纯数据验证）。</summary>
            internal static AndroidArchitecture ArchitecturesForBackend(string backend) =>
                backend == "Mono" ? AndroidArchitecture.ARMv7 : AndroidArchitecture.ARM64;

            /// <summary>设置后核对三项实际值（R4）；不一致就报错让 runner 停，不拿错设置去出包。</summary>
            void Verify(ResolutionReport report)
            {
                if (_store.Backend != _wantedBackend)
                    report.AddError(BackendRule,
                        $"Android 脚本后端没设成 {_wantedBackend}（实际 {_store.Backend}）。");
                if (_store.Architectures != _wantedArchitectures)
                    report.AddError("BUILD-ANDROID-ARCH",
                        $"Android 目标架构没设成 {_wantedArchitectures}（实际 {_store.Architectures}）；产物审计按实际设置核对 ABI。");
                if (_store.BuildAppBundle)
                    report.AddError("BUILD-ANDROID-BUNDLE",
                        "Android buildAppBundle 仍为 true，产物会是 AAB，不是本地测试用的 APK。");
            }

            /// <summary>Dispose 还原失败的原因；null 表示没改过或已核对一致（G6-S17，由 runner 汇总成 BUILD-RESTORE）。</summary>
            internal string RestoreProblem { get; private set; }

            /// <summary>逆序还原三项并核对；全部成功返回 null，否则返回问题说明（不抛异常，避免盖掉原始异常）。</summary>
            string RestoreNow()
            {
                var errors = new List<string>();
                void Step(string what, Action action)
                {
                    try
                    {
                        action();
                    }
                    catch (Exception e)
                    {
                        errors.Add($"{what}：{e.Message}");
                    }
                }
                void StepReadback(string what, Func<object> read, object expected)
                {
                    try
                    {
                        object actual = read();
                        if (!Equals(actual, expected))
                            errors.Add($"{what} 应为 {expected}，实际 {actual}");
                    }
                    catch (Exception e)
                    {
                        errors.Add($"核对 {what}：{e.Message}");
                    }
                }
                Step("buildAppBundle", () => _store.BuildAppBundle = _appBundle);
                Step("architectures", () => _store.Architectures = _architectures);
                Step("backend", () => _store.Backend = _backend);
                StepReadback("buildAppBundle", () => _store.BuildAppBundle, _appBundle);
                StepReadback("architectures", () => _store.Architectures, _architectures);
                StepReadback("backend", () => _store.Backend, _backend);
                if (errors.Count > 0) return string.Join("；", errors);
                Debug.Log($"[Build] Android 设置还原：backend={_backend}、architectures={_architectures}、buildAppBundle={_appBundle}。");
                return null;
            }

            public void Dispose()
            {
                if (_disposed || !_changed) return;
                _disposed = true;
                RestoreProblem = RestoreNow();
                if (RestoreProblem != null)
                    Debug.LogError($"[Build] Android 设置还原失败：{RestoreProblem}。检查 PlayerSettings / EditorUserBuildSettings，不要提交临时值。");
            }
        }
    }
}
