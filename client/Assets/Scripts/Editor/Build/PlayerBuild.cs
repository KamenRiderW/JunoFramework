using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.Build;
using UnityEditor.Build.Player;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;
using JunoFramework.Game;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 出包：出开发包、正式包和本地测试正式包，出包前依次做检查、准备代码和完整构建。
    /// 第 11 项。包里只有 Boot 场景，其余场景都在 Addressables 里。开发包 / 正式包：
    /// - 开发包：Development Build，开发 profile（Default，含 Test 组，测试场景在 Test 组里）。
    /// - 正式包：非 Development，Production profile（Test 组临时排除，测试场景和测试资源一起排除）；
    ///  测试程序集 JunoFramework.Tests.Framework / JunoFramework.Tests.Gameplay、开发者功能 JunoFramework.Dev、JunoFramework.Dev.Hot只在 Editor 和开发包里编译（define constraint），正式包里没有。
    /// 出包前检查：Build Settings 里只有 Boot；Boot 场景里 Bootstrap 配的第一个场景在 Addressables 里是场景（正式包里还不能在 Test 组）；
    /// 每个场景的主相机（打开场景查）；代码规矩（CodeRules）；正式包的脚本。
    /// 流程：检查 → 切到对应 profile → 构建前检查（AddressablesBuild.Preflight：图集、校验、各项规矩、协议版本；都便宜，放在 HybridCLR 的生成之前）
    /// → 准备代码（CodeBuild）→ Addressables 完整构建（AddressablesBuild，含存档；按当前平台的分发方式临时切换分组的进包 / 远程，第 13 项）
    /// → 出包（进包的内容从 Library 带进安装包）→ 打印构建报告 → 恢复 profile（finally 里）。
    /// 开发包临时打开 Player Settings 的 Frame Timing Stats（性能测量用），出完还原。
    /// 真实 CDN 地址定下来之前，正式包出不了（Production profile 是占位地址）；BuildLocalRelease 出一个内容地址指向本机的正式包，只用于本地测试。
    /// 不会自动切平台（切平台要重新导入资源、重新编译，之后才能出包），当前平台不对时先用"切换平台"菜单切过去。
    /// WebGL 包要求用项目自己的模板（WebGLTemplate）。
    /// 产物在 Builds/[平台]/[Development|ReleaseLocal|Release]/（不进 git）。
    /// </summary>
    public static class PlayerBuild
    {
        public const string BootScenePath = AssetConventions.BootScenePath;

        /// <summary>
        /// WebGL 模板（Assets/WebGLTemplates/JunoFramework/，第 12 项）：和 Default 只差 cacheControl，文件名带内容 hash 的 bundle 缓存后不再向服务器验证。
        /// 设置丢了不会报错，只会悄悄变回每次验证，所以出 WebGL 包前检查。
        /// </summary>
        public const string WebGLTemplate = "PROJECT:JunoFramework";

        /// <summary>本地测试用的正式包的远程加载地址：和开发 profile 一样指向本机（端口是 Hosting Service 的）。</summary>
        public const string LocalReleaseLoadPath = AssetConventions.DevelopmentRemoteLoadPath;

        /// <summary>
        /// 出本地测试用的正式包：真实 CDN（的 C2）还没有时，先验证开发包测不到的问题
        /// （开发包带着测试程序集，它引用的代码不会被裁掉；正式包里没有它）。和正式包只差这几点，出完全部还原：
        /// - Production profile 的 Remote.LoadPath 临时换成 LocalReleaseLoadPath；内容在 ServerData/Production/[平台]/，
        ///   用 python Tools/serve_webgl.py --build Builds/[平台]/ReleaseLocal --data ServerData/Production/[平台] 提供（先停掉 Hosting Service）；
        /// - Player Settings 的 "Allow downloads over HTTP" 临时改成 Always allowed（正式包默认不许用 HTTP 下载）；
        /// - 产物放 Builds/[平台]/ReleaseLocal/（安卓、Windows、WebGL；WebGL 是加的，量正式包的 wasm、data 大小，
        ///   包用 Player Settings 的 Brotli 压缩，serve_webgl.py 会带上 Content-Encoding）；
        /// - 构建写出的 Production 存档整个版本文件夹还原（内容状态存档、发版信息、代码存档 Code/ 等；原来没有就删掉）：
        ///   它们是正式发布版本的热更依据、进 git，本地测试的不能留，也不能覆盖已发布版本的。
        /// 这个包不能发布：内容地址是本机。
        /// </summary>
        public static BuildReport BuildLocalRelease(BuildTarget target, bool offline = false) =>
            BuildLocalRelease(target, offline, null, null);

        /// <summary>
        /// 产品构建用：outputOverride 是指定的安装包路径；archiveBuilt 在还原 Production 存档之前调用（参数是刚构建出的存档文件夹），
        /// 用来留一份基线给 ContentUpdate 补丁构建（plan §4.2 / G3-9 A）。
        /// </summary>
        internal static BuildReport BuildLocalRelease(BuildTarget target, bool offline, string outputOverride,
            Action<string> archiveBuilt)
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            var profiles = settings.profileSettings;
            string profileId = profiles.GetProfileId(AssetConventions.ProductionProfile);
            string loadPath = profiles.GetValueByName(profileId, AssetConventions.RemoteLoadPath);
            var http = PlayerSettings.insecureHttpOption;
            // 产品构建的分发来自 BuildPlanScope；没有 scope 时按当前平台在线产品解析（ProductDefaults，fail-closed）。
            string archive = BuildPaths.Resolve(AddressablesBuild.ArchivePath(target.ToString(), AssetConventions.ProductionProfile,
                BuildPlanScope.DistributionFor(target), settings.PlayerBuildVersion));
            // 存档所在的整个版本文件夹一起还原：旁边还有发版信息、代码存档 Code。
            string archiveDir = Path.GetDirectoryName(archive).Replace('\\', '/');
            var archiveBefore = SnapshotFolder(archiveDir);
            try
            {
                profiles.SetValue(profileId, AssetConventions.RemoteLoadPath, LocalReleaseLoadPath);
                PlayerSettings.insecureHttpOption = InsecureHttpOption.AlwaysAllowed;
                var report = Build(target, false, localTest: true, offline: offline, outputOverride: outputOverride);
                // 在 finally 还原/删掉存档之前留基线：本地测试正式包出完会删掉这次构建的 Production 存档，
                // 之后 ContentUpdate 需要用它作为“发版时”的依据。
                if (archiveBuilt != null && report != null && report.summary.result == BuildResult.Succeeded)
                    archiveBuilt(archiveDir);
                return report;
            }
            finally
            {
                profiles.SetValue(profileId, AssetConventions.RemoteLoadPath, loadPath);
                // SetValue 之后设置对象不一定标成已修改（实测：出包过程中临时值已经存盘，还原后 SaveAssets 没写回去），显式标记再存。
                EditorUtility.SetDirty(settings);
                AssetDatabase.SaveAssetIfDirty(settings);
                PlayerSettings.insecureHttpOption = http;
                RestoreFolder(archiveDir, archiveBefore);
                AssetDatabase.SaveAssets();

                string saved = File.ReadAllText(BuildPaths.Resolve(AssetDatabase.GetAssetPath(settings)));
                if (saved.Contains($"m_Value: {loadPath}")) // 磁盘上确认还原了（占位地址不含需要转义的字符）
                    Debug.Log($"[Build] 本地测试正式包：已还原 Production 的 {AssetConventions.RemoteLoadPath}（{loadPath}）、HTTP 设置（{http}）、Production 存档 {archiveDir}/（{(archiveBefore != null ? "原来的" : "已删除")}）。");
                else
                    Debug.LogError($"[Build] 本地测试正式包：Production 的 {AssetConventions.RemoteLoadPath} 没有还原到磁盘上，应为 {loadPath}；检查 AddressableAssetSettings.asset，不要提交临时地址。");
            }
        }

        /// <summary>读出文件夹里的所有文件（相对路径 → 内容）；文件夹不存在返回 null。</summary>
        internal static Dictionary<string, byte[]> SnapshotFolder(string folder)
        {
            if (!Directory.Exists(folder)) return null;
            return Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
                .ToDictionary(f => f.Substring(folder.Length).TrimStart('/', '\\'), File.ReadAllBytes);
        }

        /// <summary>把文件夹还原成 SnapshotFolder 时的样子；当时不存在就删掉，连同因此变空的上级目录（到 ContentState/ 为止）。</summary>
        internal static void RestoreFolder(string folder, Dictionary<string, byte[]> snapshot)
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
            if (snapshot != null)
            {
                Directory.CreateDirectory(folder);
                foreach (var pair in snapshot)
                {
                    string path = Path.Combine(folder, pair.Key);
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    File.WriteAllBytes(path, pair.Value);
                }
                return;
            }
            var dir = new DirectoryInfo(Path.GetDirectoryName(folder));
            var stop = new DirectoryInfo(AssetConventions.ContentStateArchiveFolder).FullName;
            while (dir != null && dir.Exists && dir.FullName != stop && dir.GetFileSystemInfos().Length == 0)
            {
                dir.Delete();
                dir = dir.Parent;
            }
        }

        public static bool Switch(BuildTarget target)
        {
            if (EditorUserBuildSettings.activeBuildTarget == target)
            {
                Debug.Log($"[Build] 当前平台已经是 {target}。");
                return true;
            }
            return EditorUserBuildSettings.SwitchActiveBuildTarget(BuildPipeline.GetBuildTargetGroup(target), target);
        }

        /// <summary>离线包（3a-3a）：用 BuildPlayerOptions.extraScriptingDefines 只给这次 Player 构建加这个 define（Editor 保持联网编译）。</summary>
        public const string OfflineDefine = "JUNOFRAMEWORK_OFFLINE";

        /// <summary>出包。返回构建报告；检查没通过或构建失败时返回 null（原因在 Console 里）。localTest 只给 BuildLocalRelease 用。</summary>
        public static BuildReport Build(BuildTarget target, bool development) => Build(target, development, false, false);

        /// <summary>出离线包（JUNOFRAMEWORK_OFFLINE，3a-3a）：开发/正式口径照旧，只把入口和启动流程换成离线的。</summary>
        public static BuildReport Build(BuildTarget target, bool development, bool offline) => Build(target, development, false, offline);

        /// <summary>
        /// 离线包硬保护：JUNOFRAMEWORK_OFFLINE 只加给 BuildPlayer 的 Player 构建，而 HybridCLR 的 CompileDll
        /// 在它之前、拿不到这个 define。Windows Mono 的 Code 组是内嵌代码（builtin），不受影响；其它平台或 IL2CPP 会出成
        /// “半离线包”（Game.Hot 仍连服务器），必须中止。IL2CPP 的 define 兜底和 Android/WebGL 离线支持留待后续。
        /// </summary>
        internal static bool CheckOfflineSupported(BuildTarget target, out string problem)
        {
            if (target != BuildTarget.StandaloneWindows64)
            {
                problem = $"离线包只支持 Windows Mono（当前平台：{target}）。{target} 上 HybridCLR 的 Code 组拿不到 {OfflineDefine}，会出成半离线包；其它平台的离线支持留待后续。";
                return false;
            }
            ScriptingImplementation backend = PlayerSettings.GetScriptingBackend(BuildPipeline.GetBuildTargetGroup(target));
            if (backend != ScriptingImplementation.Mono2x)
            {
                problem = $"离线包只支持 Windows Mono（当前 scripting backend：{backend}）。IL2CPP 下 HybridCLR 的 Code 组拿不到 {OfflineDefine}，会出成半离线包；IL2CPP 的离线支持留待后续。";
                return false;
            }
            problem = null;
            return true;
        }

        internal static BuildReport Build(BuildTarget target, bool development, bool localTest, bool offline,
            string outputOverride = null)
        {
            string kind = development ? (offline ? "离线开发包" : "开发包")
                : localTest ? (offline ? "离线正式包（本地测试）" : "正式包（本地测试）")
                : (offline ? "离线正式包" : "正式包");
            string operation = $"出{kind}";
            // 离线包硬保护：JUNOFRAMEWORK_OFFLINE 只通过 BuildPlayerOptions.extraScriptingDefines 给 Player 构建，
            // HybridCLR 的 CompileDll 在 BuildPlayer 之前跑、拿不到这个 define。Windows Mono 的 Code 组是内嵌代码，不受影响；
            // 其它平台/IL2CPP 会出成“半离线包”（Game.Hot 仍连服务器），所以直接中止。IL2CPP 兜底留待后续。
            if (offline && !CheckOfflineSupported(target, out string offlineProblem))
            {
                Debug.LogError($"[Build] {operation}中止：{offlineProblem}");
                return null;
            }
            // 出包前检查（Build 17 项）：ID/顺序/条件/失败文本由检查表登记，runner 失败即停。
            // Settings 先取：key-validation 和后面的 Preflight 读同一份 Addressables 设置。
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            // 产品构建带计划（BuildPlanScope）；没有 scope 的非产品入口按当前平台在线产品解析（ProductDefaults，fail-closed）。
            BuildPlan checkPlan;
            var scope = BuildPlanScope.Current;
            if (scope != null) checkPlan = scope.Plan;
            else if (!ProductDefaults.TryOnlinePlanFor(target, out checkPlan, out string planProblem))
            {
                Debug.LogError($"[Build] {operation}中止：{planProblem}");
                return null;
            }
            BuildCheckContext context;
            try
            {
                context = new BuildCheckContext(BuildCheckEntry.Build, operation, target, development, localTest, checkProtocolVersion: true)
                {
                    Settings = settings,
                    Offline = offline,
                    BuildPlan = checkPlan,
                };
            }
            catch (ArgumentOutOfRangeException e)
            {
                Debug.LogError($"[Build] {operation}中止：{e.Message}");
                return null;
            }
            var checks = new BuildCheckRunner(BuildCheckDefinitions.Table).Run(BuildCheckEntry.Build, context);
            if (!checks.Ok)
            {
                if (checks.ConfigurationProblems.Count > 0)
                    Debug.LogError($"[Build] {operation}中止：检查表配置错误：" + string.Join("；", checks.ConfigurationProblems));
                else
                    Debug.LogError($"[Build] {operation}中止：{checks.Results.First(result => result.Failed).Problem}");
                return null;
            }
            // 检查表把两个产物写在 context 上；后面 BuildPlayerOptions/LogReport 直接用，缺了说明表或委托错了。
            var scenes = context.Scenes;
            string firstScene = context.FirstScene;
            if (scenes == null || scenes.Length == 0 || string.IsNullOrEmpty(firstScene))
            {
                Debug.LogError($"[Build] {operation}中止：检查表配置错误：检查没有给出包里的场景或第一个场景。");
                return null;
            }

            string previousProfile = settings.activeProfileId;
            string profileName = development ? AssetConventions.DevelopmentProfile : AssetConventions.ProductionProfile;
            bool frameTimingStats = PlayerSettings.enableFrameTimingStats;
            string probeManifest = null;
            bool createdStreamingAssets = false;
            try
            {
                // Frame Timing Stats 只在开发包里打开（UiCameraBenchmark 读整帧的 CPU / GPU 耗时），项目里保持关闭。
                PlayerSettings.enableFrameTimingStats = development;
                settings.activeProfileId = settings.profileSettings.GetProfileId(profileName);
                // Addressables 的离线口径是 update=None（没有远程 catalog/补丁），不是 OfflineGameplay（plan §4.2）。
                // Preflight 和 FullBuild 必须用同一个口径，否则一个按离线查第一个场景、一个按联网构建。
                bool addressablesOffline = BuildPlanScope.Current?.AddressablesOffline ?? offline;

                // 构建前检查（图集整理、校验器、各项规矩、协议版本）先做：都便宜，不通过就不用等后面 HybridCLR 的生成（安卓约 1 分钟、WebGL 2–4 分钟）。
                if (!AddressablesBuild.Preflight(settings, $"出{kind}", checkProtocolVersion: true, out string checksReport, offline: addressablesOffline)) return null;

                // 代码：按平台设 HybridCLR、生成 Code 分组的文件，一直保持到出完包（HybridCLR 生成的东西和出包要一致）。
                using var code = CodeBuild.BeginBuild(target, development, out string hotCodeProblem, out string codeReport);
                if (hotCodeProblem != null)
                {
                    Debug.LogError($"[Build] 出{kind}中止：{hotCodeProblem}");
                    return null;
                }
                Debug.Log($"[Build] {codeReport}");

                // 开发包的存档只留本地（.gitignore），直接覆盖；正式包的存档已存在时弹框确认（已发布的版本不要覆盖）。
                // 本地测试的正式包直接覆盖：BuildLocalRelease 出完会还原原来的存档。
                if (!AddressablesBuild.FullBuild(interactive: !development && !localTest && !Application.isBatchMode, overwriteArchive: development || localTest, preflightReport: checksReport, offline: addressablesOffline))
                {
                    Debug.LogError($"[Build] 出{kind}中止：Addressables 完整构建没有成功（原因见上面的 [Build] 日志）。");
                    return null;
                }

                // 常驻类型探针清单（plan §4.3）：从这次产品计划写进 StreamingAssets，BuildPlayer 会把它打进包；
                // finally 删除生成文件和 .meta（.gitignore 也挡一层，构建中途崩了不脏工作区）。写不出来就中止，不能出没有探针的包。
                BuildPlan productPlan = BuildPlanScope.Current?.Plan;
                // 构建身份 + 选中公钥：BuildPlayer 前写进 Assets/Resources/，构建后删除。
                // update=None 的产品没有远程内容，不注入/不签名；Resources/CodeAndResources 注入。
                if (productPlan != null && productPlan.IsProduct &&
                    productPlan.Product.Update != BuildPlanScope.UpdateNone)
                {
                    if (!ContentSigningBuild.TryWritePlayerAssets(productPlan, target, development, localTest,
                            out string identityProblem))
                    {
                        Debug.LogError($"[Build] {operation}中止：{identityProblem}");
                        return null;
                    }
                }
                if (productPlan != null && productPlan.IsProduct)
                {
                    string streamingAssets = BuildPaths.Resolve("Assets/StreamingAssets");
                    if (!Directory.Exists(streamingAssets))
                    {
                        Directory.CreateDirectory(streamingAssets);
                        createdStreamingAssets = true;
                    }
                    probeManifest = L2ProbeManifest.Write(productPlan, L2ProbeManifest.AssetPath);
                    if (probeManifest == null)
                    {
                        Debug.LogError($"[Build] 出{kind}中止：L2 探针清单没有写成（{L2ProbeManifest.AssetPath}）。");
                        return null;
                    }
                    Debug.Log($"[Build] L2 探针清单：{probeManifest}（probe 模块 {productPlan.Probe.Count} 个；构建后删除）。");
                }

                // Android 的 backend/ARM64/buildAppBundle 由 ProductBuildRunner 单所有者设置/还原，这里不再永久改设置。
                var options = new BuildPlayerOptions
                {
                    scenes = scenes,
                    target = target,
                    targetGroup = BuildPipeline.GetBuildTargetGroup(target),
                    locationPathName = string.IsNullOrWhiteSpace(outputOverride)
                        ? OutputPath(target, development, localTest, offline)
                        : outputOverride,
                    options = development ? BuildOptions.Development : BuildOptions.None,
                };
                // 离线 define 只加给这次 Player 构建（不写进 PlayerSettings，Editor 始终按联网编译；3a-3a）。
                if (offline) options.extraScriptingDefines = new[] { OfflineDefine };
                // 旧安装包先挪到 Backups，误点了能退回上一版，也方便对比新旧包的大小。
                string backup = BuildBackups.BackupPlayer(options.locationPathName, target == BuildTarget.WebGL);
                // 运行时改过的 ScriptableObject 会被 Unity 序列化进 Library/PlayerDataCache/<平台>，磁盘上的 .asset 没变时
                // BuildPlayer 会复用这份旧值（因此连出两个坏 Windows 包）。出包前清掉，失败就中止。
                if (!ClearPlayerDataCache(target, out string cacheProblem))
                {
                    Debug.LogError($"[Build] 出{kind}中止：{cacheProblem}\n旧安装包已挪到 Backups/，新包没有生成。");
                    return null;
                }
                var report = BuildPipeline.BuildPlayer(options);
                if (report.summary.result == BuildResult.Succeeded)
                {
                    try
                    {
                        BeforePlayerArchiveStrippedForTest?.Invoke(); // 测试缝：模拟“占用 zip / 收尾失败”，正常出包为 null
                        CodeBuild.ArchiveStripped(); // 存档里换成这次出包真正裁剪出来的随包 DLL
                    }
                    catch (Exception e)
                    {
                        // 安装包已经出好，只是内容存档里裁剪后的随包代码（Code/stripped-aot.zip）没换成这次出包的：区分“出包成功、收尾失败”。
                        Debug.LogError($"[Build] 出{kind}成功，但存档收尾失败（安装包已生成）：{e.Message}\n" +
                                       "存档里的裁剪后随包代码（Code/stripped-aot.zip）还是上次的；热更构建前重新出一次包，或检查存档目录和这个 zip 是否被占用。");
                    }
                }
                LogReport(report, kind, profileName, scenes, firstScene, target, backup);
                return report.summary.result == BuildResult.Succeeded ? report : null;
            }
            finally
            {
                // 探针清单/签名身份是构建期的临时资源：先删，再还原 profile/设置/存盘，避免它被 SaveAssets 留在工作区。
                if (probeManifest != null) L2ProbeManifest.Delete(L2ProbeManifest.AssetPath);
                ContentSigningBuild.CleanupPlayerAssets();
                if (createdStreamingAssets) L2ProbeManifest.DeleteCreatedFolderIfEmpty();
                settings.activeProfileId = previousProfile;
                PlayerSettings.enableFrameTimingStats = frameTimingStats;
                AssetDatabase.SaveAssets();
                // 单所有者核对：activeProfile / frameTimingStats 必须回到构建前；不一致时明确告诉要人工恢复哪一项。
                if (settings.activeProfileId != previousProfile)
                    Debug.LogError($"[Build] 状态还原失败：Addressables activeProfile 应为 {previousProfile}，实际 {settings.activeProfileId}。");
                if (PlayerSettings.enableFrameTimingStats != frameTimingStats)
                    Debug.LogError($"[Build] 状态还原失败：Frame Timing Stats 应为 {frameTimingStats}，实际 {PlayerSettings.enableFrameTimingStats}。");
            }
        }

        /// <summary>
        /// 检查正式包会包含什么，不出包（菜单 JunoFramework/检查/正式包内容检查）：出包前检查和构建前检查（Preflight）的各项按正式包都跑一遍、不在第一个问题停下——
        /// 包里的场景（只能有 Boot）、第一个场景（在 Addressables 里、不在 Test 组）、场景相机、屏幕方向、代码规矩、版本要求、表格规矩、协议规矩和协议版本、
        /// 图集清单（先和构建前一样整理，会改文件，第 9 项）、Key 和分组校验、TMP 设置、界面文字、界面适配、声音、输入、界面资源、重复打包、
        /// 脚本（按正式包 / 开发包各编译一遍，看只给开发包的程序集在不在）、Addressables（Production 下哪些组参与构建）、分发方式。返回是否全部符合预期。
        /// 每一项单独跑：哪一项抛了异常就记成那一项的失败，其余照样跑完、报告照样出。
        /// 27 项由 BuildCheckDefinitions 的 Release binding 登记（ID、顺序、行文本、异常策略都在那里）。
        /// </summary>
        public static bool CheckReleaseContents(BuildTarget target, bool offline = false)
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            // 没有产品构建 scope 时按当前平台在线产品解析（ProductDefaults，fail-closed）；独立检查也一样。
            BuildPlan checkPlan;
            var scope = BuildPlanScope.Current;
            if (scope != null) checkPlan = scope.Plan;
            else if (!ProductDefaults.TryOnlinePlanFor(target, out checkPlan, out string planProblem))
            {
                Debug.LogError($"[Build] 正式包内容检查中止：{planProblem}");
                return false;
            }
            if (!BuildPlanScope.TryParseDistribution(checkPlan.Product.Distribution, out var distribution))
            {
                Debug.LogError($"[Build] 正式包内容检查中止：产品 {checkPlan.Product.Id} 的 distribution " +
                               $"\"{checkPlan.Product.Distribution}\" 不是 Web/Mobile/Standalone。");
                return false;
            }
            // 正式包内容检查（Release 27 项）：ID/顺序/行文本/异常策略由检查表登记，runner 把所有项跑完
            // （哪项抛异常记成那一项失败，其余照跑）。
            BuildCheckContext context;
            try
            {
                context = new BuildCheckContext(BuildCheckEntry.Release, "正式包内容检查", target,
                    development: false, localTest: false, checkProtocolVersion: false)
                {
                    Settings = settings,
                    Offline = offline,
                    ProtocolProfileName = AssetConventions.ProductionProfile,
                    ProtocolDistributionMode = distribution,
                    BuildPlan = checkPlan,
                };
            }
            catch (ArgumentOutOfRangeException e)
            {
                Debug.LogError($"[Build] 正式包内容检查中止：{e.Message}");
                return false;
            }
            var report = new BuildCheckRunner(BuildCheckDefinitions.Table).Run(BuildCheckEntry.Release, context);
            if (!report.ConfigurationValid)
            {
                Debug.LogError("[Build] 正式包内容检查中止：检查表配置错误：" + string.Join("；", report.ConfigurationProblems));
                return false;
            }

            bool ok = report.Ok;
            var lines = report.ReleaseLines;
            string message = $"[Build] 正式包内容检查（{target}）：{(ok ? "符合预期" : "有问题")}\n- " + string.Join("\n- ", lines);
            if (ok) Debug.Log(message);
            else Debug.LogWarning(message);
            return ok;
        }

        /// <summary>包里的场景：Build Settings 里只能有 Boot（开发包、正式包一样），其余场景都走 Addressables。</summary>
        internal static string[] CollectScenes(out string problem)
        {
            problem = null;
            var scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToList();
            if (scenes.Count != 1 || scenes[0] != BootScenePath)
                problem = $"Build Settings 里只能有 {BootScenePath}，其余场景要放进 Addressables（当前：{(scenes.Count > 0 ? string.Join(", ", scenes) : "空")}）";
            return new[] { BootScenePath };
        }

        static readonly Regex FirstSceneKeyPattern = new Regex(@"^\s*_firstSceneKey:\s*(\S+)\s*$", RegexOptions.Multiline);
        static readonly Regex OfflineFirstSceneKeyPattern = new Regex(@"^\s*_offlineFirstSceneKey:\s*(\S+)\s*$", RegexOptions.Multiline);

        /// <summary>
        /// Boot 场景里 Bootstrap 配的第一个场景（在线 _firstSceneKey、离线 _offlineFirstSceneKey）要在 Addressables 里、而且是场景文件；
        /// 正式包（development = false）里它不能在 Test 组（正式构建排除 Test 组）。从场景文件（文本序列化）里读，所以读的是存盘的值：
        /// 构建前本来就要求场景已保存。离线包必须填 _offlineFirstSceneKey（3a-3a，plan §9.5）。
        /// </summary>
        internal static bool CheckFirstScene(bool development, bool offline, out string key, out string problem)
        {
            key = null;
            problem = null;
            string bootSceneFile = BuildPaths.Resolve(BootScenePath);
            if (!File.Exists(bootSceneFile))
            {
                problem = $"{BootScenePath} 不存在";
                return false;
            }
            return CheckFirstSceneText(File.ReadAllText(bootSceneFile), development, offline,
                AddressableAssetSettingsDefaultObject.Settings, out key, out problem);
        }

        /// <summary>
        /// CheckFirstScene 的纯文本部分（测试也用它）：从场景文本里读出第一个场景 key，再到给定的 Addressables 设置里查。
        /// 离线读 _offlineFirstSceneKey（必须填），在线读 _firstSceneKey；找不到字段、不在 Addressables、不是场景文件、正式包在 Test 组时失败。
        /// </summary>
        internal static bool CheckFirstSceneText(string bootSceneText, bool development, bool offline,
            AddressableAssetSettings settings, out string key, out string problem)
        {
            key = null;
            problem = null;
            string field = offline ? "_offlineFirstSceneKey" : "_firstSceneKey";
            var match = bootSceneText != null
                ? (offline ? OfflineFirstSceneKeyPattern : FirstSceneKeyPattern).Match(bootSceneText)
                : Match.Empty;
            if (!match.Success)
            {
                problem = $"在 {BootScenePath} 里找不到 Bootstrap 的 {field}（场景要用文本序列化，Bootstrap 要在场景里" +
                          (offline ? "；离线包必须填这个字段" : "") + "）";
                return false;
            }
            key = match.Groups[1].Value;

            if (settings == null)
            {
                problem = "找不到 Addressables 设置";
                return false;
            }

            string sceneKey = key;
            var entry = settings.groups
                .Where(g => g != null)
                .SelectMany(g => g.entries)
                .FirstOrDefault(e => e.address == sceneKey);
            if (entry == null)
                problem = $"Bootstrap 的第一个场景 '{key}'（{field}）不在 Addressables 里";
            else if (!AssetConventions.IsSceneFile(entry.AssetPath))
                problem = $"Bootstrap 的第一个场景 '{key}'（{field}）不是场景文件（{entry.AssetPath}）";
            else if (!development && entry.parentGroup.Name == AssetConventions.TestGroup)
                problem = $"Bootstrap 的第一个场景 '{key}'（{field}）在 {AssetConventions.TestGroup} 组里，正式包不包含它";
            return problem == null;
        }

        /// <summary>
        /// 每个场景（Boot 和 Addressables 里的场景；正式包不看 Test 组）都要有一个标成 MainCamera 的相机，它是 URP 基础相机
        /// （带 UniversalAdditionalCameraData、Render Type = Base）：UI 相机要叠加到场景主相机上才会渲染，运行时补加组件在 WebGL 包里可能出问题。
        /// 真的打开场景查（InspectSceneCamera；原来在场景文件文本里粗查，主相机在预制体实例里时误报、主相机缺组件而别的相机有时漏过）。
        /// </summary>
        internal static bool CheckSceneCameras(bool development, out string problem)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                problem = "要打开场景检查主相机，先退出 Play";
                return false;
            }
            var paths = new List<string> { BootScenePath };
            paths.AddRange(AddressableAssetSettingsDefaultObject.Settings.groups
                .Where(g => g != null && (development || g.Name != AssetConventions.TestGroup))
                .SelectMany(g => g.entries)
                .Where(e => AssetConventions.IsSceneFile(e.AssetPath))
                .Select(e => e.AssetPath));
            var bad = new List<string>();
            foreach (var path in paths.Distinct())
            {
                string issue = InspectSceneCamera(path);
                if (issue != null) bad.Add($"{path}（{issue}）");
            }
            problem = bad.Count == 0 ? null : "场景的主相机不符合要求：" + string.Join("；", bad);
            return problem == null;
        }

        /// <summary>
        /// 打开场景文件检查主相机（SceneCameraProblem），没问题返回 null。已经打开的直接查（有未保存的修改时报问题：出包用的是存盘的内容）；
        /// 没打开的叠加打开、查完关掉，不改变编辑器里打开的场景。只能在 Play 之外调用。
        /// </summary>
        public static string InspectSceneCamera(string path)
        {
            if (!File.Exists(BuildPaths.Resolve(path))) return "场景文件不存在";
            var scene = SceneManager.GetSceneByPath(path);
            if (scene.IsValid() && scene.isLoaded)
                return scene.isDirty ? "场景有未保存的修改，先保存（出包用的是存盘的内容）" : SceneCameraProblem(scene);
            scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
            try
            {
                return SceneCameraProblem(scene);
            }
            finally
            {
                EditorSceneManager.CloseScene(scene, true);
            }
        }

        /// <summary>
        /// 已加载的场景里主相机的问题，没问题返回 null：要有且只有一个标成 MainCamera 的相机（含未激活的，和运行时 UiManager.FindMainCamera 一致），
        /// 它自己带 UniversalAdditionalCameraData，并且是 Base 相机（UI 相机叠加在它上面），挂了 CameraFit。
        /// </summary>
        public static string SceneCameraProblem(Scene scene)
        {
            var mains = new List<Camera>();
            foreach (var root in scene.GetRootGameObjects())
            foreach (var camera in root.GetComponentsInChildren<Camera>(true))
                if (camera.CompareTag("MainCamera")) mains.Add(camera);
            if (mains.Count == 0) return "没有标成 MainCamera 的相机";
            if (mains.Count > 1) return $"有 {mains.Count} 个标成 MainCamera 的相机（{string.Join(", ", mains.Select(c => c.name))}），只能有一个";
            var main = mains[0];
            if (!main.TryGetComponent<UniversalAdditionalCameraData>(out var data))
                return $"主相机 {main.name} 没有 URP 相机数据组件 UniversalAdditionalCameraData";
            if (data.renderType != CameraRenderType.Base)
                return $"主相机 {main.name} 是 {data.renderType} 相机，要是 Base（UI 相机叠加在它上面）";
            if (!main.TryGetComponent<CameraFit>(out _))
                return $"主相机 {main.name} 没挂 CameraFit（视口要是画面区域；菜单 {JunoFrameworkTools.MenuOrganizeScreenFit} 会补上）";
            return null;
        }

        /// <summary>
        /// 按正式包和开发包各编译一遍玩家脚本：只给开发包的程序集（CodeRules.DevOnlyAssemblies：asmdef 带编译开关 UNITY_EDITOR || DEVELOPMENT_BUILD 的，
        /// 现在是 JunoFramework.Dev、JunoFramework.Dev.Hot、JunoFramework.Tests.Framework、JunoFramework.Tests.Gameplay）正式包里不能有、开发包要有（说明 define constraint 生效；有平台限制或别的开关的不要求开发包里有）。
        /// Dev/、Tests/ 下的 asmdef 必须带这个开关由代码规矩第 9 条查（开关丢了的程序集不在这份名单里，这里查不到）。
        /// 按 asmdef 认、不写死名字（cold_copy 不带整个 Tests/ 时，写死的 JunoFramework.Tests 让这项永远过不了）。
        /// 正式包能编译通过本身也说明业务代码没有引用开发者功能、没有在编译开关外调用只为测试存在的方法。
        /// </summary>
        internal static bool CheckScripts(BuildTarget target, out string problem)
        {
            var group = BuildPipeline.GetBuildTargetGroup(target);
            var release = Compile(target, group, ScriptCompilationOptions.None, "Release");
            var development = Compile(target, group, ScriptCompilationOptions.DevelopmentBuild, "Development");
            problem = release == null || development == null
                ? "玩家脚本编译失败（见 Console）"
                : DevOnlyScriptsProblem(release, development, CodeRules.DevOnlyAssemblies());
            return problem == null;
        }

        /// <summary>
        /// CheckScripts 的比较（纯函数，正反例在代码规矩的正反例里）：release、development 是两次编译出来的文件名（JunoFramework.Dev.dll），
        /// devOnly 是只给开发包的程序集（AlwaysInDevelopment：没有平台限制和别的开关、开发包里一定有）。正式包里有的都列出来，
        /// 开发包里没有的只列 AlwaysInDevelopment 的；都对返回 null。
        /// </summary>
        public static string DevOnlyScriptsProblem(ICollection<string> release, ICollection<string> development, IEnumerable<(string Name, bool AlwaysInDevelopment)> devOnly)
        {
            var problems = new List<string>();
            foreach (var (name, always) in devOnly)
            {
                string dll = name + ".dll";
                if (release.Contains(dll)) problems.Add($"正式包的脚本里有 {dll}（它的 asmdef 带编译开关 {CodeRules.DevCondition}，没生效）");
                if (always && !development.Contains(dll)) problems.Add($"开发包的脚本里没有 {dll}（检查它的 asmdef 和编译开关 {CodeRules.DevCondition}）");
            }
            return problems.Count > 0 ? string.Join("；", problems) : null;
        }

        static HashSet<string> Compile(BuildTarget target, BuildTargetGroup group, ScriptCompilationOptions options, string name)
        {
            string output = BuildPaths.Resolve($"Temp/JunoFramework/ScriptCheck/{target}/{name}");
            Directory.CreateDirectory(output);
            var result = PlayerBuildInterface.CompilePlayerScripts(new ScriptCompilationSettings { target = target, group = group, options = options }, output);
            if (result.assemblies == null || result.assemblies.Count == 0) return null;
            return new HashSet<string>(result.assemblies);
        }

        /// <summary>
        /// 正式包的游戏服务器地址（SystemSettings）：要填、要是 wss://（网页是 https 时浏览器只允许 wss，手机上也该加密），不能是本机地址。
        /// 开发包、本地测试正式包不查（它们连本机的游戏服务器）。
        /// </summary>
        public static bool CheckReleaseServerUrl(out string problem)
        {
            var settings = AssetDatabase.LoadAssetAtPath<SystemSettings>(ScreenFitSetup.SystemSettingsPath);
            return CheckReleaseUrl(settings != null ? settings.ServerUrl : null, "wss", "游戏服务器地址", out problem);
        }

        /// <summary>有原生 SDK 的平台（安卓、iOS）：本项目自己的 SDK 用 SystemSettings 里的 SDK 服务器地址。</summary>
        public static bool HasNativeSdk(BuildTarget target) => target == BuildTarget.Android || target == BuildTarget.iOS;

        /// <summary>
        /// 正式包的 SDK 服务器地址：只查有原生 SDK 的平台；要是 https://（SDK 的网络安全配置只对本机放行明文）且不是本机。
        /// 本地测试正式包不查（和游戏服务器地址一样）。
        /// </summary>
        public static bool CheckReleaseSdkUrl(BuildTarget target, out string problem)
        {
            problem = null;
            if (!HasNativeSdk(target)) return true;
            var settings = AssetDatabase.LoadAssetAtPath<SystemSettings>(ScreenFitSetup.SystemSettingsPath);
            return CheckReleaseUrl(settings != null ? settings.SdkServerUrl : null, "https", "SDK 服务器地址", out problem);
        }

        /// <summary>正式包要连的地址：要填、协议是 scheme（加密的）、不是本机。what 是提示里的叫法（"游戏服务器地址"、"SDK 服务器地址"）。</summary>
        static bool CheckReleaseUrl(string url, string scheme, string what, out string problem)
        {
            if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
                problem = $"{ScreenFitSetup.SystemSettingsPath} 的{what}没填或不对（{url}）：正式包要连正式的服务器。";
            else if (uri.Scheme != scheme)
                problem = $"正式包的{what}要用 {scheme}://（加密），现在是 {url}。";
            else if (uri.IsLoopback)
                problem = $"正式包的{what}是本机（{url}）：先填正式的地址（本机测试用本地测试正式包）。";
            else
                problem = null;
            return problem == null;
        }

        /// <summary>安装包的输出路径；离线包单独放一层（不和联网包互相覆盖，方便对照测）。</summary>
        public static string OutputPath(BuildTarget target, bool development, bool localTest = false, bool offline = false)
        {
            string type = development ? (offline ? "DevelopmentOffline" : "Development")
                : localTest ? (offline ? "ReleaseLocalOffline" : "ReleaseLocal")
                : (offline ? "ReleaseOffline" : "Release");
            string folder = $"Builds/{target}/{type}";
            switch (target)
            {
                case BuildTarget.Android: return $"{folder}/JunoFramework.apk";
                case BuildTarget.StandaloneWindows64: return $"{folder}/JunoFramework.exe";
                default: return folder; // WebGL：输出目录本身
            }
        }

        /// <summary>
        /// 出包前清掉 Unity 的玩家数据缓存（Library/PlayerDataCache/&lt;平台&gt;）。Play 里改过的 ScriptableObject 会连同旧值
        /// 序列化进这里，磁盘资源没变时 BuildPlayer 直接复用，包就一直带旧值（连出两个坏 Windows 包）。
        /// 平台文件夹名是 Unity 内部的叫法：Windows 是 Win64（不是 StandaloneWindows64），其余和 BuildTarget 同名。
        /// 清不掉（被占用、没权限）返回 false：带着可能是旧的缓存出包，等于把旧值发给玩家，必须中止。
        /// </summary>
        internal static bool ClearPlayerDataCache(BuildTarget target, out string problem)
        {
            problem = null;
            string platform = target switch
            {
                BuildTarget.StandaloneWindows64 => "Win64",
                BuildTarget.Android => "Android",
                BuildTarget.WebGL => "WebGL",
                BuildTarget.iOS => "iOS",
                _ => null,
            };
            if (platform == null)
            {
                problem = $"不知道 {target} 的 PlayerDataCache 文件夹名，不能保证清掉旧值；请在 PlayerBuild.ClearPlayerDataCache 里补上映射后再出包。";
                return false;
            }
            string folder = Path.Combine(PlayerDataCacheRootForTest ?? Path.Combine("Library", "PlayerDataCache"), platform).Replace('\\', '/');
            string fullFolder = BuildPaths.Resolve(folder);
            if (SkipClearPlayerDataCacheForTest)
            {
                Debug.LogWarning($"[Build] 测试注入：跳过清 PlayerDataCache（{folder}），用来证明不清时旧值会进包。");
                return true;
            }
            try
            {
                BeforeClearPlayerDataCacheForTest?.Invoke(folder);
                bool existed = Directory.Exists(fullFolder);
                if (existed) Directory.Delete(fullFolder, true);
                if (existed) Debug.Log($"[Build] 出包前清掉 PlayerDataCache：{folder}/（避免 Play 里改过的 ScriptableObject 旧值进包）。");
                return true;
            }
            catch (Exception e)
            {
                string message = e.Message.Replace(fullFolder, folder).Replace(fullFolder.Replace('/', '\\'), folder);
                problem = $"清 PlayerDataCache 失败（{folder}）：{message}。关掉正在使用这些文件的程序（或手动删掉这个文件夹）后重试；" +
                          "带着这份缓存出包会把 Play 里改过的旧值发给玩家，所以中止。";
                return false;
            }
        }

        /// <summary>测试用：出包成功后、换存档里的裁剪后随包 DLL 之前调用；抛异常/占住 zip 模拟收尾失败（正常出包为 null）。</summary>
        internal static Action BeforePlayerArchiveStrippedForTest;

        /// <summary>测试用：清缓存前调用（参数是文件夹），抛异常模拟被占用、没权限（正常出包为 null）。</summary>
        internal static Action<string> BeforeClearPlayerDataCacheForTest;

        /// <summary>测试用：PlayerDataCache 的根目录（正常出包为 null，即 Library/PlayerDataCache）。</summary>
        internal static string PlayerDataCacheRootForTest;

        /// <summary>测试用：不清缓存，直接继续出包（正常出包为 false），用来复现“旧值进包”。</summary>
        internal static bool SkipClearPlayerDataCacheForTest;

        static void LogReport(BuildReport report, string kind, string profile, string[] scenes, string firstScene, BuildTarget target, string backup)
        {
            var summary = report.summary;
            string message = $"[Build] 出{kind}{(summary.result == BuildResult.Succeeded ? "完成" : $"失败（{summary.result}）")}：{target}，{profile} profile，" +
                             $"{AssetConventions.DistributionName(BuildPlanScope.DistributionFor(target))}，" +
                             $"{summary.totalTime.TotalSeconds:F0} 秒，{PackageSize(summary.outputPath, target)}，{summary.totalErrors} 个错误，" +
                             $"代码提交 {BuildInfo.CommitHash}\n" +
                             $"输出：{summary.outputPath}\n包里的场景：{string.Join(", ", scenes)}；第一个场景：{firstScene}（Addressables）" +
                             (backup != null ? $"\n{backup}" : "");
            if (target == BuildTarget.StandaloneWindows64 && summary.result == BuildResult.Succeeded)
            {
                // Mono 的 Windows 包能直接看到程序集文件，顺便确认只给开发包的程序集在不在。
                string dataFolder = Path.GetFileNameWithoutExtension(summary.outputPath) + "_Data";
                string managed = Path.Combine(Path.GetDirectoryName(summary.outputPath) ?? "", dataFolder, "Managed");
                var devOnly = CodeRules.DevOnlyAssemblies();
                message += devOnly.Count == 0 ? "\n工程里没有只给开发包的程序集" : "\n只给开发包的程序集：" + string.Join("、", devOnly
                    .Select(a => $"{a.Name} {(File.Exists(Path.Combine(managed, a.Name + ".dll")) ? "在包里" : "不在包里")}"));
            }
            if (summary.result == BuildResult.Succeeded) Debug.Log(message);
            else Debug.LogError(message);
        }

        /// <summary>
        /// 包的大小：安卓是 APK 文件，Windows、WebGL 是输出文件夹（不算 *_DoNotShip 的调试信息）。
        /// 不用构建报告的 summary.totalSize：它把这次构建写出的所有文件都算进去，安卓上含 IL2CPP 生成的 C++ 源码、Gradle 工程里没压缩的 .so 这些中间文件，
        /// 比 APK 大十几倍（之后查出来的：534 MB 里 APK 只有 54 MB）。
        /// </summary>
        static string PackageSize(string outputPath, BuildTarget target)
        {
            const double Mb = 1024.0 * 1024.0;
            try
            {
                if (target == BuildTarget.Android)
                    return File.Exists(outputPath) ? $"APK {new FileInfo(outputPath).Length / Mb:F1} MB" : "APK 没找到";
                string folder = target == BuildTarget.StandaloneWindows64 ? Path.GetDirectoryName(outputPath) : outputPath;
                if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return "输出文件夹没找到";
                long bytes = 0;
                foreach (string file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
                    if (file.IndexOf("_DoNotShip", StringComparison.OrdinalIgnoreCase) < 0)
                        bytes += new FileInfo(file).Length;
                return $"输出文件夹 {bytes / Mb:F1} MB";
            }
            catch (Exception e)
            {
                return $"包的大小量不了（{e.Message}）";
            }
        }
    }

    /// <summary>
    /// 构建期写出 Player 的常驻类型探针清单（plan §4.3）：直接写 plan.Probe，不读 JunoFrameworkModules.json（Player 里没有它）。
    /// 文件放 Assets/StreamingAssets/l2-probe.json，BuildPlayer 之前同步导入；构建后由 PlayerBuild 的 finally 删除（连同 .meta）。
    /// </summary>
    public static class L2ProbeManifest
    {
        public const string AssetPath = "Assets/StreamingAssets/l2-probe.json";

        /// <summary>写出清单；返回落盘路径（正斜杠），失败返回 null（已记错误日志并清掉半成品）。</summary>
        public static string Write(BuildPlan plan, string assetPath = AssetPath)
        {
            if (plan == null) return null;
            try
            {
                var data = new L2ProbeManifestData();
                foreach (BuildPlanProbeModule module in plan.Probe ?? new List<BuildPlanProbeModule>())
                {
                    var item = new L2ProbeModuleData
                    {
                        id = module.Id,
                        enabled = module.Enabled,
                        assemblies = module.Assemblies != null ? new List<string>(module.Assemblies) : new List<string>(),
                        namespaces = module.Namespaces != null ? new List<string>(module.Namespaces) : new List<string>(),
                        types = module.Types != null ? new List<string>(module.Types) : new List<string>(),
                    };
                    data.modules.Add(item);
                }

                string full = BuildPaths.Resolve(assetPath);
                string directory = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                File.WriteAllText(full, JsonUtility.ToJson(data, true) + "\n", new UTF8Encoding(false));
                AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceSynchronousImport);
                if (!File.Exists(full))
                    throw new IOException($"导入后文件不见了：{full}");
                return full.Replace('\\', '/');
            }
            catch (Exception e)
            {
                Debug.LogError($"[Build] 写 L2 探针清单失败（{assetPath}）：{e.Message}");
                Delete(assetPath);
                return null;
            }
        }

        /// <summary>删除构建期生成的清单文件和 .meta；失败只警告（.gitignore 兜底，不脏仓库）。</summary>
        public static void Delete(string assetPath = AssetPath)
        {
            try
            {
                AssetDatabase.DeleteAsset(assetPath);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Build] 删除 L2 探针清单资产失败（{assetPath}）：{e.Message}");
            }
            try
            {
                string full = BuildPaths.Resolve(assetPath);
                if (File.Exists(full)) File.Delete(full);
                string meta = BuildPaths.Resolve(assetPath + ".meta");
                if (File.Exists(meta)) File.Delete(meta);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Build] 清理 L2 探针清单文件失败（{assetPath}）：{e.Message}");
            }
        }

        /// <summary>如果 Assets/StreamingAssets 是这次构建新建的、现在已经空了，连文件夹和 .meta 一起删掉。</summary>
        internal static void DeleteCreatedFolderIfEmpty()
        {
            const string folderAsset = "Assets/StreamingAssets";
            try
            {
                string full = BuildPaths.Resolve(folderAsset);
                if (!Directory.Exists(full) || Directory.GetFileSystemEntries(full).Length != 0) return;
                AssetDatabase.DeleteAsset(folderAsset);
                string meta = BuildPaths.Resolve(folderAsset + ".meta");
                if (File.Exists(meta)) File.Delete(meta);
                Debug.Log($"[Build] L2 探针清单：删掉这次新建的 {folderAsset}/（构建前不存在）。");
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Build] 清理新建的 {folderAsset}/ 失败：{e.Message}");
            }
        }
    }
}
