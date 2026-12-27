using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using JunoFramework.Game.Localization;
using JunoFramework.Game.UI;
using JunoFramework.Game.UI.Controls;
using TMPro;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TextCore.LowLevel;
using UnityEngine.UI;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 界面文字规矩：构建前检查界面文字的样式、字体和文本 key，以及用到的字主字体里都有。
    /// docs/modules/ui-system.md "界面文字规矩"。Addressables 完整构建、热更构建前都会跑（AddressablesBuild），
    /// 正式包内容检查也跑；也可以用菜单 JunoFramework/检查/界面文字规矩。检查的是正式内容——Test 组以外的 Addressables 条目、
    /// Build Settings 里的场景，连同它们引用的预制体和配置——里的文字：
    /// 1. TextMeshPro 文字要挂 UiTextStyle，引用项目的样式表、样式名在表里；字体是样式表的字体（主字体），材质和样式一致（样式表是外观唯一的来源）。
    ///   按钮上的 UiButtonLook 配的灰样式名也要在表里。
    /// 2. TextMeshPro 文字上不能挂 UGUI 的 Outline / Shadow（BaseMeshEffect）：对它不起作用，描边、阴影在样式的材质里。
    /// 3. 旧版 Text / InputField 只能在随包内容和远程 Loading 表现（UI_Loading）里：它们要在字体下载之前就能显示。
    ///   随包内容里的旧版 Text 要用随包的启动阶段字体（JunoFrameworkSans-Boot.ttf）：Unity 内置字体在 WebGL 上没有中文。
    ///    远程 Loading 表现里的旧版 Text 用 Unity 内置字体，同样不能放中文等 ASCII 以外的字（WebGL 上没有中文字形）；Loading 表现用无文字图形表示。
    /// 4. TMP_InputField 要关掉富文本（否则玩家能打出标签）。
    /// 5. 界面固定文字用到的字都要在主字体文件里：文本表里所有语言的文字、预制体和场景里的 TextMeshPro 文字、
    ///    配置和界面脚本里标了 [UiText] 的字段（登录界面出来时中文补充字体还没下好，只有主字体）。直接读主字体文件查，不看字表。
    ///    缺字就中止构建：先跑收集菜单 JunoFramework/资源/收集界面用到的字（更新 Tools/font_ui_chars.txt），再跑 python Tools/make_font.py --target main
    ///    （用户确认：不在构建时自动调 Python）。
    /// 6. 含字母、汉字的 TextMeshPro 文字要挂 UiLocalizedText：固定文字填文本表的 key，代码设置的选"由代码设置"。
    ///    输入框里玩家打的字（TMP_InputField 的 Text Component）不算。
    /// 7. 文本 key 都要在文本表里：UiLocalizedText 的 key（固定文字不能空）和"可能显示的 key"、配置和界面脚本里的 TextKey 字段、
    ///    代码里的 TextKey 静态字段（反射找，测试和编辑器工具的除外）。
    /// 8. 启动阶段的文字（随包的 BootTexts.json）用到的字都要在随包字体里：缺字时重新运行 python Tools/make_font.py --target boot。
    /// 代码里拼出来的文字查不到，ASCII 以外的字手写进 Tools/font_extra_chars.txt，开发包里另有缺字警告（UiFonts）兜底。
    /// 内容根豁免：source-manifest 声明了 ui-text 的根（SourceManifests.ExemptsUiText）里的预制体、场景、配置不收集文字，
    /// 根外照常查；代码里的 TextKey 仍按第 7 条查。S4 替换演示 UI 后随内容根删掉这个声明。
    /// 规则本身（Evaluate）不碰 Unity 资源，正反例见 UiTextRulesCheckTest。
    /// </summary>
    public static class UiTextRules
    {
        public const string StyleSheetPath = AssetConventions.UiTextStyleSheetPath;

        public enum TextKind
        {
            /// <summary>TextMeshPro 文字。</summary>
            Tmp,
            /// <summary>TextMeshPro 输入框（它的文字、占位文字另外算 Tmp）。</summary>
            TmpInput,
            /// <summary>旧版 Text。</summary>
            LegacyText,
            /// <summary>旧版 InputField。</summary>
            LegacyInput,
        }

        /// <summary>正式内容里的一个文字组件或输入框。Group 为 null 表示随包的内容（Build Settings 里的场景和它引用的东西）。</summary>
        public readonly struct TextRecord
        {
            public readonly string Where;
            public readonly string Group;
            public readonly TextKind Kind;

            /// <summary>UiTextStyle 的样式名；没挂 UiTextStyle 时为 null（只对 Tmp 有意义）。</summary>
            public readonly string Style;

            /// <summary>UiTextStyle 引用的是项目的样式表，样式名在表里。</summary>
            public readonly bool StyleKnown;

            public readonly bool FontMatches;
            public readonly bool MaterialMatches;
            public readonly bool HasMeshEffect;

            /// <summary>TmpInput：富文本开着。</summary>
            public readonly bool RichText;

            public readonly string Text;

            /// <summary>Tmp：挂了 UiLocalizedText（第 6 条）。</summary>
            public readonly bool Localized;

            /// <summary>Tmp：是输入框里玩家打的字（TMP_InputField 的 Text Component），第 6 条不管。</summary>
            public readonly bool InputText;

            /// <summary>LegacyText：用的是随包的启动阶段字体（第 3 条）。</summary>
            public readonly bool BootFont;

            public TextRecord(string where, string group, TextKind kind, string text = "", string style = null, bool styleKnown = true,
                bool fontMatches = true, bool materialMatches = true, bool hasMeshEffect = false, bool richText = false,
                bool localized = false, bool inputText = false, bool bootFont = true)
            {
                Localized = localized;
                InputText = inputText;
                BootFont = bootFont;
                Where = where;
                Group = group;
                Kind = kind;
                Text = text ?? "";
                Style = style;
                StyleKnown = styleKnown;
                FontMatches = fontMatches;
                MaterialMatches = materialMatches;
                HasMeshEffect = hasMeshEffect;
                RichText = richText;
            }
        }

        /// <summary>配置或界面脚本里标了 [UiText] 的一个字段的值。</summary>
        public readonly struct ConfigText
        {
            public readonly string Where;
            public readonly string Text;

            public ConfigText(string where, string text)
            {
                Where = where;
                Text = text ?? "";
            }
        }

        /// <summary>一处文本 key 的引用（第 7 条）。Required：不能空（固定文字的 UiLocalizedText）。</summary>
        public readonly struct KeyRef
        {
            public readonly string Where;
            public readonly string Key;
            public readonly bool Required;

            public KeyRef(string where, string key, bool required = false)
            {
                Where = where;
                Key = key ?? "";
                Required = required;
            }
        }

        /// <summary>一条文字（文本表里的、随包的启动阶段文字）和它的出处。</summary>
        public readonly struct SourceText
        {
            public readonly string Where;
            public readonly string Text;

            public SourceText(string where, string text)
            {
                Where = where;
                Text = text ?? "";
            }
        }

        /// <summary>收集到的正式内容。</summary>
        public sealed class Content
        {
            public readonly List<TextRecord> Texts = new List<TextRecord>();
            public readonly List<ConfigText> ConfigTexts = new List<ConfigText>();
            public readonly List<KeyRef> KeyRefs = new List<KeyRef>();

            /// <summary>UiButtonLook 配的灰样式名（第 1 条）：在哪、样式名。</summary>
            public readonly List<(string Where, string Style)> ButtonLookStyles = new List<(string Where, string Style)>();
            public int Prefabs;
            public int Scenes;
            public int Configs;
        }

        /// <summary>
        /// 规则要的文字来源和字体：文本表里所有语言的文字（第 5 条）、key 在不在表里（第 7 条）、随包的启动阶段文字和随包字体（第 8 条）。
        /// 正反例用假的；某一项为 null 时不查那一条。
        /// </summary>
        public sealed class Sources
        {
            public Func<int, bool> InMainFont;
            public Func<int, bool> InBootFont;
            public Func<string, bool> KeyExists;
            public IReadOnlyList<SourceText> TableTexts = Array.Empty<SourceText>();
            public IReadOnlyList<SourceText> BootTexts = Array.Empty<SourceText>();
        }

        internal static void CheckMenu()
        {
            if (Check(AddressableAssetSettingsDefaultObject.Settings, out string problem, out string report)) Debug.Log("[UiTextRules] " + report);
            else Debug.LogError("[UiTextRules] " + problem);
        }

        /// <summary>
        /// 收集界面固定文字用到的 ASCII 以外的字，写进 Tools/font_ui_chars.txt（内容没变就不写）。之后要重新生成主字体：python Tools/make_font.py --target main。
        /// </summary>
        internal static void CollectMenu()
        {
            if (!UiLayoutRules.CanOpenScenes(out string reason))
            {
                Debug.LogError("[UiTextRules] 收集中止：" + reason);
                return;
            }
            var content = Collect(AddressableAssetSettingsDefaultObject.Settings);
            var table = TableTexts();
            var chars = UsedCharacters(content, table).Where(c => c > 0x7E).ToList();
            bool changed = WriteUiChars(chars);
            var missing = MainFontProbe(out string fontProblem);
            int missingCount = missing == null ? -1 : chars.Count(c => !missing(c));
            Debug.Log($"[UiTextRules] 界面固定文字用到 {chars.Count} 个 ASCII 以外的字（文本表 {table.Count} 条文字、{content.Texts.Count(t => t.Kind == TextKind.Tmp)} 个 TextMeshPro 文字、" +
                      $"{content.ConfigTexts.Count} 个 [UiText] 字段），{(changed ? "已写进" : "和")} {AssetConventions.UiCharsFile}{(changed ? "" : " 一样，没有改")}。" +
                      (missingCount < 0 ? $"没能检查主字体：{fontProblem}" :
                          missingCount == 0 ? "主字体里都有。" : $"主字体里缺 {missingCount} 个：运行 python Tools/make_font.py --target main 重新生成主字体。"));
        }

        /// <summary>检查整个项目。没问题返回 true，report 是检查了多少东西；有问题时 problem 列出每一处。要打开场景查，场景要先保存、不能在 Play。</summary>
        public static bool Check(AddressableAssetSettings settings, out string problem, out string report)
        {
            report = null;
            if (!UiLayoutRules.CanOpenScenes(out string reason))
            {
                problem = "界面文字规矩检查没跑成：" + reason;
                return false;
            }
            var content = Collect(settings);
            var inMainFont = MainFontProbe(out string fontProblem);
            var inBootFont = inMainFont == null ? null : BootFontProbe(out fontProblem);
            if (inMainFont == null || inBootFont == null)
            {
                problem = "界面文字规矩检查没跑成：" + fontProblem;
                return false;
            }
            if (TextTableCache.Error != null)
            {
                problem = "界面文字规矩检查没跑成：读不了文本表：" + TextTableCache.Error;
                return false;
            }
            content.KeyRefs.AddRange(CodeKeyRefs());
            var sources = new Sources
            {
                InMainFont = inMainFont,
                InBootFont = inBootFont,
                KeyExists = TextTableCache.Has,
                TableTexts = TableTexts(),
                BootTexts = BootTexts(out string bootProblem),
            };
            var problems = Evaluate(content.Texts, content.ConfigTexts, content.KeyRefs, sources);
            var sheetAsset = AssetDatabase.LoadAssetAtPath<UiTextStyleSheet>(StyleSheetPath);
            problems.AddRange(EvaluateButtonLookStyles(content.ButtonLookStyles, name => sheetAsset != null && sheetAsset.Find(name) != null));
            if (bootProblem != null) problems.Add(bootProblem);
            int nonAscii = UsedCharacters(content, sources.TableTexts).Count(c => c > 0x7E);
            problem = problems.Count == 0 ? null : RuleHelpers.ProblemList("界面文字规矩", "docs/modules/ui-system.md", problems);
            var tmp = content.Texts.Where(t => t.Kind == TextKind.Tmp).ToList();
            report = $"界面文字规矩检查通过（{content.Prefabs} 个预制体、{content.Scenes} 个场景、{content.Configs} 个配置；" +
                     $"TextMeshPro 文字 {tmp.Count} 个（挂了 UiLocalizedText 的 {tmp.Count(t => t.Localized)} 个），旧版 Text {content.Texts.Count(t => t.Kind == TextKind.LegacyText)} 个（随包、Loading 表现）；" +
                     $"文本 key 的引用 {content.KeyRefs.Count} 处都在文本表里；界面固定文字用到 {nonAscii} 个 ASCII 以外的字，都在主字体里；" +
                     $"启动阶段文字 {sources.BootTexts.Count} 条的字都在随包字体里）";
            return problems.Count == 0;
        }

        /// <summary>规则第 1–6 条（见类的说明）。inMainFont：这个字（Unicode 码位）在主字体文件里。返回每个问题的说明。</summary>
        public static List<string> Evaluate(IEnumerable<TextRecord> texts, IEnumerable<ConfigText> configTexts, Func<int, bool> inMainFont) =>
            Evaluate(texts, configTexts, Array.Empty<KeyRef>(), new Sources { InMainFont = inMainFont });

        /// <summary>规则本身（见类的说明）。sources 里为 null 的项不查对应的那一条。返回每个问题的说明。</summary>
        public static List<string> Evaluate(IEnumerable<TextRecord> texts, IEnumerable<ConfigText> configTexts, IEnumerable<KeyRef> keyRefs, Sources sources)
        {
            var problems = new List<string>();
            var missing = new SortedDictionary<int, string>();
            var inMainFont = sources.InMainFont ?? (_ => true);
            foreach (var text in texts)
            {
                switch (text.Kind)
                {
                    case TextKind.Tmp:
                        if (text.Style == null) problems.Add($"{text.Where}：TextMeshPro 文字没挂 UiTextStyle（第 1 条）");
                        else if (!text.StyleKnown) problems.Add($"{text.Where}：样式 '{text.Style}' 不在项目的样式表 {StyleSheetPath} 里（第 1 条）");
                        else
                        {
                            if (!text.FontMatches) problems.Add($"{text.Where}：字体不是样式表的字体（主字体）（第 1 条）");
                            if (!text.MaterialMatches) problems.Add($"{text.Where}：材质和样式 '{text.Style}' 的不一致，重新选一次样式（第 1 条）");
                        }
                        if (text.HasMeshEffect) problems.Add($"{text.Where}：TextMeshPro 文字上挂了 Outline / Shadow，对它不起作用，改用样式（第 2 条）");
                        if (!text.Localized && !text.InputText && HasLetters(text.Text))
                            problems.Add($"{text.Where}：文字 '{Shorten(text.Text)}' 没挂 UiLocalizedText：固定文字填文本表的 key，代码设置的选\"由代码设置\"（第 6 条）");
                        AddMissing(text.Text, text.Where, inMainFont, missing);
                        break;
                    case TextKind.TmpInput:
                        if (text.RichText) problems.Add($"{text.Where}：TMP_InputField 开着富文本，玩家能打出标签，关掉 Rich Text（第 4 条）");
                        break;
                    case TextKind.LegacyText:
                    case TextKind.LegacyInput:
                        if (text.Group != null && text.Group != AssetConventions.LoadingGroup)
                            problems.Add($"{text.Where}（{text.Group} 分组）：旧版 {(text.Kind == TextKind.LegacyText ? "Text" : "InputField")} 只能在随包内容和 " +
                                         $"{AssetConventions.LoadingGroup} 里，界面文字用 TextMeshPro + UiTextStyle（第 3 条）");
                        else if (text.Group == null && text.Kind == TextKind.LegacyText && !text.BootFont)
                            problems.Add($"{text.Where}：随包内容里的旧版 Text 要用随包字体 {AssetConventions.BootFontPath}（Unity 内置字体在 WebGL 上没有中文）（第 3 条）");
                        else if (text.Group == AssetConventions.LoadingGroup && !IsAscii(text.Text))
                            problems.Add($"{text.Where}（{text.Group} 分组）：远程 Loading 表现里的旧版 {(text.Kind == TextKind.LegacyText ? "Text" : "InputField")} " +
                                         "不能用中文等 ASCII 以外的字（内置字体在 WebGL 上没有中文字形）；Loading 表现用无文字图形（第 3 条）");
                        break;
                }
            }
            foreach (var config in configTexts)
                AddMissing(config.Text, config.Where, inMainFont, missing);
            foreach (var text in sources.TableTexts)
                AddMissing(text.Text, text.Where, inMainFont, missing);
            if (missing.Count > 0)
                problems.Add($"界面固定文字用到的 {missing.Count} 个字不在主字体里（第 5 条）：" +
                             string.Join("、", missing.Take(40).Select(p => $"'{char.ConvertFromUtf32(p.Key)}'（U+{p.Key:X4}，{p.Value}）")) +
                             (missing.Count > 40 ? "……" : "") + $"。先运行菜单 {JunoFrameworkTools.MenuCollectChars}，再运行 python Tools/make_font.py --target main");

            if (sources.KeyExists != null)
                foreach (var key in keyRefs)
                {
                    if (key.Key.Length == 0)
                    {
                        if (key.Required) problems.Add($"{key.Where}：没填文本 key（第 7 条）");
                    }
                    else if (!sources.KeyExists(key.Key))
                        problems.Add($"{key.Where}：文本 key '{key.Key}' 不在文本表里（Tables/Datas/Text.xlsx；加了没转换？）（第 7 条）");
                }

            if (sources.InBootFont != null)
            {
                var bootMissing = new SortedDictionary<int, string>();
                foreach (var text in sources.BootTexts) AddMissing(text.Text, text.Where, sources.InBootFont, bootMissing);
                if (bootMissing.Count > 0)
                    problems.Add($"启动阶段的文字用到的 {bootMissing.Count} 个字不在随包字体 {AssetConventions.BootFontPath} 里（第 8 条）：" +
                                 string.Join("、", bootMissing.Select(p => $"'{char.ConvertFromUtf32(p.Key)}'（U+{p.Key:X4}，{p.Value}）")) +
                                 "。运行 python Tools/make_font.py --target boot 重新生成随包字体");
            }
            return problems;
        }

        /// <summary>有没有字母、汉字（数字、符号、空白不算）。</summary>
        /// <summary>第 1 条里按钮的那部分：UiButtonLook 配的灰样式名要在样式表里（styleExists：样式表里有没有这个名字）。</summary>
        public static List<string> EvaluateButtonLookStyles(IEnumerable<(string Where, string Style)> looks, Func<string, bool> styleExists)
        {
            var problems = new List<string>();
            foreach (var (where, style) in looks)
                if (!string.IsNullOrEmpty(style) && !styleExists(style))
                    problems.Add($"{where}：UiButtonLook 的灰样式 '{style}' 不在项目的样式表 {StyleSheetPath} 里（第 1 条）");
            return problems;
        }

        public static bool HasLetters(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            for (int i = 0; i < text.Length; i++)
                if (char.IsLetter(text, i)) return true;
            return false;
        }

        /// <summary>文字里的字形是不是全在 ASCII（码位 ≤ 0x7E）里（空白、控制字符不算）。</summary>
        static bool IsAscii(string text)
        {
            foreach (int code in CodePoints(text))
                if (code > 0x7E) return false;
            return true;
        }

        static string Shorten(string text) => (text.Length > 30 ? text.Substring(0, 30) + "…" : text).Replace("\n", "\\n");

        static void AddMissing(string text, string where, Func<int, bool> inMainFont, IDictionary<int, string> missing)
        {
            foreach (int code in CodePoints(text))
                if (!missing.ContainsKey(code) && !inMainFont(code)) missing[code] = where;
        }

        /// <summary>文字里要画字形的字（Unicode 码位）：去掉控制字符、空白、零宽字符。</summary>
        public static IEnumerable<int> CodePoints(string text)
        {
            if (string.IsNullOrEmpty(text)) yield break;
            for (int i = 0; i < text.Length; i++)
            {
                int code = text[i];
                if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    code = char.ConvertToUtf32(text[i], text[i + 1]);
                    i++;
                }
                if (code < 0x20 || code == 0x7F || code <= 0xFFFF && char.IsWhiteSpace((char)code)
                    || code >= 0x200B && code <= 0x200F || code == 0x2060 || code == 0xFEFF || code == 0x00AD) continue;
                yield return code;
            }
        }

        /// <summary>界面固定文字（文本表里所有语言的文字、TextMeshPro 文字和 [UiText] 字段）用到的字，排好序。</summary>
        public static SortedSet<int> UsedCharacters(Content content, IEnumerable<SourceText> tableTexts)
        {
            var used = new SortedSet<int>();
            foreach (var text in content.Texts.Where(t => t.Kind == TextKind.Tmp))
                used.UnionWith(CodePoints(text.Text));
            foreach (var config in content.ConfigTexts)
                used.UnionWith(CodePoints(config.Text));
            foreach (var text in tableTexts)
                used.UnionWith(CodePoints(text.Text));
            return used;
        }

        /// <summary>文本表里所有语言的文字（转换好的 Assets/Data/Tables/text_tbtext.bytes，TextTableCache）。</summary>
        public static List<SourceText> TableTexts()
        {
            var result = new List<SourceText>();
            foreach (string key in TextTableCache.Keys)
            foreach (string language in TextTableCache.Columns)
            {
                string text = TextTableCache.Text(key, language);
                if (!string.IsNullOrEmpty(text)) result.Add(new SourceText($"文本表 {key}（{language}）", text));
            }
            return result;
        }

        /// <summary>随包的启动阶段文字（BootTexts.json，所有语言）。读不了时 problem 说明原因。</summary>
        public static List<SourceText> BootTexts(out string problem)
        {
            problem = null;
            var result = new List<SourceText>();
            var asset = AssetDatabase.LoadAssetAtPath<TextAsset>(AssetConventions.BootTextsPath);
            if (asset == null)
            {
                problem = $"没有随包的启动阶段文字 {AssetConventions.BootTextsPath}（点菜单 {JunoFrameworkTools.MenuConvertTables}）（第 8 条）";
                return result;
            }
            var data = JsonUtility.FromJson<BootTextData>(asset.text);
            foreach (var row in data?.rows ?? Array.Empty<BootTextData.Row>())
                for (int i = 0; row.texts != null && i < row.texts.Length; i++)
                    result.Add(new SourceText($"{row.key}（{(i < data.languages.Length ? data.languages[i] : "?")}）", row.texts[i]));
            return result;
        }

        /// <summary>
        /// 代码里的文本 key：Assets/Scripts 下的程序集（只在 Editor 编译的、Tests/ 下的除外，CodeRules.TextKeyAssemblies）里所有 TextKey 类型的静态字段
        /// （含 TextKey[]），第 7 条查它们都在表里。代码规矩第 7 条保证业务代码只在这种字段里写 key。按 asmdef 认、不按名字。
        /// </summary>
        public static List<KeyRef> CodeKeyRefs()
        {
            var result = new List<KeyRef>();
            var checkedAssemblies = CodeRules.TextKeyAssemblies();
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (!checkedAssemblies.Contains(assembly.GetName().Name)) continue;
                Type[] types;
                try
                {
                    types = assembly.GetTypes();
                }
                catch (ReflectionTypeLoadException e)
                {
                    types = e.Types.Where(t => t != null).ToArray();
                }
                foreach (var type in types)
                foreach (var field in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (field.FieldType != typeof(TextKey) && field.FieldType != typeof(TextKey[]) || type.ContainsGenericParameters) continue;
                    object value;
                    try
                    {
                        value = field.GetValue(null);
                    }
                    catch (Exception)
                    {
                        continue;
                    }
                    string where = $"代码 {type.FullName}.{field.Name}";
                    if (value is TextKey key) result.Add(new KeyRef(where, key.Key, true));
                    else if (value is TextKey[] keys)
                        for (int i = 0; i < keys.Length; i++) result.Add(new KeyRef($"{where}[{i}]", keys[i].Key, true));
                }
            }
            return result;
        }

        // ---- 从项目里收集 ----

        /// <summary>
        /// 收集正式内容里的文字：Test 组以外的 Addressables 条目和 Build Settings 里的场景，连同它们引用的预制体、场景、配置（Assets/ 下的）。
        /// 声明了 ui-text 的内容根里的资产整份跳过；按依赖路径判断，所以根外引用的预制体仍照常查（反向也一样）。
        /// </summary>
        public static Content Collect(AddressableAssetSettings settings)
        {
            var sheet = AssetDatabase.LoadAssetAtPath<UiTextStyleSheet>(StyleSheetPath);
            var roots = new List<(string Path, string Group)>();
            foreach (var group in settings.groups)
            {
                if (group == null || group.Name == AssetConventions.BuiltInGroup || group.Name == AssetConventions.TestGroup) continue;
                foreach (var entry in group.entries) roots.Add((entry.AssetPath, group.Name));
            }
            foreach (var scene in EditorBuildSettings.scenes.Where(s => s.enabled)) roots.Add((scene.path, null));

            var content = new Content();
            var seen = new HashSet<(string, string)>();
            foreach (var root in roots)
            foreach (string path in AssetDatabase.GetDependencies(root.Path, true))
            {
                if (!path.StartsWith("Assets/") || !seen.Add((path, root.Group))) continue;
                // 内容根豁免按依赖的实际路径判断：根内的资产不管被哪个条目引用都跳过，根外的照常查。
                if (SourceManifests.ExemptsUiText(path)) continue;
                if (path.EndsWith(".prefab"))
                {
                    var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                    if (prefab == null) continue;
                    content.Prefabs++;
                    Inspect(prefab, path, root.Group, sheet, content);
                }
                else if (path.EndsWith(AssetConventions.SceneFileExtension))
                {
                    content.Scenes++;
                    InspectScene(path, root.Group, sheet, content);
                }
                else if (path.EndsWith(".asset") && AssetDatabase.GetMainAssetTypeAtPath(path) is Type type && typeof(ScriptableObject).IsAssignableFrom(type)
                         && IsOurs(type))
                {
                    content.Configs++;
                    CollectUiTextFields(AssetDatabase.LoadMainAssetAtPath(path), path, content);
                }
            }
            return content;
        }

        static bool IsOurs(Type type) => type.Namespace != null && type.Namespace.StartsWith("JunoFramework");

        static void InspectScene(string path, string group, UiTextStyleSheet sheet, Content content)
        {
            var scene = UiLayoutRules.OpenSceneIfNeeded(path, out bool opened);
            try
            {
                foreach (var root in scene.GetRootGameObjects()) Inspect(root, path, group, sheet, content);
            }
            finally
            {
                if (opened) EditorSceneManager.CloseScene(scene, true);
            }
        }

        static void Inspect(GameObject root, string assetPath, string group, UiTextStyleSheet sheet, Content content)
        {
            var inputTexts = new HashSet<TMP_Text>(root.GetComponentsInChildren<TMP_InputField>(true).Select(i => i.textComponent).Where(t => t != null));
            foreach (var text in root.GetComponentsInChildren<TMP_Text>(true))
            {
                var style = text.GetComponent<UiTextStyle>();
                var sheetStyle = style != null && style.Sheet == sheet && sheet != null ? sheet.Find(style.Style) : null;
                var expectedMaterial = sheetStyle == null ? null : sheetStyle.Material != null ? sheetStyle.Material : sheet.Font != null ? sheet.Font.material : null;
                content.Texts.Add(new TextRecord(Where(assetPath, text.transform), group, TextKind.Tmp, text.text,
                    style: style != null ? style.Style ?? "" : null,
                    styleKnown: sheetStyle != null,
                    fontMatches: sheet != null && text.font == sheet.Font,
                    materialMatches: sheetStyle != null && text.fontSharedMaterial == expectedMaterial,
                    hasMeshEffect: text.GetComponent<BaseMeshEffect>() != null,
                    localized: text.GetComponent<UiLocalizedText>() != null,
                    inputText: inputTexts.Contains(text)));
            }
            foreach (var localized in root.GetComponentsInChildren<UiLocalizedText>(true))
            {
                string where = Where(assetPath, localized.transform);
                if (localized.Mode == UiLocalizedText.Source.Key) content.KeyRefs.Add(new KeyRef(where, localized.Key.Key, true));
                else
                    for (int i = 0; i < localized.PossibleKeys.Count; i++)
                        content.KeyRefs.Add(new KeyRef($"{where}（可能显示的 key 第 {i + 1} 个）", localized.PossibleKeys[i].Key, true));
            }
            foreach (var input in root.GetComponentsInChildren<TMP_InputField>(true))
                content.Texts.Add(new TextRecord(Where(assetPath, input.transform), group, TextKind.TmpInput, richText: input.richText));
            foreach (var text in root.GetComponentsInChildren<Text>(true))
                content.Texts.Add(new TextRecord(Where(assetPath, text.transform), group, TextKind.LegacyText, text.text,
                    bootFont: text.font != null && AssetDatabase.GetAssetPath(text.font) == AssetConventions.BootFontPath));
            foreach (var input in root.GetComponentsInChildren<InputField>(true))
                content.Texts.Add(new TextRecord(Where(assetPath, input.transform), group, TextKind.LegacyInput));
            foreach (var look in root.GetComponentsInChildren<UiButtonLook>(true))
                if (!string.IsNullOrEmpty(look.GrayStyle)) content.ButtonLookStyles.Add((Where(assetPath, look.transform), look.GrayStyle));
            foreach (var behaviour in root.GetComponentsInChildren<MonoBehaviour>(true))
                if (behaviour != null && IsOurs(behaviour.GetType()) && !(behaviour is UiLocalizedText))
                    CollectUiTextFields(behaviour, Where(assetPath, behaviour.transform), content);
        }

        static string Where(string assetPath, Transform t)
        {
            string path = t.name;
            for (var p = t.parent; p != null; p = p.parent) path = p.name + "/" + path;
            return $"{assetPath} › {path}";
        }

        /// <summary>找对象里标了 [UiText] 的序列化 string 字段和 TextKey 字段（含列表、数组、嵌套的可序列化类里的，SerializedFields）。</summary>
        static void CollectUiTextFields(object obj, string where, Content content) =>
            SerializedFields.Walk(obj, where, (field, value, at) =>
            {
                if (value is string text)
                {
                    if (field.IsDefined(typeof(UiTextAttribute))) content.ConfigTexts.Add(new ConfigText(at, text));
                }
                else if (value is TextKey key) content.KeyRefs.Add(new KeyRef(at, key.Key));
            });

        /// <summary>
        /// 读主字体文件（样式表的字体资源的源文件），返回"这个字在不在里面"的判断；读不了时返回 null，fontProblem 说明原因。
        /// 用 FontEngine 直接查字体文件的字符表：动态字体资源在 Editor 里生成过哪些字不算数。
        /// </summary>
        static Func<int, bool> MainFontProbe(out string fontProblem)
        {
            fontProblem = null;
            var sheet = AssetDatabase.LoadAssetAtPath<UiTextStyleSheet>(StyleSheetPath);
            var file = sheet != null && sheet.Font != null ? sheet.Font.sourceFontFile : null;
            if (file == null)
            {
                fontProblem = $"找不到主字体文件（样式表 {StyleSheetPath} 的字体资源没有源字体文件）";
                return null;
            }
            FontEngine.InitializeFontEngine();
            if (FontEngine.LoadFontFace(file, 48) != FontEngineError.Success)
            {
                fontProblem = $"读不了主字体文件 {AssetDatabase.GetAssetPath(file)}";
                return null;
            }
            var cache = new Dictionary<int, bool>();
            return code =>
            {
                if (cache.TryGetValue(code, out bool has)) return has;
                // 字体引擎一次只加载一个字体，查之前再加载一次（中间可能被别的字体换掉）
                FontEngine.LoadFontFace(file, 48);
                has = FontEngine.TryGetGlyphIndex((uint)code, out uint index) && index != 0;
                cache[code] = has;
                return has;
            };
        }

        /// <summary>读随包字体文件（JunoFrameworkSans-Boot.ttf），返回"这个字在不在里面"的判断；读不了时返回 null（第 8 条）。</summary>
        static Func<int, bool> BootFontProbe(out string fontProblem)
        {
            fontProblem = null;
            var font = AssetDatabase.LoadAssetAtPath<Font>(AssetConventions.BootFontPath);
            if (font == null)
            {
                fontProblem = $"找不到随包字体 {AssetConventions.BootFontPath}（python Tools/make_font.py --target boot 生成）";
                return null;
            }
            FontEngine.InitializeFontEngine();
            if (FontEngine.LoadFontFace(font, 48) != FontEngineError.Success)
            {
                fontProblem = $"读不了随包字体 {AssetConventions.BootFontPath}";
                return null;
            }
            var cache = new Dictionary<int, bool>();
            return code =>
            {
                if (cache.TryGetValue(code, out bool has)) return has;
                FontEngine.LoadFontFace(font, 48);
                has = FontEngine.TryGetGlyphIndex((uint)code, out uint index) && index != 0;
                cache[code] = has;
                return has;
            };
        }

        /// <summary>写 Tools/font_ui_chars.txt，返回内容有没有变。</summary>
        static bool WriteUiChars(IEnumerable<int> chars)
        {
            var list = chars.ToList();
            var sb = new StringBuilder();
            sb.Append("# 界面固定文字用到的 ASCII 以外的字（UTF-8），由 Unity 菜单 JunoFramework/资源/收集界面用到的字 生成，不要手改。\n");
            sb.Append("# Tools/make_font.py 把这里的字和 ASCII、Tools/font_extra_chars.txt 一起收进主字体 JunoFrameworkSans-Main.ttf。\n");
            sb.Append("# 来源：文本表里所有语言的文字，正式内容里预制体、场景中的 TextMeshPro 文字，配置和界面脚本里标了 [UiText] 的字段（UiTextRules）。\n");
            if (list.Count == 0) sb.Append("# 现在界面的固定文字全是 ASCII，所以下面是空的。\n");
            for (int i = 0; i < list.Count; i += 50)
                sb.Append(string.Concat(list.Skip(i).Take(50).Select(char.ConvertFromUtf32))).Append('\n');
            string text = sb.ToString();
            string path = AssetConventions.UiCharsFile;
            if (File.Exists(path) && File.ReadAllText(path) == text) return false;
            File.WriteAllText(path, text, new UTF8Encoding(false));
            return true;
        }
    }
}
