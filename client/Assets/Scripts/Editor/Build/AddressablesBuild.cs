using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Build;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// Addressables 的完整构建和热更构建：先跑构建前的各项检查，有问题就中止，再把内容打成资源包。
    /// 细讲见 docs/modules/modularity-and-build.md、docs/modules/assets-and-hot-update.md。两者都先跑构建前检查（Preflight）：整理图集清单（UiAtlasOrganizer，第 9 项）→ 校验器、分发方式、版本要求、表格、协议、CDN 地址、TMP 设置 →
    /// 界面文字（UiTextRules，第 8 项第 3 步）、界面适配、声音、输入、界面资源（UiAssetRules）规矩和重复打包检查（BundleDuplicateCheck）→ 最后清掉动态字体里 Editor 生成的字形（UiFontTools），有错误就中止。
    /// 两者都按当前平台的分发方式（产品构建取 BuildPlan；非产品工具按当前平台在线产品，ProductDefaults）临时切换分组的进包 / 远程（ContentDistribution），构建完还原。
    /// 完整构建：构建后把内容状态文件按 [BuildTarget]/[profile]/[分发方式]/[版本号] 存档到 ContentState/（Production 的进 git，开发用的 Default 不进）。
    /// Test 组只在开发 profile 下参与构建：用 Production 构建时临时排除（构建完恢复），正式内容里没有测试资源。
    /// 完整构建还在存档旁边写发版信息（ReleaseInfo：Boot 场景的 hash、进包内容的大小、表格的结构 hash、协议版本和每个 .proto 的 hash）。
    /// 热更构建：以当前平台、profile、分发方式、版本号的存档为依据，只重新打变化了的远程分组；进包分组里变了的资源按原分组临时挪进补丁分组，
    /// 打成远程的补丁包（ContentPatch）。Boot 场景（不在 Addressables 里）和发版时相比变了会中止，那需要发新版本；
    /// 表格的结构、协议（随包、不走热更，docs/decisions/protocol-tables-and-server.md）和发版时不一样也中止。
    /// 构建前检查（Preflight）里有表格规矩（TableRules）、协议规矩（ProtocolRules）、输入规矩（InputRules）；完整构建和出包还查"协议变了而 Protocol/VERSION 没加"。
    /// 出包（PlayerBuild）先做构建前检查再准备代码，把检查的说明传给 FullBuild，不再做第二遍。
    /// 远程产物在 Remote.BuildPath（开发 profile 是 ServerData/[BuildTarget]），上传 CDN 不在这里做；进包的在 Library 里，出包时带进安装包。
    /// 两者构建完都往远程产物里写强更检查的版本要求 app_version.json（AppUpdateSettings，第 15 项），构建前检查版本号和版本要求。
    /// </summary>
    public static class AddressablesBuild
    {
        /// <summary>
        /// 工具菜单的完整构建（JunoFrameworkTools）。开发 profile 的存档只留本地、出开发包时本来就直接覆盖，这里也直接覆盖；
        /// Production 的存档已存在时弹框确认（已发布的版本不要覆盖）。
        /// </summary>
        internal static void FullBuildMenu()
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            bool development = settings != null && settings.profileSettings.GetProfileName(settings.activeProfileId) == AssetConventions.DevelopmentProfile;
            FullBuild(interactive: true, overwriteArchive: development);
        }

        internal static void ContentUpdateMenu() => ContentUpdate();

        /// <summary>
        /// 完整构建。同一平台、同一版本号已有存档时：interactive 下弹框确认覆盖，否则要 overwriteArchive = true 才继续
        /// （已经发布过的版本被覆盖存档，之后的热更会以新构建为依据，而玩家手里的是旧构建）。
        /// preflightReport 不为 null 表示调用方（出包）已经做过构建前检查、这是它的说明，这里不再做。返回是否成功。
        /// </summary>
        public static bool FullBuild(bool interactive, bool overwriteArchive = false, string preflightReport = null, bool offline = false)
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            string checksReport = preflightReport;
            if (checksReport == null && !Preflight(settings, "完整构建", checkProtocolVersion: true, out checksReport, offline)) return false;

            BuildTarget buildTarget = EditorUserBuildSettings.activeBuildTarget;
            if (!BuildPlanScope.TryCurrentPlan(buildTarget, out BuildPlan plan, out string planProblem))
            {
                Debug.LogError($"[Build] 完整构建中止：{planProblem}");
                return false;
            }
            if (!BuildPlanScope.TryParseDistribution(plan.Product.Distribution, out var mode))
            {
                Debug.LogError($"[Build] 完整构建中止：产品 {plan.Product.Id} 的 distribution " +
                               $"\"{plan.Product.Distribution}\" 不是 Web/Mobile/Standalone。");
                return false;
            }
            string target = buildTarget.ToString();
            string version = settings.PlayerBuildVersion;
            string profile = settings.profileSettings.GetProfileName(settings.activeProfileId);
            string archive = BuildPaths.Resolve(ArchivePath(target, profile, mode, version));
            if (File.Exists(archive) && !overwriteArchive)
            {
                string question = $"{target} 版本 {version}（{AssetConventions.DistributionName(mode)}）已经有内容状态存档：\n{archive}\n\n如果这个版本已经发布，覆盖后热更构建会以这次构建为依据，和玩家手里的版本对不上。确定覆盖？";
                if (!interactive)
                {
                    Debug.LogError($"[Build] 完整构建中止：{archive} 已存在。要覆盖请传 overwriteArchive = true。");
                    return false;
                }
                if (!EditorUtility.DisplayDialog("Addressables Full Build", question, "覆盖并构建", "取消")) return false;
            }

            // 代码：出包时 PlayerBuild 已经准备好了（沿用）；单独做完整构建时这里准备，构建完清掉。
            using var code = CodeBuild.BeginBuild(EditorUserBuildSettings.activeBuildTarget, profile == AssetConventions.DevelopmentProfile, out string codeProblem, out string codeReport);
            if (codeProblem != null)
            {
                Debug.LogError($"[Build] 完整构建中止：{codeProblem}");
                return false;
            }

            // Production 的远程内容和存档先留一份上一版。
            string backup = profile == AssetConventions.ProductionProfile ? BuildBackups.BackupProduction(target, mode, version) : null;

            AddressablesPlayerBuildResult result;
            using (ContentDistribution.Apply(settings, mode))
            using (ExcludeTestGroupForProduction(settings))
            using (ExcludeGroupsNotInPlan(settings, plan.Groups))
                AddressableAssetSettings.BuildPlayerContent(out result);
            if (!string.IsNullOrEmpty(result.Error))
            {
                Debug.LogError($"[Build] 完整构建失败：{result.Error}");
                return false;
            }

            // 构建后读 built catalog，断言远程=verified/本地=pass-through、DisableCatalogUpdateOnStartup。
            // 反向注入默认 provider 或漏掉 Remote 模板/远程组在这里失败（不只看分组 schema）。
            if (!ContentSigningBuild.VerifyBuiltProviderCatalog(settings, out string providerReport, out string providerProblem))
            {
                Debug.LogError($"[Build] 完整构建中止：{providerProblem}");
                return false;
            }
            Debug.Log($"[Build] {providerReport}");

            // 内容预算只警告，不阻断构建：检查本身出任何意外也压成一条 Warning，不改变这次构建的结果。
            try
            {
                ContentBudgetReport(result, EditorUserBuildSettings.activeBuildTarget);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Build] 内容预算检查出错（只警告，不阻断构建）：{e.Message}");
            }

            string produced = ContentUpdateScript.GetContentStateDataPath(false, settings);
            if (!File.Exists(produced))
            {
                Debug.LogError($"[Build] 完整构建完成，但找不到内容状态文件 {produced}，没有存档。");
                return false;
            }

            // 补丁清单（热更新流程调整）：完整构建写空清单，客户端靠它区分“没有补丁”和“构建漏了”。
            // 清单写在远程产物文件夹，和存档事务无关；写不出来时旧存档原样保留。
            if (!PatchManifestBuild.Write(settings, archive, contentUpdate: false, out string manifestReport, out string manifestProblem))
            {
                Debug.LogError($"[Build] 完整构建中止：补丁清单没写成：{manifestProblem}");
                return false;
            }

            // 存档收尾事务：先在同级临时文件夹里备齐 archive + ReleaseInfo + Code，对临时存档做清单校验，
            // 全部通过才整个换进正式版本文件夹。中途失败旧存档 / 旧 Code/ / 旧发版信息原样保留；
            // 构建本身已经成功，错误信息要区分开，不能让人以为资源没打出来。
            string archiveDir = Path.GetDirectoryName(archive).Replace('\\', '/');
            string stagingDir = archiveDir + ".staging";
            string previousDir = archiveDir + ".previous";
            string stagingArchive = Path.Combine(stagingDir, Path.GetFileName(archive)).Replace('\\', '/');
            string manifestCheck;
            string appUpdate;
            long packagedBytes;
            try
            {
                if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, true);
                Directory.CreateDirectory(stagingDir);
                File.Copy(produced, stagingArchive, true);
                packagedBytes = PackagedBytes(settings, result, mode);
                ReleaseInfo.Write(stagingArchive, packagedBytes);
                CodeBuild.Archive(stagingDir);
                var manifestProblems = PatchManifestBuild.Verify(settings, stagingArchive, out string manifestSummary);
                if (manifestProblems.Count > 0)
                    throw new InvalidOperationException("补丁清单和临时存档 / 产物不一致：\n- " + string.Join("\n- ", manifestProblems));
                manifestCheck = $"补丁清单检查：通过（{manifestSummary}）";
                appUpdate = AppUpdateSettings.WriteAfterBuild(settings, EditorUserBuildSettings.activeBuildTarget); // 强更检查的版本要求（第 15 项）
                FinalizeStageForTest?.Invoke(stagingDir);
                SwapFolders(archiveDir, stagingDir, previousDir);
                CodeBuild.RepointArchive(stagingDir, archiveDir);
            }
            catch (Exception e)
            {
                DeleteFolder(stagingDir);
                Debug.LogError($"[Build] 完整构建的内容已经生成，但存档收尾失败（旧存档保持不变）：{e.Message}\n" +
                               $"旧存档：{archive}；这次的新内容没有换进去。修好原因（文件占用、权限、磁盘空间）后重新构建。" +
                               "远程产物和补丁清单已经写出，但内容状态存档还是旧的——在修好之前不要发布这次的内容。");
                return false;
            }

            Debug.Log($"[Build] 完整构建完成（{result.Duration:F1} 秒，{profile} profile，{AssetConventions.DistributionName(mode)}，代码提交 {BuildInfo.CommitHash}）\n" +
                      Summary(settings, result, mode) + $"进包内容：{Size(packagedBytes)}\n" + appUpdate + "\n" + manifestReport + "\n" + manifestCheck + "\n" +
                      $"内容状态已存档：{archive}（发版信息 {AssetConventions.ReleaseInfoFileName}、代码 {CodeBuild.ArchiveFolder}/）\n" + codeReport + "\n" +
                      (backup != null ? backup + "\n" : "") + $"构建前检查：{checksReport}");
            return true;
        }

        /// <summary>测试用：临时存档备齐、清单校验通过、强更版本要求写完后调用（参数是临时存档文件夹）；抛异常模拟换入失败（正常构建为 null）。</summary>
        internal static Action<string> FinalizeStageForTest;

        /// <summary>测试用：旧文件夹已经挪成 .previous、临时文件夹即将挪进来时调用（参数是正式文件夹）；抛异常模拟换入失败（正常构建为 null）。</summary>
        internal static Action<string> BeforeSwapInForTest;

        /// <summary>
        /// 把临时文件夹换进正式版本文件夹：旧文件夹先改名成 .previous，临时文件夹再改名进来，最后删掉 .previous。
        /// 换入失败时把旧文件夹改回原名；连改回都失败时在异常里写明旧存档在哪，别让人把它删了。
        /// </summary>
        internal static void SwapFolders(string dir, string staging, string previous)
        {
            if (Directory.Exists(previous))
            {
                // 上次换入失败、旧存档挪回也失败时，旧存档只留在 .previous；正式位置空着说明它就是唯一一份，
                // 这次不能再当“过期备份”删掉。
                if (!Directory.Exists(dir))
                    throw new IOException($"上次换入失败后旧存档留在 {previous}，正式位置没有存档；先把旧存档挪回 {dir} 再构建，不要删它。");
                Directory.Delete(previous, true);
            }
            bool hadOld = Directory.Exists(dir);
            if (hadOld) Directory.Move(dir, previous);
            try
            {
                BeforeSwapInForTest?.Invoke(dir);
                Directory.Move(staging, dir);
            }
            catch (Exception moveStaging)
            {
                if (hadOld && !Directory.Exists(dir) && Directory.Exists(previous))
                {
                    try
                    {
                        Directory.Move(previous, dir);
                    }
                    catch (Exception restore)
                    {
                        throw new IOException($"新存档换入失败（{moveStaging.Message}），旧存档挪回也失败（{restore.Message}）。旧存档还在 {previous}，不要删它。", moveStaging);
                    }
                }
                throw;
            }
            try
            {
                if (Directory.Exists(previous)) Directory.Delete(previous, true);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Build] 完整构建：新存档已经换入，但旧存档备份没删掉（{previous}）：{e.Message}。可以手动删除。");
            }
        }

        /// <summary>删临时文件夹；删不掉只提醒，不能盖掉收尾失败的原始异常。</summary>
        static void DeleteFolder(string dir)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Build] 完整构建：临时存档文件夹没删掉（{dir}）：{e.Message}。下次完整构建会先清掉它。");
            }
        }

        /// <summary>热更构建，以当前平台、profile、分发方式、版本号的存档为依据。返回是否成功。offline 只用于构建前检查的离线口径（3a-3a）。</summary>
        public static bool ContentUpdate(bool offline = false)
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (!Preflight(settings, "热更构建", checkProtocolVersion: false, out string checksReport, offline)) return false;

            BuildTarget buildTarget = EditorUserBuildSettings.activeBuildTarget;
            if (!BuildPlanScope.TryCurrentPlan(buildTarget, out BuildPlan plan, out string planProblem))
            {
                Debug.LogError($"[Build] 热更构建中止：{planProblem}");
                return false;
            }
            if (!BuildPlanScope.TryParseDistribution(plan.Product.Distribution, out var mode))
            {
                Debug.LogError($"[Build] 热更构建中止：产品 {plan.Product.Id} 的 distribution " +
                               $"\"{plan.Product.Distribution}\" 不是 Web/Mobile/Standalone。");
                return false;
            }
            string target = buildTarget.ToString();
            string version = settings.PlayerBuildVersion;
            string profile = settings.profileSettings.GetProfileName(settings.activeProfileId);
            string archive = BuildPaths.Resolve(ArchivePath(target, profile, mode, version));
            if (!File.Exists(archive))
            {
                Debug.LogError($"[Build] 热更构建中止：没有 {target} / {profile} / {AssetConventions.DistributionName(mode)} 版本 {version} 的内容状态存档（{archive}）。" +
                               "先做一次完整构建，或把版本号改回已发布的版本；刚换了分发方式的话，热更要用发版时的方式（新方式要先完整构建、发新版本）。");
                return false;
            }

            // Boot 场景在 Build Settings 里、不在 Addressables 里，热更换不了它（Addressables 也查不到它变没变），和发版信息比。
            // 旧版存档没有发版信息：不查 Boot 场景、不算补丁占比，只提醒。
            // 发版信息坏了（JSON 截断、读不了）不能当成没有：那样会跳过 Boot 场景、表格、协议的全部核对，直接热更出一个旧客户端打不开的包。
            var releaseStatus = ReleaseInfo.TryRead(archive, out long packagedBytes, out var bootAtRelease, out string releaseProblem);
            bool hasReleaseInfo = releaseStatus == ReleaseInfo.ReadResult.Ok;
            if (releaseStatus == ReleaseInfo.ReadResult.Corrupt)
            {
                Debug.LogError($"[Build] 热更构建中止：发版信息读不了（{ReleaseInfo.PathFor(archive)}）：{releaseProblem}。" +
                               "不能当成\"旧存档没有发版信息\"跳过 Boot 场景、表格、协议核对。从版本库恢复这个文件，或重新做一次完整构建（发新版本）。");
                return false;
            }
            if (hasReleaseInfo)
            {
                var bootChanges = ReleaseInfo.Changes(bootAtRelease, ReleaseInfo.BootSceneHashes());
                // 随包的启动阶段文字只提醒：文本表里的那份能热更，表格读进来以后的 Loading 都用它；
                // 只有第一次启动、表格下载之前的 Loading 还是旧的。用到新字时随包字体也会变，那时照样中止。
                int bootTexts = bootChanges.RemoveAll(c => c.StartsWith(AssetConventions.BootTextsPath + "（", StringComparison.Ordinal));
                if (bootTexts > 0)
                    Debug.LogWarning($"[Build] 热更构建：启动阶段的文字（{AssetConventions.BootTextsPath}，文本表里 Boot. 开头的行）和发版时不一样。" +
                                     "热更只对表格读进来以后的 Loading 生效；第一次启动、表格下载之前的 Loading 还是安装包里的旧文字，要等新安装包。");
                if (bootChanges.Count > 0)
                {
                    Debug.LogError($"[Build] 热更构建中止：Boot 场景（{AssetConventions.BootScenePath}，随安装包、不在 Addressables 里）引用的资源和发版时相比有变化，" +
                                   "热更换不了，要么还原，要么发新版本（完整构建、出包）：\n- " + string.Join("\n- ", bootChanges));
                    return false;
                }
            }
            else
            {
                Debug.LogWarning($"[Build] 热更构建：存档旁边没有发版信息（{ReleaseInfo.PathFor(archive)}，旧版完整构建），不检查 Boot 场景、不算补丁占比。");
            }

            // 表格的结构：代码不热更的平台（Windows 用 Mono）读表代码在安装包里，表结构变了（加列、改类型、加表、删表）
            // 旧客户端读不了新数据，要发新版本。代码热更的平台读表代码跟着热更，不用查。
            // 构建前检查已经保证数据和表格一致，这里拿数据文件头里的结构 hash 和发版时记的比。
            if (CodeBuild.CodeHotUpdatableForBuild(EditorUserBuildSettings.activeBuildTarget))
            {
            }
            else if (hasReleaseInfo && ReleaseInfo.TryReadTables(archive, out var tablesAtRelease))
            {
                var tableChanges = ReleaseInfo.TableChanges(tablesAtRelease, TableRules.DataHashes());
                if (tableChanges.Count > 0)
                {
                    Debug.LogError("[Build] 热更构建中止：表格的结构和发版时不一样（读表代码在安装包里，热更换不了），要么还原表结构，要么发新版本（完整构建、出包）：\n- " +
                                   string.Join("\n- ", tableChanges));
                    return false;
                }
            }
            else if (hasReleaseInfo)
            {
                Debug.LogWarning("[Build] 热更构建：发版信息里没有表格的结构（旧版完整构建），不检查表格结构。");
            }

            // 协议（docs/decisions/protocol-tables-and-server.md）：协议随包、任何改动都和服务器一起发新版本，所有平台都查：
            // 每个 .proto 的 hash 和协议版本都要和发版时一样。随包代码的指纹检查（下面的 CodeBuild）也拦得住，这里先报清楚是协议。
            if (hasReleaseInfo && ReleaseInfo.TryReadProtocol(archive, out uint protocolAtRelease, out var protocolFilesAtRelease))
            {
                var protocolChanges = ProtocolRules.Changes(protocolFilesAtRelease, ProtocolRules.SourceFileHashes());
                uint protocolNow = ProtocolRules.CurrentVersion();
                if (protocolNow != protocolAtRelease) protocolChanges.Add($"{ProtocolPipeline.ProtocolFolder}/{ProtocolPipeline.VersionFile}（{protocolAtRelease} → {protocolNow}）");
                if (protocolChanges.Count > 0)
                {
                    Debug.LogError("[Build] 热更构建中止：协议和发版时不一样（协议随包、不走热更，所有平台都一样；docs/decisions/protocol-tables-and-server.md），" +
                                   "要么还原，要么和服务器一起发新版本（完整构建、出包）：\n- " + string.Join("\n- ", protocolChanges));
                    return false;
                }
            }
            else if (hasReleaseInfo)
            {
                Debug.LogWarning("[Build] 热更构建：发版信息里没有协议（旧版完整构建），不检查协议；协议代码变了会被随包代码的检查拦下。");
            }

            // 代码：重新编译；随包代码和发版时比（变了中止），热更代码用到被裁剪掉的随包函数也中止；生成 Code 分组的文件。
            using var code = CodeBuild.BeginContentUpdate(EditorUserBuildSettings.activeBuildTarget, profile == AssetConventions.DevelopmentProfile,
                Path.GetDirectoryName(archive), out string codeProblem, out string codeReport);
            if (codeProblem != null)
            {
                Debug.LogError($"[Build] 热更构建中止：{codeProblem}");
                return false;
            }

            // 分组按发版时的方式切换（存档按方式分开，所以就是当前方式），Test 组的排除和完整构建一致；
            // 产品计划外的分组（旧分组、别的产品专用分组）也临时排除，产品产物只包含 plan.groups。
            // 进包分组（Cannot Change Post Release）里变了的资源热更改不了玩家包里的那份：按原分组临时挪进补丁分组，打成远程的补丁包。
            using var distribution = ContentDistribution.Apply(settings, mode);
            using var excluded = ExcludeTestGroupForProduction(settings);
            using var outsidePlan = ExcludeGroupsNotInPlan(settings, plan.Groups);
            var patchItems = ContentPatch.Gather(settings, archive);
            if (patchItems == null)
            {
                Debug.LogError($"[Build] 热更构建中止：读不了内容状态存档 {archive}。");
                return false;
            }

            string backup = profile == AssetConventions.ProductionProfile ? BuildBackups.BackupProduction(target, mode, version) : null;
            AddressablesPlayerBuildResult result;
            string patchReport = null;
            bool tooLarge = false;
            using (patchItems.Count > 0 ? ContentPatch.Apply(settings, patchItems) : null)
            {
                result = ContentUpdateScript.BuildContentUpdate(settings, archive);
                // 补丁分组还原时就删掉了，构建结果里指向它们的引用随之失效，所以在还原前算补丁的说明。
                if (result != null && string.IsNullOrEmpty(result.Error))
                    patchReport = PatchReport(patchItems, result, hasReleaseInfo ? packagedBytes : -1, out tooLarge);
            }
            if (result == null || !string.IsNullOrEmpty(result.Error))
            {
                Debug.LogError($"[Build] 热更构建失败：{result?.Error ?? "内容状态存档和当前设置不匹配（详见上面 Addressables 的错误，常见原因：Remote Catalog Load Path 和发布时不同、profile 选错）"}");
                return false;
            }

            // 补丁构建也读 built patch catalog；Patch_* 必须继承 Remote 模板的 verified provider。
            if (!ContentSigningBuild.VerifyBuiltProviderCatalog(settings, out string providerReport, out string providerProblem))
            {
                Debug.LogError($"[Build] 热更构建中止：{providerProblem}");
                return false;
            }
            Debug.Log($"[Build] {providerReport}");

            // 补丁清单（热更新流程调整）：这次相对发版存档的累计 diff，来源是远程 catalog − 发版存档，包含 Patch_*、远程改动包和 Patch_Code。
            if (!PatchManifestBuild.Write(settings, archive, contentUpdate: true, out string manifestReport, out string manifestProblem))
            {
                Debug.LogError($"[Build] 热更构建中止：补丁清单没写成：{manifestProblem}");
                return false;
            }
            // 到这里资源包已经打出来了，发版存档没动；后面失败要说明是“构建成功、收尾失败”，不能让人以为补丁没生成。
            var manifestProblems = PatchManifestBuild.Verify(settings, archive, out string manifestSummary);
            if (manifestProblems.Count > 0)
            {
                Debug.LogError("[Build] 热更构建的内容已经生成，但收尾失败（发版存档保持不变）：补丁清单和产物不一致：\n- " + string.Join("\n- ", manifestProblems));
                return false;
            }
            string manifestCheck = $"补丁清单检查：通过（{manifestSummary}）";
            string appUpdate;
            try
            {
                appUpdate = AppUpdateSettings.WriteAfterBuild(settings, EditorUserBuildSettings.activeBuildTarget); // 强更检查的版本要求（第 15 项）
            }
            catch (Exception e)
            {
                Debug.LogError($"[Build] 热更构建的内容已经生成，但收尾失败（发版存档保持不变）：写强更版本要求失败：{e.Message}");
                return false;
            }
            Debug.Log($"[Build] 热更构建完成（{result.Duration:F1} 秒，{AssetConventions.DistributionName(mode)}，基于 {archive}，代码提交 {BuildInfo.CommitHash}）\n" + patchReport + "\n" + codeReport + "\n" +
                      Summary(settings, result, mode) + appUpdate + "\n" + manifestReport + "\n" + manifestCheck + "\n" + (backup != null ? backup + "\n" : "") + $"构建前检查：{checksReport}");
            if (tooLarge)
                Debug.LogWarning($"[Build] 注意：这次的补丁超过了进包内容的 {AssetConventions.PatchWarnRatio:P0}（见上一条日志）。玩家要下载的接近重下安装包里的内容，发新版本通常更合适。");
            return true;
        }

        /// <summary>这次构建进了安装包的资源包一共多大（按分发方式进包的分组的包）。</summary>
        static long PackagedBytes(AddressableAssetSettings settings, AddressablesPlayerBuildResult result, AssetConventions.DistributionMode mode)
        {
            var inPackage = new HashSet<string>(ContentDistribution.Plan(settings, mode).Where(p => p.InPackage).Select(p => p.Group.Name));
            return result.AssetBundleBuildResults
                .Where(b => b.SourceAssetGroup != null && inPackage.Contains(b.SourceAssetGroup.Name) && File.Exists(b.FilePath))
                .Sum(b => new FileInfo(b.FilePath).Length);
        }

        /// <summary>补丁的说明：每个资源为什么进补丁、每个补丁包多大、补丁一共多大、占进包内容的比例。packagedBytes &lt; 0 表示不知道进包内容多大。</summary>
        static string PatchReport(List<ContentPatch.Item> items, AddressablesPlayerBuildResult result, long packagedBytes, out bool tooLarge)
        {
            tooLarge = false;
            if (items.Count == 0) return "补丁：进包的内容没有变化，没有补丁。";
            var sb = new StringBuilder();
            var bundles = result.AssetBundleBuildResults
                .Where(b => b.SourceAssetGroup != null && b.SourceAssetGroup.Name.StartsWith(AssetConventions.PatchGroupPrefix, StringComparison.Ordinal))
                .ToList();
            long total = bundles.Where(b => File.Exists(b.FilePath)).Sum(b => new FileInfo(b.FilePath).Length);
            string ratio = packagedBytes > 0 ? $"，是进包内容（{Size(packagedBytes)}）的 {(double)total / packagedBytes:P0}" : "";
            tooLarge = packagedBytes > 0 && total > packagedBytes * AssetConventions.PatchWarnRatio;
            sb.AppendLine($"补丁：{items.Count} 个进包的资源（按原分组打成 {bundles.Count} 个远程补丁包），一共 {Size(total)}{ratio}");
            foreach (var bySource in items.GroupBy(i => i.SourceGroup.Name))
            {
                sb.AppendLine($"  {ContentPatch.PatchGroupName(bySource.Key)}：");
                foreach (var item in bySource) sb.AppendLine($"    {item.Entry.address}（{item.Reason}）");
            }
            foreach (var bundle in bundles.OrderBy(b => b.FilePath, StringComparer.Ordinal))
                sb.AppendLine($"  [{bundle.SourceAssetGroup.Name}] {Path.GetFileName(bundle.FilePath)}  {(File.Exists(bundle.FilePath) ? new FileInfo(bundle.FilePath).Length : -1)} B");
            return sb.ToString().TrimEnd();
        }

        static string Size(long bytes) => bytes >= 1024 * 1024 ? $"{bytes / (1024.0 * 1024.0):F2} MB" : $"{bytes / 1024.0:F1} KB";

        /// <summary>某个平台、profile、分发方式的存档都在这个文件夹下，再按版本号分一层（BuildBackups、ProtocolRules 也用它，不要各拼一份）。</summary>
        public static string ArchiveFolder(string buildTarget, string profile, AssetConventions.DistributionMode mode)
            => $"{AssetConventions.ContentStateArchiveFolder}/{buildTarget}/{profile}/{mode}";

        public static string ArchivePath(string buildTarget, string profile, AssetConventions.DistributionMode mode, string version)
            => $"{ArchiveFolder(buildTarget, profile, mode)}/{version}/{AssetConventions.ContentStateFileName}";

        /// <summary>
        /// 当前是 Production profile 时，临时把 Test 组设为不参与构建，Dispose 时恢复。完整构建和热更构建都要用，两者包含的组才一致。
        /// 开发 profile 下什么都不做（返回 null，using 可以接受 null）。
        /// </summary>
        public static IDisposable ExcludeTestGroupForProduction(AddressableAssetSettings settings)
        {
            if (settings.profileSettings.GetProfileName(settings.activeProfileId) != AssetConventions.ProductionProfile) return null;
            var schema = settings.FindGroup(AssetConventions.TestGroup)?.GetSchema<BundledAssetGroupSchema>();
            if (schema == null || !schema.IncludeInBuild) return null;
            schema.IncludeInBuild = false;
            Debug.Log($"[Build] {AssetConventions.ProductionProfile} 构建：{AssetConventions.TestGroup} 组临时不参与构建。");
            return new Restore(() =>
            {
                schema.IncludeInBuild = true;
                EditorUtility.SetDirty(schema);
                AssetDatabase.SaveAssets();
            });
        }

        /// <summary>
        /// 产品路径的分组唯一来源：plan.groups 之外、仍在 Addressables 设置里且参与构建的分组，构建期间临时设为不参与，
        /// Dispose 时恢复。完整构建和热更构建都用，保证产物里没有计划外的分组（例如 offline 产品不应有 Scene_Login/Scene_Main 的包）。
        /// 没有产品计划（旧入口）返回 null；计划里一个分组都没有时拒绝排除全部，留给 ContentDistribution.Check 报错。
        /// </summary>
        internal static IDisposable ExcludeGroupsNotInPlan(AddressableAssetSettings settings, BuildPlanGroups groups)
        {
            if (settings == null || groups == null) return null;
            var wanted = new HashSet<string>(ContentDistribution.PlanGroupNames(groups), StringComparer.Ordinal);
            if (wanted.Count == 0)
            {
                Debug.LogError("[Build] 产品计划的 groups 是空的，不能把全部分组都排除；先修 JunoFrameworkModules.json 的模块分组声明。");
                return null;
            }
            var schemas = new List<BundledAssetGroupSchema>();
            var names = new List<string>();
            foreach (var group in settings.groups)
            {
                if (group == null || wanted.Contains(group.Name)) continue;
                var schema = group.GetSchema<BundledAssetGroupSchema>();
                if (schema == null || !schema.IncludeInBuild) continue;
                schema.IncludeInBuild = false;
                schemas.Add(schema);
                names.Add(group.Name);
            }
            if (schemas.Count == 0) return null;
            names.Sort(StringComparer.Ordinal);
            Debug.Log($"[Build] 计划外分组本次构建排除（plan.groups 是唯一来源）：{string.Join("、", names)}");
            return new Restore(() =>
            {
                foreach (var schema in schemas) schema.IncludeInBuild = true;
                foreach (var schema in schemas) EditorUtility.SetDirty(schema);
                AssetDatabase.SaveAssets();
            });
        }

        sealed class Restore : IDisposable
        {
            Action _action;
            public Restore(Action action) => _action = action;

            public void Dispose()
            {
                _action?.Invoke();
                _action = null;
            }
        }

        /// <summary>
        /// 构建前的检查（完整构建、热更构建、出包都走这里；出包在准备代码之前做，PlayerBuild）。通过时 checksReport 是各项检查的说明（图集、表格、协议、
        /// 界面资源、重复打包等的尺寸和耗时），由调用方打进构建完成的日志。checkProtocolVersion：完整构建、出包时查"协议变了而 Protocol/VERSION 没加"；
        /// 热更构建不查（它比的是同一个版本的存档，协议变了直接中止）。offline：离线构建（3a-3a），第一个场景按 _offlineFirstSceneKey 检查。
        /// </summary>
        internal static bool Preflight(AddressableAssetSettings settings, string what, bool checkProtocolVersion, out string checksReport, bool offline = false)
        {
            checksReport = null;
            if (settings == null)
            {
                Debug.LogError($"[Build] {what}中止：找不到 Addressables 设置。");
                return false;
            }
            Debug.Log($"[Build] {what}：代码提交 {BuildInfo.CommitHash}");

            // 检查项由检查表登记和调度：顺序、角色、异常策略和报告拼接都在 runner 里。
            // settings 空和“代码提交”日志留在 runner 之前，保持原有日志时序（recover/atlas 等日志由各自委托按原位置打）。
            BuildTarget buildTarget = EditorUserBuildSettings.activeBuildTarget;
            if (!BuildPlanScope.TryCurrentPlan(buildTarget, out BuildPlan plan, out string planProblem))
            {
                Debug.LogError($"[Build] {what}中止：{planProblem}");
                return false;
            }
            if (!BuildPlanScope.TryParseDistribution(plan.Product.Distribution, out var distribution))
            {
                Debug.LogError($"[Build] {what}中止：产品 {plan.Product.Id} 的 distribution " +
                               $"\"{plan.Product.Distribution}\" 不是 Web/Mobile/Standalone。");
                return false;
            }
            if (BuildPlanScope.Current == null)
                Debug.Log($"[Build] {what}：没有产品构建 scope，按当前平台在线产品 {plan.Product.Id}" +
                          $"（{plan.Product.Platform}，distribution={plan.Product.Distribution}，update={plan.Product.Update}）解析。");
            BuildCheckContext context;
            try
            {
                context = new BuildCheckContext(BuildCheckEntry.Preflight, what, buildTarget,
                    development: false, localTest: false, checkProtocolVersion: checkProtocolVersion)
                {
                    Settings = settings,
                    Offline = offline,
                    ProtocolProfileName = settings.profileSettings.GetProfileName(settings.activeProfileId),
                    ProtocolDistributionMode = distribution,
                    BuildPlan = plan,
                };
            }
            catch (ArgumentOutOfRangeException e)
            {
                Debug.LogError($"[Build] {what}中止：{e.Message}");
                return false;
            }
            var report = new BuildCheckRunner(BuildCheckDefinitions.Table).Run(BuildCheckEntry.Preflight, context);
            if (!report.Ok)
            {
                if (report.ConfigurationProblems.Count > 0)
                    Debug.LogError($"[Build] {what}中止：检查表配置错误：" + string.Join("；", report.ConfigurationProblems));
                else
                    Debug.LogError($"[Build] {what}中止：{report.Results.First(result => result.Failed).Problem}");
                return false;
            }
            checksReport = report.ChecksReport;
            return true;
        }

        /// <summary>
        /// 完整构建后的内容预算检查：按 ContentBudgetConfig 只对 groupPrefixes 命中且未被豁免的组，逐个 bundle 比较构建产物的文件字节。
        /// 超过阈值的每个 bundle 打一条 Warning（平台/组/bundle/字节/阈值），最后一条汇总；只警告，绝不让构建失败。
        /// 配置缺失/坏 JSON 时按 ContentBudgetConfig 的默认值（80 MB、不监视任何组）继续，并把降级原因打出来。返回逐条说明。
        /// bundle 级报告和 check.release 摘要复用 ContentBudgetConfig.Load()，不要另写解析。
        /// </summary>
        internal static string ContentBudgetReport(AddressablesPlayerBuildResult result, BuildTarget target, ContentBudgetConfig config = null)
        {
            if (result?.AssetBundleBuildResults == null) return "";
            if (config == null) config = ContentBudgetConfig.Load();
            if (!string.IsNullOrEmpty(config.Problem))
                Debug.LogWarning($"[Build] 内容预算配置降级（只警告，不阻断构建）：{config.Problem}。");

            var lines = new StringBuilder();
            int watched = 0;
            int over = 0;
            int unreadable = 0;
            long watchedBytes = 0;
            foreach (var bundle in result.AssetBundleBuildResults
                         .OrderBy(b => b.SourceAssetGroup?.Name, StringComparer.Ordinal)
                         .ThenBy(b => b.FilePath, StringComparer.Ordinal))
            {
                string group = bundle.SourceAssetGroup?.Name;
                if (!config.IsWatchedGroup(group)) continue;
                watched++;
                long bytes = File.Exists(bundle.FilePath) ? new FileInfo(bundle.FilePath).Length : -1;
                if (bytes < 0)
                {
                    unreadable++;
                    continue;
                }
                watchedBytes += bytes;
                if (!config.ShouldWarn(group, bytes)) continue;
                over++;
                string line = $"平台 {target} / 组 {group} / bundle {Path.GetFileName(bundle.FilePath)} / 字节 {bytes} B（{Size(bytes)}） / 阈值 {config.WarnBytes} B（{Size(config.WarnBytes)}）";
                Debug.LogWarning($"[Build] 内容预算报警（只警告，不阻断构建）：{line}");
                lines.AppendLine(line);
            }

            string summary;
            if (watched == 0)
                summary = $"[Build] 内容预算：没有受监视的 bundle（{config.Describe()}）。";
            else if (over == 0)
                summary = $"[Build] 内容预算：{watched} 个受监视 bundle 共 {watchedBytes} B（{Size(watchedBytes)}），没有超过阈值 {config.WarnBytes} B（{Size(config.WarnBytes)}）。";
            else
                summary = $"[Build] 内容预算：{watched} 个受监视 bundle 共 {watchedBytes} B（{Size(watchedBytes)}），其中 {over} 个超过阈值 {config.WarnBytes} B（{Size(config.WarnBytes)}）；只警告，不阻断构建。";
            if (over > 0) Debug.LogWarning(summary); else Debug.Log(summary);
            if (unreadable > 0)
                Debug.LogWarning($"[Build] 内容预算：有 {unreadable} 个受监视 bundle 的产物文件找不到，没算进检查（构建结果本身已经成功）。");
            return lines.ToString();
        }

        static string Summary(AddressableAssetSettings settings, AddressablesPlayerBuildResult result, AssetConventions.DistributionMode mode)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"分发方式：{ContentDistribution.Describe(settings, mode)}");
            string remoteBuild = settings.profileSettings.EvaluateString(settings.activeProfileId,
                settings.profileSettings.GetValueByName(settings.activeProfileId, AssetConventions.RemoteBuildPath));
            string remoteLoad = settings.RemoteCatalogLoadPath.GetValue(settings);
            sb.AppendLine($"远程产物：{remoteBuild}（加载地址 {remoteLoad}）");
            foreach (var bundle in result.AssetBundleBuildResults.OrderBy(b => b.SourceAssetGroup?.Name).ThenBy(b => b.FilePath))
            {
                long size = File.Exists(bundle.FilePath) ? new FileInfo(bundle.FilePath).Length : -1;
                sb.AppendLine($"  [{bundle.SourceAssetGroup?.Name}] {Path.GetFileName(bundle.FilePath)}  {size} B");
            }
            return sb.ToString();
        }
    }
}
