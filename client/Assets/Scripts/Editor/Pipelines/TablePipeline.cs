using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Luban.SimpleJSON;
using JunoFramework.Game.Tables;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 表格转换的流水线：调 Luban 把 Excel 表格转成代码和数据并查表的约定，结果先放在临时目录。
    /// docs/modules/tables-text-and-localization.md。调固定版本的 Luban 把 Tables/ 下的 xlsx 转到临时目录，
    /// 再加 8 字节文件头（结构 hash，TableData）、生成 TableSchemas.cs、查 #asset / #sound 标记的字段；有文本表（Text.TbText）时
    /// 再跑一次 Luban 的 editor 目标导出检查用的列（用途、最大长度），查文本表、生成 TextColumns.cs 和随包的 BootTexts.json（TextTableRules）。不碰工程里的文件：
    /// 转换菜单（TableConverter）把结果同步进工程，出包前的表格规矩（TableRules）拿结果和工程里的比。
    /// Luban 用 .NET 的 invariant 模式跑（它解析数字跟着系统区域走），时区固定（AssetConventions.TableTimeZone），--strict（检查不过就失败）。
    /// 生成后用 GeneratedCodeMarkerCheck 查输出代码的 &lt;auto-generated&gt; 标记，缺了加 Errors（只报错，不改生成文件）。
    /// </summary>
    public static class TablePipeline
    {
        public const string SchemasFileName = "TableSchemas.cs";

        public sealed class TableInfo
        {
            public string FullName;
            public string Name;
            public string File;
            public string Key;
            public string Mode;
            public uint Hash;
            public string ValueType;
            public string Index;
        }

        public sealed class Result
        {
            public bool Ok => Errors.Count == 0;
            public readonly List<string> Errors = new List<string>();

            /// <summary>生成的代码：相对 TableCodeFolder 的路径（/ 分隔）→ 内容。含 TableSchemas.cs。</summary>
            public readonly SortedDictionary<string, byte[]> Code = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);

            /// <summary>数据：文件名（带 .bytes）→ 带文件头的内容。</summary>
            public readonly SortedDictionary<string, byte[]> Data = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);

            public readonly List<TableInfo> Tables = new List<TableInfo>();
            public int AssetReferences;
            public int SoundReferences;
            public double Seconds;

            /// <summary>只提醒、不拦的问题（文本超过最大长度）。</summary>
            public readonly List<string> Warnings = new List<string>();

            /// <summary>随包的启动阶段文字（BootTexts.json 的内容）；没有文本表时为 null。</summary>
            public byte[] BootTexts;

            /// <summary>文本表的行数和语言列（没有文本表时 0 行、没有列）。</summary>
            public int TextRows;

            /// <summary>服务器导出的读表代码：相对 ServerExport/Tables/Code 的路径 → 内容（luban.conf 里没有 server 目标时为空）。</summary>
            public readonly SortedDictionary<string, byte[]> ServerCode = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);

            /// <summary>服务器导出的数据：文件名（带 .bytes）→ 内容（不加文件头：服务器的代码和数据总是一起同步、一起部署）。</summary>
            public readonly SortedDictionary<string, byte[]> ServerData = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);

            /// <summary>这次有没有导出服务器的（luban.conf 里有 server 目标）。</summary>
            public bool HasServerExport;
            public readonly List<string> TextLanguages = new List<string>();
        }

        /// <param name="tablesFolder">放 luban.conf 的目录（工程是 Tables/，正反例用 Library 下的临时目录）。</param>
        /// <param name="workFolder">临时输出目录（会被清空）。</param>
        /// <param name="assetExists">#asset 字段的值在不在 Addressables 里。</param>
        /// <param name="soundProblem">#sound 字段的值有什么问题（null = 没问题）。</param>
        /// <param name="text">文本表的检查设置（上线的语言等）；null = 没有上线的语言要查。</param>
        /// <param name="requireText">没有文本表算错（工程里 GameText 要读它；正反例的小套表格不要求）。</param>
        public static Result Run(string tablesFolder, string workFolder, Func<string, bool> assetExists, Func<string, string> soundProblem,
            TextTableRules.Options text = null, bool requireText = false)
        {
            var result = new Result();
            var watch = Stopwatch.StartNew();
            try
            {
                RunLuban(tablesFolder, workFolder, result);
                if (result.Ok)
                    GeneratedCodeMarkerCheck.AddProblems(Path.Combine(BuildPaths.Resolve(workFolder), "code"), "表格代码", result.Errors);
                if (result.Ok) Collect(workFolder, result, assetExists, soundProblem);
                if (result.Ok) CollectText(tablesFolder, workFolder, result, text ?? new TextTableRules.Options(), requireText);
                if (result.Ok && HasServerTarget(tablesFolder)) RunServerExport(tablesFolder, workFolder, result);
            }
            catch (Exception e)
            {
                result.Errors.Add($"转换出错：{e.Message}");
            }
            result.Seconds = watch.Elapsed.TotalSeconds;
            return result;
        }

        // ---- 调 Luban ----

        static void RunLuban(string tablesFolder, string workFolder, Result result)
        {
            string conf = BuildPaths.Resolve(Path.Combine(tablesFolder, "luban.conf"));
            if (!File.Exists(conf))
            {
                result.Errors.Add($"找不到 {conf}");
                return;
            }
            string dll = BuildPaths.Resolve(AssetConventions.LubanDll);
            if (!File.Exists(dll))
            {
                result.Errors.Add($"找不到 Luban（{AssetConventions.LubanDll}），见 Tools/Luban/README.md");
                return;
            }
            string work = BuildPaths.Resolve(workFolder);
            if (Directory.Exists(work)) Directory.Delete(work, true);
            Directory.CreateDirectory(work);

            string templates = BuildPaths.Resolve(AssetConventions.TableTemplatesFolder);
            var args = new StringBuilder();
            args.Append(Quote(dll)).Append(" --conf ").Append(Quote(conf));
            args.Append(" -t client -c cs-bin -c schema-json -d bin -d json --strict --locale zh --errorFormat json");
            args.Append(" --timeZone ").Append(Quote(AssetConventions.TableTimeZone));
            args.Append(" --customTemplateDir ").Append(Quote(templates));
            args.Append(" -x cs-bin.outputCodeDir=").Append(Quote(Path.Combine(work, "code")));
            args.Append(" -x schema-json.outputCodeDir=").Append(Quote(Path.Combine(work, "schema")));
            args.Append(" -x bin.outputDataDir=").Append(Quote(Path.Combine(work, "bin")));
            args.Append(" -x json.outputDataDir=").Append(Quote(Path.Combine(work, "json")));
            args.Append(" -x bin.fileExt=bytes -x code.lineEnding=LF -x data.lineEnding=LF");
            Exec(tablesFolder, args.ToString(), result);
        }

        /// <summary>
        /// 第二次跑 Luban：editor 目标（客户端的字段 + 只给检查用的 e 分组），只导出 json 到 work/editor（文本表的用途、最大长度在这里）。
        /// luban.conf 里要有 editor 目标。
        /// </summary>
        static void RunLubanForChecks(string tablesFolder, string workFolder, Result result)
        {
            string conf = BuildPaths.Resolve(Path.Combine(tablesFolder, "luban.conf"));
            var args = new StringBuilder();
            args.Append(Quote(BuildPaths.Resolve(AssetConventions.LubanDll))).Append(" --conf ").Append(Quote(conf));
            args.Append(" -t editor -d json --strict --locale zh --errorFormat json");
            args.Append(" --timeZone ").Append(Quote(AssetConventions.TableTimeZone));
            args.Append(" -x json.outputDataDir=").Append(Quote(Path.Combine(BuildPaths.Resolve(workFolder), "editor")));
            args.Append(" -x data.lineEnding=LF");
            Exec(tablesFolder, args.ToString(), result);
        }

        /// <summary>luban.conf 里有没有 server 目标（正反例的小套表格没有，就不导出服务器的）。</summary>
        static bool HasServerTarget(string tablesFolder)
        {
            var conf = JSON.Parse(File.ReadAllText(BuildPaths.Resolve(Path.Combine(tablesFolder, "luban.conf")), Encoding.UTF8));
            foreach (JSONNode target in conf["targets"].Children)
                if (target["name"].Value == "server") return true;
            return false;
        }

        /// <summary>
        /// 第三次跑 Luban：server 目标（服务器要的字段），用 Luban 自带的 cs-bin 模板（不用我们改过的客户端模板：
        /// 那两个模板引用的是 Unity 这边的读表入口），代码和数据收进 ServerCode / ServerData。数据不加文件头。
        /// </summary>
        static void RunServerExport(string tablesFolder, string workFolder, Result result)
        {
            string work = BuildPaths.Resolve(workFolder);
            string codeOut = Path.Combine(work, "server-code"), dataOut = Path.Combine(work, "server-bin");
            var args = new StringBuilder();
            args.Append(Quote(BuildPaths.Resolve(AssetConventions.LubanDll))).Append(" --conf ").Append(Quote(BuildPaths.Resolve(Path.Combine(tablesFolder, "luban.conf"))));
            args.Append(" -t server -c cs-bin -d bin --strict --locale zh --errorFormat json");
            args.Append(" --timeZone ").Append(Quote(AssetConventions.TableTimeZone));
            args.Append(" -x cs-bin.outputCodeDir=").Append(Quote(codeOut));
            args.Append(" -x bin.outputDataDir=").Append(Quote(dataOut));
            args.Append(" -x bin.fileExt=bytes -x code.lineEnding=LF -x data.lineEnding=LF");
            Exec(tablesFolder, args.ToString(), result);
            if (!result.Ok) return;
            result.HasServerExport = true;
            foreach (string path in Directory.GetFiles(codeOut, "*.cs", SearchOption.AllDirectories))
                result.ServerCode[path.Substring(codeOut.Length + 1).Replace('\\', '/')] = File.ReadAllBytes(path);
            foreach (string path in Directory.GetFiles(dataOut, "*.bytes", SearchOption.AllDirectories))
                result.ServerData[path.Substring(dataOut.Length + 1).Replace('\\', '/')] = File.ReadAllBytes(path);
        }

        static void Exec(string tablesFolder, string arguments, Result result)
        {
            var start = new ProcessStartInfo(DotnetPath(), arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = BuildPaths.Resolve(tablesFolder),
            };
            start.EnvironmentVariables["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"] = "1";
            start.EnvironmentVariables["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            start.EnvironmentVariables["DOTNET_NOLOGO"] = "1";

            Process process;
            try
            {
                process = Process.Start(start);
            }
            catch (Exception e)
            {
                result.Errors.Add($"运行不了 dotnet（{e.Message}）。要装 .NET 8：winget install Microsoft.DotNet.SDK.8，见 Tools/Luban/README.md");
                return;
            }
            using (process)
            {
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(120000))
                {
                    try { process.Kill(); } catch (Exception) { }
                    result.Errors.Add("Luban 两分钟还没跑完，已结束它");
                    return;
                }
                process.WaitForExit();
                string output = stdout.Result, errors = stderr.Result;
                if (process.ExitCode == 0) return;
                AddLubanErrors(output, errors, tablesFolder, result);
            }
        }

        /// <summary>
        /// Luban 失败时的错误：--errorFormat json 写在 stderr 里（文件、位置、原因）；但检查器（#ref、#range……）不过时那里只有一句"存在校验失败"，
        /// 具体哪条记录在普通输出的 |ERROR| 行里，这种换成那些行。路径都去掉 Tables 目录前面的部分。
        /// </summary>
        static void AddLubanErrors(string output, string errors, string tablesFolder, Result result)
        {
            string root = BuildPaths.Resolve(tablesFolder).Replace('\\', '/') + "/";
            string Shorten(string text) => text.Replace('\\', '/').Replace(root, "");
            var lines = output.Split('\n').Where(l => l.Contains("|ERROR|")).Select(l => l.Substring(l.IndexOf("|ERROR|", StringComparison.Ordinal) + 7).Trim())
                .Where(l => l.Length > 0 && !l.StartsWith("====")).Select(Shorten).ToList();
            int start = errors.IndexOf('{');
            if (start >= 0)
            {
                try
                {
                    var report = JSON.Parse(errors.Substring(start));
                    if (report != null && report.HasKey("errors") && report["errors"].Count > 0)
                    {
                        foreach (JSONNode error in report["errors"].Children)
                        {
                            if (error["category"].Value == "validation")
                            {
                                var details = lines.Where(l => l.StartsWith("记录") || l.Contains("不存在") || l.Contains("不在") || l.Contains("范围")).ToList();
                                if (details.Count == 0) details = lines.Where(l => !l.Contains("运行失败")).ToList();
                                result.Errors.AddRange(details.Count > 0 ? details : new List<string> { error["message"].Value });
                                continue;
                            }
                            string file = error.HasKey("file") ? Shorten(error["file"].Value) : "";
                            string location = error.HasKey("location") ? error["location"].Value : "";
                            string where = string.Join(" ", new[] { file, location }.Where(s => !string.IsNullOrEmpty(s)));
                            result.Errors.Add($"{error["message"].Value}{(where.Length > 0 ? $"（{where}）" : "")}");
                        }
                        return;
                    }
                }
                catch (Exception)
                {
                    // 不是 JSON：下面原样列出
                }
            }
            string text = (string.Join("\n", lines) + "\n" + errors).Trim();
            if (text.Contains("You must install or update .NET") || text.Contains("framework 'Microsoft.NETCore.App'"))
                text = "这台机器没有 .NET 8（Luban 5.1.0 要它）：winget install Microsoft.DotNet.SDK.8\n" + text;
            result.Errors.Add("Luban 转换失败：" + (text.Length > 0 ? text : "（没有输出）"));
        }

        static string DotnetPath()
        {
            string[] candidates = Application.platform == RuntimePlatform.WindowsEditor
                ? new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe") }
                : new[] { "/usr/local/share/dotnet/dotnet", "/usr/share/dotnet/dotnet", "/opt/homebrew/bin/dotnet", "/usr/local/bin/dotnet" };
            foreach (string path in candidates)
                if (File.Exists(path)) return path;
            return "dotnet";
        }

        static string Quote(string s) => "\"" + s.Replace('\\', '/') + "\"";

        // ---- 收集结果 ----

        static void Collect(string workFolder, Result result, Func<string, bool> assetExists, Func<string, string> soundProblem)
        {
            string work = BuildPaths.Resolve(workFolder);
            var schema = JSON.Parse(File.ReadAllText(Path.Combine(work, "schema", "schema.json"), Encoding.UTF8));
            var model = new Model(schema);

            foreach (JSONNode table in schema["tables"].Children)
            {
                var info = new TableInfo
                {
                    FullName = table["fullName"].Value,
                    Name = table["name"].Value,
                    File = table["outputDataFile"].Value,
                    Mode = table["mode"].Value,
                    ValueType = table["valueType"].Value,
                    Index = table.HasKey("index") ? table["index"].Value : "",
                };
                info.Key = AssetConventions.TableKey(info.FullName);
                if (!AssetConventions.KeyPattern.IsMatch(info.Key))
                {
                    result.Errors.Add($"表名 {info.FullName} 不合规矩：模块名和表名都要 PascalCase（字母和数字，首字母大写），如 Growth.TbLevelExp（key 会是 {info.Key}）");
                    continue;
                }
                info.Hash = Fnv1a(model.Canonical(info));
                result.Tables.Add(info);
            }
            result.Tables.Sort((a, b) => string.CompareOrdinal(a.FullName, b.FullName));

            string binFolder = Path.Combine(work, "bin");
            foreach (var info in result.Tables)
            {
                string bin = Path.Combine(binFolder, info.File + ".bytes");
                if (!File.Exists(bin))
                {
                    result.Errors.Add($"Luban 没有输出 {info.FullName} 的数据（{info.File}.bytes）");
                    continue;
                }
                result.Data[info.File + ".bytes"] = TableData.WithHeader(info.Hash, File.ReadAllBytes(bin));
            }

            string codeFolder = Path.Combine(work, "code");
            foreach (string path in Directory.GetFiles(codeFolder, "*.cs", SearchOption.AllDirectories))
            {
                string relative = path.Substring(codeFolder.Length + 1).Replace('\\', '/');
                result.Code[relative] = File.ReadAllBytes(path);
            }
            if (result.Code.ContainsKey(SchemasFileName))
                result.Errors.Add($"有一张表生成了 {SchemasFileName}，和转换工具生成的文件重名：给那张表换个名字");
            result.Code[SchemasFileName] = Encoding.UTF8.GetBytes(SchemasSource(result.Tables));

            var references = new References(model, assetExists, soundProblem, result);
            foreach (var info in result.Tables)
            {
                string json = Path.Combine(work, "json", info.File + ".json");
                if (File.Exists(json)) references.CheckTable(info, JSON.Parse(File.ReadAllText(json, Encoding.UTF8)));
            }
        }

        static string SchemasSource(List<TableInfo> tables)
        {
            var sb = new StringBuilder();
            sb.Append("//------------------------------------------------------------------------------\n");
            sb.Append("// <auto-generated>\n");
            sb.Append("//     由 JunoFramework/资源/转换表格 生成（docs/modules/tables-text-and-localization.md），请勿手改。\n");
            sb.Append("//     每张表的数据文件名、Addressables key、结构 hash（数据文件头里的要和它一样）、模式。\n");
            sb.Append("// </auto-generated>\n");
            sb.Append("//------------------------------------------------------------------------------\n\n");
            sb.Append("using System.Collections.Generic;\nusing JunoFramework.Game.Tables;\n\n");
            sb.Append("namespace JunoFramework.Generated\n{\n");
            sb.Append("    public static class TableSchemas\n    {\n");
            sb.Append("        public static readonly IReadOnlyList<TableSchema> All = new[]\n        {\n");
            foreach (var t in tables)
            {
                string property = Pascal(t.Name);
                string count = t.Mode == "one" ? $"t => t.{property}.Data != null ? 1 : 0" : $"t => t.{property}.DataList.Count";
                sb.Append($"            new TableSchema(\"{t.FullName}\", \"{t.File}\", \"{t.Key}\", 0x{t.Hash:x8}u, \"{t.Mode}\", {count}),\n");
            }
            sb.Append("        };\n    }\n}\n");
            return sb.ToString();
        }

        /// <summary>
        /// 文本表：结构、每一行的检查（TextTableRules），生成 TextColumns.cs 和 BootTexts.json。
        /// 用途、最大长度不在客户端的数据里，另跑一次 Luban 的 editor 目标导出来查。
        /// </summary>
        static void CollectText(string tablesFolder, string workFolder, Result result, TextTableRules.Options options, bool requireText)
        {
            var info = result.Tables.FirstOrDefault(t => t.FullName == AssetConventions.TextTableName);
            if (info == null)
            {
                if (requireText) result.Errors.Add($"没有文本表 {AssetConventions.TextTableName}（Tables/Datas/Text.xlsx，GameText 要读它，不能删；见 docs/modules/tables-text-and-localization.md）");
                return;
            }
            string work = BuildPaths.Resolve(workFolder);
            var schema = JSON.Parse(File.ReadAllText(Path.Combine(work, "schema", "schema.json"), Encoding.UTF8));
            var bean = new Model(schema).Bean(info.ValueType, null);
            TextTableRules.CheckStructure(info, bean, result.Errors);
            if (!result.Ok) return;
            var columns = TextTableRules.LanguageColumns(bean);
            result.TextLanguages.AddRange(columns);

            RunLubanForChecks(tablesFolder, workFolder, result);
            if (!result.Ok) return;
            string json = Path.Combine(work, "editor", info.File + ".json");
            if (!File.Exists(json))
            {
                result.Errors.Add($"Luban 没有导出文本表的检查数据（{info.File}.json；luban.conf 里要有 editor 目标，分组 c 和 {AssetConventions.TextCheckGroup}）");
                return;
            }
            var rows = JSON.Parse(File.ReadAllText(json, Encoding.UTF8));
            result.TextRows = rows.Count;
            TextTableRules.Check(info.FullName, rows, columns, options, result.Errors, result.Warnings);

            if (result.Code.ContainsKey(TextTableRules.ColumnsFileName))
                result.Errors.Add($"有一张表生成了 {TextTableRules.ColumnsFileName}，和转换工具生成的文件重名：给那张表换个名字");
            result.Code[TextTableRules.ColumnsFileName] = Encoding.UTF8.GetBytes(TextTableRules.ColumnsSource(info, columns));
            result.BootTexts = TextTableRules.BootTextsJson(rows, columns);
        }

        /// <summary>Luban 生成属性名的规则（csharp-default）：按下划线分段、每段首字母大写。</summary>
        static string Pascal(string name) =>
            string.Concat(name.Split('_').Where(p => p.Length > 0).Select(p => char.ToUpperInvariant(p[0]) + p.Substring(1)));

        /// <summary>FNV-1a 32 位（UTF-8）。</summary>
        public static uint Fnv1a(string text)
        {
            uint hash = 2166136261;
            foreach (byte b in Encoding.UTF8.GetBytes(text))
            {
                hash ^= b;
                hash *= 16777619;
            }
            return hash;
        }

        // ---- 类型字符串 ----

        /// <summary>一段类型：名字（list、int、Growth.Cost、int? ……）和它带的标记（#ref=…、#asset……）。</summary>
        public readonly struct TypePart
        {
            public readonly string Name;
            public readonly string Tags;

            public TypePart(string name, string tags)
            {
                Name = name;
                Tags = tags;
            }

            public string BaseName => Name.TrimEnd('?');

            /// <summary>带不带某个标记（#asset、#sound；多个标记用 # 或 &amp; 隔开，标记名 = 等号前面的部分）。</summary>
            public bool HasTag(string tag)
            {
                if (string.IsNullOrEmpty(Tags)) return false;
                foreach (string piece in Tags.Split('#', '&'))
                {
                    string key = piece.Trim().TrimStart('(');
                    int eq = key.IndexOf('=');
                    if ((eq >= 0 ? key.Substring(0, eq) : key).Trim() == tag) return true;
                }
                return false;
            }
        }

        /// <summary>
        /// 把 Luban 的类型字符串拆成几段：(list#sep=|),(string#asset) → [list #sep=|] [string #asset]；Growth.Cost → [Growth.Cost]；
        /// 顶层按逗号分，括号、方括号、花括号里的逗号不算。
        /// </summary>
        public static List<TypePart> ParseType(string type)
        {
            var parts = new List<TypePart>();
            foreach (string token in SplitTopLevel(type ?? ""))
            {
                string t = token.Trim();
                if (t.StartsWith("(") && t.EndsWith(")")) t = t.Substring(1, t.Length - 2).Trim();
                int hash = t.IndexOf('#');
                parts.Add(hash >= 0 ? new TypePart(t.Substring(0, hash).Trim(), t.Substring(hash + 1)) : new TypePart(t, null));
            }
            return parts;
        }

        static IEnumerable<string> SplitTopLevel(string text)
        {
            int depth = 0, start = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '(' || c == '[' || c == '{') depth++;
                else if (c == ')' || c == ']' || c == '}') depth--;
                else if (c == ',' && depth == 0)
                {
                    yield return text.Substring(start, i - start);
                    start = i + 1;
                }
            }
            yield return text.Substring(start);
        }

        static readonly HashSet<string> Containers = new HashSet<string> { "list", "array", "set", "map" };

        /// <summary>算结构 hash 时的类型名：text 是 string#text=1 的简写（只多一个检查，二进制一样），按 string 算。</summary>
        static string CanonicalTypeName(string name) => name == "text" ? "string" : name == "text?" ? "string?" : name;

        /// <summary>结构说明（schema.json）：结构体、枚举，按全名找，也按"所在模块 + 名字"找。</summary>
        sealed class Model
        {
            readonly Dictionary<string, JSONNode> _beans = new Dictionary<string, JSONNode>(StringComparer.Ordinal);
            readonly Dictionary<string, JSONNode> _enums = new Dictionary<string, JSONNode>(StringComparer.Ordinal);

            public Model(JSONNode schema)
            {
                foreach (JSONNode bean in schema["beans"].Children) _beans[bean["fullName"].Value] = bean;
                foreach (JSONNode e in schema["enums"].Children) _enums[e["fullName"].Value] = e;
            }

            public JSONNode Bean(string name, string ns) => Find(_beans, name, ns);
            public JSONNode Enum(string name, string ns) => Find(_enums, name, ns);

            static JSONNode Find(Dictionary<string, JSONNode> map, string name, string ns)
            {
                for (string scope = ns ?? ""; ; scope = scope.Contains('.') ? scope.Substring(0, scope.LastIndexOf('.')) : "")
                {
                    string full = scope.Length > 0 ? scope + "." + name : name;
                    if (map.TryGetValue(full, out var node)) return node;
                    if (scope.Length == 0) return null;
                }
            }

            /// <summary>
            /// 一张表的结构（算 hash 用）：模式、主键、记录类型，用到的结构体（字段名和去掉标记的类型、父类、子类、是不是抽象的）和枚举（项名和值），按名字排好。
            /// 说明、分组、标记、数据都不算：它们不改二进制的样子。不导出给客户端的字段（只给服务器的 s、只给检查用的 e）也不算。
            /// </summary>
            public string Canonical(TableInfo table)
            {
                var beans = new SortedDictionary<string, JSONNode>(StringComparer.Ordinal);
                var enums = new SortedDictionary<string, JSONNode>(StringComparer.Ordinal);
                var pending = new Queue<JSONNode>();
                void AddBean(JSONNode bean)
                {
                    if (bean == null || beans.ContainsKey(bean["fullName"].Value)) return;
                    beans[bean["fullName"].Value] = bean;
                    pending.Enqueue(bean);
                }
                AddBean(Bean(table.ValueType, null));
                while (pending.Count > 0)
                {
                    var bean = pending.Dequeue();
                    string ns = bean["namespace"].Value;
                    if (bean.HasKey("parent")) AddBean(Bean(bean["parent"].Value, ns));
                    if (bean.HasKey("children"))
                        foreach (JSONNode child in bean["children"].Children) AddBean(Bean(child.Value, null));
                    foreach (JSONNode field in bean["fields"].Children)
                    {
                        if (!TextTableRules.IsClientField(field)) continue;
                        foreach (var part in ParseType(field["type"].Value))
                        {
                            if (Containers.Contains(part.BaseName)) continue;
                            AddBean(Bean(part.BaseName, ns));
                            var e = Enum(part.BaseName, ns);
                            if (e != null) enums[e["fullName"].Value] = e;
                        }
                    }
                }

                var sb = new StringBuilder();
                sb.Append($"format=1;mode={table.Mode};index={table.Index};value={table.ValueType}\n");
                foreach (var bean in beans.Values)
                {
                    sb.Append($"bean {bean["fullName"].Value} parent={(bean.HasKey("parent") ? bean["parent"].Value : "")} abstract={bean["isAbstract"].AsBool}");
                    if (bean.HasKey("children")) sb.Append(" children=" + string.Join(",", bean["children"].Children.Select(c => c.Value).OrderBy(c => c, StringComparer.Ordinal)));
                    sb.Append(':');
                    foreach (JSONNode field in bean["fields"].Children)
                        if (TextTableRules.IsClientField(field))
                            sb.Append($" {field["name"].Value}={string.Join(",", ParseType(field["type"].Value).Select(p => CanonicalTypeName(p.Name)))};");
                    sb.Append('\n');
                }
                foreach (var e in enums.Values)
                {
                    sb.Append($"enum {e["fullName"].Value} flags={e["isFlags"].AsBool}:");
                    foreach (JSONNode item in e["items"].Children) sb.Append($" {item["name"].Value}={item["value"].Value};");
                    sb.Append('\n');
                }
                return sb.ToString();
            }
        }

        /// <summary>
        /// 查 #asset（Addressables key）和 #sound（音效表里的名字）：标记打在字符串字段上，或者字符串的列表 / 数组 / 集合 / map 上（里面每个字符串都查）；
        /// 结构体字段往里查它自己字段上的标记。空字符串（没填）不查。
        /// </summary>
        sealed class References
        {
            readonly Model _model;
            readonly Func<string, bool> _assetExists;
            readonly Func<string, string> _soundProblem;
            readonly Result _result;

            public References(Model model, Func<string, bool> assetExists, Func<string, string> soundProblem, Result result)
            {
                _model = model;
                _assetExists = assetExists;
                _soundProblem = soundProblem;
                _result = result;
            }

            public void CheckTable(TableInfo table, JSONNode rows)
            {
                var bean = _model.Bean(table.ValueType, null);
                if (bean == null || rows == null) return;
                int row = 0;
                foreach (JSONNode record in rows.Children)
                {
                    row++;
                    string where = table.Mode == "one" ? table.FullName
                        : table.Mode == "map" && !string.IsNullOrEmpty(table.Index) && record.HasKey(table.Index) ? $"{table.FullName}（{table.Index} = {record[table.Index].Value}）"
                        : $"{table.FullName}（第 {row} 条）";
                    CheckBean(record, bean, where, 0);
                }
            }

            void CheckBean(JSONNode value, JSONNode bean, string where, int depth)
            {
                if (value == null || !value.IsObject || depth > 16) return;
                if (value.HasKey("$type"))
                {
                    var actual = _model.Bean(value["$type"].Value, bean["namespace"].Value) ?? _model.Bean(value["$type"].Value, null);
                    if (actual != null) bean = actual;
                }
                string ns = bean["namespace"].Value;
                foreach (JSONNode field in bean["fields"].Children)
                {
                    string name = field["name"].Value;
                    if (!value.HasKey(name)) continue;
                    CheckValue(value[name], ParseType(field["type"].Value), 0, false, false, ns, $"{where}.{name}", depth);
                }
            }

            void CheckValue(JSONNode value, List<TypePart> parts, int index, bool asset, bool sound, string ns, string where, int depth)
            {
                if (value == null || value.IsNull || index >= parts.Count) return;
                var part = parts[index];
                asset |= part.HasTag("asset");
                sound |= part.HasTag("sound");
                switch (part.BaseName)
                {
                    case "list":
                    case "array":
                    case "set":
                        foreach (JSONNode element in value.Children) CheckValue(element, parts, index + 1, asset, sound, ns, where, depth);
                        return;
                    case "map":
                        foreach (JSONNode pair in value.Children)
                        {
                            if (pair.Count < 2) continue;
                            CheckValue(pair[0], parts, index + 1, asset, sound, ns, where, depth);
                            CheckValue(pair[1], parts, index + 2, asset, sound, ns, where, depth);
                        }
                        return;
                    case "string":
                        if (string.IsNullOrEmpty(value.Value)) return;
                        if (asset)
                        {
                            _result.AssetReferences++;
                            if (!_assetExists(value.Value)) _result.Errors.Add($"{where}：资源 key '{value.Value}' 在 Addressables 里找不到（#asset）");
                        }
                        if (sound)
                        {
                            _result.SoundReferences++;
                            string problem = _soundProblem(value.Value);
                            if (problem != null) _result.Errors.Add($"{where}：{problem}（#sound）");
                        }
                        return;
                    default:
                        var bean = _model.Bean(part.BaseName, ns);
                        if (bean != null) CheckBean(value, bean, where, depth + 1);
                        return;
                }
            }
        }

        /// <summary>给转换菜单和表格规矩用：工程里的 Addressables key 集合和音效表。</summary>
        public static Result RunForProject()
        {
            var settings = UnityEditor.AddressableAssets.AddressableAssetSettingsDefaultObject.Settings;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            if (settings != null)
                foreach (var group in settings.groups)
                {
                    if (group == null) continue;
                    foreach (var entry in group.entries) keys.Add(entry.address);
                }
            var tables = SoundTables.All();
            return Run(AssetConventions.TablesFolder, AssetConventions.TableWorkFolder, keys.Contains, name => AudioRules.NameProblem(name, null, tables),
                TextTableRules.Options.FromProject(), true);
        }

        internal static void LogErrors(string what, Result result)
        {
            Debug.LogError($"[Tables] {what}：表格有 {result.Errors.Count} 个问题（见 docs/modules/tables-text-and-localization.md）：\n- " +
                           string.Join("\n- ", result.Errors.Take(80)) + (result.Errors.Count > 80 ? $"\n…（一共 {result.Errors.Count} 个）" : ""));
        }

        /// <summary>只提醒的问题（文本超过最大长度）打一条警告；没有就不打。</summary>
        internal static void LogWarnings(Result result)
        {
            if (result.Warnings.Count == 0) return;
            Debug.LogWarning($"[Tables] 提醒（不拦）：{result.Warnings.Count} 条文本超过了表里写的最大长度（估算；准的是出包前的排版检查，docs/modules/tables-text-and-localization.md）：\n- " +
                             string.Join("\n- ", result.Warnings.Take(80)) + (result.Warnings.Count > 80 ? $"\n…（一共 {result.Warnings.Count} 条）" : ""));
        }
    }
}
