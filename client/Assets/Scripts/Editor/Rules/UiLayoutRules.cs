using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using JunoFramework.Game;
using JunoFramework.Game.UI;
using JunoFramework.Game.UI.Controls;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 界面适配规矩：检查画布和相机的适配设置，并在各种设备上离线摆一遍界面，查出界、重叠、放不下。
    /// docs/modules/ui-system.md "界面适配规矩"。出包前（开发包、正式包）、Addressables 完整构建和热更构建前、
    /// 正式包内容检查都会跑，也可以用菜单 JunoFramework/检查/界面适配规矩。分两部分：
    /// - **设置**（Assets/Prefabs、Assets/Scenes 下）：
    ///   1. 游戏界面的根画布：CanvasScaler 是 Scale With Screen Size + 项目模式的设计区 + Expand，挂了 UiScreenFit（ScreenFitSetup.CanvasProblem）。
    ///   2. 基础相机（ScreenFrame 的填充相机除外）挂了 CameraFit。
    ///   3. UiModeLayout 横屏、竖屏两套都记了。
    ///   4. 正式内容（Test 文件夹以外）里能点的控件（Selectable）都在 SafeAreaFitter 里面。
    ///  5. 滚动复用列表（UiRecycleList）的结构对：ScrollRect 的 Viewport、Content 设对，视口有裁剪，Content 上没有布局组件，
    ///      格子模板是 Content 下唯一的子物体、隐藏着，ScrollRect 只开了和方向一致的那个轴（UiRecycleList.FindProblem）。
    ///     Content 上的嵌套画布不查（只在列表外面元素多的窗口有明显好处，Inspector 里提示）。
    ///     提醒（不算问题）：勾了首尾相接、ScrollRect 上还配着滚动条（LoopScrollbarReminder）。
    ///   设置不符合的，菜单 JunoFramework/资源/整理屏幕适配设置 能改好 1、2；3、4、5 要手动改。
    /// - **排布**：每个界面（ExplicitCases 列的状态——框架自己的在这里，游戏的由游戏的编辑器代码用 [UiLayoutCases] 登记——加上每个界面的默认状态，见 AllCases）
    ///   在**两种屏幕模式**的设备表（UiLayoutPreview）上离线摆出来查：
    ///   能点的控件和文字都在安全区里；能点的控件互相不重叠；文字放得下（实际占的比它的框宽，或者高出框的 TextHeightSlack 倍）、没被截断
    ///   （Truncate / Ellipsis 模式下有字没显示出来；开了自动缩小的，缩到下限还放不下）；
    ///   图片框要么完整在画面区域里、要么在那个方向上铺满（不能被画面边缘裁掉一截）。
    ///  **每种上线的语言都排一遍**：挂了 UiLocalizedText 的文字换成那种语言——固定文字取它的 key，代码设置的按"可能显示的 key"
    ///   一个一个排（参数用样例值 SampleArgs）；随包 Loading 的旧版 Text 按 Case.LegacyKeys 排（旧版 Text 量的是它的 preferred 大小）。
    ///   同样的问题在几台设备上出现合成一条。开了自动缩小、缩到原字号 90% 以下的文字列在报告里（只作参考，不算问题）。
    ///   滚动区域（RectMask2D 的视口）里的元素按视口裁剪后再查：完全在外面的不算，露出一部分的按露出的部分算；
    ///   滚动复用列表在离线排布时按视口填满格子（UiLayoutPreview），查的是填满时的样子。
    ///   两种模式都查：JunoFramework 是通用框架，现有界面两种模式都要能用（用户定的）。
    /// 截图（菜单 JunoFramework/检查/界面适配截图）：同样的排布渲染成图，每种模式、每种语言、每台设备一张总览（代码设置的文字取最长的那个 key），
    /// 存到 TestOutput/ScreenFit/latest/（不进 git）：检查只管放不放得下，好不好看（缩小了多少、换行位置、对齐）靠人看截图。
    /// 规则本身（EvaluateArrangement、Inside 等）不碰 Unity 资源，正反例见 UiLayoutRulesCheckTest。
    /// </summary>
    public static class UiLayoutRules
    {
        /// <summary>
        /// 设置第 5 条的提醒（只提醒、不算问题）：勾了首尾相接，ScrollRect 上却还配着滚动条（循环时滚动条没有意义）。
        /// 在列表的 Inspector 里勾上首尾相接时会自动去掉；这里查的是后来又配上、或者用别的办法改的。没有时返回 null。
        /// </summary>
        public static string LoopScrollbarReminder(UiRecycleList list) =>
            list.LoopsWithScrollbar
                ? "勾了首尾相接，但 ScrollRect 上还配着滚动条（循环时滚动条没有意义）：把 ScrollRect 的 Vertical / Horizontal Scrollbar 留空、滚动条物体隐藏（在列表的 Inspector 里重新勾一下首尾相接就会处理好）"
                : null;


        /// <summary>容差（像素）：小于它的越界、重叠不算。</summary>
        public const float Tolerance = 1.5f;

        /// <summary>文字在高度上允许超出框的比例：单行字的行高（含上下留白）常比框高一点，看不出来；换成两行被挤出去的会超出一倍多。</summary>
        public const float TextHeightSlack = 1.25f;

        public const string SheetsFolder = "TestOutput/ScreenFit/latest";

        /// <summary>要查的一个界面状态：预制体（或场景里根节点的名字）+ 摆内容的回调。</summary>
        public sealed class Case
        {
            public Case(string name, string assetPath, Action<GameObject> setup = null, string sceneRoot = null, Dictionary<string, string[]> legacyKeys = null)
            {
                Name = name;
                AssetPath = assetPath;
                Setup = setup;
                SceneRoot = sceneRoot;
                LegacyKeys = legacyKeys ?? new Dictionary<string, string[]>();
            }

            public string Name { get; }
            public string AssetPath { get; }
            public Action<GameObject> Setup { get; }

            /// <summary>旧版 Text（随包 Loading，挂不了 UiLocalizedText）可能显示的文本 key：物体名 → key。</summary>
            public Dictionary<string, string[]> LegacyKeys { get; }

            /// <summary>AssetPath 是场景时，要查的根对象的名字。</summary>
            public string SceneRoot { get; }

            public override string ToString() => Name;
        }

        /// <summary>
        /// 明确列出的界面状态（打开默认隐藏的部分、填示例文字，摆出最挤的样子）：框架自己的界面（确认框、飘字、Loading）列在 FrameworkCases，
        /// 游戏的界面由游戏自己的编辑器代码用 [UiLayoutCases] 登记（S-A1：框架的工具不认识具体游戏；这个游戏的在
        /// JunoFramework.Gameplay.EditorTools.GameplayUiLayoutCases）。每个界面的默认状态不用登记，自动查（AllCases）；界面有默认以外要查的状态（打开隐藏的部分、长文字、空列表），在登记它的那一处加一条。
        /// 登记的方法写错（不是无参数、返回 IEnumerable&lt;Case&gt; 的静态方法，或者是泛型的）、方法本身抛了异常时抛 InvalidOperationException：检查跑不下去，要先改好。
        /// 界面状态的名字不能重复（排布图按名字存文件），由 Check 报（DuplicateCaseNames）。
        /// </summary>
        public static List<Case> ExplicitCases() => ExplicitCases(TypeCache.GetMethodsWithAttribute<UiLayoutCasesAttribute>());

        /// <summary>ExplicitCases 的实现：框架自己的加上 methods 登记的（按类型全名、方法名排；正反例传测试里不带特性的方法，不碰项目真实的登记）。</summary>
        public static List<Case> ExplicitCases(IEnumerable<MethodInfo> methods)
        {
            var cases = FrameworkCases();
            foreach (var method in methods.OrderBy(m => m.DeclaringType?.FullName, StringComparer.Ordinal).ThenBy(m => m.Name, StringComparer.Ordinal))
                cases.AddRange(RegisteredCases(method));
            return cases;
        }

        /// <summary>
        /// 名字重复的界面状态（明确列出的和按预制体默认状态查的一起算；按存成文件的名字比，不分大小写——Windows 的文件名不分）：每组一条问题。
        /// 排布图按名字存文件，重复的后一个会盖掉前一个，检查也算两遍。
        /// </summary>
        public static List<string> DuplicateCaseNames(IEnumerable<Case> cases) =>
            cases.GroupBy(c => Safe(c.Name), StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .Select(g => $"界面状态的名字重复：{string.Join("、", g.Select(c => $"{c.Name}（{c.AssetPath}）"))}——排布图按名字存文件，后一个会盖掉前一个；" +
                             "登记的界面状态改个名字（预制体同名的，给其中一个明确登记一条）")
                .ToList();

        static List<Case> FrameworkCases() => new List<Case>
        {
            new Case("ConfirmPopup", "Assets/Prefabs/UI/ConfirmPopup.prefab", g =>
            {
                SetText(g, "Title", "Quit");
                SetText(g, "Message", "Quit the game? Unsaved progress on this device will be lost.");
            }),
            new Case("Toast", "Assets/Prefabs/UI/Toast.prefab", g =>
            {
                SetActive(g, "NoticeTemplate", true);
                SetText(g, "Text", "Not enough gold.");
            }),
            new Case("LoadingScreen-progress", "Assets/Prefabs/Boot/LoadingScreen.prefab", g =>
            {
                SetActive(g, "Content", true);
                SetActive(g, "Bar", true);
            }, legacyKeys: new Dictionary<string, string[]>
            {
                ["Stage"] = new[] { "Boot.Initializing", "Boot.Checking", "Boot.CheckingRetry", "Boot.LoadingAssets", "Boot.LoadingScene", "Boot.Preparing",
                    "Boot.Downloading", "Boot.NetworkRetrying", "Boot.Retrying" },
            }),
            new Case("LoadingScreen-prompt", "Assets/Prefabs/Boot/LoadingScreen.prefab", g =>
            {
                SetActive(g, "Content", true);
                SetActive(g, "Bar", false);
                SetActive(g, "Message", true);
                SetText(g, "Message", "Download failed. Please check your network connection.");
                SetActive(g, "PromptButton", true);
            }, legacyKeys: new Dictionary<string, string[]>
            {
                ["Message"] = new[] { "Boot.NetworkError", "Boot.ContentError", "Boot.StorageError", "Boot.MobileDataPrompt", "Boot.InitFailedApp", "Boot.InitFailedWeb" },
                ["Label"] = new[] { "Boot.Retry", "Boot.Download" },
            }),
        };

        static IEnumerable<Case> RegisteredCases(MethodInfo method)
        {
            string where = $"{method.DeclaringType?.FullName}.{method.Name}";
            if (!method.IsStatic || method.GetParameters().Length != 0 || method.ContainsGenericParameters
                || !typeof(IEnumerable<Case>).IsAssignableFrom(method.ReturnType))
                throw new InvalidOperationException($"[UiLayoutCases] 要标在无参数、返回 IEnumerable<UiLayoutRules.Case> 的静态方法上（不能是泛型的，也不能在泛型类里）：{where}");
            try
            {
                return ((IEnumerable<Case>)method.Invoke(null, null) ?? Enumerable.Empty<Case>()).ToList();
            }
            catch (TargetInvocationException e)
            {
                throw new InvalidOperationException($"[UiLayoutCases] {where} 抛了异常：{e.InnerException?.Message ?? e.Message}", e.InnerException ?? e);
            }
        }

        /// <summary>
        /// 代码设置的文字排版时参数的样例值：按占位符的名字取，往长了取（名字 19 个字母、金币七位数、下载大小 999.9 MB）；
        /// 没列的名字用 SampleDefault。
        /// </summary>
        public static readonly Dictionary<string, string> SampleArgs = new Dictionary<string, string>
        {
            ["name"] = "demo_user_long_name", ["level"] = "20", ["gold"] = "1,234,567", ["price"] = "1,234,567", ["exp"] = "99999", ["next"] = "99999",
            ["size"] = "999.9 MB", ["done"] = "999.9 MB", ["total"] = "999.9 MB", ["percent"] = "100", ["retry"] = "3", ["retries"] = "3",
            ["score"] = "1280", ["hits"] = "32", ["shots"] = "40", ["seconds"] = "60", ["day"] = "30",
        };

        public const string SampleDefault = "888888";

        /// <summary>自动缩小到原字号的这个比例以下时列进报告（只作参考）。</summary>
        public const float ShrinkNoteRatio = 0.9f;

        /// <summary>文字按样例值填参数（{{ }} 换回花括号）。</summary>
        public static string FillSamples(string text)
        {
            if (string.IsNullOrEmpty(text)) return text ?? "";
            var sb = new System.Text.StringBuilder(text.Length + 16);
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if ((c == '{' || c == '}') && i + 1 < text.Length && text[i + 1] == c)
                {
                    sb.Append(c);
                    i++;
                    continue;
                }
                int end = c == '{' ? text.IndexOf('}', i + 1) : -1;
                if (end < 0)
                {
                    sb.Append(c);
                    continue;
                }
                string name = text.Substring(i + 1, end - i - 1);
                sb.Append(SampleArgs.TryGetValue(name, out var value) ? value : SampleDefault);
                i = end;
            }
            return sb.ToString();
        }

        /// <summary>
        /// 把界面里的文字换成某种语言：挂了 UiLocalizedText 的固定文字取它的 key；代码设置的取第 variant 个"可能显示的 key"
        /// （超出个数时取最后一个；variant 为 -1 时取这种语言里最长的那个，截图用）；Case.LegacyKeys 里的旧版 Text 同样。参数用样例值。
        /// 返回每个换了的文字用的 key（标在问题说明里）。
        /// </summary>
        public static Dictionary<Transform, string> ApplyLanguage(GameObject instance, Case c, string language, int variant)
        {
            var used = new Dictionary<Transform, string>();
            string Pick(IReadOnlyList<string> keys)
            {
                if (keys.Count == 0) return null;
                if (variant >= 0) return keys[Math.Min(variant, keys.Count - 1)];
                return keys.OrderByDescending(k => TextTableRules.DisplayWidth(FillSamples(TextTableCache.Text(k, language) ?? ""), 0)).First();
            }
            var root = instance.transform.root;
            foreach (var localized in root.GetComponentsInChildren<UiLocalizedText>(true))
            {
                string key = localized.Mode == UiLocalizedText.Source.Key ? localized.Key.Key : Pick(localized.PossibleKeys.Select(k => k.Key).ToList());
                string text = key != null ? TextTableCache.Text(key, language) : null;
                if (text == null) continue;
                localized.Text.text = FillSamples(text);
                used[localized.transform] = key;
            }
            foreach (var pair in c.LegacyKeys)
            {
                var t = Find(root.gameObject, pair.Key);
                string key = Pick(pair.Value);
                string text = key != null ? TextTableCache.Text(key, language) : null;
                if (t == null || text == null || !t.TryGetComponent(out Text legacy)) continue;
                legacy.text = FillSamples(text);
                used[t] = key;
            }
            return used;
        }

        /// <summary>
        /// 估算文本表"最大长度"（给填表用，不是检查）：每个界面状态在项目屏幕模式、第一台设备上排好，
        /// 每处用到 key 的文字（显示着的）按框算能放多少个半角字符——框宽 ÷ (字号 × 0.5)，换行的再乘行数（框高 × TextHeightSlack ÷ (字号 × 1.45)），
        /// 开了自动缩小的按最小字号算；同一个 key 用在几处取最小的。返回 key → 半角字符数。
        /// </summary>
        public static Dictionary<string, int> EstimateCapacities()
        {
            var result = new Dictionary<string, int>();
            void Add(string key, float width, float height, float font, bool wrap)
            {
                if (string.IsNullOrEmpty(key) || font <= 0f || width <= 0f) return;
                int perLine = Mathf.FloorToInt(width / (font * 0.5f));
                int lines = wrap ? Mathf.Max(1, Mathf.FloorToInt(height * TextHeightSlack / (font * 1.45f))) : 1;
                int capacity = perLine * lines;
                result[key] = result.TryGetValue(key, out int old) ? Math.Min(old, capacity) : capacity;
            }
            var mode = ScreenFitSetup.ProjectMode;
            foreach (var c in AllCases())
            {
                var source = LoadSource(c, out var openedScene);
                try
                {
                    if (source == null) continue;
                    using (var preview = new UiLayoutPreview(source, mode, c.Setup))
                    {
                        preview.Arrange(UiLayoutPreview.DevicesFor(mode)[0]);
                        var root = preview.Instance.transform.root;
                        foreach (var localized in root.GetComponentsInChildren<UiLocalizedText>(false))
                        {
                            var tmp = localized.Text;
                            if (!tmp.isActiveAndEnabled) continue; // 隐藏的模板没经过布局，框不准
                            var rect = tmp.rectTransform.rect;
                            float font = tmp.enableAutoSizing ? tmp.fontSizeMin : tmp.fontSize;
                            var keys = localized.Mode == UiLocalizedText.Source.Key ? new[] { localized.Key.Key } : localized.PossibleKeys.Select(k => k.Key).ToArray();
                            foreach (string key in keys) Add(key, rect.width, rect.height, font, tmp.enableWordWrapping);
                        }
                        foreach (var pair in c.LegacyKeys)
                        {
                            var t = Find(root.gameObject, pair.Key);
                            if (t == null || !t.TryGetComponent(out Text legacy) || !legacy.isActiveAndEnabled) continue;
                            var rect = legacy.rectTransform.rect;
                            foreach (string key in pair.Value) Add(key, rect.width, rect.height, legacy.fontSize, legacy.horizontalOverflow == HorizontalWrapMode.Wrap);
                        }
                    }
                }
                finally
                {
                    if (openedScene.IsValid()) EditorSceneManager.CloseScene(openedScene, true);
                }
            }
            return result;
        }

        /// <summary>这个界面状态按"可能显示的 key"要排几遍（最多的那个文字有几个 key；至少 1 遍）。</summary>
        static int VariantCount(GameObject instance, Case c)
        {
            int count = 1;
            foreach (var localized in instance.transform.root.GetComponentsInChildren<UiLocalizedText>(true))
                if (localized.Mode == UiLocalizedText.Source.Code) count = Math.Max(count, localized.PossibleKeys.Count);
            foreach (var keys in c.LegacyKeys.Values) count = Math.Max(count, keys.Length);
            return count;
        }

        // ---- 菜单 ----

        internal static void CheckMenu()
        {
            if (Check(out string problem, out string report)) Debug.Log("[UiLayoutRules] " + report);
            else Debug.LogError("[UiLayoutRules] " + problem);
        }

        internal static void SheetsMenu()
        {
            if (!CanOpenScenes(out string reason))
            {
                Debug.LogError("[UiLayoutRules] 截图没做：" + reason);
                return;
            }
            int count = RenderSheets(SheetsFolder);
            Debug.Log($"[UiLayoutRules] 界面适配截图：{count} 张总览，在 {SheetsFolder}/（每种模式、每种语言、每台设备一张；单张在子文件夹里）。");
        }

        // ---- 检查 ----

        /// <summary>
        /// 检查整个项目（设置 + 两种模式的排布）。没问题返回 true；有问题时 problem 列出每一处。场景要先保存、不能在 Play。
        /// "提醒"（起）不算问题、不让检查失败：当场打一条警告，并写进 report（出包时 Console 会被清，构建完成的日志里还看得到）。
        /// </summary>
        public static bool Check(out string problem, out string report)
        {
            report = null;
            if (!CanOpenScenes(out string reason))
            {
                problem = "界面适配规矩检查没跑成：" + reason;
                return false;
            }
            var mode = ScreenFitSetup.ProjectMode;
            var warnings = new List<string>();
            var problems = CheckSettings(mode, out int canvases, out int cameras, warnings);
            var cases = AllCases();
            problems.AddRange(DuplicateCaseNames(cases));
            int arrangements = 0;
            var shrinks = new Dictionary<string, float>();
            foreach (var m in new[] { ScreenMode.Portrait, ScreenMode.Landscape })
                problems.AddRange(CheckArrangements(cases, m, ref arrangements, shrinks));
            problem = problems.Count == 0 ? null : RuleHelpers.ProblemList("界面适配规矩", "docs/modules/ui-system.md", problems);
            var languages = TextTableCache.ShippedLanguages;
            report = $"界面适配规矩检查通过（屏幕模式 {mode}；{canvases} 块画布、{cameras} 个相机的设置；{cases.Count} 个界面状态 × 两种模式的设备表" +
                     $" × {(languages.Count > 0 ? $"{languages.Count} 种语言（{string.Join("、", languages)}）和可能显示的 key" : "（没有文本表，不换语言）")}，一共 {arrangements} 次排布）";
            if (shrinks.Count > 0)
                report += $"。自动缩小到原字号 {ShrinkNoteRatio:P0} 以下的文字 {shrinks.Count} 处（只作参考，看截图）：\n- " +
                          string.Join("\n- ", shrinks.OrderBy(p => p.Value).Take(40).Select(p => $"{p.Key}：{p.Value:P0}"));
            if (warnings.Count > 0)
            {
                string reminder = $"界面适配规矩有 {warnings.Count} 条提醒（不影响出包）：\n- " + string.Join("\n- ", warnings);
                Debug.LogWarning("[UiLayoutRules] " + reminder);
                report += "。" + reminder;
            }
            return problems.Count == 0;
        }

        /// <summary>设置部分（见类的说明 1–5）。warnings 收"提醒"（不算问题），不要时传 null。</summary>
        public static List<string> CheckSettings(ScreenMode mode, out int canvases, out int cameras, List<string> warnings = null)
        {
            var problems = new List<string>();
            var design = GameScreen.DesignSizeOf(mode);
            int canvasCount = 0, cameraCount = 0;
            ForEachRoot((root, path) =>
            {
                bool formal = !IsTestPath(path);
                foreach (var canvas in root.GetComponentsInChildren<Canvas>(true))
                {
                    if (!ScreenFitSetup.IsGameCanvas(canvas) || IsInstancePart(canvas.gameObject)) continue;
                    canvasCount++;
                    string issue = ScreenFitSetup.CanvasProblem(canvas, design);
                    if (issue != null) problems.Add($"{path} › {ScreenFitSetup.PathOf(canvas.transform)}：画布{issue}（菜单 {JunoFrameworkTools.MenuOrganizeScreenFit} 能改好）");
                }
                foreach (var camera in root.GetComponentsInChildren<Camera>(true))
                {
                    if (!ScreenFitSetup.IsGameCamera(camera) || IsInstancePart(camera.gameObject)) continue;
                    cameraCount++;
                    if (!camera.TryGetComponent<CameraFit>(out _))
                        problems.Add($"{path} › {ScreenFitSetup.PathOf(camera.transform)}：基础相机没挂 CameraFit（菜单 {JunoFrameworkTools.MenuOrganizeScreenFit} 能补上）");
                }
                foreach (var layout in root.GetComponentsInChildren<UiModeLayout>(true))
                {
                    if (IsInstancePart(layout.gameObject)) continue;
                    if (!layout.Has(ScreenMode.Landscape) || !layout.Has(ScreenMode.Portrait))
                        problems.Add($"{path} › {ScreenFitSetup.PathOf(layout.transform)}：UiModeLayout 没记{(!layout.Has(ScreenMode.Landscape) ? "横屏" : "")}{(!layout.Has(ScreenMode.Landscape) && !layout.Has(ScreenMode.Portrait) ? "、" : "")}{(!layout.Has(ScreenMode.Portrait) ? "竖屏" : "")}的摆法");
                }
                foreach (var list in root.GetComponentsInChildren<UiRecycleList>(true))
                {
                    if (IsInstancePart(list.gameObject)) continue;
                    string issue = list.FindProblem(true);
                    if (issue != null) problems.Add($"{path} › {ScreenFitSetup.PathOf(list.transform)}：滚动复用列表{issue}");
                    string reminder = LoopScrollbarReminder(list);
                    if (reminder != null) warnings?.Add($"{path} › {ScreenFitSetup.PathOf(list.transform)}：滚动复用列表{reminder}");
                }
                if (!formal) return;
                foreach (var selectable in root.GetComponentsInChildren<Selectable>(true))
                    if (!IsInstancePart(selectable.gameObject) && OutsideSafeAreaFitter(selectable))
                        problems.Add($"{path} › {ScreenFitSetup.PathOf(selectable.transform)}：能点的控件不在 SafeAreaFitter 里（会被刘海、圆角挡住）");
            });
            canvases = canvasCount;
            cameras = cameraCount;
            return problems;
        }

        /// <summary>
        /// 规则 4：界面里能点的控件不在 SafeAreaFitter 里。"界面里"= 在画布下，或者在 UiPanel 下（窗口、弹窗的预制体自己没有画布，运行时放进 UI 系统各层的画布）；
        /// 两边的填充、"请横过来"的提示（ScreenFrame 里的）不算。
        /// </summary>
        public static bool OutsideSafeAreaFitter(Selectable selectable) =>
            IsInGameUi(selectable) && selectable.GetComponentInParent<SafeAreaFitter>(true) == null;

        /// <summary>在游戏界面里：在画布下，或者在 UiPanel 下（窗口、弹窗的预制体自己没有画布）；ScreenFrame 里的不算。声音规矩（按钮音效的提醒）也用。</summary>
        public static bool IsInGameUi(Component component)
        {
            bool inUi = component.GetComponentInParent<Canvas>(true) != null || component.GetComponentInParent<UiPanel>(true) != null;
            return inUi && component.GetComponentInParent<ScreenFrame>(true) == null;
        }

        /// <summary>
        /// 排布部分：每个界面状态在这个模式的每台设备上、每种上线的语言（和可能显示的 key）摆出来查。同样的问题在几台设备上出现合成一条。
        /// shrinks 收"自动缩小到 ShrinkNoteRatio 以下"的文字（界面、语言、文字、key → 最小的比例），不要时传 null。
        /// </summary>
        public static List<string> CheckArrangements(IEnumerable<Case> cases, ScreenMode mode, ref int arrangements, Dictionary<string, float> shrinks = null)
        {
            var problems = new List<string>();
            var languages = TextTableCache.ShippedLanguages.Count > 0 && TextTableCache.Error == null ? TextTableCache.ShippedLanguages.ToList() : new List<string> { null };
            foreach (var c in cases)
            {
                var source = LoadSource(c, out var openedScene);
                try
                {
                    if (source == null)
                    {
                        problems.Add($"{c.Name}：找不到 {c.AssetPath}{(c.SceneRoot != null ? " › " + c.SceneRoot : "")}");
                        continue;
                    }
                    using (var preview = new UiLayoutPreview(source, mode, c.Setup))
                    {
                        var found = new Dictionary<string, List<string>>();
                        int variants = languages[0] == null ? 1 : VariantCount(preview.Instance, c);
                        foreach (string language in languages)
                        for (int v = 0; v < variants; v++)
                        {
                            var keys = language != null ? ApplyLanguage(preview.Instance, c, language, v) : new Dictionary<Transform, string>();
                            foreach (var device in UiLayoutPreview.DevicesFor(mode))
                            {
                                preview.Arrange(device);
                                arrangements++;
                                var elements = Measure(preview, keys.Keys).Select(e => e.Transform != null && keys.TryGetValue(e.Transform, out var k) ? e.Renamed($"{e.Name}（{k}）") : e).ToList();
                                foreach (var issue in EvaluateArrangement(elements, preview.ContentRect, preview.SafeArea))
                                {
                                    // 同一个问题在不同设备上只是数不一样：去掉最后的（数）合成一条，留第一台设备上的数。
                                    string at = $"{mode} / {c.Name}{(language != null ? " / " + language : "")}：";
                                    string merged = at + System.Text.RegularExpressions.Regex.Replace(issue, @"（[^（）]*\d[^（）]*）$", "");
                                    if (!found.TryGetValue(merged, out var devices)) found[merged] = devices = new List<string> { at + issue };
                                    if (!devices.Contains(device.Name)) devices.Add(device.Name);
                                }
                                if (shrinks != null) NoteShrinks(preview, c, language, keys, shrinks);
                            }
                        }
                        foreach (var pair in found) problems.Add($"{pair.Value[0]}（设备：{string.Join("、", pair.Value.Skip(1))}）");
                    }
                }
                finally
                {
                    if (openedScene.IsValid()) EditorSceneManager.CloseScene(openedScene, true);
                }
            }
            return problems;
        }

        static void NoteShrinks(UiLayoutPreview preview, Case c, string language, Dictionary<Transform, string> keys, Dictionary<string, float> shrinks)
        {
            foreach (var text in preview.Instance.transform.root.GetComponentsInChildren<TMPro.TMP_Text>(false))
            {
                if (!text.isActiveAndEnabled || !text.enableAutoSizing || text.fontSizeMax <= 0f || string.IsNullOrWhiteSpace(text.text)) continue;
                float ratio = text.fontSize / text.fontSizeMax;
                if (ratio >= ShrinkNoteRatio) continue;
                string id = $"{preview.Mode} / {c.Name}{(language != null ? " / " + language : "")} / {ScreenFitSetup.PathOf(text.transform)}{(keys.TryGetValue(text.transform, out var k) ? $"（{k}）" : "")}";
                shrinks[id] = shrinks.TryGetValue(id, out float old) ? Math.Min(old, ratio) : ratio;
            }
        }

        /// <summary>量出来的一个元素。</summary>
        public readonly struct Element
        {
            public Element(string name, ElementKind kind, Rect rect, Rect? content = null, Transform transform = null, bool truncated = false)
            {
                Name = name;
                Kind = kind;
                Rect = rect;
                Content = content;
                Transform = transform;
                Truncated = truncated;
            }

            /// <summary>换个名字（标上用的文本 key）。</summary>
            public Element Renamed(string name) => new Element(name, Kind, Rect, Content, Transform, Truncated);

            /// <summary>文字被截断了：有字没显示出来（Truncate / Ellipsis 模式，或者自动缩小到下限还放不下）。</summary>
            public bool Truncated { get; }

            public string Name { get; }
            public ElementKind Kind { get; }

            /// <summary>元素的框（像素）。</summary>
            public Rect Rect { get; }

            /// <summary>文字实际占的矩形（只有文字有）。</summary>
            public Rect? Content { get; }

            /// <summary>用来判断谁是谁的父节点（正反例里可以为 null）。</summary>
            public Transform Transform { get; }
        }

        public enum ElementKind
        {
            Selectable,
            Text,
            Image,
        }

        /// <summary>
        /// 把排好的界面量成元素：显示着的能点控件、有字的文字、图片。滚动区域里的按视口裁剪（ClipToMask），完全在外面的不算。
        /// legacy：要量的旧版 Text（随包 Loading 里换过语言的那几个，Case.LegacyKeys）；别的旧版 Text 不量。
        /// </summary>
        public static List<Element> Measure(UiLayoutPreview preview, ICollection<Transform> legacy = null)
        {
            var list = new List<Element>();
            var root = preview.Instance.transform.root;
            void Add(Element e)
            {
                var mask = e.Transform.GetComponentInParent<RectMask2D>();
                if (mask == null)
                {
                    list.Add(e);
                    return;
                }
                var clipped = ClipToMask(e, preview.ScreenRect(mask.rectTransform));
                if (clipped.HasValue) list.Add(clipped.Value);
            }
            foreach (var selectable in root.GetComponentsInChildren<Selectable>(false))
                if (selectable.isActiveAndEnabled)
                    Add(new Element(ScreenFitSetup.PathOf(selectable.transform), ElementKind.Selectable, preview.ScreenRect((RectTransform)selectable.transform), null, selectable.transform));
            foreach (var text in root.GetComponentsInChildren<TMPro.TMP_Text>(false))
            {
                if (!text.isActiveAndEnabled || string.IsNullOrWhiteSpace(text.text) || text.alpha <= 0f) continue;
                if (text.GetComponentInParent<RectMask2D>() != null && text.GetComponentInParent<TMPro.TMP_InputField>() != null) continue; // 输入框里的字由输入框裁剪
                var bounds = preview.TextScreenRect(text);
                if (bounds == null) continue;
                Add(new Element(ScreenFitSetup.PathOf(text.transform), ElementKind.Text, preview.ScreenRect(text.rectTransform), bounds, text.transform, text.isTextTruncated));
            }
            // 旧版 Text（随包的 Loading）：按它的 preferred 大小量（换行时宽度不超过框），放在框的中间。
            foreach (var text in root.GetComponentsInChildren<Text>(false))
            {
                if (legacy == null || !legacy.Contains(text.transform)) continue;
                if (!text.isActiveAndEnabled || string.IsNullOrWhiteSpace(text.text) || text.resizeTextForBestFit) continue;
                var box = preview.ScreenRect(text.rectTransform);
                var local = text.rectTransform.rect;
                if (local.width <= 0f || local.height <= 0f) continue;
                float k = box.width / local.width;
                float w = text.horizontalOverflow == HorizontalWrapMode.Wrap ? Mathf.Min(text.preferredWidth, local.width) : text.preferredWidth;
                float h = text.preferredHeight;
                bool truncated = text.verticalOverflow == VerticalWrapMode.Truncate && h > local.height + Tolerance;
                var used = new Rect(box.center.x - w * k / 2f, box.center.y - Mathf.Min(h, text.verticalOverflow == VerticalWrapMode.Truncate ? local.height : h) * k / 2f,
                    w * k, Mathf.Min(h, text.verticalOverflow == VerticalWrapMode.Truncate ? local.height : h) * k);
                Add(new Element(ScreenFitSetup.PathOf(text.transform), ElementKind.Text, box, used, text.transform, truncated));
            }
            foreach (var image in root.GetComponentsInChildren<Image>(false))
            {
                if (!image.isActiveAndEnabled || image.color.a <= 0f || image.sprite == null) continue;
                Add(new Element(ScreenFitSetup.PathOf(image.transform), ElementKind.Image, preview.ScreenRect(image.rectTransform), null, image.transform));
            }
            return list;
        }

        /// <summary>这个框把安全区整个盖住（容差内）。</summary>
        static bool CoversSafeArea(Rect rect, Rect safe) =>
            rect.xMin <= safe.xMin + Tolerance && rect.yMin <= safe.yMin + Tolerance && rect.xMax >= safe.xMax - Tolerance && rect.yMax >= safe.yMax - Tolerance;

        /// <summary>
        /// 滚动区域里的元素按视口（mask，像素）裁剪：完全在外面（或只露出容差以内）返回 null；露出一部分的，框和文字实际占的矩形都只留露出的部分（文字被截断的照样算截断）。
        /// </summary>
        public static Element? ClipToMask(Element e, Rect mask)
        {
            var rect = GameScreen.Intersect(e.Rect, mask);
            if (rect.width <= Tolerance || rect.height <= Tolerance) return null;
            Rect? content = null;
            if (e.Content.HasValue)
            {
                var used = GameScreen.Intersect(e.Content.Value, mask);
                if (used.width > Tolerance && used.height > Tolerance) content = used; // 字都被裁掉了就不查这段字
            }
            return new Element(e.Name, e.Kind, rect, content, e.Transform, e.Truncated);
        }

        /// <summary>
        /// 规则本身：能点的控件、文字在安全区里；能点的控件互相不重叠（父子除外；铺满安全区、画在下面的那一个也除外：点窗口外面关闭的那一层，
        /// elements 按画的先后排，前面的在下面；铺满的画在上面照样报，它会挡住下面的）；文字放得下；
        /// 图片要么完整在画面区域里、要么在那个方向上铺满。
        /// </summary>
        public static List<string> EvaluateArrangement(IReadOnlyList<Element> elements, Rect content, Rect safe)
        {
            var problems = new List<string>();
            var selectables = elements.Where(e => e.Kind == ElementKind.Selectable).ToList();
            foreach (var e in selectables)
                if (!Inside(e.Rect, safe)) problems.Add($"能点的 {e.Name} 超出安全区（{Format(e.Rect)}，安全区 {Format(safe)}）");
            for (int i = 0; i < selectables.Count; i++)
            for (int j = i + 1; j < selectables.Count; j++)
            {
                var a = selectables[i];
                var b = selectables[j];
                if (a.Transform != null && b.Transform != null && (a.Transform.IsChildOf(b.Transform) || b.Transform.IsChildOf(a.Transform))) continue;
                // a 在下面、铺满安全区：点窗口外面关闭的那一层，上面的控件本来就压在它上面。上面的 b 也铺满时 a 被整个盖住，照样报
                if (CoversSafeArea(a.Rect, safe) && !CoversSafeArea(b.Rect, safe)) continue;
                var overlap = GameScreen.Intersect(a.Rect, b.Rect);
                if (overlap.width > Tolerance && overlap.height > Tolerance) problems.Add($"能点的 {a.Name} 和 {b.Name} 重叠（{Format(overlap)}）");
            }
            foreach (var e in elements.Where(e => e.Kind == ElementKind.Text && e.Content.HasValue))
            {
                var used = e.Content.Value;
                if (!Inside(used, safe)) problems.Add($"文字 {e.Name} 超出安全区（{Format(used)}，安全区 {Format(safe)}）");
                if (used.width > e.Rect.width + Tolerance * 2 || used.height > e.Rect.height * TextHeightSlack + Tolerance * 2)
                    problems.Add($"文字 {e.Name} 放不下（字占 {used.width:F0}×{used.height:F0}，框 {e.Rect.width:F0}×{e.Rect.height:F0}）");
            }
            foreach (var e in elements.Where(e => e.Kind == ElementKind.Text && e.Truncated))
                problems.Add($"文字 {e.Name} 被截断了（有字没显示出来；开了自动缩小的是缩到下限还放不下）");
            foreach (var e in elements.Where(e => e.Kind == ElementKind.Image))
            {
                bool xOk = InsideRange(e.Rect.xMin, e.Rect.xMax, content.xMin, content.xMax) || Covers(e.Rect.xMin, e.Rect.xMax, content.xMin, content.xMax);
                bool yOk = InsideRange(e.Rect.yMin, e.Rect.yMax, content.yMin, content.yMax) || Covers(e.Rect.yMin, e.Rect.yMax, content.yMin, content.yMax);
                if (!xOk || !yOk) problems.Add($"图片 {e.Name} 被画面边缘裁掉一截（{Format(e.Rect)}，画面区域 {Format(content)}）");
            }
            return problems;
        }

        public static bool Inside(Rect inner, Rect outer) =>
            inner.xMin >= outer.xMin - Tolerance && inner.xMax <= outer.xMax + Tolerance && inner.yMin >= outer.yMin - Tolerance && inner.yMax <= outer.yMax + Tolerance;

        static bool InsideRange(float min, float max, float outerMin, float outerMax) => min >= outerMin - Tolerance && max <= outerMax + Tolerance;

        static bool Covers(float min, float max, float outerMin, float outerMax) => min <= outerMin + Tolerance && max >= outerMax - Tolerance;

        static string Format(Rect r) => $"{r.xMin:F0},{r.yMin:F0}–{r.xMax:F0},{r.yMax:F0}";

        // ---- 截图 ----

        /// <summary>
        /// 两种模式 × 每种上线的语言 × 设备表，每台设备一张总览（所有界面状态排成一行行），单张在子文件夹里。
        /// 代码设置的文字取那种语言里最长的那个"可能显示的 key"（最挤的样子）。返回总览张数。
        /// </summary>
        public static int RenderSheets(string folder)
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
            var cases = AllCases();
            var languages = TextTableCache.ShippedLanguages.Count > 0 && TextTableCache.Error == null ? TextTableCache.ShippedLanguages.ToList() : new List<string> { null };
            int sheets = 0;
            foreach (var mode in new[] { ScreenMode.Portrait, ScreenMode.Landscape })
            foreach (string language in languages)
            {
                string tag = language != null ? $"{mode}_{language}" : mode.ToString();
                var devices = UiLayoutPreview.DevicesFor(mode);
                var shots = new Dictionary<string, List<Texture2D>>();
                foreach (var device in devices) shots[device.Name] = new List<Texture2D>();
                foreach (var c in cases)
                {
                    var source = LoadSource(c, out var openedScene);
                    try
                    {
                        if (source == null) continue;
                        using (var preview = new UiLayoutPreview(source, mode, c.Setup))
                        {
                            if (language != null) ApplyLanguage(preview.Instance, c, language, -1);
                            foreach (var device in devices)
                            {
                                preview.Arrange(device);
                                var texture = preview.RenderTexture2D();
                                try
                                {
                                    File.WriteAllBytes(EnsureDir(Path.Combine(folder, tag, Safe(device.Name), Safe(c.Name) + ".png")), texture.EncodeToPNG());
                                    shots[device.Name].Add(Thumbnail(texture));
                                }
                                finally
                                {
                                    Object.DestroyImmediate(texture);
                                }
                            }
                        }
                    }
                    finally
                    {
                        if (openedScene.IsValid()) EditorSceneManager.CloseScene(openedScene, true);
                    }
                }
                foreach (var device in devices)
                {
                    var list = shots[device.Name];
                    if (list.Count == 0) continue; // 一个界面状态都没有（ExplicitCases 清空了、也没有界面预制体）
                    File.WriteAllBytes(EnsureDir(Path.Combine(folder, $"_{tag}_{Safe(device.Name)}.png")), Sheet(list, 4).EncodeToPNG());
                    foreach (var t in list) Object.DestroyImmediate(t);
                    sheets++;
                }
            }
            return sheets;
        }

        static string Safe(string name) => string.Concat(name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) || ch == ' ' ? '_' : ch));

        static string EnsureDir(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            return path;
        }

        /// <summary>缩小到长边不超过 480 的缩略图（拼总览用；原图很大，全留在内存里会占几个 GB）。</summary>
        static Texture2D Thumbnail(Texture2D source)
        {
            const int Cell = 480;
            float k = Mathf.Min(1f, Mathf.Min((float)Cell / source.width, (float)Cell / source.height));
            int w = Mathf.Max(1, Mathf.RoundToInt(source.width * k)), h = Mathf.Max(1, Mathf.RoundToInt(source.height * k));
            var previous = RenderTexture.active;
            var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            try
            {
                Graphics.Blit(source, rt);
                RenderTexture.active = rt;
                var thumb = new Texture2D(w, h, TextureFormat.RGBA32, false);
                thumb.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                thumb.Apply();
                return thumb;
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(rt);
            }
        }

        /// <summary>把同样大小的缩略图拼成一张（每行 columns 张）。</summary>
        static Texture2D Sheet(List<Texture2D> thumbs, int columns)
        {
            const int Gap = 12;
            int w = thumbs[0].width, h = thumbs[0].height;
            int rows = (thumbs.Count + columns - 1) / columns;
            var sheet = new Texture2D(columns * (w + Gap) + Gap, rows * (h + Gap) + Gap, TextureFormat.RGBA32, false);
            var fill = new Color32[sheet.width * sheet.height];
            for (int i = 0; i < fill.Length; i++) fill[i] = new Color32(64, 64, 64, 255);
            sheet.SetPixels32(fill);
            for (int i = 0; i < thumbs.Count; i++)
            {
                int col = i % columns, row = rows - 1 - i / columns;
                sheet.SetPixels(Gap + col * (w + Gap), Gap + row * (h + Gap), w, h, thumbs[i].GetPixels());
            }
            sheet.Apply();
            return sheet;
        }

        // ---- 收集 ----

        /// <summary>
        /// 要查的界面状态：明确列出的 + 每个界面（Assets/Prefabs 下带游戏画布或根节点是 UiPanel 的预制体，Test、ScreenFrame 除外）的默认状态。
        /// 登记过别的状态的界面，默认状态照样查（之前登记了任何一个状态就不再查默认状态，新界面只登记"最挤的样子"时默认状态漏查），
        /// 名字是"预制体名-default"；登记的状态里已经有默认状态（没有 Setup）的不再加。
        /// </summary>
        public static List<Case> AllCases()
        {
            var cases = ExplicitCases();
            var listed = new HashSet<string>(cases.Select(c => c.AssetPath));
            var hasDefault = new HashSet<string>(cases.Where(c => c.Setup == null && c.SceneRoot == null).Select(c => c.AssetPath));
            foreach (string path in AssetDatabase.FindAssets("t:Prefab", ScreenFitSetup.PrefabFolders).Select(AssetDatabase.GUIDToAssetPath).Distinct().OrderBy(p => p))
            {
                if (hasDefault.Contains(path) || IsTestPath(path)) continue;
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (prefab == null || prefab.GetComponentInChildren<ScreenFrame>(true) != null) continue;
                bool isUi = prefab.GetComponent<UiPanel>() != null || prefab.GetComponentsInChildren<Canvas>(true).Any(ScreenFitSetup.IsGameCanvas);
                string name = Path.GetFileNameWithoutExtension(path);
                if (isUi) cases.Add(new Case(listed.Contains(path) ? name + DefaultCaseSuffix : name, path));
            }
            return cases;
        }

        /// <summary>登记过别的状态的界面，它的默认状态的名字后缀。</summary>
        public const string DefaultCaseSuffix = "-default";

        static GameObject LoadSource(Case c, out Scene openedScene)
        {
            openedScene = default;
            if (c.SceneRoot == null) return AssetDatabase.LoadAssetAtPath<GameObject>(c.AssetPath);
            if (!File.Exists(c.AssetPath)) return null;
            var scene = OpenSceneIfNeeded(c.AssetPath, out bool opened);
            if (opened) openedScene = scene;
            return scene.GetRootGameObjects().FirstOrDefault(r => r.name == c.SceneRoot);
        }

        /// <summary>Assets/Prefabs、Assets/Scenes 下每个预制体、每个场景的根对象（场景叠加打开、看完关掉）。</summary>
        internal static void ForEachRoot(Action<GameObject, string> visit)
        {
            foreach (string path in AssetDatabase.FindAssets("t:Prefab", ScreenFitSetup.PrefabFolders).Select(AssetDatabase.GUIDToAssetPath).Distinct().OrderBy(p => p))
            {
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (prefab != null) visit(prefab, path);
            }
            foreach (string path in AssetDatabase.FindAssets("t:Scene", ScreenFitSetup.SceneFolders).Select(AssetDatabase.GUIDToAssetPath).Distinct().OrderBy(p => p))
            {
                var scene = OpenSceneIfNeeded(path, out bool opened);
                try
                {
                    foreach (var root in scene.GetRootGameObjects()) visit(root, path);
                }
                finally
                {
                    if (opened) EditorSceneManager.CloseScene(scene, true);
                }
            }
        }

        /// <summary>场景没打开就叠加打开（opened = true，看完要 CloseScene）；已经打开着的直接用。界面文字规矩也用。</summary>
        internal static Scene OpenSceneIfNeeded(string path, out bool opened)
        {
            var scene = SceneManager.GetSceneByPath(path);
            opened = !scene.IsValid() || !scene.isLoaded;
            return opened ? EditorSceneManager.OpenScene(path, OpenSceneMode.Additive) : scene;
        }

        /// <summary>是不是别的预制体的实例里的东西（预制体里嵌套的、场景里的预制体实例）：它们在自己的预制体里查。</summary>
        internal static bool IsInstancePart(GameObject go) => PrefabUtility.IsPartOfPrefabInstance(go);

        internal static bool IsTestPath(string path) => path.Contains("/Test/") || path.Contains("/Tests/");

        internal static bool CanOpenScenes(out string reason)
        {
            reason = null;
            if (EditorApplication.isPlayingOrWillChangePlaymode) reason = "先退出 Play";
            for (int i = 0; reason == null && i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (scene.isDirty) reason = $"场景 {scene.path} 有未保存的修改，先保存（要打开场景检查，查的是存盘的内容）";
            }
            return reason == null;
        }

        // ---- 摆内容用的小工具（按名字找，界面结构调整后不用改路径） ----

        public static Transform Find(GameObject root, string name) => Find(root.transform, name);

        public static Transform Find(Transform root, string name)
        {
            if (root.name == name) return root;
            foreach (Transform child in root)
            {
                var found = Find(child, name);
                if (found != null) return found;
            }
            return null;
        }

        static Transform Require(GameObject root, string name) => Find(root, name) ?? throw new ArgumentException($"{root.name} 下没有叫 {name} 的节点");

        /// <summary>parent 下只显示 child 这一个子节点。</summary>
        public static void ShowOnly(GameObject root, string parent, string child)
        {
            foreach (Transform t in Require(root, parent)) t.gameObject.SetActive(t.name == child);
        }

        public static void SetText(GameObject root, string name, string text)
        {
            var t = Require(root, name);
            if (t.TryGetComponent(out TMPro.TMP_Text tmp)) tmp.text = text;
            else if (t.TryGetComponent(out Text legacy)) legacy.text = text;
            else throw new ArgumentException($"{root.name} 的 {name} 上没有文字组件");
        }

        public static void SetActive(GameObject root, string name, bool active) => Require(root, name).gameObject.SetActive(active);

        /// <summary>
        /// 代码设的、不是文本 key 的文字（倒计时、数字）按给的这串字排：去掉它的 UiLocalizedText（不然按它列的 key 排），再设文字
        /// （签到按钮上的倒计时）。只在 Case 的 setup 里用（排布用的是预览的副本）。
        /// </summary>
        public static void SetCodeText(GameObject root, string name, string text)
        {
            var t = Require(root, name);
            if (t.TryGetComponent(out UiLocalizedText localized)) Object.DestroyImmediate(localized);
            SetText(root, name, text);
        }
    }

    /// <summary>
    /// 标在游戏自己的编辑器代码里一个无参数的静态方法上，方法返回 IEnumerable&lt;UiLayoutRules.Case&gt;：游戏的界面在界面适配检查里要摆出来查的状态
    /// （UiLayoutRules.ExplicitCases 收集；S-A1）。
    /// </summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class UiLayoutCasesAttribute : Attribute
    {
    }
}
