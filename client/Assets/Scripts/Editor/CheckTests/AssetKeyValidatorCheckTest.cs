using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 正反例：Key/分组校验的 Include in Build和 Anim/Timeline 类型规则（4a/P3）。
    /// 参与构建的分组必须 Include in Build；例外只有正式构建临时排除的 Test、跳过校验的 Built In Data，
    /// 以及预检前会被清理掉的 Patch_*。规则先用纯函数逐个例子验，再在项目的 AddressableAssetSettings 上验 profile 判断；
    /// 测试前备份、测试后还原 Test 组的 Include in Build 和当前 profile，不留改动。
    /// </summary>
    public static class AssetKeyValidatorCheckTest
    {
        const string Tag = "[AssetKeyValidatorCheckTest]";
        static int _pass, _fail;

        public static void Run()
        {
            _pass = _fail = 0;

            RuleCases();
            TypeCases();
            SettingsCases();

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        /// <summary>纯函数规则：不碰项目设置，全部用内存里的例子。</summary>
        static void RuleCases()
        {
            // 非例外分组关掉 Include in Build：报 Error，消息要能让用户定位和修复。
            var issues = ValidateGroupRecord(Remote("Scene_Main", includeInBuild: false));
            var includeIssues = IncludeIssues(issues);
            Check(includeIssues.Count == 1 && includeIssues[0].Severity == IssueSeverity.Error,
                $"非例外分组 Include in Build = false 报一条 Error（实际 {includeIssues.Count} 条）");
            var message = includeIssues.Count == 1 ? includeIssues[0].Message : "";
            Check(message.Contains("Scene_Main") && message.Contains("false") && message.Contains("true") &&
                  message.Contains("Include in Build") && message.Contains("分组套用本地远程模板"),
                $"错误消息带组名、当前值、期望值和修复入口：{message}");

            // Test 是例外表里唯一的分组：正式构建（excludedGroups 含 Test）放行，开发构建（不含）报错。
            var test = Remote(AssetConventions.TestGroup, includeInBuild: false);
            Check(IncludeIssues(ValidateGroupRecord(test, new[] { AssetConventions.TestGroup })).Count == 0,
                "Test 在正式构建被临时排除时放行");
            Check(IncludeIssues(ValidateGroupRecord(test)).Count == 1,
                "开发 profile 下 Test 的 Include in Build = false 报错（没有例外）");

            // Built In Data 不归我们管，跳过。
            Check(ValidateGroupRecord(Remote(AssetConventions.BuiltInGroup, includeInBuild: false)).Count == 0,
                "Built In Data 跳过 Include in Build 校验");

            // Patch_* 是热更构建临时分组，预检的 recover-leftovers 在 Key 校验之前会清理；规则本身不再报 Include in Build。
            Check(IncludeIssues(ValidateGroupRecord(Remote(AssetConventions.PatchGroupPrefix + "Scene_Main", includeInBuild: false))).Count == 0,
                "Patch_* 不按 Include in Build 报错（预检前清理）");

            // 正常分组：参与构建时没有这条错误。
            Check(IncludeIssues(ValidateGroupRecord(Remote("Scene_Main", includeInBuild: true))).Count == 0,
                "Include in Build = true 的正常分组不报错");
        }

        /// <summary>Anim/Timeline 类型规则（4a/P3）：纯函数，不依赖项目里已有这些资源。</summary>
        static void TypeCases()
        {
            var animation = TypeIssues(new AssetRecord("Shared_GameKit", "Anim/EllenRun", "Assets/ThirdParty/3DGameKit/Art/Animations/EllenRun.anim", true));
            Check(animation.Count == 0, $".anim 可以是 Anim/（实际 {animation.Count} 条：{Messages(animation)}）");
            var model = TypeIssues(new AssetRecord("Shared_GameKit", "Anim/EllenRun", "Assets/ThirdParty/3DGameKit/Art/Animations/EllenRun.fbx", true));
            Check(model.Count == 0, $"带 AnimationClip 的模型文件可以是 Anim/（实际 {model.Count} 条：{Messages(model)}）");
            var prefab = TypeIssues(new AssetRecord("Shared_GameKit", "Anim/EllenRun", "Assets/ThirdParty/3DGameKit/Ellen.prefab", false));
            Check(prefab.Count == 1 && prefab[0].Severity == IssueSeverity.Error &&
                  prefab[0].Message.Contains("Anim") && prefab[0].Message.Contains("不是动画片段"),
                $"Anim/ 指向预制体要报错（实际 {prefab.Count} 条：{Messages(prefab)}）");
            var modelWithoutClip = TypeIssues(new AssetRecord("Shared_GameKit", "Anim/EllenRun", "Assets/ThirdParty/3DGameKit/Ellen.fbx", false));
            Check(modelWithoutClip.Count == 1 && modelWithoutClip[0].Message.Contains("不是动画片段"),
                $"Anim/ 指向不带 AnimationClip 的模型要报错（实际 {modelWithoutClip.Count} 条：{Messages(modelWithoutClip)}）");

            var timeline = TypeIssues(new AssetRecord("Scene_Level01", "Timeline/Intro", "Assets/ThirdParty/3DGameKit/Art/Timelines/Intro.playable"));
            Check(timeline.Count == 0, $".playable 可以是 Timeline/（实际 {timeline.Count} 条：{Messages(timeline)}）");
            var wrongTimeline = TypeIssues(new AssetRecord("Scene_Level01", "Timeline/Intro", "Assets/ThirdParty/3DGameKit/Art/Animations/Intro.anim"));
            Check(wrongTimeline.Count == 1 && wrongTimeline[0].Message.Contains("Timeline") && wrongTimeline[0].Message.Contains(".playable"),
                $"Timeline/ 指向非 .playable 要报错（实际 {wrongTimeline.Count} 条：{Messages(wrongTimeline)}）");

            var env = TypeIssues(new AssetRecord("Shared_GameKit", "Env/Rock", "Assets/ThirdParty/3DGameKit/Art/Models/Rock.fbx"));
            var prop = TypeIssues(new AssetRecord("Shared_GameKit", "Prop/HealthCrate", "Assets/ThirdParty/3DGameKit/Art/Prefabs/HealthCrate.prefab"));
            Check(env.Count == 0 && prop.Count == 0, $"Env/Prop 不按动画类型检查（Env {env.Count} 条、Prop {prop.Count} 条）");
        }

        static List<AssetIssue> TypeIssues(AssetRecord record) =>
            AssetKeyValidator.Validate(new string[0], new[] { record }, null);

        static string Messages(List<AssetIssue> issues) => string.Join("；", issues.Select(issue => issue.Message));

        /// <summary>在项目真实的设置上验：开发 profile 手动关掉 Test 必须报错，正式 profile 由构建临时排除、放行。</summary>
        static void SettingsCases()
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            var test = settings?.FindGroup(AssetConventions.TestGroup);
            var schema = test?.GetSchema<BundledAssetGroupSchema>();
            if (schema == null)
            {
                Check(false, $"项目里找不到 {AssetConventions.TestGroup} 组的 BundledAssetGroupSchema");
                return;
            }

            string profileBefore = settings.activeProfileId;
            bool includeBefore = schema.IncludeInBuild;
            try
            {
                // 正常项目：当前 profile 下 14 个分组都参与构建，不应误报。
                Check(IncludeIssues(AssetKeyValidator.Validate(settings)).Count == 0, "当前项目（所有分组参与构建）没有 Include in Build 误报");

                // 开发 profile：手动关掉 Test 的 Include in Build，构建会静默漏掉 Test 资源，预检必须报错。
                SetActiveProfile(settings, AssetConventions.DevelopmentProfile);
                schema.IncludeInBuild = false;
                Check(AssetKeyValidator.ExcludedGroupsForBuild(settings).Count == 0, "开发 profile 的例外表是空的");
                var issues = IncludeIssues(AssetKeyValidator.Validate(settings));
                Check(issues.Count == 1 && issues[0].Severity == IssueSeverity.Error && issues[0].Message.Contains(AssetConventions.TestGroup),
                    $"开发 profile 下 Test 的 Include in Build = false 报 Error（实际 {issues.Count} 条）");

                // 正式 profile：Test 由 ExcludeTestGroupForProduction 在构建期间临时排除，预检不能因此拦下构建。
                // 例外表按 profile 算，和 Test 组当前的值无关：预检跑在 ExcludeTestGroupForProduction 之前也对。
                SetActiveProfile(settings, AssetConventions.ProductionProfile);
                var excluded = AssetKeyValidator.ExcludedGroupsForBuild(settings);
                Check(excluded.Count == 1 && excluded[0] == AssetConventions.TestGroup,
                    $"正式 profile 的例外表只有 Test（实际 {string.Join("、", excluded)}）");
                Check(IncludeIssues(AssetKeyValidator.Validate(settings)).Count == 0,
                    "正式 profile 下 Test 的 Include in Build = false 放行（构建时临时排除）");

                // Test 仍是 true 时例外表也不变：证明它来自 profile，不是读当前值。
                schema.IncludeInBuild = true;
                Check(AssetKeyValidator.ExcludedGroupsForBuild(settings).Count == 1,
                    "正式 profile 下 Test 还参与构建时，预检也已经知道它会被排除（不依赖执行顺序）");
            }
            finally
            {
                schema.IncludeInBuild = includeBefore;
                EditorUtility.ClearDirty(schema);
                SetActiveProfile(settings, profileBefore);
            }
        }

        static GroupRecord Remote(string name, bool includeInBuild) =>
            new GroupRecord(name, AssetConventions.RemoteBuildPath, AssetConventions.RemoteLoadPath, false, true, includeInBuild);

        /// <summary>只拿一个分组的配置跑规则；groupNames 留空，避免分组名规则干扰这条规则的断言。</summary>
        static List<AssetIssue> ValidateGroupRecord(GroupRecord group, IEnumerable<string> excludedGroups = null) =>
            AssetKeyValidator.Validate(new string[0], new AssetRecord[0], null, new[] { group }, excludedGroups);

        static List<AssetIssue> IncludeIssues(List<AssetIssue> issues) => issues.Where(IsIncludeIssue).ToList();

        static bool IsIncludeIssue(AssetIssue issue) => issue.Message.Contains("Include in Build");

        /// <summary>直接改私有字段，不走 activeProfileId 的 setter（它会把设置存盘）。</summary>
        static void SetActiveProfile(AddressableAssetSettings settings, string profileNameOrId)
        {
            string id = settings.profileSettings.GetProfileId(profileNameOrId) ?? profileNameOrId;
            var field = typeof(AddressableAssetSettings).GetField("m_ActiveProfileId", BindingFlags.Instance | BindingFlags.NonPublic);
            field.SetValue(settings, id);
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
