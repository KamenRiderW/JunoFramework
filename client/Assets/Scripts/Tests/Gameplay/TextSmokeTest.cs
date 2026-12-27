using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Events;
using JunoFramework.Game;
using JunoFramework.Game.Hot;
using JunoFramework.Game.Localization;
using JunoFramework.Game.UI.Controls;
using JunoFramework.Generated;
using JunoFramework.Gameplay.Growth;
using JunoFramework.Gameplay.Main;
using TMPro;
using Unity.Profiling;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 Text 组：测多语言的取文字和格式化、缺 key 的处理、换语言后文字跟着变、文字放不下的警告。
    /// Run Smoke Tests 时排在声音之后、屏幕之前（在主场景；不在时先进主场景）。冒烟测试整体用英文跑（SmokeTestRunner 切的），这里切到别的语言后换回来：
    /// - 设置：上线的语言、后备语言、系统语言对照（简体、繁体中文 → zh，其他 → 后备语言）；文字从表里取，启动阶段的文字也在。
    /// - 取文字：Get、Format（数按 invariant 格式）、服务器那样的"key + 带名字的参数"；格式化的边界（花括号、名字、各种数、抛异常和嵌套的参数）、
    ///  格式化只分配结果字符串。
    /// - 找不到：缺 key 显示 key、缺参数原样留着、不是上线的语言不换，各打一次 [Text] 错误，同样的再来不重复打（预期 3 条）。
    /// - 换语言：发 LanguageChangedEvent、取到的文字跟着变、不存档；挂 UiLocalizedText 的文字（Set 的 key 和参数、SetRaw 的不翻译）跟着刷新。
    /// - 放不下：故意放一段很长的文字进很小的框，下一帧打一条 [UI] Text overflow 警告（预期 1 条），放得下的不报。
    /// - 两种语言各把主界面、成长窗口、占位窗口、确认框打开一遍：文字是那种语言的，没有溢出警告（有的话冒烟测试会算成意外警告）。
    /// 所有平台都是 30 项 PASS。结果看 Console 里的 [TextSmokeTest] 日志。
    /// </summary>
    public class TextSmokeTest : MonoBehaviour
    {
        const string Tag = "[TextSmokeTest]";

        static readonly TextKey Ok = new TextKey("Common.Ok");
        static readonly TextKey LevelUp = new TextKey("Growth.LevelUp");
        static readonly TextKey QuitMessage = new TextKey("Common.QuitMessage");

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            string before = GameText.Language;
            try
            {
                Settings();
                Formatting();
                FormattingEdges();
                FormattingNoGarbage();
                Missing();
                Switching();
                await ComponentRefresh();
                await Overflow();
                await MainScreens();
                Debug.Log($"{Tag} DONE");
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: unexpected exception {e}");
            }
            finally
            {
                GameText.SetLanguage(before, false);
                Destroy(gameObject);
            }
        }

        static void Settings()
        {
            Debug.Log($"{Tag} -- Settings (system language {Application.systemLanguage}, saved {GameText.SavedLanguage ?? "none"})");
            var settings = SystemSettings.Current;
            Check(GameText.Languages.SequenceEqual(new[] { "zh", "en" }) && settings.FallbackLanguage == "en",
                $"shipped languages {string.Join(", ", GameText.Languages)}, fallback {settings.FallbackLanguage}");
            Check(settings.LanguageFor(SystemLanguage.ChineseSimplified) == "zh" && settings.LanguageFor(SystemLanguage.ChineseTraditional) == "zh"
                  && settings.LanguageFor(SystemLanguage.Japanese) == "en" && settings.LanguageFor(SystemLanguage.English) == "en",
                "system language mapping: Chinese (simplified, traditional) -> zh, others -> the fallback language");
            Check(GameText.UsesTables && GameText.Describe().Contains("Text.TbText") && TextColumns.Languages.Contains("zh") && TextColumns.Languages.Contains("en"),
                "texts come from the text table once the tables are loaded");
            Check(GameText.Has("Boot.Retry") && GameText.Has("Login.Title") && !GameText.Has("Smoke.Missing"), "Has: boot texts and table texts, not unknown keys");
        }

        static void Formatting()
        {
            Debug.Log($"{Tag} -- Formatting (language {GameText.Language})");
            Check(GameText.Get(Ok) == "OK" && GameText.Format(LevelUp, ("level", 3)) == "Level up! Lv.3",
                $"Get and Format in English ('{GameText.Get(Ok)}', '{GameText.Format(LevelUp, ("level", 3))}')");
            Check(GameText.Format(LevelUp, ("level", 12345)) == "Level up! Lv.12345", "numbers use the invariant format (no thousands separator unless the caller formats them)");
            var server = new Dictionary<string, object> { ["price"] = "90", ["exp"] = 100 };
            Check(GameText.FormatByKey("Growth.BuyMessage", server) == "Spend 90 gold for 100 EXP?",
                $"a server message: text key + named arguments ('{GameText.FormatByKey("Growth.BuyMessage", server)}')");
        }

        /// <summary>
        /// 格式化的边界（改了 Fill 的实现，这里锁住输出）：花括号的几种写法、名字前缀相同的参数、参数在开头和结尾、各种整数、枚举、
        /// 浮点数、null；参数的 ToString 抛异常以后下一次照样对；参数的 ToString 里又调 GameText（嵌套）。都给了参数，不打 [Text] 错误。5 项。
        /// </summary>
        static void FormattingEdges()
        {
            Debug.Log($"{Tag} -- FormattingEdges");
            string braces = GameText.DevFormatTemplate("{{x}} {a{b} {} } { end", ("a{b", 1), ("", 2));
            Check(braces == "{x} 1 2 } { end", $"escaped braces, a name with '{{' in it, an empty name, a lone '}}' and a lone '{{' ('{braces}')");
            string names = GameText.DevFormatTemplate("{v}:{score}/{scoreMax}:{v}", ("scoreMax", 10), ("score", 3), ("v", 7));
            Check(names == "7:3/10:7", $"names that share a prefix, arguments at the start and the end ('{names}')");
            string numbers = GameText.DevFormatTemplate("{a}|{b}|{c}|{d}|{e}|{f}|{g}|{h}|{i}|{j}|{k}",
                ("a", -5), ("b", 9000000000L), ("c", int.MinValue), ("d", ulong.MaxValue), ("e", (short)-3), ("f", (byte)200), ("g", 0),
                ("h", DayOfWeek.Monday), ("i", 1.5f), ("j", null), ("k", "x"));
            Check(numbers == "-5|9000000000|-2147483648|18446744073709551615|-3|200|0|Monday|1.5||x",
                $"integers of every size (invariant, no separators), enums as names, floats, null and strings ('{numbers}')");
            bool threw = false;
            try
            {
                GameText.DevFormatTemplate("{x}", ("x", new ThrowingValue()));
            }
            catch (InvalidOperationException)
            {
                threw = true;
            }
            string afterThrow = GameText.Format(LevelUp, ("level", 4));
            Check(threw && afterThrow == "Level up! Lv.4", $"an argument whose ToString throws: the exception goes to the caller and the next Format is fine ('{afterThrow}')");
            string nested = GameText.DevFormatTemplate("[{x}] {y}", ("x", new NestedValue()), ("y", 5));
            Check(nested == "[Level up! Lv.2] 5", $"an argument whose ToString calls GameText itself ('{nested}')");
        }

        /// <summary>
        /// 格式化不另外制造垃圾：同一个参数数组调 FormatCalls 次，平均每次不超过同一环境里同样长度的一个字符串 + 16 字节
        /// （剩下的只该是结果字符串；量法同 ObservableSmokeTest.NoAllocations，别的线程恰好分配时最多试三遍）。1 项。
        /// </summary>
        static void FormattingNoGarbage()
        {
            Debug.Log($"{Tag} -- FormattingNoGarbage");
            const int FormatCalls = 1000;
            var args = new (string Name, object Value)[] { ("level", 3) };
            string sample = GameText.Format(LevelUp, args);
            for (int i = 0; i < 10; i++) GameText.Format(LevelUp, args); // 先跑热
            using var recorder = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            long format = long.MaxValue, control = long.MaxValue;
            string keep = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                long before = recorder.CurrentValue;
                for (int i = 0; i < FormatCalls; i++) keep = GameText.Format(LevelUp, args);
                format = Math.Min(format, recorder.CurrentValue - before);
                before = recorder.CurrentValue;
                for (int i = 0; i < FormatCalls; i++) keep = new string('x', sample.Length);
                control = Math.Min(control, recorder.CurrentValue - before);
            }
            GC.KeepAlive(keep);
            double perFormat = format / (double)FormatCalls, perString = control / (double)FormatCalls;
            Check(recorder.Valid && control > 0 && perFormat <= perString + 16,
                $"Format allocates only its result: {perFormat:F1} bytes a call, a {sample.Length}-character string is {perString:F1} bytes here");
        }

        sealed class ThrowingValue
        {
            public override string ToString() => throw new InvalidOperationException("test: ToString throws");
        }

        sealed class NestedValue
        {
            public override string ToString() => GameText.Format(LevelUp, ("level", 2));
        }

        static void Missing()
        {
            Debug.Log($"{Tag} -- Missing");
            int before = GameText.DevReported.Count;
            string missing = GameText.GetByKey("Smoke.MissingKey");
            int afterFirst = GameText.DevReported.Count;
            GameText.GetByKey("Smoke.MissingKey");
            Check(missing == "Smoke.MissingKey" && afterFirst == before + 1 && GameText.DevReported.Count == afterFirst,
                "a missing key shows the key and is reported once ([Text] error)");
            string noArg = GameText.FormatByKey("Growth.LevelUp");
            int afterArg = GameText.DevReported.Count;
            GameText.FormatByKey("Growth.LevelUp");
            Check(noArg == "Level up! Lv.{level}" && afterArg == afterFirst + 1 && GameText.DevReported.Count == afterArg,
                $"a missing argument stays as {{level}} and is reported once ('{noArg}')");
            Check(!GameText.SetLanguage("fr", false) && GameText.Language == "en", "a language that is not shipped is refused ([Text] error)");
        }

        static void Switching()
        {
            Debug.Log($"{Tag} -- Switching");
            string saved = GameText.SavedLanguage;
            bool restart = SwitchBeforeLanguageIsChosen();
            var events = new List<LanguageChangedEvent>();
            using (EventBus.Global.Subscribe<LanguageChangedEvent>(events.Add))
            {
                bool switched = GameText.SetLanguage("zh", false);
                bool again = GameText.SetLanguage("zh", false);
                Check(restart && switched && again && events.Count == 1 && events[0].Language == "zh" && events[0].Previous == "en",
                    $"switching publishes LanguageChangedEvent once ({events.Count} event(s)); switching to the same language does nothing; " +
                    $"a first switch before the language was chosen still rebuilds and publishes");
                Check(GameText.Get(Ok) == "确定" && GameText.Format(LevelUp, ("level", 3)) == "升级了！Lv.3", $"texts follow the language ('{GameText.Get(Ok)}')");
                Check(GameText.SavedLanguage == saved, "a switch with save = false does not touch the player's saved language");
                GameText.SetLanguage("en", false);
                Check(events.Count == 2 && GameText.Get(Ok) == "OK", "switching back");
            }
        }

        /// <summary>
        /// 语言还没定过（_language == null）时 SetLanguage(save: true) 先读 previous 再写存档，仍重建文字、发事件。
        /// 存档先设成当前语言，让 previous 解析成确定的值（不然 _language 为 null 时按系统语言选，Previous 会随机器变）；
        /// 先写存档的旧实现会把 previous 读成新值、提前返回，文字仍是旧语言的缓存。PlayerPrefs 和 _language 都备份/还原。
        /// 结果合在 Switching 的第一项检查里（不另加一项）。
        /// </summary>
        static bool SwitchBeforeLanguageIsChosen()
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            var languageField = typeof(GameText).GetField("_language", flags);
            var rebuild = typeof(GameText).GetMethod("Rebuild", flags);
            bool hadSaved = PlayerPrefs.HasKey(GameText.LanguagePrefsKey);
            string savedBefore = PlayerPrefs.GetString(GameText.LanguagePrefsKey, "");
            string before = GameText.Language;
            string other = before == "zh" ? "en" : "zh";
            var events = new List<LanguageChangedEvent>();
            try
            {
                PlayerPrefs.SetString(GameText.LanguagePrefsKey, before);
                PlayerPrefs.Save();
                languageField.SetValue(null, null);
                using (EventBus.Global.Subscribe<LanguageChangedEvent>(events.Add))
                    GameText.SetLanguage(other, true);
                return events.Count == 1 && events[0].Previous == before && events[0].Language == other && GameText.Language == other
                       && GameText.SavedLanguage == other && GameText.Get(Ok) == (other == "zh" ? "确定" : "OK");
            }
            finally
            {
                if (hadSaved) PlayerPrefs.SetString(GameText.LanguagePrefsKey, savedBefore);
                else PlayerPrefs.DeleteKey(GameText.LanguagePrefsKey);
                PlayerPrefs.Save();
                languageField.SetValue(null, before);
                rebuild.Invoke(null, null);
            }
        }

        static async UniTask ComponentRefresh()
        {
            Debug.Log($"{Tag} -- ComponentRefresh");
            var (text, localized) = CreateText("SmokeLocalizedText", new Vector2(600f, 80f));
            try
            {
                localized.Set(Ok);
                bool en = text.text == "OK";
                GameText.SetLanguage("zh", false);
                Check(en && text.text == "确定", "UiLocalizedText.Set shows the key's text and refreshes when the language changes");
                localized.Set(LevelUp, ("level", 5));
                bool zh = text.text == "升级了！Lv.5";
                GameText.SetLanguage("en", false);
                Check(zh && text.text == "Level up! Lv.5", $"the arguments are kept for the refresh ('{text.text}')");
                localized.SetRaw("player_name");
                GameText.SetLanguage("zh", false);
                Check(text.text == "player_name", "SetRaw text is not translated");
                GameText.SetLanguage("en", false);
                localized.gameObject.SetActive(false);
                localized.Set(Ok);
                GameText.SetLanguage("zh", false);
                localized.gameObject.SetActive(true);
                Check(text.text == "确定", "a disabled text picks up the language when it is enabled again");
                GameText.SetLanguage("en", false);
                await UniTask.NextFrame();
            }
            finally
            {
                Destroy(text.transform.parent.gameObject);
            }
        }

        static async UniTask Overflow()
        {
            Debug.Log($"{Tag} -- Overflow");
            var (small, smallText) = CreateText("SmokeOverflowSmall", new Vector2(40f, 20f));
            var (wide, wideText) = CreateText("SmokeOverflowWide", new Vector2(600f, 80f));
            try
            {
                int before = UiTextOverflowCheck.ReportedTexts.Count;
                smallText.Set(QuitMessage);
                wideText.Set(Ok);
                await UniTask.NextFrame();
                await UniTask.NextFrame();
                await UniTask.NextFrame();
                Check(UiTextOverflowCheck.Problem(small) != null && UiTextOverflowCheck.Problem(wide) == null,
                    $"the overflow rule: a long text in a tiny box does not fit ({UiTextOverflowCheck.Problem(small)}), OK in a wide box fits");
                Check(UiTextOverflowCheck.ReportedTexts.Count == before + 1 && UiTextOverflowCheck.ReportedTexts.Any(t => t.Contains("SmokeOverflowSmall")),
                    "a text that does not fit is reported once in the next frame ([UI] Text overflow warning)");
            }
            finally
            {
                Destroy(small.transform.parent.gameObject);
                Destroy(wide.transform.parent.gameObject);
            }
        }

        /// <summary>两种语言各把主界面、成长窗口、占位窗口、确认框打开一遍。</summary>
        static async UniTask MainScreens()
        {
            Debug.Log($"{Tag} -- MainScreens");
            if (!(Services.Scenes.CurrentEntry is MainEntry)) await GameFlow.EnterMainAsync();
            var main = Services.Scenes.CurrentEntry as MainEntry;
            Check(main != null && main.Hud != null, "in the main scene");
            if (main == null || main.Hud == null) return;
            int overflowBefore = UiTextOverflowCheck.ReportedTexts.Count;
            foreach (string language in new[] { "zh", "en" })
            {
                GameText.SetLanguage(language, false);
                await UniTask.NextFrame();
                var entry = new TextKey("Main.EntryGrowth");
                bool button = main.Hud.FindButton(GameText.Get(entry)) != null && main.Hud.FindButton(GameText.GetByKey("Main.EntryTargetPractice")) != null;
                var growth = await Services.Ui.OpenAsync<GrowthWindow>(AssetKeys.UI_GrowthWindow, entry);
                var placeholder = await Services.Ui.OpenAsync<PlaceholderPanel>(AssetKeys.UI_PlaceholderPanel, new TextKey("Main.EntryGrowthB"));
                var confirm = Services.Ui.ConfirmAsync(GameFlow.QuitTitle, GameFlow.QuitMessage, GameFlow.QuitButton, GameFlow.QuitCancelButton);
                for (int i = 0; i < 4; i++) await UniTask.NextFrame();
                var popup = Services.Ui.Find(AssetKeys.UI_ConfirmPopup) as Game.UI.ConfirmPopup;
                Check(button && growth != null && growth.TitleText == GameText.Get(entry) && placeholder != null && placeholder.Title == GameText.GetByKey("Main.EntryGrowthB")
                      && popup != null && popup.TitleText == GameText.GetByKey("Common.QuitTitle") && popup.OkButton.GetComponentInChildren<TMP_Text>(true).text == GameText.GetByKey("Common.Quit"),
                    $"{language}: the main screen, the growth window, a placeholder window and a confirm popup show {language} texts ('{growth?.TitleText}', '{popup?.TitleText}')");
                popup?.Close();
                await confirm;
                placeholder?.Close();
                growth?.Close();
                await UniTask.NextFrame();
            }
            Check(UiTextOverflowCheck.ReportedTexts.Count == overflowBefore, $"no text overflow on those screens in either language ({UiTextOverflowCheck.ReportedTexts.Count - overflowBefore} new)");
        }

        /// <summary>在一块临时画布上建一段挂 UiLocalizedText 的文字（字体用主界面上现成的）。</summary>
        static (TMP_Text Text, UiLocalizedText Localized) CreateText(string name, Vector2 size)
        {
            var canvas = new GameObject(name + "Canvas", typeof(RectTransform), typeof(Canvas));
            canvas.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;
            var go = new GameObject(name, typeof(RectTransform));
            go.SetActive(false); // 先设好字体再启用：没有字体时 TextMeshPro 启用会找默认字体、打警告
            go.transform.SetParent(canvas.transform, false);
            ((RectTransform)go.transform).sizeDelta = size;
            var text = go.AddComponent<TextMeshProUGUI>();
            var font = FindObjectsByType<TMP_Text>(FindObjectsSortMode.None).Select(t => t.font).FirstOrDefault(f => f != null);
            if (font != null) text.font = font;
            text.fontSize = 24f;
            text.enableWordWrapping = true;
            var localized = go.AddComponent<UiLocalizedText>();
            go.SetActive(true);
            return (text, localized);
        }

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);
    }
}
