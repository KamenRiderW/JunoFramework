using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Core.Events;
using UnityEngine;

namespace JunoFramework.Game.Localization
{
    /// <summary>
    /// 文字的统一入口：按 key 取当前语言的文字，换语言时界面上的文字一起换。
    /// 玩家看得到的文字都经它取（见 docs/modules/tables-text-and-localization.md），文字来自文本表（Tables/Datas/Text.xlsx，表 Text.TbText）。
    /// - 代码里：GameText.Get(CommonTexts.Ok)、GameText.Format(key, ("level", 3))；key 是 TextKey 静态字段（出包前检查都在表里）。
    ///   界面上的固定文字挂 UiLocalizedText，不用写代码。从表格、服务器来的 key 用 GetByKey / FormatByKey。
    /// - 参数写成 {名字}（花括号本身写 {{ }}），值是数时按 invariant 格式（1200，不带千分位；要千分位自己先格式化成字符串）。
    ///  格式化不缓存结果，每次生成一个新字符串；一次格式化里不另外制造垃圾（拼字的缓冲整个程序共用一个、名字不截子串、整数自己写），
    ///   剩下的分配只有调用方的参数数组、数字装箱和结果字符串。
    /// - 语言：玩家选过的（玩家存档 JunoFramework.Language）→ 系统语言（SystemSettings 的对照表）→ 后备语言。SetLanguage 换语言，
    ///   挂 UiLocalizedText 的文字立刻刷新，并在 EventBus.Global 上发 LanguageChangedEvent（代码设置的文字自己刷新）。
    /// - 来源：表格读进来之前（Boot、第一次 Loading）只有随包的启动阶段文字（key 以 Boot. 开头，Bootstrap 调 InitBoot）；读进来以后用表里的
    ///  （读表代码在热更代码里，读完由 GameTables 调 SetTable 交过来）。
    ///   找文字的顺序：表里的当前语言 → 表里的后备语言 → 随包的当前语言 → 随包的后备语言 → key 本身。
    /// - 找不到（本地配置类问题，只打日志）：打一次 [Text] 错误（每个 key 一次），显示 key；当前语言的文字是空的，用后备语言、不打日志。
    /// 仅限主线程。开发者面板的 "Language" 显示 Describe()、切换语言（开发者切的不存档）。
    /// </summary>
    public static class GameText
    {
        /// <summary>玩家选的语言存在玩家存档的这个 key 里（玩家的设置，和音量一样）。</summary>
        public const string LanguagePrefsKey = "JunoFramework.Language";

        static string _language;
        static BootTextData _boot;
        static Dictionary<string, string> _bootCurrent, _bootFallback;
        static Dictionary<string, string> _tableCurrent, _tableFallback;
        static ITextTable _table;
        static bool _fromTables;
        static readonly HashSet<string> Reported = new HashSet<string>();

        /// <summary>拼字的缓冲：整个程序共用一个（只在主线程用），用完清空；容量超过 FillKeepChars 的用完不留。正在用时（嵌套）临时建一个。</summary>
        static StringBuilder _fillBuffer = new StringBuilder(FillInitialChars);
        static bool _fillBusy;
        const int FillInitialChars = 256;
        const int FillKeepChars = 4096;

        /// <summary>换了语言（界面控件 UiLocalizedText 用它刷新；业务代码订阅 EventBus.Global 上的 LanguageChangedEvent）。</summary>
        public static event Action LanguageChanged;

        /// <summary>当前语言（文本表的列名，如 zh、en）。</summary>
        public static string Language => _language ??= ChooseLanguage();

        /// <summary>上线的语言（SystemSettings），设置界面列出来给玩家选。</summary>
        public static IReadOnlyList<string> Languages => SystemSettings.Current.Languages;

        /// <summary>玩家自己选过的语言（存档里的）；没选过（跟着系统语言）时为 null。</summary>
        public static string SavedLanguage
        {
            get
            {
                string saved = PlayerPrefs.GetString(LanguagePrefsKey, "");
                return IsShipped(saved) ? saved : null;
            }
        }

        /// <summary>文字已经从表格里取了（表格读进来以后）；false 时只有随包的启动阶段文字。</summary>
        public static bool UsesTables => EnsureSource();

        /// <summary>代码里的 key 取当前语言的文字。</summary>
        public static string Get(TextKey key) => GetByKey(key.Key);

        /// <summary>代码里的 key 取文字并填参数：GameText.Format(GrowthTexts.LevelUp, ("level", 3))。</summary>
        public static string Format(TextKey key, params (string Name, object Value)[] args) => FormatByKey(key.Key, args);

        /// <summary>从表格、服务器来的 key（字符串）取文字。</summary>
        public static string GetByKey(string key)
        {
            if (TryFind(key, out string text)) return Unescape(text);
            ReportMissing(key);
            return key ?? "";
        }

