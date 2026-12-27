using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Luban.SimpleJSON;
using JunoFramework.Game;
using JunoFramework.Game.Localization;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 文本表在转换表格时的检查，并生成按语言取文字的代码和随包的启动阶段文字。
    /// 文本表就是多语言的文字表，docs/modules/tables-text-and-localization.md。由 TablePipeline 调：
    /// - 检查（有问题转换不做、出包前拦下）：key 的格式；上线的语言（SystemSettings）都是文本表的列、每一行都不空；后备语言在上线的语言里；
    ///   占位符的写法（{name}，花括号本身写成 {{ }}）、同一行各语言的占位符一样。
    /// - 提醒（不拦）：上线的语言超过"最大长度"（按半角字符算：汉字、全角标点算 2，每个占位符算 AssetConventions.TextPlaceholderWidth，有换行时按最长的一行）。
    ///   这只是估算（字母宽窄不一），准的是出包前的排版检查。
    /// - 生成：TextColumns.cs（按语言取文字，GameText 用）、BootTexts.json（key 以 Boot. 开头的行，随包）。
    /// "用途""最大长度"两列在 Luban 的 e 分组：不进游戏数据，转换时另跑一次 Luban 的 editor 目标导出 json 来查。
    /// </summary>
    public static class TextTableRules
    {
        public const string KeyField = "key";
        public const string MaxLengthField = "max_length";
        public const string ColumnsFileName = "TextColumns.cs";

        /// <summary>key：模块.名字，每段首字母大写、只用字母和数字（Login.WrongPassword）。</summary>
        public static readonly Regex KeyPattern = new Regex(@"^[A-Z][A-Za-z0-9]*(\.[A-Z][A-Za-z0-9]*)+$");

        static readonly Regex PlaceholderName = new Regex(@"^[a-z][A-Za-z0-9_]*$");

        /// <summary>检查用的设置：上线的语言、后备语言、占位符算几个半角字符。</summary>
        public sealed class Options
        {
            public IReadOnlyList<string> Languages = Array.Empty<string>();
            public string Fallback = "";
            public int PlaceholderWidth = AssetConventions.TextPlaceholderWidth;

            /// <summary>工程的设置（SystemSettings 资源）；找不到资源时用 SystemSettings 的默认值。</summary>
            public static Options FromProject()
            {
                var settings = AssetDatabase.LoadAssetAtPath<SystemSettings>(ScreenFitSetup.SystemSettingsPath);
                if (settings == null) settings = SystemSettings.Current;
                return new Options { Languages = settings.Languages.ToArray(), Fallback = settings.FallbackLanguage };
            }
        }

        // ---- 结构 ----

        /// <summary>Luban 结构说明里的这个字段会不会导出给客户端（没有分组 = 默认分组，含 c）。</summary>
        public static bool IsClientField(JSONNode field)
        {
            if (field == null || !field.HasKey("groups") || field["groups"].Count == 0) return true;
            return field["groups"].Children.Any(g => g.Value == "c");
        }

        /// <summary>文本表的语言列：记录类型里导出给客户端的 string 字段，key 除外（按表头的顺序）。</summary>
        public static List<string> LanguageColumns(JSONNode bean)
        {
            var columns = new List<string>();
            if (bean == null) return columns;
            foreach (JSONNode field in bean["fields"].Children)
            {
                string name = field["name"].Value;
                if (name == KeyField || !IsClientField(field)) continue;
                if (TablePipeline.ParseType(field["type"].Value).Select(p => p.Name).SequenceEqual(new[] { "string" })) columns.Add(name);
            }
            return columns;
        }

        /// <summary>文本表的结构问题（记录类型要有 string 的 key、是 map 表、主键是 key、至少一种语言）。</summary>
        public static void CheckStructure(TablePipeline.TableInfo table, JSONNode bean, List<string> errors)
        {
            string name = table.FullName;
            if (table.Mode != "map" || table.Index != KeyField) errors.Add($"{name} 要是 map 表、主键是 {KeyField}（__tables__.xlsx 里 mode 填 map、index 填 {KeyField}）");
            var key = bean?["fields"].Children.FirstOrDefault(f => f["name"].Value == KeyField);
            if (key == null || key["type"].Value != "string") errors.Add($"{name} 的第一列要是 {KeyField}（类型 string）");
            if (LanguageColumns(bean).Count == 0) errors.Add($"{name} 没有语言列（zh、en 这样的 string 列）");
        }

        // ---- 检查 ----

        /// <summary>
        /// 检查文本表的每一行（rows 是 editor 目标导出的 json：含用途、最大长度）。问题加进 errors（转换不做），超过最大长度加进 warnings（只提醒）。
        /// </summary>
        public static void Check(string table, JSONNode rows, IReadOnlyList<string> columns, Options options, List<string> errors, List<string> warnings)
        {
            foreach (string language in options.Languages)
                if (!columns.Contains(language))
                    errors.Add($"{table} 没有上线语言 {language} 这一列（上线的语言在 SystemSettings 里，列名就是语言；现在的列：{string.Join("、", columns)}）");
            if (!options.Languages.Contains(options.Fallback))
                errors.Add($"后备语言 '{options.Fallback}' 不在上线的语言（{string.Join("、", options.Languages)}）里（SystemSettings）");
            if (rows == null) return;

            foreach (JSONNode row in rows.Children)
            {
                string key = row[KeyField].Value;
                string where = $"{table}（key = {key}）";
                if (!KeyPattern.IsMatch(key))
                    errors.Add($"{where}：key 的格式不对，要写成 模块.名字（每段首字母大写，只用字母和数字），如 Login.WrongPassword");

                string firstSet = null, firstLanguage = null;
                foreach (string language in columns)
                {
                    string text = row[language].Value ?? "";
                    bool shipped = options.Languages.Contains(language);
                    if (text.Length == 0)
                    {
                        if (shipped) errors.Add($"{where}：{language} 是空的（上线的语言每一行都要填）");
                        continue;
                    }
                    var names = new List<string>();
                    if (!TryParse(text, names, out string problem))
                    {
                        errors.Add($"{where}：{language} 的占位符写错了：{problem}（'{text}'）");
                        continue;
                    }
                    string set = string.Join(", ", names.Distinct().OrderBy(n => n, StringComparer.Ordinal).Select(n => "{" + n + "}"));
                    if (firstSet == null)
                    {
                        firstSet = set;
                        firstLanguage = language;
                    }
                    else if (set != firstSet)
                        errors.Add($"{where}：各语言的占位符不一样（{firstLanguage}：{(firstSet.Length > 0 ? firstSet : "没有")}；{language}：{(set.Length > 0 ? set : "没有")}）");

                    int max = row.HasKey(MaxLengthField) ? row[MaxLengthField].AsInt : 0;
                    if (shipped && max > 0)
                    {
                        int width = DisplayWidth(text, options.PlaceholderWidth);
                        if (width > max) warnings.Add($"{where}：{language} '{Shorten(text)}' 长度 {width}，超过最大长度 {max}（半角字符：汉字算 2，占位符算 {options.PlaceholderWidth}）");
                    }
                }
            }
        }

        static string Shorten(string text) => (text.Length > 40 ? text.Substring(0, 40) + "…" : text).Replace("\n", "\\n");

        /// <summary>
        /// 解析占位符：{name}（name 小写字母开头，字母、数字、下划线）；花括号本身写成 {{、}}。names 收集用到的名字（按出现顺序，可重复）。
        /// </summary>
        public static bool TryParse(string text, List<string> names, out string problem)
        {
            problem = null;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '{')
                {
                    if (i + 1 < text.Length && text[i + 1] == '{')
                    {
                        i++;
                        continue;
                    }
                    int end = text.IndexOf('}', i + 1);
                    if (end < 0)
                    {
                        problem = "有 { 没有对应的 }（花括号本身写成 {{）";
                        return false;
                    }
                    string name = text.Substring(i + 1, end - i - 1);
                    if (!PlaceholderName.IsMatch(name))
                    {
                        problem = $"占位符 {{{name}}} 的名字要小写字母开头，只用字母、数字、下划线";
                        return false;
                    }
                    names?.Add(name);
                    i = end;
                }
                else if (c == '}')
                {
                    if (i + 1 < text.Length && text[i + 1] == '}')
                    {
                        i++;
                        continue;
                    }
                    problem = "有 } 没有对应的 {（花括号本身写成 }}）";
                    return false;
                }
            }
            return true;
        }

        /// <summary>按半角字符算的长度：汉字、全角标点、假名、韩文算 2，其余算 1，每个占位符算 placeholderWidth；有换行时按最长的一行。</summary>
        public static int DisplayWidth(string text, int placeholderWidth)
        {
            int longest = 0, width = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\n')
                {
                    longest = Math.Max(longest, width);
                    width = 0;
                }
                else if (c == '{' && i + 1 < text.Length && text[i + 1] == '{' || c == '}' && i + 1 < text.Length && text[i + 1] == '}')
                {
                    width++;
                    i++;
                }
                else if (c == '{' && text.IndexOf('}', i + 1) > i)
                {
                    width += placeholderWidth;
                    i = text.IndexOf('}', i + 1);
                }
                else if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    width += 2; // 表情和扩展区的汉字
                    i++;
                }
                else if (c != '\r') width += IsWide(c) ? 2 : 1;
            }
            return Math.Max(longest, width);
        }

        /// <summary>东亚的宽字符（汉字、全角标点和符号、假名、韩文），加上中文字体里占一个字宽的 —— … ‘ ’ “ ”。</summary>
        public static bool IsWide(char c) =>
            c >= 0x1100 && c <= 0x115F || c >= 0x2E80 && c <= 0x303E || c >= 0x3041 && c <= 0x33FF || c >= 0x3400 && c <= 0x4DBF ||
            c >= 0x4E00 && c <= 0x9FFF || c >= 0xA000 && c <= 0xA4CF || c >= 0xAC00 && c <= 0xD7A3 || c >= 0xF900 && c <= 0xFAFF ||
            c >= 0xFE30 && c <= 0xFE4F || c >= 0xFF00 && c <= 0xFF60 || c >= 0xFFE0 && c <= 0xFFE6 ||
            c == '—' || c == '…' || c >= '‘' && c <= '‟';

        // ---- 生成 ----

        /// <summary>BootTexts.json：key 以 Boot. 开头的行（所有语言列），给启动阶段用，随包。</summary>
        public static byte[] BootTextsJson(JSONNode rows, IReadOnlyList<string> columns)
        {
            var data = new BootTextData { languages = columns.ToArray() };
            var list = new List<BootTextData.Row>();
            if (rows != null)
                foreach (JSONNode row in rows.Children)
                {
                    string key = row[KeyField].Value;
                    if (!key.StartsWith(BootTextData.KeyPrefix, StringComparison.Ordinal)) continue;
                    list.Add(new BootTextData.Row { key = key, texts = columns.Select(c => row[c].Value ?? "").ToArray() });
                }
            data.rows = list.OrderBy(r => r.key, StringComparer.Ordinal).ToArray();
            return Encoding.UTF8.GetBytes(JsonUtility.ToJson(data, true).Replace("\r\n", "\n") + "\n");
        }

        /// <summary>TextColumns.cs：文本表有哪些语言列、按语言取出一种语言的所有文字（GameText 用；属性名是 Luban 的规则）。</summary>
        public static string ColumnsSource(TablePipeline.TableInfo table, IReadOnlyList<string> columns)
        {
            string tableType = table.FullName;
            string rowType = table.ValueType;
            var sb = new StringBuilder();
            sb.Append("//------------------------------------------------------------------------------\n");
            sb.Append("// <auto-generated>\n");
            sb.Append("//     由 JunoFramework/资源/转换表格 生成（docs/modules/tables-text-and-localization.md），请勿手改。\n");
            sb.Append("//     文本表的语言列，和按语言取出一种语言的所有文字（GameText 用）。\n");
            sb.Append("// </auto-generated>\n");
            sb.Append("//------------------------------------------------------------------------------\n\n");
            sb.Append("using System;\nusing System.Collections.Generic;\n\n");
            sb.Append("namespace JunoFramework.Generated\n{\n");
            sb.Append("    public static class TextColumns\n    {\n");
            sb.Append($"        /// <summary>{tableType} 的语言列（列名就是语言）。</summary>\n");
            sb.Append("        public static readonly IReadOnlyList<string> Languages = new[] { " + string.Join(", ", columns.Select(c => $"\"{c}\"")) + " };\n\n");
            sb.Append("        /// <summary>一种语言的所有文字：key → 文字（空的不放）。language 不是文本表的列时返回 null。</summary>\n");
            sb.Append($"        public static Dictionary<string, string> Build({tableType} table, string language)\n        {{\n");
            sb.Append($"            Func<{rowType}, string> pick;\n");
            sb.Append("            switch (language)\n            {\n");
            foreach (string c in columns) sb.Append($"                case \"{c}\": pick = r => r.{Pascal(c)}; break;\n");
            sb.Append("                default: return null;\n            }\n");
            sb.Append("            var map = new Dictionary<string, string>(table.DataList.Count);\n");
            sb.Append("            foreach (var row in table.DataList)\n            {\n");
            sb.Append("                string text = pick(row);\n");
            sb.Append("                if (!string.IsNullOrEmpty(text)) map[row.Key] = text;\n");
            sb.Append("            }\n            return map;\n        }\n    }\n}\n");
            return sb.ToString();
        }

        static string Pascal(string name) =>
            string.Concat(name.Split('_').Where(p => p.Length > 0).Select(p => char.ToUpperInvariant(p[0]) + p.Substring(1)));
    }
}
