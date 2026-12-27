using System;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 生产检查表：三个入口的检查项和 binding 都登记在这里。Build 17、Preflight 23、Release 27 个 binding；
    /// 每项的 ID/name/label/order/role/packages/targets/effects 以 BuildCheckTableCheckTest.FrozenRows 为准
    /// （当前 67 行 / 42 个 spec）。docs/modules/modularity-and-build.md 是 2026-11-01 的 57 行历史抽取，不再权威。
    /// </summary>
    public static class BuildCheckDefinitions
    {
        static BuildCheckTable _table;

        /// <summary>生产检查表；域重载后重新建。</summary>
        public static BuildCheckTable Table => _table ?? (_table = CreateTable());

        /// <summary>建生产检查表：Build 17 个 binding（3 Precondition + 14 Check）；Preflight 23 个 binding
        /// （4 Precondition + 2 Prepare + 16 Check + 1 Cleanup）；Release 27 个 binding（24 Check + 3 Info，
        /// 其中热更代码是 OutsideRun）。preflight.resource-matrix 只读（effects OpensScenes），
        /// 不跑 BundleDuplicateCheck、不重导入、不写 Library；full 检查只在菜单。</summary>
        public static BuildCheckTable CreateTable()
        {
            return new BuildCheckTable(new[]
            {
                new BuildCheckSpec("build.play", "先退出 Play", BuildCheckEffects.ReadOnly, CheckPlay,
                    BuildBinding(10, BuildCheckRole.Precondition),
                    PreflightBinding(20, BuildCheckRole.Precondition)),
                new BuildCheckSpec("build.platform", "当前平台", BuildCheckEffects.ReadOnly, CheckPlatform,
                    BuildBinding(20, BuildCheckRole.Precondition)),
                new BuildCheckSpec("build.webgl-template", "WebGL 模板", BuildCheckEffects.ReadOnly, CheckWebGLTemplate,
                    BuildBinding(30, BuildCheckRole.Precondition, targets: BuildCheckTargets.WebGL)),
                new BuildCheckSpec("scenes.build-settings", "包里的场景（Build Settings）", BuildCheckEffects.ReadOnly, CheckScenes,
                    BuildBinding(40, BuildCheckRole.Check),
                    ReleaseBinding(10, BuildCheckRole.Check, "包里的场景",
                        o => o.Ok ? $"包里的场景：{o.Report}" : $"包里的场景：{o.Problem}")),
                new BuildCheckSpec("scenes.first", "第一个场景", BuildCheckEffects.ReadOnly, CheckFirstScene,
                    BuildBinding(50, BuildCheckRole.Check),
                    ReleaseBinding(20, BuildCheckRole.Check, "第一个场景",
                        o => o.Ok ? $"第一个场景：{o.Report}（Addressables）" : $"第一个场景：{o.Problem}")),
                new BuildCheckSpec("release.system-settings", "系统设置", BuildCheckEffects.ReadOnly, CheckSystemSettings,
                    ReleaseBinding(25, BuildCheckRole.Check, "系统设置",
                        o => o.Ok ? $"系统设置：{o.Report}" : $"系统设置：{o.Problem}")),
                new BuildCheckSpec("scenes.cameras", "场景相机", BuildCheckEffects.OpensScenes, CheckSceneCameras,
                    BuildBinding(60, BuildCheckRole.Check),
                    ReleaseBinding(30, BuildCheckRole.Check, "场景相机", o => o.Ok
                        ? "场景相机：每个场景都有一个主相机，是带 URP 相机数据的基础相机，挂了 CameraFit"
                        : $"场景相机：{o.Problem}")),
                new BuildCheckSpec("screen.orientation", "屏幕方向", BuildCheckEffects.ReadOnly, CheckOrientation,
                    BuildBinding(70, BuildCheckRole.Check),
                    ReleaseBinding(40, BuildCheckRole.Check, "屏幕方向",
                        o => o.Ok ? $"屏幕方向：Player Settings 和屏幕模式（{o.Report}）一致" : $"屏幕方向：{o.Problem}")),
                new BuildCheckSpec("rules.code", "代码规矩", BuildCheckEffects.ReadOnly, CheckCodeRules,
                    BuildBinding(80, BuildCheckRole.Check),
                    ReleaseBinding(50, BuildCheckRole.Check, "代码规矩",
                        o => o.Ok ? "代码规矩：都符合" : $"代码规矩：{o.Problem}")),
                new BuildCheckSpec("rules.quality", "画质规矩", BuildCheckEffects.ReadOnly, CheckQualityRules,
                    BuildBinding(90, BuildCheckRole.Check),
                    ReleaseBinding(60, BuildCheckRole.Check, "画质",
                        o => o.Ok ? $"画质：{o.Report}" : $"画质：{o.Problem}")),
                new BuildCheckSpec("android.sdk-java", "SDK 的 Java 代码",
                    BuildCheckEffects.RunsExternalTool | BuildCheckEffects.WritesLibraryFiles, CheckAndroidSdk,
                    BuildBinding(100, BuildCheckRole.Check, targets: BuildCheckTargets.Android)),
                new BuildCheckSpec("scripts.compile-twice", "脚本（正式包/开发包各编译一次）", BuildCheckEffects.WritesLibraryFiles,
                    CheckScriptCompilation,
                    BuildBinding(110, BuildCheckRole.Check, packages: BuildCheckPackages.ReleaseLocal | BuildCheckPackages.Release),
                    ReleaseBinding(200, BuildCheckRole.Check, "脚本",
                        o => o.Ok ? $"脚本：{o.Report}" : $"脚本：{o.Problem}")),
                new BuildCheckSpec("release.server-url", "正式包的游戏服务器地址", BuildCheckEffects.ReadOnly,
                    CheckReleaseServerUrl,
                    BuildBinding(120, BuildCheckRole.Check, packages: BuildCheckPackages.Release)),
                new BuildCheckSpec("release.sdk-url", "正式包的 SDK 服务器地址", BuildCheckEffects.ReadOnly,
                    CheckReleaseSdkUrl,
                    BuildBinding(130, BuildCheckRole.Check, packages: BuildCheckPackages.Release)),

                // ---- Preflight 独有 ----
                new BuildCheckSpec("preflight.settings", "Addressables 设置", BuildCheckEffects.ReadOnly, CheckPreflightSettings,
                    PreflightBinding(10, BuildCheckRole.Precondition)),
                new BuildCheckSpec("preflight.version", "PlayerBuildVersion 与版本号一致", BuildCheckEffects.ReadOnly,
                    CheckPreflightVersion,
                    PreflightBinding(30, BuildCheckRole.Precondition)),
                new BuildCheckSpec("preflight.unsaved-scenes", "场景已保存", BuildCheckEffects.ReadOnly, CheckPreflightUnsavedScenes,
                    PreflightBinding(40, BuildCheckRole.Precondition)),
                new BuildCheckSpec("preflight.recover-leftovers", "挪回上次中断留下的补丁分组", BuildCheckEffects.ModifiesProject,
                    PrepareRecoverLeftovers,
                    PreflightBinding(50, BuildCheckRole.Prepare)),
                new BuildCheckSpec("preflight.cdn-placeholder", "CDN 地址不是占位", BuildCheckEffects.ReadOnly, CheckCdnPlaceholder,
                    PreflightBinding(130, BuildCheckRole.Check)),
                new BuildCheckSpec("preflight.clear-font", "清掉字体里 Editor 生成的字形",
                    BuildCheckEffects.WritesFont | BuildCheckEffects.ModifiesProject, CleanupDynamicFont,
                    PreflightBinding(210, BuildCheckRole.Cleanup)),

                // ---- Release 独有 ----
                new BuildCheckSpec("release.heat-code-info", "热更代码（信息行）", BuildCheckEffects.ReadOnly, CheckHeatCodeInfo,
                    ReleaseBinding(75, BuildCheckRole.Info, "热更代码", o => o.Line,
                        runScope: BuildCheckRunScope.OutsideRun)),
                new BuildCheckSpec("release.addressables-info", "Addressables（信息行）", BuildCheckEffects.ReadOnly,
                    CheckAddressablesInfo,
                    ReleaseBinding(210, BuildCheckRole.Info, "Addressables", o => o.Line)),
                new BuildCheckSpec("release.dependencies-info", "依赖分析（信息行）", BuildCheckEffects.ReadOnly,
                    DependenciesInfoCheck.Run,
                    ReleaseBinding(230, BuildCheckRole.Info, "依赖分析", o => o.Line)),

                // ---- Build/Preflight/Release 共用 ----
                new BuildCheckSpec("preflight.atlas-organize", "整理图集清单", BuildCheckEffects.ModifiesProject, PrepareAtlas,
                    PreflightBinding(60, BuildCheckRole.Prepare, exceptionPolicy: BuildCheckExceptionPolicy.CatchToAbort,
                        failureText: e => $"整理图集清单失败：{e.Message}"),
                    ReleaseBinding(110, BuildCheckRole.Check, "图集清单",
                        o => o.Ok ? $"图集清单：{o.Report}" : $"图集清单：{o.Problem}")),
                new BuildCheckSpec("preflight.key-validation", "Key 和分组校验", BuildCheckEffects.OpensScenes, CheckKeyValidation,
                    BuildBinding(95, BuildCheckRole.Check),
                    PreflightBinding(70, BuildCheckRole.Check),
                    ReleaseBinding(120, BuildCheckRole.Check, "Key 和分组校验",
                        o => o.Ok ? "Key 和分组校验：没有错误" : $"Key 和分组校验：{o.Problem}")),
                // 内容签名：SIGN-CONFIG 校验公钥配置；SIGN-KEY 按包型选测试/生产键并核对构建身份。
                // SIGN-PROVIDER 属于最终 provider 的构建检查，不在这张表里冒充已验证。
                new BuildCheckSpec("content.sign-config", "签名配置（SIGN-CONFIG）", BuildCheckEffects.ReadOnly,
                    ContentSigningBuild.CheckConfig,
                    BuildBinding(96, BuildCheckRole.Check)),
                new BuildCheckSpec("content.sign-key", "签名密钥（SIGN-KEY）", BuildCheckEffects.ReadOnly,
                    ContentSigningBuild.CheckKey,
                    BuildBinding(97, BuildCheckRole.Check)),
                // 代码签名检查；Code 随包时不要求远程索引（in-package/builtin 例外），远程组要求 verified provider/索引覆盖。
                new BuildCheckSpec("content.sign-code", "代码签名（SIGN-CODE）", BuildCheckEffects.ReadOnly,
                    CodeBuild.CheckSignCode,
                    BuildBinding(98, BuildCheckRole.Check)),
                new BuildCheckSpec("preflight.distribution", "分发方式", BuildCheckEffects.ReadOnly, CheckDistribution,
                    PreflightBinding(80, BuildCheckRole.Check),
                    ReleaseBinding(220, BuildCheckRole.Check, "分发方式",
                        o => o.Ok ? $"分发方式：{o.Report}" : $"分发方式：{o.Problem}")),
                new BuildCheckSpec("preflight.app-update", "版本要求（强更检查）", BuildCheckEffects.ReadOnly, CheckAppUpdate,
                    PreflightBinding(90, BuildCheckRole.Check),
                    ReleaseBinding(70, BuildCheckRole.Check, "版本要求（强更检查）",
                        o => o.Ok ? $"版本要求（强更检查）：{o.Report}" : $"版本要求（强更检查）：{o.Problem}")),
                new BuildCheckSpec("preflight.tables", "表格规矩",
                    BuildCheckEffects.RunsExternalTool | BuildCheckEffects.WritesLibraryFiles, CheckTables,
                    PreflightBinding(100, BuildCheckRole.Check),
                    ReleaseBinding(80, BuildCheckRole.Check, "表格", o => o.Ok ? o.Report : $"表格：{o.Problem}")),
                new BuildCheckSpec("preflight.protocol", "协议规矩",
                    BuildCheckEffects.RunsExternalTool | BuildCheckEffects.WritesLibraryFiles, CheckProtocol,
                    PreflightBinding(110, BuildCheckRole.Check),
                    ReleaseBinding(90, BuildCheckRole.Check, "协议", o => o.Ok ? o.Report : $"协议：{o.Problem}")),
                new BuildCheckSpec("preflight.protocol-version", "协议版本（变了要加 VERSION）", BuildCheckEffects.ReadOnly,
                    CheckProtocolVersion,
                    PreflightBinding(120, BuildCheckRole.Check, onlyIfCheckProtocolVersion: true),
                    ReleaseBinding(100, BuildCheckRole.Check, "协议版本",
                        o => o.Ok ? $"协议版本：{o.Report}" : $"协议版本：{o.Problem}")),
                new BuildCheckSpec("preflight.tmp-settings", "TMP 设置", BuildCheckEffects.ReadOnly, CheckTmpSettings,
                    PreflightBinding(140, BuildCheckRole.Check),
                    ReleaseBinding(130, BuildCheckRole.Check, "TMP 设置",
                        o => o.Ok ? "TMP 设置：符合（不引用字体）" : $"TMP 设置：{o.Problem}")),
                new BuildCheckSpec("preflight.ui-text", "界面文字规矩", BuildCheckEffects.OpensScenes, CheckUiText,
                    PreflightBinding(150, BuildCheckRole.Check),
                    ReleaseBinding(140, BuildCheckRole.Check, "界面文字", o => o.Ok ? o.Report : $"界面文字：{o.Problem}")),
                new BuildCheckSpec("preflight.ui-layout", "界面适配规矩", BuildCheckEffects.OpensScenes, CheckUiLayout,
                    PreflightBinding(160, BuildCheckRole.Check),
                    ReleaseBinding(150, BuildCheckRole.Check, "屏幕适配", o => o.Ok ? o.Report : $"屏幕适配：{o.Problem}")),
                new BuildCheckSpec("preflight.audio", "声音规矩", BuildCheckEffects.OpensScenes, CheckAudio,
                    PreflightBinding(170, BuildCheckRole.Check),
                    ReleaseBinding(160, BuildCheckRole.Check, "声音", o => o.Ok ? o.Report : $"声音：{o.Problem}")),
                new BuildCheckSpec("preflight.3d-assets", "3D 资源规矩", BuildCheckEffects.ReadOnly, CheckThreeDAssets,
                    PreflightBinding(175, BuildCheckRole.Check),
                    ReleaseBinding(165, BuildCheckRole.Check, "3D 资源", o => o.Ok ? o.Report : $"3D 资源：{o.Problem}")),
                new BuildCheckSpec("preflight.input", "输入规矩", BuildCheckEffects.ReadOnly, CheckInput,
                    PreflightBinding(180, BuildCheckRole.Check),
                    ReleaseBinding(170, BuildCheckRole.Check, "输入", o => o.Ok ? o.Report : $"输入：{o.Problem}")),
                new BuildCheckSpec("preflight.ui-assets", "界面资源规矩", BuildCheckEffects.ReadOnly, CheckUiAssets,
                    PreflightBinding(190, BuildCheckRole.Check),
                    ReleaseBinding(180, BuildCheckRole.Check, "界面资源", o => o.Ok ? o.Report : $"界面资源：{o.Problem}")),
                new BuildCheckSpec("preflight.duplicates", "重复打包",
                    BuildCheckEffects.ClearsConsole | BuildCheckEffects.WritesLibraryFiles, CheckDuplicates,
                    PreflightBinding(200, BuildCheckRole.Check),
                    ReleaseBinding(190, BuildCheckRole.Check, "重复打包", o => o.Ok ? o.Report : $"重复打包：{o.Problem}")),
                // 只读矩阵 + 稳定资源路径清单：effects 只有 OpensScenes（矩阵叠加打开场景集后恢复），
                // 不跑 BundleDuplicateCheck、不重导入、不写 Library；check.resource-matrix-full 不进自动入口。
                new BuildCheckSpec("preflight.resource-matrix", "资源完备矩阵", BuildCheckEffects.OpensScenes,
                    CheckResourceMatrix,
                    PreflightBinding(205, BuildCheckRole.Check),
                    ReleaseBinding(195, BuildCheckRole.Check, "资源完备矩阵",
                        o => o.Ok ? $"资源完备矩阵：{o.Report}" : $"资源完备矩阵：{o.Problem}")),
            });
        }

        static BuildCheckBinding BuildBinding(int order, BuildCheckRole role,
            BuildCheckPackages packages = BuildCheckPackages.None, BuildCheckTargets targets = BuildCheckTargets.None) =>
            new BuildCheckBinding(BuildCheckEntry.Build, order, role, packages, targets);

        static BuildCheckBinding PreflightBinding(int order, BuildCheckRole role,
            bool onlyIfCheckProtocolVersion = false, BuildCheckExceptionPolicy? exceptionPolicy = null,
            Func<Exception, string> failureText = null) =>
            new BuildCheckBinding(BuildCheckEntry.Preflight, order, role, onlyIfCheckProtocolVersion: onlyIfCheckProtocolVersion,
                exceptionPolicy: exceptionPolicy, failureText: failureText);

        static BuildCheckBinding ReleaseBinding(int order, BuildCheckRole role, string label,
            Func<BuildCheckOutcome, string> releaseLine, BuildCheckRunScope runScope = BuildCheckRunScope.InsideRun,
            BuildCheckExceptionPolicy? exceptionPolicy = null) =>
            new BuildCheckBinding(BuildCheckEntry.Release, order, role, packages: BuildCheckPackages.Release,
                runScope: runScope, exceptionPolicy: exceptionPolicy, label: label, releaseLine: releaseLine);

        // ---- 委托：条件和失败文本与 PlayerBuild.Build / AddressablesBuild.Preflight 原内联检查逐字一致 ----

        static BuildCheckOutcome CheckPlay(BuildCheckContext context)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
                return BuildCheckOutcome.Failure("先退出 Play。");
            return BuildCheckOutcome.Success();
        }

        static BuildCheckOutcome CheckPlatform(BuildCheckContext context)
        {
            var current = EditorUserBuildSettings.activeBuildTarget;
            if (current != context.Target)
                return BuildCheckOutcome.Failure(
                    $"当前平台是 {current}，先用菜单 {JunoFrameworkTools.SwitchMenuFor(context.Target)} 切过去，等导入和编译完再出包。");
            return BuildCheckOutcome.Success();
        }

        static BuildCheckOutcome CheckWebGLTemplate(BuildCheckContext context)
        {
            if (context.Target == BuildTarget.WebGL && PlayerSettings.WebGL.template != PlayerBuild.WebGLTemplate)
                return BuildCheckOutcome.Failure($"Player Settings 的 WebGL 模板是 {PlayerSettings.WebGL.template}，应为 {PlayerBuild.WebGLTemplate}" +
                                                 "（它让文件名带 hash 的远程 bundle 缓存后不再向服务器验证）。");
            return BuildCheckOutcome.Success();
        }

        static BuildCheckOutcome CheckScenes(BuildCheckContext context)
        {
            context.Scenes = PlayerBuild.CollectScenes(out string problem);
            if (problem != null) return BuildCheckOutcome.Failure(problem);
            return BuildCheckOutcome.Success(context.Entry == BuildCheckEntry.Release ? string.Join(", ", context.Scenes) : null);
        }

        static BuildCheckOutcome CheckFirstScene(BuildCheckContext context)
        {
            bool ok = PlayerBuild.CheckFirstScene(context.Development, context.Offline, out string firstScene, out string problem);
            context.FirstScene = firstScene;
            if (!ok) return BuildCheckOutcome.Failure(problem);
            return BuildCheckOutcome.Success(context.Entry == BuildCheckEntry.Release ? firstScene : null);
        }

        static BuildCheckOutcome CheckSceneCameras(BuildCheckContext context) =>
            PlayerBuild.CheckSceneCameras(context.Development, out string problem)
                ? BuildCheckOutcome.Success()
                : BuildCheckOutcome.Failure(problem);

        static BuildCheckOutcome CheckOrientation(BuildCheckContext context)
        {
            var screenMode = ScreenFitSetup.ProjectMode;
            string problem = ScreenFitSetup.OrientationProblem(screenMode);
            if (problem != null) return BuildCheckOutcome.Failure(problem);
            return BuildCheckOutcome.Success(context.Entry == BuildCheckEntry.Release ? screenMode.ToString() : null);
        }

        static BuildCheckOutcome CheckCodeRules(BuildCheckContext context) =>
            CodeRules.Check(out string problem) ? BuildCheckOutcome.Success() : BuildCheckOutcome.Failure(problem);

        static BuildCheckOutcome CheckQualityRules(BuildCheckContext context) =>
            QualityRules.Check(out string problem, out string report) ? BuildCheckOutcome.Success(context.Entry == BuildCheckEntry.Release ? report : null) : BuildCheckOutcome.Failure(problem);

        static BuildCheckOutcome CheckSystemSettings(BuildCheckContext context) =>
            SystemSettingsCheck.Check(out string problem, out string report) ? BuildCheckOutcome.Success(report) : BuildCheckOutcome.Failure(problem);

        static BuildCheckOutcome CheckAndroidSdk(BuildCheckContext context)
        {
            if (context.Target == BuildTarget.Android && !AndroidSdkCheck.Check(out string problem, out _))
                return BuildCheckOutcome.Failure(problem);
            return BuildCheckOutcome.Success();
        }

        static BuildCheckOutcome CheckScriptCompilation(BuildCheckContext context)
        {
            if (!context.Development && !PlayerBuild.CheckScripts(context.Target, out string problem))
                return BuildCheckOutcome.Failure(problem);
            if (context.Entry != BuildCheckEntry.Release) return BuildCheckOutcome.Success();
            var devOnly = CodeRules.DevOnlyAssemblies().Select(a => a.Name).ToList();
            return BuildCheckOutcome.Success(devOnly.Count > 0
                ? $"正式包不含只给开发包的 {string.Join("、", devOnly)}，开发包含"
                : "工程里没有只给开发包的程序集");
        }

        static BuildCheckOutcome CheckReleaseServerUrl(BuildCheckContext context) =>
            PlayerBuild.CheckReleaseServerUrl(out string problem) ? BuildCheckOutcome.Success() : BuildCheckOutcome.Failure(problem);

        static BuildCheckOutcome CheckReleaseSdkUrl(BuildCheckContext context) =>
            PlayerBuild.CheckReleaseSdkUrl(context.Target, out string problem) ? BuildCheckOutcome.Success() : BuildCheckOutcome.Failure(problem);

        // ---- Preflight 委托 ----

        static BuildCheckOutcome CheckPreflightSettings(BuildCheckContext context) =>
            context.Settings == null
                ? BuildCheckOutcome.Failure("找不到 Addressables 设置。")
                : BuildCheckOutcome.Success();

        static BuildCheckOutcome CheckPreflightVersion(BuildCheckContext context)
        {
            string problem = PatchManifestBuild.VersionMismatchProblem(context.Settings);
            return problem == null ? BuildCheckOutcome.Success() : BuildCheckOutcome.Failure(problem);
        }

        static BuildCheckOutcome CheckPreflightUnsavedScenes(BuildCheckContext context)
        {
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (scene.isDirty)
                    return BuildCheckOutcome.Failure($"场景 {scene.path} 有未保存的修改，先保存。");
            }
            return BuildCheckOutcome.Success();
        }

        static BuildCheckOutcome PrepareRecoverLeftovers(BuildCheckContext context)
        {
            string recovered = ContentPatch.RecoverLeftovers(context.Settings);
            if (recovered != null) Debug.LogWarning($"[Build] {context.Operation}前：{recovered}");
            return BuildCheckOutcome.Success();
        }

        static BuildCheckOutcome PrepareAtlas(BuildCheckContext context)
        {
            string report = UiAtlasOrganizer.Organize(context.Settings);
            if (context.Entry == BuildCheckEntry.Preflight)
                Debug.Log($"[Build] {context.Operation}前整理图集：{report}");
            return BuildCheckOutcome.Success(report);
        }

        static BuildCheckOutcome CheckKeyValidation(BuildCheckContext context)
        {
            if (context.Settings == null) return BuildCheckOutcome.Failure("找不到 Addressables 设置。");
            // ValidateAll：原有规则 + 场景/预制体组件和项目配置 SO 的 [AddressableKey] 内容扫描；菜单 check.keys 共用同一入口。
            var errors = AssetKeyValidator.ValidateAll(context.Settings)
                .Where(i => i.Severity == IssueSeverity.Error).ToList();
            if (errors.Count == 0) return BuildCheckOutcome.Success();
            if (context.Entry == BuildCheckEntry.Release)
                return BuildCheckOutcome.Failure(
                    $"{errors.Count} 个错误：\n  - " + string.Join("\n  - ", errors.Select(e => e.Message)));
            return BuildCheckOutcome.Failure(
                $"资源规范校验有 {errors.Count} 个错误：\n- " + string.Join("\n- ", errors.Select(e => e.Message)));
        }

        static BuildCheckOutcome CheckDistribution(BuildCheckContext context)
        {
            // 产品构建的分发读 context.BuildPlan；没有计划（非产品工具/独立检查）按当前平台在线产品解析
            // （ProductDefaults，fail-closed：未知平台/解析失败就是这项检查的失败，不回退旧平台级分发）。
            BuildPlan plan = context.BuildPlan;
            if (plan == null && !ProductDefaults.TryOnlinePlanFor(context.Target, out plan, out string planProblem))
                return BuildCheckOutcome.Failure(planProblem);
            if (!BuildPlanScope.TryParseDistribution(plan.Product.Distribution, out var mode))
                return BuildCheckOutcome.Failure(
                    $"产品 {plan.Product.Id} 的 distribution \"{plan.Product.Distribution}\" 不是 Web/Mobile/Standalone。");
            if (!ContentDistribution.Check(context.Settings, context.Target, mode, plan.Groups, out string problem))
                return BuildCheckOutcome.Failure(problem);
            if (context.Entry == BuildCheckEntry.Release)
                return BuildCheckOutcome.Success(ContentDistribution.Describe(context.Settings, mode, plan.Groups));
            return BuildCheckOutcome.Success();
        }

        static BuildCheckOutcome CheckAppUpdate(BuildCheckContext context)
        {
            string problem = AppUpdateSettings.Problem(context.Target, PlayerSettings.bundleVersion);
            if (problem != null)
                return context.Entry == BuildCheckEntry.Release
                    ? BuildCheckOutcome.Failure(problem)
                    : BuildCheckOutcome.Failure($"{problem}（菜单 {JunoFrameworkTools.MenuAppUpdate}）。");
            string warning = AppUpdateSettings.Warning(context.Target, PlayerSettings.bundleVersion);
            if (context.Entry == BuildCheckEntry.Release)
            {
                string line = $"这次版本 {PlayerSettings.bundleVersion}，{AppUpdateSettings.PolicyFor(context.Target)}" +
                              (warning != null ? "；" + warning : "");
                return new BuildCheckOutcome { Ok = true, Warning = warning, Report = line, Line = line };
            }
            if (warning != null)
            {
                Debug.LogWarning($"[Build] {context.Operation}：{warning}");
                return new BuildCheckOutcome { Ok = true, Warning = warning };
            }
            return BuildCheckOutcome.Success();
        }

        static BuildCheckOutcome CheckTables(BuildCheckContext context) =>
            TableRules.Check(out string problem, out string report)
                ? BuildCheckOutcome.Success(report)
                : BuildCheckOutcome.Failure(problem);

        static BuildCheckOutcome CheckProtocol(BuildCheckContext context) =>
            ProtocolRules.Check(out string problem, out string report)
                ? BuildCheckOutcome.Success(report)
                : BuildCheckOutcome.Failure(problem);

        static BuildCheckOutcome CheckProtocolVersion(BuildCheckContext context)
        {
            string bumpProblem = ProtocolRules.VersionBumpProblem(context.Target.ToString(), context.ProtocolProfileName,
                context.ProtocolDistributionMode, context.Settings.PlayerBuildVersion, out string protocolNote);
            return bumpProblem == null ? BuildCheckOutcome.Success(protocolNote) : BuildCheckOutcome.Failure(bumpProblem);
        }

        static BuildCheckOutcome CheckCdnPlaceholder(BuildCheckContext context)
        {
            string loadPath = context.Settings.profileSettings.EvaluateString(context.Settings.activeProfileId,
                context.Settings.profileSettings.GetValueByName(context.Settings.activeProfileId, AssetConventions.RemoteLoadPath));
            if (loadPath != null && loadPath.Contains(AssetConventions.CdnPlaceholderHost))
                return BuildCheckOutcome.Failure(
                    $"当前 profile 的 {AssetConventions.RemoteLoadPath} 还是占位地址（{loadPath}），先填上 CDN 地址。");
            return BuildCheckOutcome.Success();
        }

        static BuildCheckOutcome CheckTmpSettings(BuildCheckContext context) =>
            UiFontTools.CheckTmpSettings(out string problem) ? BuildCheckOutcome.Success() : BuildCheckOutcome.Failure(problem);

        static BuildCheckOutcome CheckUiText(BuildCheckContext context) =>
            UiTextRules.Check(context.Settings, out string problem, out string report)
                ? BuildCheckOutcome.Success(report)
                : BuildCheckOutcome.Failure(problem);

        static BuildCheckOutcome CheckUiLayout(BuildCheckContext context) =>
            UiLayoutRules.Check(out string problem, out string report)
                ? BuildCheckOutcome.Success(report)
                : BuildCheckOutcome.Failure(problem);

        static BuildCheckOutcome CheckAudio(BuildCheckContext context) =>
            AudioRules.Check(out string problem, out string report)
                ? BuildCheckOutcome.Success(report)
                : BuildCheckOutcome.Failure(problem);

        static BuildCheckOutcome CheckThreeDAssets(BuildCheckContext context) =>
            ThreeDAssetRules.Check(out string problem, out string report)
                ? BuildCheckOutcome.Success(report)
                : BuildCheckOutcome.Failure(problem);

        static BuildCheckOutcome CheckInput(BuildCheckContext context) =>
            InputRules.Check(out string problem, out string report)
                ? BuildCheckOutcome.Success(report)
                : BuildCheckOutcome.Failure(problem);

        static BuildCheckOutcome CheckUiAssets(BuildCheckContext context) =>
            UiAssetRules.Check(context.Settings, out string problem, out string report)
                ? BuildCheckOutcome.Success(report)
                : BuildCheckOutcome.Failure(problem);

        static BuildCheckOutcome CheckDuplicates(BuildCheckContext context) =>
            BundleDuplicateCheck.Check(context.Settings, out string problem, out string report)
                ? BuildCheckOutcome.Success(report)
                : BuildCheckOutcome.Failure(problem);

        static BuildCheckOutcome CheckResourceMatrix(BuildCheckContext context) =>
            ResourceMatrixPreflightCheck.Check();

        // ---- Release 独有委托 ----

        static BuildCheckOutcome CheckHeatCodeInfo(BuildCheckContext context)
        {
            // 产品计划按 update 判断代码热更，不再只按 backend 猜；旧入口仍按平台事实。
            var facts = context.Facts;
            var target = facts != null ? facts.Target : context.Target;
            bool? planHot = CodeBuild.CodeHotUpdatableForPlan(context.BuildPlan);
            bool hotUpdatable = planHot ?? (facts != null ? facts.ScriptingBackend == "IL2CPP" : CodeBuild.IsCodeHotUpdatable(target));
            string update = context.BuildPlan?.Product?.Update ?? facts?.Update;
            var hot = context.BuildPlan?.HotUpdate?.HotOrder != null
                ? context.BuildPlan.HotUpdate.HotOrder.Where(entry => !entry.DevOnly).Select(entry => entry.Name).ToList()
                : CodeBuild.HotAssembliesFor(false);
            string line = hotUpdatable
                ? $"热更代码：从 Code 分组加载（HybridCLR，update={(update ?? "旧入口")}），正式包的热更程序集 {string.Join(", ", hot)}（只给开发包的不在里面）"
                : update != null
                    ? $"热更代码：update={update} 只更新资源，代码随包、不热更（{string.Join(", ", hot)}）"
                    : $"热更代码：{target} 用 Mono，热更程序集编进包里、不热更（{string.Join(", ", hot)}）";
            return BuildCheckOutcome.Success(line: line);
        }

        static BuildCheckOutcome CheckAddressablesInfo(BuildCheckContext context)
        {
            var planGroups = context.BuildPlan?.Groups;
            if (planGroups != null)
            {
                // 产品只列计划内分组，计划外的明确标成“构建时排除”，不再把 settings.groups 全算进来。
                var wanted = new System.Collections.Generic.HashSet<string>(
                    ContentDistribution.PlanGroupNames(planGroups), System.StringComparer.Ordinal);
                bool production = context.Settings.profileSettings.GetProfileName(context.Settings.activeProfileId) ==
                                  AssetConventions.ProductionProfile;
                var included = context.Settings.groups
                    .Where(g => g != null && wanted.Contains(g.Name))
                    .Where(g => !(production && g.Name == AssetConventions.TestGroup))
                    .Select(g => $"{g.Name}（{g.entries.Count} 个资源）");
                var outside = ContentDistribution.OutsidePlan(context.Settings, planGroups);
                string suffix = outside.Count == 0 ? "计划外分组：无" : $"计划外分组（构建时排除）：{string.Join(", ", outside)}";
                return BuildCheckOutcome.Success(line:
                    $"Addressables（产品计划 local/resident/onDemand，{suffix}）：" + string.Join(", ", included));
            }
            var all = context.Settings.groups
                .Where(g => g != null && g.Name != AssetConventions.TestGroup)
                .Where(g => g.GetSchema<UnityEditor.AddressableAssets.Settings.GroupSchemas.BundledAssetGroupSchema>()
                    ?.IncludeInBuild == true)
                .Select(g => $"{g.Name}（{g.entries.Count} 个资源）");
            return BuildCheckOutcome.Success(line:
                $"Addressables（{AssetConventions.ProductionProfile} 下参与构建，{AssetConventions.TestGroup} 组临时排除）：" +
                string.Join(", ", all));
        }

        static BuildCheckOutcome CleanupDynamicFont(BuildCheckContext context)
        {
            UiFontTools.ClearDynamicFontData();
            return BuildCheckOutcome.Success();
        }
    }
}
