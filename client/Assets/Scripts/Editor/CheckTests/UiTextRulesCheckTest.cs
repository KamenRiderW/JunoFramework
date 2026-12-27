using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using TMPro;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.SceneManagement;
using UnityEngine;
using Kind = JunoFramework.EditorTools.UiTextRules.TextKind;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 正反例：用假的字体、文本表和文字，看界面文字规矩认不认得出每种写错的情况。
    /// 查的是 UiTextRules；菜单 JunoFramework/自检工具/正反例：界面文字规矩，结果看 [UiTextRulesCheckTest] 日志
    /// （最后一行是 PASS / FAIL 数）。第一例检查整个项目（要打开场景，场景要先保存）；其余是规则的例子，都是内存里的数据，
    /// "主字体"是假的：ASCII 加 "设置"两个字；"随包字体"是假的：ASCII 加 "重试"两个字；"文本表"里只有 Common.Ok、Boot.Retry 两个 key。
    /// </summary>
    public static class UiTextRulesCheckTest
    {
        const string Tag = "[UiTextRulesCheckTest]";
        const string Where = "Assets/Prefabs/UI/Example.prefab › Window/Title";
        const string ExemptionParent = "Assets/ThirdParty/JunoFrameworkUiTextCheckTest";
        const string ExemptionRoot = ExemptionParent + "/__Fixture__";
        const string ExemptionManifest = ExemptionRoot + "/source-manifest.json";
        const string ExemptionScene = ExemptionRoot + "/Scenes/Exempt.unity";
        const string OutsideScene = ExemptionParent + "/Outside.unity";
        static int _pass, _fail;

        static readonly HashSet<int> FakeMainFont = BuildFakeFont();

        static HashSet<int> BuildFakeFont()
        {
            var set = new HashSet<int>();
            for (int c = 0x20; c < 0x7F; c++) set.Add(c);
            set.Add('设');
            set.Add('置');
            return set;
        }

        static readonly HashSet<int> FakeBootFont = BuildFakeBootFont();

        static HashSet<int> BuildFakeBootFont()
        {
            var set = new HashSet<int>();
            for (int c = 0x20; c < 0x7F; c++) set.Add(c);
            set.Add('重');
            set.Add('试');
            return set;
        }

        static readonly HashSet<string> FakeKeys = new HashSet<string> { "Common.Ok", "Boot.Retry" };

        public static void Run()
        {
            _pass = _fail = 0;

            bool ok = UiTextRules.Check(AddressableAssetSettingsDefaultObject.Settings, out string problem, out string report);
            Check(ok, "整个项目：" + (ok ? report : problem));

            ContentRootExemption();

            // 第 1、2 条：TextMeshPro 文字的样式
            Expect("TextMeshPro 文字挂了样式、字体和材质一致", Tmp("Settings", "Heading"), false);
            Expect("没挂 UiTextStyle", Tmp("Settings", null), true, "没挂 UiTextStyle");
            Expect("样式不在样式表里", new UiTextRules.TextRecord(Where, "UI", Kind.Tmp, "Settings", "Fancy", styleKnown: false), true, "不在项目的样式表");
            Expect("字体不是主字体", new UiTextRules.TextRecord(Where, "UI", Kind.Tmp, "Settings", "Heading", fontMatches: false), true, "字体不是样式表的字体");
            Expect("材质和样式不一致（直接改了材质）", new UiTextRules.TextRecord(Where, "UI", Kind.Tmp, "Settings", "Heading", materialMatches: false), true, "材质和样式");
            Expect("TextMeshPro 文字上挂了 Outline", new UiTextRules.TextRecord(Where, "UI", Kind.Tmp, "Settings", "Heading", hasMeshEffect: true), true, "挂了 Outline / Shadow");
            Func<string, bool> styles = name => name == "ButtonGray";
            Report("按钮的 UiButtonLook 配的灰样式在样式表里（没配的不查）", UiTextRules.EvaluateButtonLookStyles(new[] { (Where, "ButtonGray"), (Where, "") }, styles), false);
            Report("按钮的 UiButtonLook 配的灰样式不在样式表里", UiTextRules.EvaluateButtonLookStyles(new[] { (Where, "ButtonGrey") }, styles), true, "UiButtonLook 的灰样式");

            // 第 3 条：旧版 Text / InputField 只在随包内容和 Loading 表现里
            Expect("随包内容里的旧版 Text", Legacy(null, Kind.LegacyText), false);
            Expect("远程 Loading 表现里的旧版 Text", Legacy(AssetConventions.LoadingGroup, Kind.LegacyText), false);
            Expect("主场景里的旧版 Text", Legacy("Scene_Main", Kind.LegacyText), true, "旧版 Text 只能在随包内容和");
            Expect("界面里的旧版 InputField", Legacy("UI", Kind.LegacyInput), true, "旧版 InputField 只能在随包内容和");
            Expect("随包内容里的旧版 Text 有中文（随包字体，不查主字体）", new UiTextRules.TextRecord(Where, null, Kind.LegacyText, "加载中"), false);
            Expect("随包内容里的旧版 Text 没用随包字体（内置字体）", new UiTextRules.TextRecord(Where, null, Kind.LegacyText, "Loading", bootFont: false), true, "随包内容里的旧版 Text 要用随包字体");
            Expect("远程 Loading 表现里的旧版 Text 用内置字体", new UiTextRules.TextRecord(Where, AssetConventions.LoadingGroup, Kind.LegacyText, "Loading", bootFont: false), false);
            Expect("远程 Loading 表现里的旧版 Text 有中文（内置字体在 WebGL 上没有中文字形）",
                new UiTextRules.TextRecord(Where, AssetConventions.LoadingGroup, Kind.LegacyText, "加载中", bootFont: false), true, "不能用中文");

            // 第 4 条：输入框关掉富文本
            Expect("TMP_InputField 关了富文本", new UiTextRules.TextRecord(Where, "UI", Kind.TmpInput, richText: false), false);
            Expect("TMP_InputField 开着富文本", new UiTextRules.TextRecord(Where, "UI", Kind.TmpInput, richText: true), true, "TMP_InputField 开着富文本");

            // 第 5 条：界面固定文字用到的字在主字体里
            Expect("固定文字的中文在主字体里", Tmp("设置", "Heading"), false);
            Expect("固定文字的中文不在主字体里", Tmp("商店", "Heading"), true, "个字不在主字体里（第 5 条）");
            Expect("换行、空格、零宽空格不算", Tmp("A b\nc​", "Body"), false);
            Expect("表情（代理对）不在主字体里", Tmp("Hi \U0001F600", "Body"), true, "个字不在主字体里（第 5 条）");
            ExpectConfig("[UiText] 字段的中文在主字体里", "设置", false);
            ExpectConfig("[UiText] 字段的中文不在主字体里", "背包", true, "个字不在主字体里（第 5 条）");
            ExpectSources("文本表里的中文在主字体里", new UiTextRules.Sources { TableTexts = new[] { Table("设置") } }, false);
            ExpectSources("文本表里的中文不在主字体里（英文界面也要收进主字体：所有语言都收）", new UiTextRules.Sources { TableTexts = new[] { Table("商店") } }, true, "个字不在主字体里（第 5 条）");

            // 第 6 条：含字母、汉字的 TextMeshPro 文字要挂 UiLocalizedText
            Expect("英文文字没挂 UiLocalizedText", new UiTextRules.TextRecord(Where, "UI", Kind.Tmp, "Settings", "Heading"), true, "没挂 UiLocalizedText");
            Expect("中文文字没挂 UiLocalizedText", new UiTextRules.TextRecord(Where, "UI", Kind.Tmp, "设置", "Heading"), true, "没挂 UiLocalizedText");
            Expect("只有数字和符号的文字（0%、+10）不用挂", new UiTextRules.TextRecord(Where, "UI", Kind.Tmp, "0% +10 / 99", "Stat"), false);
            Expect("输入框里玩家打的字不用挂", new UiTextRules.TextRecord(Where, "UI", Kind.Tmp, "player", "Input", inputText: true), false);
            Expect("挂了 UiLocalizedText（预制体里的预览文字）", Tmp("Settings", "Heading"), false);

            // 第 7 条：文本 key 都在文本表里
            ExpectKey("固定文字的 key 在表里", new UiTextRules.KeyRef(Where, "Common.Ok", true), false);
            ExpectKey("固定文字的 key 不在表里（拼错）", new UiTextRules.KeyRef(Where, "Common.OK", true), true, "不在文本表里");
            ExpectKey("固定文字没填 key", new UiTextRules.KeyRef(Where, "", true), true, "没填文本 key");
            ExpectKey("配置里可以不填的 TextKey 字段空着", new UiTextRules.KeyRef("Assets/Config/Example.asset .Title", ""), false);
            ExpectKey("代码里的 TextKey 静态字段不在表里", new UiTextRules.KeyRef("代码 JunoFramework.Example.Texts.Missing", "Example.Missing", true), true, "不在文本表里");

            // 第 8 条：启动阶段的文字都在随包字体里
            ExpectSources("启动阶段的文字都在随包字体里", new UiTextRules.Sources { InBootFont = c => FakeBootFont.Contains(c), BootTexts = new[] { Boot("重试 Retry") } }, false);
            ExpectSources("启动阶段的文字有随包字体里没有的字", new UiTextRules.Sources { InBootFont = c => FakeBootFont.Contains(c), BootTexts = new[] { Boot("正在下载") } }, true, "个字不在随包字体");

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        /// <summary>
        /// 内容根豁免：声明了 ui-text 的临时内容根里的 TMP 不收集；同一父目录下、根外的 TMP 仍收集并照样报。
        /// 用临时场景，不碰真实的第三方内容。
        /// </summary>
        static void ContentRootExemption()
        {
            var originalScenes = EditorBuildSettings.scenes;
            bool scenesChanged = false;
            string hostScene = null;
            try
            {
                AssetDatabase.DeleteAsset(ExemptionParent);
                Write(ExemptionManifest,
                    "{\"schemaVersion\":1,\"root\":\"" + ExemptionRoot + "\",\"exemptRules\":[\"ui-text\"]}");
                // batchmode 启动时是一个未命名、没存过的空场景：附加打开新场景前先把它存到 fixture 里，
                // 收尾时换回新的未命名场景再删 fixture。交互式编辑器里当前场景已保存时不碰它。
                var active = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
                if (string.IsNullOrEmpty(active.path))
                {
                    if (active.rootCount > 0)
                        throw new InvalidOperationException("当前是没保存过的场景，先保存再跑内容根豁免 fixture");
                    hostScene = ExemptionParent + "/Host.unity";
                    Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(Application.dataPath) ?? ".",
                        ExemptionParent));
                    if (!EditorSceneManager.SaveScene(active, hostScene))
                        throw new InvalidOperationException("存不了 fixture 的宿主场景 " + hostScene);
                }
                CreateTmpScene(ExemptionScene, "ExemptTmp");
                CreateTmpScene(OutsideScene, "OutsideTmp");
                AssetDatabase.ImportAsset(ExemptionManifest, ImportAssetOptions.ForceUpdate);
                SourceManifests.Invalidate();

                Check(SourceManifests.ForAsset(ExemptionScene)?.Exempts(SourceManifests.UiTextRule) == true,
                    "内容根豁免 / manifest 声明 ui-text 认出来");
                Check(SourceManifests.ExemptsUiText(ExemptionScene) && !SourceManifests.ExemptsUiText(OutsideScene),
                    "内容根豁免 / ui-text 按根范围：根内是、根外不是");

                EditorBuildSettings.scenes = originalScenes.Concat(new[]
                {
                    new EditorBuildSettingsScene(ExemptionScene, true),
                    new EditorBuildSettingsScene(OutsideScene, true),
                }).ToArray();
                scenesChanged = true;

                var content = UiTextRules.Collect(AddressableAssetSettingsDefaultObject.Settings);
                bool exemptCollected = content.Texts.Any(t => t.Where.StartsWith(ExemptionScene + " ›", StringComparison.Ordinal));
                var outside = content.Texts.Where(t => t.Where.StartsWith(OutsideScene + " ›", StringComparison.Ordinal)).ToList();
                Check(!exemptCollected, "内容根豁免 / 根内 TMP 不收集（不报界面文字规矩）");
                Check(outside.Any(t => t.Kind == Kind.Tmp), $"内容根豁免 / 根外 TMP 仍收集（{outside.Count} 条）");
                Report("内容根豁免 / 根外 TMP 仍按规矩报",
                    UiTextRules.Evaluate(outside, new UiTextRules.ConfigText[0], c => FakeMainFont.Contains(c)), true, "没挂 UiTextStyle");
            }
            catch (Exception e)
            {
                Check(false, "内容根豁免 fixture 异常：" + e);
            }
            finally
            {
                if (scenesChanged) EditorBuildSettings.scenes = originalScenes;
                // 宿主场景还开着时删不掉它的资产：先换成一个新的未命名场景（batchmode 收场时本来就是这个状态）。
                if (hostScene != null)
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(ExemptionParent);
                AssetDatabase.Refresh();
                SourceManifests.Invalidate();
            }
        }

        static void CreateTmpScene(string assetPath, string name)
        {
            string full = Full(assetPath);
            Directory.CreateDirectory(Path.GetDirectoryName(full) ?? throw new InvalidOperationException(assetPath));
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            try
            {
                var go = new GameObject(name);
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(go, scene);
                var text = go.AddComponent<TextMeshProUGUI>();
                text.text = "Settings";
                if (!EditorSceneManager.SaveScene(scene, assetPath))
                    throw new InvalidOperationException("存不了临时场景 " + assetPath);
            }
            finally
            {
                EditorSceneManager.CloseScene(scene, true);
            }
        }

        static void Write(string assetPath, string text)
        {
            string full = Full(assetPath);
            Directory.CreateDirectory(Path.GetDirectoryName(full) ?? throw new InvalidOperationException(assetPath));
            File.WriteAllText(full, text, new UTF8Encoding(false));
        }

        static string Full(string assetPath) =>
            Path.Combine(Path.GetDirectoryName(Application.dataPath) ?? throw new InvalidOperationException(), assetPath);

        static UiTextRules.TextRecord Tmp(string text, string style) => new UiTextRules.TextRecord(Where, "UI", Kind.Tmp, text, style, localized: true);

        static UiTextRules.SourceText Table(string text) => new UiTextRules.SourceText("文本表 Example.Key（zh）", text);

        static UiTextRules.SourceText Boot(string text) => new UiTextRules.SourceText("Boot.Example（zh）", text);

        static void ExpectSources(string name, UiTextRules.Sources sources, bool violation, string expected = null)
        {
            sources.InMainFont = c => FakeMainFont.Contains(c);
            var problems = UiTextRules.Evaluate(new UiTextRules.TextRecord[0], new UiTextRules.ConfigText[0], new UiTextRules.KeyRef[0], sources);
            Report(name, problems, violation, expected);
        }

        static void ExpectKey(string name, UiTextRules.KeyRef key, bool violation, string expected = null)
        {
            var sources = new UiTextRules.Sources { InMainFont = c => FakeMainFont.Contains(c), KeyExists = FakeKeys.Contains };
            var problems = UiTextRules.Evaluate(new UiTextRules.TextRecord[0], new UiTextRules.ConfigText[0], new[] { key }, sources);
            Report(name, problems, violation, expected);
        }

        static UiTextRules.TextRecord Legacy(string group, Kind kind) => new UiTextRules.TextRecord(Where, group, kind, "Loading");

        static void Expect(string name, UiTextRules.TextRecord record, bool violation, string expected = null)
        {
            var problems = UiTextRules.Evaluate(new[] { record }, new UiTextRules.ConfigText[0], c => FakeMainFont.Contains(c));
            Report(name, problems, violation, expected);
        }

        static void ExpectConfig(string name, string text, bool violation, string expected = null)
        {
            var problems = UiTextRules.Evaluate(new UiTextRules.TextRecord[0], new[] { new UiTextRules.ConfigText("Assets/Config/Example.asset .Title", text) },
                c => FakeMainFont.Contains(c));
            Report(name, problems, violation, expected);
        }

        /// <summary>
        /// 负例不只看"报了没有"，还要看报的是不是这一条：problems 里得有 expected 这段说明。
        /// 以前只数个数，例子不小心触发了另一条规则时旧断言照样绿；现在换一条规则报就红。
        /// 正例（violation 为 false）要求一条问题都没有。
        /// </summary>
        static void Report(string name, List<string> problems, bool violation, string expected = null)
        {
            string detail = problems.Count == 0 ? "没报" : "报了：" + string.Join("；", problems);
            if (!violation)
            {
                Check(problems.Count == 0, $"{name}：不应该报，{detail}");
                return;
            }
            if (string.IsNullOrEmpty(expected))
            {
                Check(false, $"{name}：负例没写要报哪条规则（expected），没法确认是这条规则拦下的");
                return;
            }
            Check(problems.Exists(p => p.Contains(expected)), $"{name}：应该报「{expected}」，{detail}");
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
