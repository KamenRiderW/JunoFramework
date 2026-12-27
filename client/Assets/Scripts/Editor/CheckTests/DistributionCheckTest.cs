using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
using UnityEngine;
using Layer = JunoFramework.EditorTools.AssetConventions.ContentLayer;
using Mode = JunoFramework.EditorTools.AssetConventions.DistributionMode;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 正反例：分发方式下各分组属于哪层、进不进安装包，构建时临时切换的分组设置能原样还原。
    /// 来历：第 13 项。菜单 JunoFramework/自检工具/正反例：分发方式，结果看 [DistributionCheckTest] 日志（最后一行是 PASS / FAIL 数）。
    /// 分层、进不进包、平台默认方式都是内存里的数据；"临时切换和还原"在项目真实的分组上切换再还原，
    /// 检查切换后的值、还原后的值和分组设置文件（逐字节和切换前比），不留改动。
    /// </summary>
    public static class DistributionCheckTest
    {
        const string Tag = "[DistributionCheckTest]";
        static int _pass, _fail;

        public static void Run()
        {
            _pass = _fail = 0;
            var settings = AddressableAssetSettingsDefaultObject.Settings;

            // 分层
            Check(AssetConventions.LayerOf("Boot") == Layer.Boot, "Boot 是启动层");
            foreach (var group in AssetConventions.ResidentGroups)
                Check(AssetConventions.LayerOf(group) == Layer.Resident, $"{group} 是常驻层");
            foreach (var group in new[] { "Scene_TargetPractice", "Test", "Scene_Forest", "Battle_Boss", "UI_Shop" })
                Check(AssetConventions.LayerOf(group) == Layer.OnDemand, $"{group} 是按需层（没列进常驻层的分组，包括以后新建的）");

            // 每层在各方式下进不进包
            var expected = new Dictionary<(Layer, Mode), bool>
            {
                [(Layer.Boot, Mode.Web)] = true, [(Layer.Resident, Mode.Web)] = false, [(Layer.OnDemand, Mode.Web)] = false,
                [(Layer.Boot, Mode.Mobile)] = true, [(Layer.Resident, Mode.Mobile)] = true, [(Layer.OnDemand, Mode.Mobile)] = false,
                [(Layer.Boot, Mode.Standalone)] = true, [(Layer.Resident, Mode.Standalone)] = true, [(Layer.OnDemand, Mode.Standalone)] = true,
            };
            foreach (var pair in expected)
                Check(AssetConventions.IsInPackage(pair.Key.Item1, pair.Key.Item2) == pair.Value, $"{pair.Key.Item2} 下 {pair.Key.Item1} 层{(pair.Value ? "进包" : "放远程")}");

            // 各平台的默认方式
            Check(AssetConventions.DefaultDistributionFor(BuildTarget.WebGL) == Mode.Web, "WebGL 默认网页式");
            Check(AssetConventions.DefaultDistributionFor(BuildTarget.Android) == Mode.Mobile, "安卓默认移动式");
            Check(AssetConventions.DefaultDistributionFor(BuildTarget.iOS) == Mode.Mobile, "iOS 默认移动式");
            Check(AssetConventions.DefaultDistributionFor(BuildTarget.StandaloneWindows64) == Mode.Standalone, "Windows 默认单机式");

            // 存档路径按方式分开
            Check(AddressablesBuild.ArchivePath("Android", "Default", Mode.Mobile, "0.1.0") == "ContentState/Android/Default/Mobile/0.1.0/addressables_content_state.bin",
                "内容状态存档的路径里有分发方式");

            // 项目：没有产品 scope 时按当前平台在线产品解析分发和分组；分组都在、每个分组都能切换。
            Check(ContentDistribution.Check(settings, EditorUserBuildSettings.activeBuildTarget, out string problem), $"项目通过构建前的分发方式检查{(problem != null ? "：" + problem : "")}");
            Check(ProductDefaults.TryOnlinePlanFor(EditorUserBuildSettings.activeBuildTarget, out BuildPlan onlinePlan,
                      out string onlineProblem),
                $"没有产品 scope 时能解析到在线产品{(onlineProblem != null ? "：" + onlineProblem : "")}");
            if (onlinePlan != null)
            {
                var onlineLocal = new HashSet<string>(onlinePlan.Groups.Local ?? new List<string>(), StringComparer.Ordinal);
                var onlineResident = new HashSet<string>(onlinePlan.Groups.Resident ?? new List<string>(), StringComparer.Ordinal);
                var web = ContentDistribution.Plan(settings, Mode.Web);
                Check(web.All(p => p.InPackage == onlineLocal.Contains(p.Group.Name)),
                    $"网页式只有在线产品计划的启动层进包（{string.Join("、", onlineLocal)}）");
                var mobile = ContentDistribution.Plan(settings, Mode.Mobile);
                Check(mobile.All(p => p.InPackage == (onlineLocal.Contains(p.Group.Name) || onlineResident.Contains(p.Group.Name))),
                    "移动式：在线产品计划的启动层和常驻层进包，其余远程");
                Check(ContentDistribution.Plan(settings, Mode.Standalone).All(p => p.InPackage),
                    "单机式：在线产品计划内的分组全部进包");
                Check(web.All(p => p.Group.Name != AssetConventions.BuiltInGroup), "Built In Data 不参与切换（它没有打包设置）");
            }

            // A-4 消费者正反例：显式传入 BuildPlan.Groups 时按计划分层，不再看静态名单。
            var sample = settings.groups.FirstOrDefault(g => g != null &&
                g.GetSchema<BundledAssetGroupSchema>() != null && g.GetSchema<ContentUpdateGroupSchema>() != null);
            if (sample != null)
            {
                var planGroups = new BuildPlanGroups
                {
                    Local = AssetConventions.LocalGroups.ToList(),
                    Resident = new List<string> { sample.Name },
                    OnDemand = new List<string>(),
                };
                var plannedResident = ContentDistribution.Plan(settings, Mode.Mobile, planGroups);
                Check(plannedResident.Any(p => p.Group.Name == sample.Name && p.InPackage),
                    $"A-4 分发：计划常驻层分组在移动式下进包（{sample.Name}；读 BuildPlan.Groups）");
                planGroups.Resident.Clear();
                planGroups.OnDemand.Add(sample.Name);
                var plannedOnDemand = ContentDistribution.Plan(settings, Mode.Mobile, planGroups);
                Check(plannedOnDemand.Any(p => p.Group.Name == sample.Name && !p.InPackage),
                    $"A-4 分发反例：同一个分组改成计划按需层就放远程（{sample.Name}；证明读的是传入的计划，不是静态名单）");
                Check(ContentDistribution.Check(settings, EditorUserBuildSettings.activeBuildTarget, Mode.Mobile, planGroups,
                        out string planGroupsProblem),
                    $"A-4 分发：显式计划分组通过构建前检查{(planGroupsProblem != null ? "：" + planGroupsProblem : "")}");
                planGroups.OnDemand.Add("A4_NoSuchGroup");
                Check(!ContentDistribution.Check(settings, EditorUserBuildSettings.activeBuildTarget, Mode.Mobile, planGroups,
                        out string missingPlanGroup) && missingPlanGroup != null && missingPlanGroup.Contains("BuildPlan.Groups"),
                    $"A-4 分发反例：计划里不存在的分组要报 BuildPlan.Groups（{missingPlanGroup}）");
            }
            else
            {
                Check(false, "A-4 分发：找不到同时有打包设置和热更设置的分组，无法验证计划分组正反例");
            }

            // 临时切换和还原（项目真实的分组）
            foreach (Mode m in Enum.GetValues(typeof(Mode)))
                ApplyAndRestore(settings, m, fail: false);
            ApplyAndRestore(settings, Mode.Standalone, fail: true);
            MidApplyFailure(settings);

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        /// <summary>切换到这种方式，检查每个分组的值；fail 时在切换期间抛异常（模拟构建出错）。还原后检查值和文件都和切换前一样。</summary>
        static void ApplyAndRestore(AddressableAssetSettings settings, Mode mode, bool fail)
        {
            string localBuild = settings.profileSettings.GetProfileDataByName(AssetConventions.LocalBuildPath).Id;
            string localLoad = settings.profileSettings.GetProfileDataByName(AssetConventions.LocalLoadPath).Id;
            string remoteBuild = settings.profileSettings.GetProfileDataByName(AssetConventions.RemoteBuildPath).Id;
            string remoteLoad = settings.profileSettings.GetProfileDataByName(AssetConventions.RemoteLoadPath).Id;

            var plan = ContentDistribution.Plan(settings, mode);
            var before = plan.ToDictionary(p => p.Group.Name, p => Snapshot(p.Group));
            var files = plan.SelectMany(p => new ScriptableObject[] { p.Group.GetSchema<BundledAssetGroupSchema>(), p.Group.GetSchema<ContentUpdateGroupSchema>() })
                .Select(AssetDatabase.GetAssetPath).ToDictionary(path => path, File.ReadAllBytes);

            string what = fail ? $"{mode}（切换期间出错）" : mode.ToString();
            try
            {
                using (ContentDistribution.Apply(settings, mode))
                {
                    var wrong = plan.Where(p =>
                    {
                        var (build, load, isStatic) = Snapshot(p.Group);
                        return p.InPackage
                            ? build != localBuild || load != localLoad || !isStatic
                            : build != remoteBuild || load != remoteLoad || isStatic;
                    }).Select(p => p.Group.Name).ToList();
                    Check(wrong.Count == 0, $"{what}：切换后每个分组的进包 / 远程、可不可改都对{(wrong.Count > 0 ? "；不对的：" + string.Join("、", wrong) : "")}");
                    if (fail) throw new InvalidOperationException("模拟构建出错");
                }
            }
            catch (InvalidOperationException e) when (fail && e.Message == "模拟构建出错")
            {
            }

            var changed = plan.Where(p => !Snapshot(p.Group).Equals(before[p.Group.Name])).Select(p => p.Group.Name).ToList();
            Check(changed.Count == 0, $"{what}：还原后分组的值和切换前一样{(changed.Count > 0 ? "；没还原的：" + string.Join("、", changed) : "")}");
            var diskChanged = files.Where(f => !File.ReadAllBytes(f.Key).SequenceEqual(f.Value)).Select(f => f.Key).ToList();
            Check(diskChanged.Count == 0 && ContentDistribution.LastRewrittenFiles == 0,
                $"{what}：还原后分组设置文件和切换前逐字节一致，不用写回（写回了 {ContentDistribution.LastRewrittenFiles} 个{(diskChanged.Count > 0 ? "；不一致的：" + string.Join("、", diskChanged) : "")}）");
        }

        /// <summary>
        /// 切换分组时第 5 次设置出错：前面的分组已经切换、当前分组只改了 BuildPath。
        /// 失败后所有分组都要回到切换前的值，抛出的是注入的原始异常，不能被还原时的异常盖掉。
        /// </summary>
        static void MidApplyFailure(AddressableAssetSettings settings)
        {
            const Mode mode = Mode.Standalone;
            var plan = ContentDistribution.Plan(settings, mode);
            var before = plan.ToDictionary(p => p.Group.Name, p => Snapshot(p.Group));
            var files = plan.SelectMany(p => new ScriptableObject[] { p.Group.GetSchema<BundledAssetGroupSchema>(), p.Group.GetSchema<ContentUpdateGroupSchema>() })
                .Select(AssetDatabase.GetAssetPath).ToDictionary(path => path, File.ReadAllBytes);

            bool originalSeen = false, restoredByCode = false;
            int changedAtFailure = -1, rewrittenByCode = -1;
            ContentDistribution.SetFailureForTest = step =>
            {
                if (step != 4) return;
                changedAtFailure = plan.Count(p => !Snapshot(p.Group).Equals(before[p.Group.Name]));
                throw new InvalidOperationException("模拟第 5 次设置分组时出错");
            };
            try
            {
                using (ContentDistribution.Apply(settings, mode))
                {
                }
            }
            catch (InvalidOperationException e) when (e.Message == "模拟第 5 次设置分组时出错")
            {
                originalSeen = true;
                restoredByCode = plan.All(p => Snapshot(p.Group).Equals(before[p.Group.Name]));
                rewrittenByCode = ContentDistribution.LastRewrittenFiles;
            }
            finally
            {
                ContentDistribution.SetFailureForTest = null;
                // 万一没还原（旧代码反例），把测试用的分组设回切换前的值，别把项目留在坏状态。
                foreach (var p in plan)
                {
                    var bundled = p.Group.GetSchema<BundledAssetGroupSchema>();
                    var update = p.Group.GetSchema<ContentUpdateGroupSchema>();
                    var snapshot = before[p.Group.Name];
                    if (bundled.BuildPath.Id != snapshot.Build) bundled.BuildPath.SetVariableById(settings, snapshot.Build);
                    if (bundled.LoadPath.Id != snapshot.Load) bundled.LoadPath.SetVariableById(settings, snapshot.Load);
                    update.StaticContent = snapshot.Static;
                    EditorUtility.SetDirty(bundled);
                    EditorUtility.SetDirty(update);
                }
                AssetDatabase.SaveAssets();
            }

            Check(changedAtFailure >= 2, $"注入时有分组已经切换、当前分组也改了一部分（改了 {changedAtFailure} 个）");
            Check(originalSeen, "抛出的是注入的原始异常，没有被还原时的异常盖掉");
            Check(restoredByCode, $"中途失败时 ContentDistribution 自己把分组设置全部还原（实际 {(restoredByCode ? "是" : "否")}；否的时候上面有测试收尾还原的日志）");
            var changed = plan.Where(p => !Snapshot(p.Group).Equals(before[p.Group.Name])).Select(p => p.Group.Name).ToList();
            Check(changed.Count == 0, $"中途失败后分组的 BuildPath / LoadPath / StaticContent 和切换前一样{(changed.Count > 0 ? "；没还原的：" + string.Join("、", changed) : "")}");
            var diskChanged = files.Where(f => !File.ReadAllBytes(f.Key).SequenceEqual(f.Value)).Select(f => f.Key).ToList();
            Check(diskChanged.Count == 0 && rewrittenByCode == 0,
                $"中途失败后分组设置文件和切换前逐字节一致、不用写回（ContentDistribution 写回了 {rewrittenByCode} 个{(diskChanged.Count > 0 ? "；不一致的：" + string.Join("、", diskChanged) : "")}）");
        }

        static (string Build, string Load, bool Static) Snapshot(AddressableAssetGroup group)
        {
            var bundled = group.GetSchema<BundledAssetGroupSchema>();
            var update = group.GetSchema<ContentUpdateGroupSchema>();
            return (bundled.BuildPath.Id, bundled.LoadPath.Id, update.StaticContent);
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