        /// <summary>从表格、服务器来的 key 取文字并填参数。</summary>
        public static string FormatByKey(string key, params (string Name, object Value)[] args)
        {
            if (!TryFind(key, out string text))
            {
                ReportMissing(key);
                return key ?? "";
            }
            var lookup = new ArrayArgs(args);
            return Fill(key, text, ref lookup);
        }

        /// <summary>服务器发来的"文本 key + 带名字的参数"取文字。</summary>
        public static string FormatByKey(string key, IReadOnlyDictionary<string, object> args)
        {
            if (!TryFind(key, out string text))
            {
                ReportMissing(key);
                return key ?? "";
            }
            var lookup = new DictionaryArgs(args);
            return Fill(key, text, ref lookup);
        }

        /// <summary>有没有这个 key（当前能用的来源里；不打日志）。</summary>
        public static bool Has(string key) => TryFind(key, out _);

        /// <summary>
        /// 换语言（要是上线的语言）。save = true 时存进玩家存档（设置界面用）；开发者面板、测试切的不存（开发者设置不持久化）。
        /// 换了以后挂 UiLocalizedText 的文字立刻刷新，发 LanguageChangedEvent。返回是否换成了（不是上线的语言时打错误、不换）。
        /// 先读 previous 再写存档：写存档会改掉"当前语言"的来源。语言还没定过时（启动阶段直接调）即使和选出来的一样也要重建、发事件。
        /// </summary>
        public static bool SetLanguage(string language, bool save = true)
        {
            if (!IsShipped(language))
            {
                GameLog.Error($"[Text] '{language}' is not a shipped language ({string.Join(", ", Languages)}); not switching.");
                return false;
            }
            bool wasUnset = _language == null;
            string previous = Language;
            if (save)
            {
                PlayerPrefs.SetString(LanguagePrefsKey, language);
                PlayerPrefs.Save();
            }
            if (!wasUnset && previous == language) return true;
            _language = language;
            Rebuild();
            GameLog.Info($"[Text] Language: {previous} -> {language}{(save ? " (saved)" : "")}.");
            LanguageChanged?.Invoke();
            EventBus.Global.Publish(new LanguageChangedEvent(language, previous));
            return true;
        }

        /// <summary>
        /// Bootstrap 第一次启动时调（SystemSettings 应用之后）：按存档 / 系统语言选语言，读随包的启动阶段文字（BootTexts.json）。
        /// 没配文件是本地配置问题：打错误，启动阶段的文字显示成 key。
        /// </summary>
        public static void InitBoot(TextAsset bootTexts)
        {
            _language = null;
            _boot = null;
            if (bootTexts == null) GameLog.Error("[Text] Bootstrap has no BootTexts asset; boot texts show as keys. Assign Assets/Data/Text/BootTexts.json in the Boot scene.");
            else
            {
                try
                {
                    _boot = JsonUtility.FromJson<BootTextData>(bootTexts.text);
                }
                catch (Exception e)
                {
                    GameLog.Error($"[Text] BootTexts could not be read ({e.Message}); boot texts show as keys.");
                }
            }
            Rebuild();
            GameLog.Info($"[Text] Language {Language} ({(SavedLanguage != null ? "saved" : $"system language {Application.systemLanguage}")}); " +
                         $"{_boot?.rows?.Length ?? 0} boot text(s).");
        }

        /// <summary>
        /// 表格读进来以后由 GameTables 调：交过来文本表，下一次取文字时换成表里的。null = 回到只有启动阶段文字。
        /// </summary>
        public static void SetTable(ITextTable table)
        {
            _table = table;
            _fromTables = false;
            if (table == null) Rebuild();
        }

        /// <summary>开发者面板显示的说明：语言、来源、条数、找不到的 key。</summary>
        public static string Describe()
        {
            EnsureSource();
            var sb = new StringBuilder();
            sb.AppendLine($"Language: {Language} (shipped: {string.Join(", ", Languages)}; fallback {SystemSettings.Current.FallbackLanguage}; " +
                          $"{(SavedLanguage != null ? $"saved {SavedLanguage}" : $"not saved, system language {Application.systemLanguage}")})");
            sb.AppendLine(_fromTables
                ? $"Source: table {_table.Name} ({_tableCurrent?.Count ?? 0} text(s) in {Language}, {_table.RowCount} row(s), columns {string.Join(", ", _table.Languages)})"
                : $"Source: boot texts only ({_bootCurrent?.Count ?? 0}); the tables are not loaded yet");
            if (Reported.Count > 0) sb.AppendLine($"Missing ({Reported.Count}): {string.Join(", ", Reported.Take(20))}{(Reported.Count > 20 ? ", ..." : "")}");
            return sb.ToString().TrimEnd();
        }

        // ---- 内部 ----

