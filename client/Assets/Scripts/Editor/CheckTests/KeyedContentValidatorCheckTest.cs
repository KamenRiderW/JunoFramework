using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using JunoFramework.Core.Assets;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEngine;
using Object = UnityEngine.Object;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 内容扫描的正反例：纯字段判定和 runner 红色接线。
    /// 默认 Run() 只用内存夹具/假扫描器（不碰 GameKit 资产/类型），framework-only 副本也能跑；
    /// 本游戏真实内容（场景/预制体/依赖 SO/条目 SO）的用例在 evidence-only 的 RunCurrentContent() 里，
    /// 不注册菜单，框架副本不跑；它要求退出 Play、场景已保存，环境/资产不满足时输出“不适用”而不是 FAIL。
    /// 字段判定含 Required 空串/空列表/列表空元素、optional 空、坏 key、消息子串；runner 红色 CheckTest 用返回 1 条 Error
    /// 的假扫描器证明 preflight.key-validation 会失败且保留消息，菜单 wrapper 走同一个 ValidateAll，并断言 override 复位。
    /// </summary>
    public static class KeyedContentValidatorCheckTest
    {
        const string Tag = "[KeyedContentValidatorCheckTest]";
        const string ScenePath = "Assets/Scenes/GameKit/Level01Slice.unity";
        const string PlayerPrefabPath = "Assets/Prefabs/GameKit/EllenPlayer.prefab";
        const string ChomperPrefabPath = "Assets/Prefabs/GameKit/ChomperEnemy.prefab";
        const string LevelDefinitionPath = "Assets/Data/GameKit/Level01Slice.asset";
        const string ChomperArchetypePath = "Assets/Data/GameKit/ChomperEnemy.asset";
        const string MainEntriesPath = "Assets/Data/Main/MainEntries.asset";
        static int _pass, _fail;

        /// <summary>默认入口：纯字段判定 + 假扫描器接线；不打开场景、不引用本游戏资产/类型（framework-only 副本可跑）。</summary>
        public static void Run()
        {
            _pass = _fail = 0;

            RequiredStringCases();
            RequiredEmptyListCase();
            RequiredListElementCase();
            OptionalEmptyCase();
            BadKeyCase();
            MessageSubstringCase();
            RunnerRedCase();

            LogSummary();
        }

        /// <summary>
        /// Evidence-only：本游戏当前生产内容的真实扫描（场景/预制体/依赖 SO/条目 SO）。
        /// 不注册菜单；framework-only 副本/Play/未保存场景/资产缺失时输出“不适用”并返回，不判 FAIL。
        /// </summary>
        public static void RunCurrentContent()
        {
            _pass = _fail = 0;
            string missing = CurrentContentMissing();
            if (missing != null)
            {
                Debug.Log($"{Tag} 不适用（framework-only/环境不满足）：{missing}");
                return;
            }
            if (!UiLayoutRules.CanOpenScenes(out string reason))
            {
                Debug.Log($"{Tag} 不适用（环境不满足）：{reason}；真实内容用例需要退出 Play 且场景已保存");
                return;
            }
            try
            {
                ConfigDependencyCase();
                RealContentCases();
            }
            catch (Exception e)
            {
                Check(false, $"真实内容用例抛异常：{e.GetType().Name}: {e.Message}");
            }
            LogSummary();
        }

        static void LogSummary()
        {
            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        /// <summary>本游戏资产/类型是否齐全；缺了返回原因（framework-only 副本不跑真实内容用例）。</summary>
        static string CurrentContentMissing()
        {
            if (AddressableAssetSettingsDefaultObject.Settings == null) return "没有 Addressables 设置";
            if (Type.GetType("JunoFramework.Gameplay.GameKit.Content.LevelDefinition, JunoFramework.Gameplay") == null)
                return "没有 JunoFramework.Gameplay（framework-only 副本）";
            var missing = new List<string>();
            foreach (string path in new[]
                     {
                         ScenePath, PlayerPrefabPath, ChomperPrefabPath, LevelDefinitionPath, ChomperArchetypePath,
                         MainEntriesPath,
                     })
                if (AssetDatabase.LoadMainAssetAtPath(path) == null) missing.Add(path);
            return missing.Count == 0 ? null : "缺少本游戏资产：" + string.Join(", ", missing);
        }

        // ---- 纯字段判定（不打开场景/预制体） ----

        sealed class RequiredStringFixture
        {
            [SerializeField] [AddressableKey(Required = true)] string _key = "";
            public void Set(string value) => _key = value;
        }

        sealed class RequiredListFixture
        {
            [SerializeField] [AddressableKey(Required = true)] string[] _keys = Array.Empty<string>();
            public void Set(string[] value) => _keys = value;
        }

        sealed class OptionalFixture
        {
            [SerializeField] [AddressableKey] string _key = "unset";
            public void Set(string value) => _key = value;
        }

        static List<AssetIssue> ScanFixture(object target, IEnumerable<string> keys, bool checkMissingKeys = true) =>
            KeyedContentValidator.ScanObject(target, "Assets/Temp/KeyedContentFixture.prefab",
                $"Assets/Temp/KeyedContentFixture.prefab：Fixture（{target?.GetType().Name ?? "null"}）",
                new HashSet<string>(keys, StringComparer.Ordinal), checkMissingKeys);

        static void RequiredStringCases()
        {
            var fixture = new RequiredStringFixture();
            fixture.Set(null);
            var nullIssues = ScanFixture(fixture, Array.Empty<string>());
            Check(nullIssues.Count == 1 && nullIssues[0].Severity == IssueSeverity.Error,
                $"Required 字符串 null 报一条 Error（实际 {nullIssues.Count} 条）");
            Check(nullIssues.Count == 1 && nullIssues[0].Message.Contains("_key") && nullIssues[0].Message.Contains("为空"),
                $"Required 字符串 null 的消息带字段和当前值：{(nullIssues.Count == 1 ? nullIssues[0].Message : "（没有）")}");

            fixture.Set("");
            var emptyIssues = ScanFixture(fixture, Array.Empty<string>());
            Check(emptyIssues.Count == 1 && emptyIssues[0].Message.Contains("空字符串"),
                $"Required 字符串空串报一条 Error（实际 {emptyIssues.Count} 条：{Messages(emptyIssues)}）");
        }

        static void RequiredEmptyListCase()
        {
            var fixture = new RequiredListFixture();
            fixture.Set(Array.Empty<string>());
            var issues = ScanFixture(fixture, Array.Empty<string>());
            Check(issues.Count == 1 && issues[0].Severity == IssueSeverity.Error &&
                  issues[0].Message.Contains("_keys") && issues[0].Message.Contains("空列表"),
                $"Required 空列表报一条 Error（实际 {issues.Count} 条：{Messages(issues)}）");

            fixture.Set(null);
            var nullIssues = ScanFixture(fixture, Array.Empty<string>());
            Check(nullIssues.Count == 1 && nullIssues[0].Message.Contains("空列表"),
                $"Required 列表 null 也按空列表报一条 Error（实际 {nullIssues.Count} 条：{Messages(nullIssues)}）");
        }

        static void RequiredListElementCase()
        {
            var fixture = new RequiredListFixture();
            fixture.Set(new[] { "Char/EllenPlayer", "" });
            var issues = ScanFixture(fixture, new[] { "Char/EllenPlayer" });
            Check(issues.Count == 1 && issues[0].Message.Contains("_keys[1]") && issues[0].Message.Contains("空元素"),
                $"Required 列表里的空字符串元素报一条 Error、位置带下标（实际 {issues.Count} 条：{Messages(issues)}）");

            fixture.Set(new[] { "Char/EllenPlayer", null });
            var nullIssues = ScanFixture(fixture, new[] { "Char/EllenPlayer" });
            Check(nullIssues.Count == 1 && nullIssues[0].Message.Contains("_keys[1]") &&
                  nullIssues[0].Message.Contains("空元素（null）"),
                $"Required 列表里的 null 元素报一条 Error、消息统一为“空元素（null）”（实际 {nullIssues.Count} 条：{Messages(nullIssues)}）");
        }

        static void OptionalEmptyCase()
        {
            var fixture = new OptionalFixture();
            fixture.Set("");
            var empty = ScanFixture(fixture, Array.Empty<string>());
            Check(empty.Count == 0, $"optional 的空串不报错（实际 {empty.Count} 条：{Messages(empty)}）");

            fixture.Set(null);
            var nullIssues = ScanFixture(fixture, Array.Empty<string>());
            Check(nullIssues.Count == 0, $"optional 的 null 不报错（实际 {nullIssues.Count} 条：{Messages(nullIssues)}）");

            fixture.Set("Char/NotARealKey");
            var missing = ScanFixture(fixture, Array.Empty<string>());
            Check(missing.Count == 1 && missing[0].Message.Contains("不是 Addressables 里的 key"),
                $"optional 的非空值仍查 key 存在（实际 {missing.Count} 条：{Messages(missing)}）");
        }

        static void BadKeyCase()
        {
            var fixture = new RequiredStringFixture();
            fixture.Set("Char/NotARealKey");
            var issues = ScanFixture(fixture, new[] { "Char/EllenPlayer" });
            Check(issues.Count == 1 && issues[0].Severity == IssueSeverity.Error &&
                  issues[0].Message.Contains("Char/NotARealKey") && issues[0].Message.Contains("不是 Addressables 里的 key"),
                $"坏 key 报一条 Error 并带当前值（实际 {issues.Count} 条：{Messages(issues)}）");
        }

        /// <summary>真实项目配置 SO（不在 Addressables 的 LevelDefinition）：用反射建实例、改内存字段，不写资产。</summary>
        static void ConfigDependencyCase()
        {
            Type type = Type.GetType("JunoFramework.Gameplay.GameKit.Content.LevelDefinition, JunoFramework.Gameplay");
            if (type == null)
            {
                Check(false, "依赖 SO 用例找不到 JunoFramework.Gameplay.GameKit.Content.LevelDefinition（JunoFramework.Gameplay 没编译？）");
                return;
            }
            var definition = ScriptableObject.CreateInstance(type);
            try
            {
                FieldInfo sceneKey = type.GetField("_sceneKey", BindingFlags.Instance | BindingFlags.NonPublic);
                if (sceneKey == null)
                {
                    Check(false, "LevelDefinition 上找不到 _sceneKey 字段");
                    return;
                }
                sceneKey.SetValue(definition, "");
                var emptyIssues = KeyedContentValidator.ScanObject(definition, LevelDefinitionPath,
                    $"{LevelDefinitionPath}：{type.Name}", new HashSet<string> { "Scene/Level01Slice" }, checkMissingKeys: true);
                Check(emptyIssues.Count == 1 && emptyIssues[0].Message.Contains("_sceneKey") && emptyIssues[0].Message.Contains("空字符串"),
                    $"配置 SO 的 Required 空串报一条 Error（实际 {emptyIssues.Count} 条：{Messages(emptyIssues)}）");

                sceneKey.SetValue(definition, "Scene/NotARealLevel");
                var missing = KeyedContentValidator.ScanObject(definition, LevelDefinitionPath,
                    $"{LevelDefinitionPath}：{type.Name}", new HashSet<string> { "Scene/Level01Slice" }, checkMissingKeys: true);
                Check(missing.Count == 1 && missing[0].Message.Contains("Scene/NotARealLevel"),
                    $"配置 SO 的坏 key 报一条 Error（实际 {missing.Count} 条：{Messages(missing)}）");

                // Addressables 条目 SO 的非空缺失由第 11 条报；新扫描只补 Required 空值（checkMissingKeys=false）。
                var entrySkipped = KeyedContentValidator.ScanObject(definition, LevelDefinitionPath,
                    $"{LevelDefinitionPath}：{type.Name}", new HashSet<string> { "Scene/Level01Slice" }, checkMissingKeys: false);
                Check(entrySkipped.Count == 0,
                    $"条目 SO 的非空缺失不重复报（实际 {entrySkipped.Count} 条：{Messages(entrySkipped)}）");
            }
            finally
            {
                Object.DestroyImmediate(definition);
            }
        }

        // ---- 真实内容：场景/prefab/依赖 SO/条目 SO/去重（evidence-only；当前生产内容必须绿） ----

        static void RealContentCases()
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            var roots = KeyedContentValidator.CollectRoots(settings);
            Check(roots.Contains(ScenePath), $"根集合包含生产场景 {ScenePath}（共 {roots.Count} 个根）");
            Check(roots.All(r => r.StartsWith("Assets/", StringComparison.Ordinal)) &&
                  roots.All(r => !r.Contains("/Test/")),
                "根集合只含 Assets/ 下、排除 Test 路径的场景/prefab");

            var watch = Stopwatch.StartNew();
            var issues = KeyedContentValidator.Validate(settings, out var summary);
            watch.Stop();
            Debug.Log($"{Tag} 真实扫描：根 {summary.Roots}、命中 {summary.HitRoots}、打开场景 {summary.ScenesOpened}、" +
                      $"加载预制体 {summary.PrefabsLoaded}、配置 SO {summary.ConfigsScanned}（条目 {summary.EntryConfigsScanned}）、" +
                      $"keyed 组件 {summary.KeyedComponents}、keyed 字段 {summary.KeyedFields}（配置 {summary.KeyedConfigFields}），" +
                      $"耗时 {watch.Elapsed.TotalSeconds:F2} s");

            Check(issues.Count == 0, $"当前生产内容扫描 0 个 Error（实际 {issues.Count} 条：{Messages(issues)}）");
            Check(summary.HitRootPaths.Contains(ScenePath) && summary.HitRootPaths.Contains(PlayerPrefabPath) &&
                  summary.HitRootPaths.Contains(ChomperPrefabPath),
                $"预筛命中生产场景、玩家 prefab、敌人 prefab（命中 {summary.HitRootPaths.Count} 个）");
            Check(summary.OpenedScenePaths.Contains(ScenePath) || RootWasAlreadyOpen(ScenePath),
                $"预筛命中的场景被扫描（打开 {summary.OpenedScenePaths.Count} 个；本来开着也算）");
            Check(summary.PrefabPaths.Contains(PlayerPrefabPath) && summary.PrefabPaths.Contains(ChomperPrefabPath),
                $"玩家/敌人 prefab 都被扫描（扫描 {summary.PrefabPaths.Count} 个）");
            // 实际 walk 计数：预筛/扫根变了但这些仍是 0 时，说明组件/字段没被读到（当前生产内容绿也救不了）。
            Check(summary.KeyedComponents > 0 && summary.KeyedFields > 0,
                $"真实 walk 到了 keyed 组件/字段（组件 {summary.KeyedComponents}、字段 {summary.KeyedFields}）");
            Check(summary.EntryConfigsScanned > 0 && summary.KeyedConfigFields > 0,
                $"条目配置 SO 被扫描并读到 keyed 字段（条目 {summary.EntryConfigsScanned}、配置字段 {summary.KeyedConfigFields}）");

            var duplicateConfigs = summary.ConfigPaths.GroupBy(p => p, StringComparer.Ordinal).Where(g => g.Count() > 1).ToList();
            Check(duplicateConfigs.Count == 0,
                $"依赖里的配置 SO 按资产路径去重（重复 {duplicateConfigs.Count} 个）");
            Check(summary.ConfigPaths.Count(p => p == LevelDefinitionPath) == 1,
                $"LevelDefinition 依赖 SO 只扫一次（{summary.ConfigPaths.Count(p => p == LevelDefinitionPath)} 次）");
            Check(summary.ConfigPaths.Contains(ChomperArchetypePath) && summary.ConfigPaths.Contains(MainEntriesPath),
                $"敌人模板依赖 SO 和 Addressables 条目 SO 都被扫描（{string.Join("、", summary.ConfigPaths)}）");
        }

        static bool RootWasAlreadyOpen(string path) =>
            UnityEngine.SceneManagement.SceneManager.GetSceneByPath(path).IsValid();

        // ---- 消息子串 ----

        static void MessageSubstringCase()
        {
            var fixture = new RequiredStringFixture();
            fixture.Set("");
            var empty = ScanFixture(fixture, Array.Empty<string>());
            Check(empty.Count == 1 &&
                  empty[0].Message.Contains("Assets/Temp/KeyedContentFixture.prefab") &&
                  empty[0].Message.Contains("Fixture") &&
                  empty[0].Message.Contains("_key") &&
                  empty[0].Message.Contains("空字符串") &&
                  empty[0].Message.Contains("修复"),
                $"Required 空值消息含资产路径/组件/字段/当前值/修法：{(empty.Count == 1 ? empty[0].Message : "（没有）")}");

            fixture.Set("Char/NotARealKey");
            var missing = ScanFixture(fixture, Array.Empty<string>());
            Check(missing.Count == 1 &&
                  missing[0].Message.Contains("Assets/Temp/KeyedContentFixture.prefab") &&
                  missing[0].Message.Contains("_key") &&
                  missing[0].Message.Contains("Char/NotARealKey") &&
                  missing[0].Message.Contains("修复"),
                $"坏 key 消息含资产路径/字段/当前值/修法：{(missing.Count == 1 ? missing[0].Message : "（没有）")}");
        }

        // ---- runner 红色 CheckTest（假扫描器，不开场景） ----

        static void RunnerRedCase()
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            Check(settings != null, "runner 红色用例：Addressables 设置存在");
            if (settings == null) return;
            Check(AssetKeyValidator.ContentScanOverride == null, "生产默认 ContentScanOverride 为空（真实扫描）");

            var previous = AssetKeyValidator.ContentScanOverride;
            const string marker = "[KeyedContentValidatorCheckTest] 注入的扫描 Error";
            int calls = 0;
            try
            {
                AssetKeyValidator.ContentScanOverride = _ =>
                {
                    calls++;
                    return new List<AssetIssue> { new AssetIssue(IssueSeverity.Error, marker) };
                };
                var table = BuildCheckDefinitions.Table;
                var spec = table.Specs.First(s => s.Id == "preflight.key-validation");
                var context = new BuildCheckContext(BuildCheckEntry.Preflight, "test.keyed-content",
                    BuildTarget.StandaloneWindows64, false, false, true) { Settings = settings };
                var outcome = spec.Run(context);
                Check(!outcome.Ok && outcome.Problem != null && outcome.Problem.Contains(marker),
                    $"假扫描器 1 条 Error 让 preflight.key-validation 失败且消息保留（Ok={outcome.Ok}）");
                Check(calls == 1, $"spec 走 ValidateAll 并且只调用一次假扫描器（实际 {calls} 次）");

                var mapping = BuildCheckToolMap.Mappings.First(m => m.ToolId == "check.keys");
                calls = 0;
                var menuOutcome = mapping.Underlying(context);
                Check(!menuOutcome.Ok && menuOutcome.Problem != null && menuOutcome.Problem.Contains(marker),
                    "菜单 check.keys 的 wrapper 和 runner 共用 ValidateAll、同样失败并保留消息");
                Check(calls == 1, $"菜单 wrapper 只调用一次假扫描器（实际 {calls} 次）");
            }
            finally
            {
                AssetKeyValidator.ContentScanOverride = previous;
            }
            Check(AssetKeyValidator.ContentScanOverride == null, "测试后 ContentScanOverride 复位为空（无泄漏）");
        }

        static string Messages(List<AssetIssue> issues) => string.Join("；", issues.Select(issue => issue.Message));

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
