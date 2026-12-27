using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using JunoFramework.Game.Localization;
using JunoFramework.Game.Tables;
using JunoFramework.Generated;
using UnityEditor;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 编辑器里读文本表：读转换好的文本表数据，文件改了自动重读，给 Inspector 和检查用。
    /// 读的是转换好的 Assets/Data/Tables/text_tbtext.bytes，和游戏里读的是同一份。
    /// Inspector 的 key 下拉、预览文字、出包前的文本 key 检查和排版检查用它。
    /// </summary>
    public static class TextTableCache
    {
        public const string DataPath = AssetConventions.TableDataFolder + "/text_tbtext.bytes";
        const string PreviewLanguageKey = "JunoFramework.TextPreviewLanguage";

        static DateTime _stamp;
        static Dictionary<string, Dictionary<string, string>> _byLanguage = new Dictionary<string, Dictionary<string, string>>();
        static List<string> _keys = new List<string>();
        static HashSet<string> _keySet = new HashSet<string>();
        static string _error;

        /// <summary>所有 key（按表里的顺序）。</summary>
        public static IReadOnlyList<string> Keys
        {
            get
            {
                Load();
                return _keys;
            }
        }

        /// <summary>读不了时的原因（没有时为 null）。</summary>
        public static string Error
        {
            get
            {
                Load();
                return _error;
            }
        }

        public static bool Has(string key)
        {
            Load();
            return key != null && _keySet.Contains(key);
        }

        /// <summary>某种语言的文字（没有、或是空的时返回 null）。</summary>
        public static string Text(string key, string language)
        {
            Load();
            return key != null && language != null && _byLanguage.TryGetValue(language, out var map) && map.TryGetValue(key, out var text) ? text : null;
        }

        /// <summary>文本表的语言列。</summary>
        public static IReadOnlyList<string> Columns => TextColumns.Languages;

        /// <summary>上线的语言（SystemSettings 资源）。</summary>
        public static IReadOnlyList<string> ShippedLanguages => TextTableRules.Options.FromProject().Languages;

        /// <summary>编辑器里预览用的语言（这次打开编辑器期间记住；默认第一种上线的语言）。</summary>
        public static string PreviewLanguage
        {
            get
            {
                string saved = SessionState.GetString(PreviewLanguageKey, "");
                var shipped = ShippedLanguages;
                return shipped.Contains(saved) ? saved : shipped.Count > 0 ? shipped[0] : "";
            }
            set => SessionState.SetString(PreviewLanguageKey, value ?? "");
        }

        /// <summary>预览语言的文字，按给的参数填（参数用名字本身占位）。key 不在表里时返回 null。</summary>
        public static string Preview(string key, string language = null)
        {
            string text = Text(key, language ?? PreviewLanguage);
            return text?.Replace("{{", "{").Replace("}}", "}");
        }

        /// <summary>强制下次重读（转换表格以后）。</summary>
        public static void Invalidate() => _stamp = default;

        static void Load()
        {
            var info = new FileInfo(BuildPaths.Resolve(DataPath));
            DateTime stamp = info.Exists ? info.LastWriteTimeUtc : DateTime.MinValue;
            if (stamp == _stamp && _stamp != default) return;
            _stamp = stamp == DateTime.MinValue ? new DateTime(1, 1, 2) : stamp;
            _byLanguage = new Dictionary<string, Dictionary<string, string>>();
            _keys = new List<string>();
            _keySet = new HashSet<string>();
            _error = null;
            if (!info.Exists)
            {
                _error = $"没有 {DataPath}（文本表还没转换？点菜单 {JunoFrameworkTools.MenuConvertTables}）";
                return;
            }
            var errors = new List<string>();
            byte[] bytes = File.ReadAllBytes(BuildPaths.Resolve(DataPath));
            var tables = GameTables.Build(file => file == "text_tbtext" ? bytes : null, errors);
            if (errors.Count > 0)
            {
                _error = string.Join("\n", errors);
                return;
            }
            var table = tables.TbText;
            _keys = table.DataList.Select(r => r.Key).ToList();
            _keySet = new HashSet<string>(_keys);
            foreach (string language in TextColumns.Languages)
                _byLanguage[language] = TextColumns.Build(table, language) ?? new Dictionary<string, string>();
        }

        /// <summary>语言的显示名（编辑器里用）。</summary>
        public static string LanguageLabel(string language) => language == "zh" ? "中文" : language == "en" ? "English" : language;

        /// <summary>key 在 TextKey 里的字段名（SerializedProperty 用）。</summary>
        public const string KeyFieldName = "_key";

        internal static string KeyOf(SerializedProperty textKey) => textKey?.FindPropertyRelative(KeyFieldName)?.stringValue ?? "";

        /// <summary>BootTextData 的前缀（启动阶段的文字）。</summary>
        public static bool IsBootKey(string key) => key != null && key.StartsWith(BootTextData.KeyPrefix, StringComparison.Ordinal);
    }
}