        static string ChooseLanguage()
        {
            string saved = SavedLanguage;
            if (saved != null) return saved;
            var settings = SystemSettings.Current;
            string system = settings.LanguageFor(Application.systemLanguage);
            if (IsShipped(system)) return system;
            if (IsShipped(settings.FallbackLanguage)) return settings.FallbackLanguage;
            return settings.Languages.Count > 0 ? settings.Languages[0] : "";
        }

        static bool IsShipped(string language) => !string.IsNullOrEmpty(language) && Languages.Contains(language);

        static string Fallback => SystemSettings.Current.FallbackLanguage;

        /// <summary>表格读进来以后第一次用时换成表里的文字。返回现在是不是用表里的。</summary>
        static bool EnsureSource()
        {
            if (!_fromTables && _table != null) Rebuild();
            return _fromTables;
        }

        static void Rebuild()
        {
            string language = Language;
            _bootCurrent = BootFor(language);
            _bootFallback = language == Fallback ? null : BootFor(Fallback);
            _fromTables = _table != null;
            if (!_fromTables)
            {
                _tableCurrent = _tableFallback = null;
                return;
            }
            _tableCurrent = _table.Build(language);
            if (_tableCurrent == null) GameLog.Error($"[Text] The text table has no column '{language}' (columns: {string.Join(", ", _table.Languages)}).");
            _tableFallback = language == Fallback ? null : _table.Build(Fallback);
        }

        static Dictionary<string, string> BootFor(string language)
        {
            if (_boot?.languages == null || _boot.rows == null) return null;
            int column = Array.IndexOf(_boot.languages, language);
            if (column < 0) return null;
            var map = new Dictionary<string, string>(_boot.rows.Length);
            foreach (var row in _boot.rows)
                if (row?.texts != null && column < row.texts.Length && !string.IsNullOrEmpty(row.texts[column])) map[row.key] = row.texts[column];
            return map;
        }

        static bool TryFind(string key, out string text)
        {
            text = null;
            if (string.IsNullOrEmpty(key)) return false;
            EnsureSource();
            if (_language == null) Rebuild();
            return _tableCurrent != null && _tableCurrent.TryGetValue(key, out text)
                   || _tableFallback != null && _tableFallback.TryGetValue(key, out text)
                   || _bootCurrent != null && _bootCurrent.TryGetValue(key, out text)
                   || _bootFallback != null && _bootFallback.TryGetValue(key, out text);
        }

        static void ReportMissing(string key)
        {
            if (!Reported.Add(key ?? "")) return;
            GameLog.Error(string.IsNullOrEmpty(key)
                ? "[Text] An empty text key was used."
                : _fromTables
                    ? $"[Text] No text '{key}' in the text table (language {Language}); showing the key."
                    : $"[Text] No text '{key}' yet: the tables are not loaded, only boot texts (keys starting with {BootTextData.KeyPrefix}) can be used now; showing the key.");
        }

        /// <summary>没有参数的文字：只把 {{ }} 换回花括号。</summary>
        static string Unescape(string text) => text.IndexOf('{') < 0 && text.IndexOf('}') < 0 ? text : text.Replace("{{", "{").Replace("}}", "}");

        /// <summary>按名字找参数的值。name 是 text 里 [start, start + length) 那一段（不截子串）。</summary>
        interface IFillArgs
        {
            bool TryGet(string text, int start, int length, out object value);
        }

        /// <summary>代码传的参数数组：按顺序找第一个名字一样的（逐字比，不截子串）。</summary>
        readonly struct ArrayArgs : IFillArgs
        {
            readonly (string Name, object Value)[] _args;

            public ArrayArgs((string Name, object Value)[] args) => _args = args;

            public bool TryGet(string text, int start, int length, out object value)
            {
                if (_args != null)
                    foreach (var arg in _args)
                        if (arg.Name != null && arg.Name.Length == length && string.CompareOrdinal(text, start, arg.Name, 0, length) == 0)
                        {
                            value = arg.Value;
                            return true;
                        }
                value = null;
                return false;
            }
        }

        /// <summary>服务器发来的带名字的参数：查字典要字符串 key，这里截一次子串（这条路不频繁）。</summary>
        readonly struct DictionaryArgs : IFillArgs
        {
            readonly IReadOnlyDictionary<string, object> _args;

            public DictionaryArgs(IReadOnlyDictionary<string, object> args) => _args = args;

            public bool TryGet(string text, int start, int length, out object value)
            {
                if (_args != null && _args.TryGetValue(text.Substring(start, length), out value)) return true;
                value = null;
                return false;
            }
        }

        /// <summary>
        /// 填参数：{name} 换成值（找不到的参数原样留着，打一次错误）；{{ }} 换回花括号。整数（按确切类型）自己一位一位写，
        /// 其他 IFormattable（枚举、浮点数……）照旧 ToString(null, Invariant)，其余 ToString()。拼字用共用的缓冲（见 _fillBuffer）。
        /// </summary>
        static string Fill<TArgs>(string key, string text, ref TArgs args) where TArgs : struct, IFillArgs
        {
            if (text.IndexOf('{') < 0 && text.IndexOf('}') < 0) return text;
            bool shared = !_fillBusy; // 嵌套：参数的 ToString、报错日志的处理函数里又调了 GameText
            var sb = shared ? _fillBuffer : new StringBuilder(text.Length + 16);
            if (shared) _fillBusy = true;
            try
            {
                sb.Clear();
                sb.EnsureCapacity(text.Length + 16); // 先留够，保持一整块（分了块的再 Clear 会重新分配）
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
                    int start = i + 1, length = end - i - 1;
                    if (args.TryGet(text, start, length, out object value)) AppendValue(sb, value);
                    else
                    {
                        sb.Append(text, i, end - i + 1);
                        string name = text.Substring(start, length);
                        if (Reported.Add(key + "{" + name + "}")) GameLog.Error($"[Text] '{key}' needs the argument '{name}', which was not given.");
                    }
                    i = end;
                }
                return sb.ToString();
            }
            finally
            {
                if (shared)
                {
                    if (sb.Capacity > FillKeepChars) _fillBuffer = new StringBuilder(FillInitialChars);
                    else sb.Clear();
                    _fillBusy = false;
                }
            }
        }

        static void AppendValue(StringBuilder sb, object value)
        {
            switch (value)
            {
                case null:
                    return;
                case string s:
                    sb.Append(s);
                    return;
                case int v:
                    AppendInteger(sb, v);
                    return;
                case long v:
                    AppendInteger(sb, v);
                    return;
                case short v:
                    AppendInteger(sb, v);
                    return;
                case sbyte v:
                    AppendInteger(sb, v);
                    return;
                case byte v:
                    AppendUnsigned(sb, v);
                    return;
                case ushort v:
                    AppendUnsigned(sb, v);
                    return;
                case uint v:
                    AppendUnsigned(sb, v);
                    return;
                case ulong v:
                    AppendUnsigned(sb, v);
                    return;
                case IFormattable f:
                    sb.Append(f.ToString(null, CultureInfo.InvariantCulture)); // 枚举照旧输出名字
                    return;
                default:
                    sb.Append(value.ToString());
                    return;
            }
        }

        /// <summary>和 invariant 格式一样：负数前面一个 '-'，没有千位分隔。</summary>
        static void AppendInteger(StringBuilder sb, long value)
        {
            if (value >= 0)
            {
                AppendUnsigned(sb, (ulong)value);
                return;
            }
            sb.Append('-');
            AppendUnsigned(sb, value == long.MinValue ? 9223372036854775808UL : (ulong)-value);
        }

        static void AppendUnsigned(StringBuilder sb, ulong value)
        {
            int first = sb.Length;
            do
            {
                sb.Append((char)('0' + (int)(value % 10)));
                value /= 10;
            } while (value != 0);
            for (int i = first, j = sb.Length - 1; i < j; i++, j--) // 倒着写出来的，翻过来
            {
                char t = sb[i];
                sb[i] = sb[j];
                sb[j] = t;
            }
        }

        // 每次进入 Play 前回到初始状态（也兼容关闭 Domain Reload 时静态数据跨 Play 保留）。
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad()
        {
            _language = null;
            _boot = null;
            _bootCurrent = _bootFallback = _tableCurrent = _tableFallback = null;
            _table = null;
            _fromTables = false;
            Reported.Clear();
            LanguageChanged = null;
            _fillBuffer = new StringBuilder(FillInitialChars);
            _fillBusy = false;
        }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        /// <summary>测试用：忘掉"已经报过的 key"。</summary>
        public static void DevResetReported() => Reported.Clear();

        /// <summary>测试用：找不到过的 key（每个只记一次）。</summary>
        public static IReadOnlyCollection<string> DevReported => Reported;

        /// <summary>测试用：不查表，直接按这段模板填参数（和 Format 同一段代码；缺参数照样报，key 记成 "Dev.Template"）。</summary>
        public static string DevFormatTemplate(string template, params (string Name, object Value)[] args)
        {
            var lookup = new ArrayArgs(args);
            return Fill("Dev.Template", template ?? "", ref lookup);
        }
#endif
    }

    /// <summary>换了语言（GameText.SetLanguage）。代码设置的文字（不是挂 UiLocalizedText 的）订阅它刷新。</summary>
    public sealed class LanguageChangedEvent
    {
        public LanguageChangedEvent(string language, string previous)
        {
            Language = language;
            Previous = previous;
        }

        public string Language { get; }
        public string Previous { get; }

        public override string ToString() => $"LanguageChanged({Previous} -> {Language})";
    }
}
