using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Luban.SimpleJSON;
using JunoFramework.Game.Tables;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 正反例：用代码生成的小表格真跑一遍 Luban，看表格规矩和转换表格认不认得出对错。
    /// 查的是 TablePipeline、TableConverter、TableRules；菜单 JunoFramework/自检工具/正反例：表格规矩，
    /// 结果看 [TableRulesCheckTest] 日志（最后一行是 PASS / FAIL 数）。测试用的表格由代码生成在 Library/JunoFramework/TableRulesCheck/
    /// （CSV 写数据和登记表、XML 写结构体和枚举，Luban 都认；工程里的表格用 xlsx），每例跑一遍真的 Luban，最后一例检查整个项目。
    /// 文本表另有一套小表格（Library/JunoFramework/TableRulesCheck/text-src）：文本表的检查、生成物、只给检查用的列、Luban 的 text 校验。
    /// </summary>
    public static class TableRulesCheckTest
    {
        const string Tag = "[TableRulesCheckTest]";
        const string Root = "Library/JunoFramework/TableRulesCheck";
        const string Source = Root + "/src";
        const string Work = Root + "/work";
        const string ProjectCode = Root + "/project/code";
        const string ProjectData = Root + "/project/data";
        const string TextSource = Root + "/text-src";
        const string TextWork = Root + "/text-work";

        static int _pass, _fail;

        static readonly HashSet<string> Assets = new HashSet<string> { "UI/A", "UI/B", "UI/Gold" };

        static string SoundProblem(string name) => name == "UiClick" ? null : $"声音 '{name}' 不在任何音效表里";

        public static void Run()
        {
            _pass = _fail = 0;
            try
            {
                var good = Good();
                LubanChecks();
                References();
                Hashes(good);
                Compare(good);
                MachineSettings();
                ReleaseChanges();
                TextTable();
                ConverterTransaction();
            }
            catch (Exception e)
            {
                Check(false, "意外的异常：" + e);
            }

            bool projectOk = TableRules.Check(out string problem, out string report);
            Check(projectOk, projectOk ? "整个项目：" + report : "整个项目：" + problem);

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        // ---- 测试用的表格 ----

        /// <summary>一列：字段名、类型、说明、每一行的值。</summary>
        sealed class Column
        {
            public string Name, Type, Comment;
            public string[] Values;

            public Column(string name, string type, string comment, params string[] values)
            {
                Name = name;
                Type = type;
                Comment = comment;
                Values = values;
            }
        }

        /// <summary>一套表格：Test.TbItem（map，主键 id）、Test.TbGlobal（单例，竖表），结构体 Test.Cost 和枚举 Test.Kind 在 XML 里。</summary>
        sealed class Fixture
        {
            public List<Column> Columns = new List<Column>
            {
                new Column("id", "int", "编号", "1", "2"),
                new Column("name", "string", "名字", "剑", "盾"),
                new Column("kind", "Test.Kind", "种类", "A", "B"),
                new Column("icons", "(list#sep=|),(string#asset)", "图标", "UI/A|UI/B", ""),
                new Column("cost", "Test.Cost", "消耗", "5,UI/Gold", "6,UI/Gold"),
                new Column("when", "datetime", "时间", "2026-10-01 10:00:00", "2026-10-01"),
                new Column("ratio", "float", "小数", "1.5", "0.25"),
                new Column("sfx", "string#sound", "声音", "UiClick", ""),
                new Column("parent", "int#ref=Test.TbItem?", "上一级", "2", "0"),
            };

            public string Module = "Test";
            public string GlobalStartLevel = "1";
            public int KindB = 2;

            public Column this[string name] => Columns.First(c => c.Name == name);

            public void Write()
            {
                if (Directory.Exists(Source)) Directory.Delete(Source, true);
                Directory.CreateDirectory(Source + "/Datas");
                Directory.CreateDirectory(Source + "/Defines");
                File.WriteAllText(Source + "/luban.conf",
                    "{\"groups\":[{\"names\":[\"c\"],\"default\":true},{\"names\":[\"s\"],\"default\":true}]," +
                    "\"schemaFiles\":[{\"fileName\":\"Defines\",\"type\":\"\"},{\"fileName\":\"Datas/__tables__.csv\",\"type\":\"table\"}]," +
                    "\"dataDir\":\"Datas\",\"targets\":[{\"name\":\"client\",\"manager\":\"ConfigTables\",\"groups\":[\"c\"],\"topModule\":\"JunoFramework.Generated\"}],\"xargs\":[]}");
                File.WriteAllText(Source + "/Defines/defs.xml",
                    $"<module name=\"{Module}\">\n" +
                    $"  <enum name=\"Kind\">\n    <var name=\"A\" value=\"1\"/>\n    <var name=\"B\" value=\"{KindB}\"/>\n  </enum>\n" +
                    "  <bean name=\"Cost\" sep=\",\">\n    <var name=\"id\" type=\"int\"/>\n    <var name=\"icon\" type=\"string#asset\"/>\n  </bean>\n" +
                    "</module>\n");
                File.WriteAllText(Source + "/Datas/__tables__.csv",
                    "##var,full_name,value_type,read_schema_from_file,input,index,mode,group,comment,tags,output\n" +
                    $",{Module}.TbItem,{Module}.Item,true,Item.csv,id,map,,,,\n" +
                    $",{Module}.TbGlobal,{Module}.Global,true,Global.csv,,one,,,,\n", new UTF8Encoding(false));
                var sb = new StringBuilder();
                sb.Append("##var," + string.Join(",", Columns.Select(c => Csv(c.Name))) + "\n");
                sb.Append("##type," + string.Join(",", Columns.Select(c => Csv(c.Type.Replace("Test.", Module + ".")))) + "\n");
                sb.Append("##," + string.Join(",", Columns.Select(c => Csv(c.Comment))) + "\n");
                for (int row = 0; row < Columns[0].Values.Length; row++) sb.Append("," + string.Join(",", Columns.Select(c => Csv(c.Values[row]))) + "\n");
                File.WriteAllText(Source + "/Datas/Item.csv", sb.ToString(), new UTF8Encoding(false));
                File.WriteAllText(Source + "/Datas/Global.csv", $"##column,##type,##,\nstart_level,{Csv("int#range=[1,]")},起始等级,{GlobalStartLevel}\n", new UTF8Encoding(false));
            }

            static string Csv(string value) => CsvValue(value);

            public static string CsvValue(string value) =>
                value.IndexOfAny(new[] { ',', '"', '\n' }) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;

            public TablePipeline.Result Run(bool requireText = false)
            {
                Write();
                return TablePipeline.Run(Source, Work, Assets.Contains, SoundProblem, null, requireText);
            }
        }

        static uint ItemHash(TablePipeline.Result r) => r.Tables.First(t => t.FullName.EndsWith(".TbItem")).Hash;
        static byte[] ItemData(TablePipeline.Result r) => r.Data["test_tbitem.bytes"];
        static string Errors(TablePipeline.Result r) => r.Ok ? "没有错误" : string.Join(" | ", r.Errors);

        // ---- 正例 ----

        static TablePipeline.Result Good()
        {
            var r = new Fixture().Run();
            Check(r.Ok && r.Tables.Count == 2 && r.Tables.Any(t => t.Key == "Config/Table/Test/TbItem" && t.File == "test_tbitem" && t.Mode == "map")
                  && r.Tables.Any(t => t.Key == "Config/Table/Test/TbGlobal" && t.Mode == "one"),
                $"正例：两张表都转出来了，key = Config/Table/ + 全名（{Errors(r)}）");
            Check(r.Ok && TableData.TryReadHash(ItemData(r), out uint hash) && hash == ItemHash(r) && r.Data.Count == 2,
                "正例：数据带 8 字节文件头，里面是这张表的结构 hash");
            Check(r.Ok && r.Code.ContainsKey("ConfigTables.cs") && r.Code.ContainsKey("Test/TbItem.cs") && r.Code.ContainsKey(TablePipeline.SchemasFileName)
                  && Encoding.UTF8.GetString(r.Code[TablePipeline.SchemasFileName]).Contains($"0x{ItemHash(r):x8}u"),
                "正例：生成的代码里有 ConfigTables、每张表的类，TableSchemas 里记着结构 hash");
            Check(r.Ok && Encoding.UTF8.GetString(r.Code["Test/TbItem.cs"]).Contains("TableLog.MissingKey") && Encoding.UTF8.GetString(r.Code["ConfigTables.cs"]).Contains("TableLoad.Build"),
                "正例：用的是改过的模板（Get 找不到打日志、每张表单独读）");
            Check(r.Ok && r.AssetReferences == 4 && r.SoundReferences == 1,
                $"正例：#asset 查了 4 处（列表里的、结构体里的；空的不查），#sound 查了 1 处（实际 {r.AssetReferences}、{r.SoundReferences}）");
            return r;
        }

        // ---- Luban 自己的检查（--strict）和表名 ----

        static void LubanChecks()
        {
            var f = new Fixture();
            f["id"].Values[0] = "abc";
            var r = f.Run();
            Check(!r.Ok && r.Errors.Any(e => e.Contains("abc") && e.Contains("int")), $"反例：int 列填了字母 → 失败，说清是哪一格（{Errors(r)}）");

            f = new Fixture();
            f["id"].Values[1] = "1";
            r = f.Run();
            Check(!r.Ok, $"反例：主键重复 → 失败（{Errors(r)}）");

            f = new Fixture();
            f["parent"].Values[0] = "9";
            r = f.Run();
            Check(!r.Ok && r.Errors.Any(e => e.Contains("parent = 9") && e.Contains("不存在") && !e.Contains(":/")), $"反例：#ref 引用的 id 不存在 → 失败，说清是哪条记录（路径去掉了 Tables 目录前面的部分）（{Errors(r)}）");

            f = new Fixture { GlobalStartLevel = "0" };
            r = f.Run();
            Check(!r.Ok && r.Errors.Any(e => e.Contains("start_level") && e.Contains("范围")), $"反例：#range 超出范围 → 失败，说清是哪个值（{Errors(r)}）");

            f = new Fixture { Module = "test" };
            r = f.Run();
            Check(!r.Ok && r.Errors.Any(e => e.Contains("PascalCase")), $"反例：模块名小写（key 不合规矩）→ 失败（{Errors(r)}）");

            f = new Fixture();
            f.Columns.Add(new Column("item", "int", "和记录类型同名", "1", "2"));
            r = f.Run();
            Check(!r.Ok, $"反例：字段名和记录类型同名（生成的 C# 编译不过）→ 失败（{Errors(r)}）");
        }

        // ---- #asset / #sound ----

        static void References()
        {
            var f = new Fixture();
            f["icons"].Values[0] = "UI/A|UI/Missing";
            var r = f.Run();
            Check(!r.Ok && r.Errors.Count == 1 && r.Errors[0].Contains("UI/Missing") && r.Errors[0].Contains("Test.TbItem（id = 1）.icons"),
                $"反例：列表里的 #asset 有一个不在 Addressables 里 → 失败，说清是哪张表哪一条哪个字段（{Errors(r)}）");

            f = new Fixture();
            f["cost"].Values[1] = "6,UI/Nope";
            r = f.Run();
            Check(!r.Ok && r.Errors.Count == 1 && r.Errors[0].Contains("UI/Nope") && r.Errors[0].Contains("id = 2") && r.Errors[0].Contains(".cost.icon"),
                $"反例：结构体字段上的 #asset 也查（{Errors(r)}）");

            f = new Fixture();
            f["sfx"].Values[0] = "NoSuchSound";
            r = f.Run();
            Check(!r.Ok && r.Errors.Count == 1 && r.Errors[0].Contains("NoSuchSound") && r.Errors[0].Contains("#sound"), $"反例：#sound 的名字不在音效表里 → 失败（{Errors(r)}）");
        }

        // ---- 结构 hash ----

        static void Hashes(TablePipeline.Result good)
        {
            uint h0 = ItemHash(good);
            var again = new Fixture().Run();
            Check(again.Ok && ItemData(again).SequenceEqual(ItemData(good)) && again.Code.Count == good.Code.Count
                  && again.Code.All(p => good.Code.TryGetValue(p.Key, out var b) && b.SequenceEqual(p.Value)),
                "同样的表格转两次，代码和数据的字节完全一样");

            var f = new Fixture();
            f["name"].Comment = "改了说明";
            var r = f.Run();
            Check(r.Ok && ItemHash(r) == h0 && ItemData(r).SequenceEqual(ItemData(good)), "只改说明：结构 hash 和数据都不变");

            f = new Fixture();
            f["name"].Values[0] = "刀";
            r = f.Run();
            Check(r.Ok && ItemHash(r) == h0 && !ItemData(r).SequenceEqual(ItemData(good)), "只改数据：结构 hash 不变、数据变了（能热更）");

            f = new Fixture();
            f["parent"].Type = "int";
            r = f.Run();
            Check(r.Ok && ItemHash(r) == h0, "只改标记（去掉 #ref）：结构 hash 不变（二进制的样子没变）");

            f = new Fixture();
            f["ratio"].Type = "double";
            r = f.Run();
            Check(r.Ok && ItemHash(r) != h0, "改字段类型（float → double）：结构 hash 变了");

            f = new Fixture();
            int name = f.Columns.FindIndex(c => c.Name == "name"), kind = f.Columns.FindIndex(c => c.Name == "kind");
            (f.Columns[name], f.Columns[kind]) = (f.Columns[kind], f.Columns[name]);
            r = f.Run();
            Check(r.Ok && ItemHash(r) != h0, "换两列的顺序：结构 hash 变了");

            f = new Fixture();
            f.Columns.Add(new Column("extra", "int", "新加的列", "1", "2"));
            r = f.Run();
            Check(r.Ok && ItemHash(r) != h0, "加一列：结构 hash 变了");

            f = new Fixture { KindB = 3 };
            r = f.Run();
            Check(r.Ok && ItemHash(r) != h0, "表用到的枚举改了项的值：结构 hash 变了");
        }

        // ---- 和工程里的比 ----

        static void Compare(TablePipeline.Result good)
        {
            void WriteProject()
            {
                if (Directory.Exists(Root + "/project")) Directory.Delete(Root + "/project", true);
                foreach (var p in good.Code) Write(ProjectCode + "/" + p.Key, p.Value);
                foreach (var p in good.Data) Write(ProjectData + "/" + p.Key, p.Value);
            }

            WriteProject();
            var problems = TableRules.Compare(good, ProjectCode, ProjectData, null);
            Check(problems.Count == 0, $"工程里的和转出来的一样：没有问题（{string.Join(" | ", problems)}）");

            WriteProject();
            var data = File.ReadAllBytes(ProjectData + "/test_tbitem.bytes");
            data[data.Length - 1] ^= 1;
            File.WriteAllBytes(ProjectData + "/test_tbitem.bytes", data);
            problems = TableRules.Compare(good, ProjectCode, ProjectData, null);
            Check(problems.Count == 1 && problems[0].Contains("test_tbitem.bytes") && problems[0].Contains("不一样"), $"反例：表格改了没转换（数据不一样）（{string.Join(" | ", problems)}）");

            WriteProject();
            File.AppendAllText(ProjectCode + "/Test/TbItem.cs", "// 手改\n");
            problems = TableRules.Compare(good, ProjectCode, ProjectData, null);
            Check(problems.Count == 1 && problems[0].Contains("TbItem.cs"), $"反例：生成的代码被手改了（{string.Join(" | ", problems)}）");

            WriteProject();
            Write(ProjectData + "/old_table.bytes", new byte[] { 1 });
            problems = TableRules.Compare(good, ProjectCode, ProjectData, null);
            Check(problems.Count == 1 && problems[0].Contains("多出来的") && problems[0].Contains("old_table.bytes"), $"反例：多出来的数据文件（表删了没转换）（{string.Join(" | ", problems)}）");

            WriteProject();
            File.Delete(ProjectData + "/test_tbglobal.bytes");
            problems = TableRules.Compare(good, ProjectCode, ProjectData, null);
            Check(problems.Count == 1 && problems[0].Contains("缺") && problems[0].Contains("test_tbglobal.bytes"), $"反例：缺数据文件（{string.Join(" | ", problems)}）");

            var f = new Fixture();
            f["id"].Values[0] = "abc";
            var broken = f.Run();
            problems = TableRules.Compare(broken, ProjectCode, ProjectData, null);
            Check(problems.Count > 0 && problems.SequenceEqual(broken.Errors), "反例：表格本身有错时，比较的结果就是这些错误");
        }

        static void Write(string path, byte[] bytes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, bytes);
        }

        // ---- 文本表 ----

        /// <summary>一套带文本表的小表格：Text.TbText（key、zh、en，用途和最大长度在 e 分组）+ Test.TbItem（name 是 text 类型）。</summary>
        sealed class TextFixture
        {
            public List<string[]> Rows = new List<string[]>
            {
                new[] { "Boot.Retry", "重试", "Retry", "Loading 的按钮", "10" },
                new[] { "Common.Ok", "确定", "OK", "确认框的按钮", "8" },
                new[] { "Item.Sword", "剑", "Sword", "道具名", "" },
                new[] { "Growth.LevelUp", "升级了！Lv.{level}", "Level up! Lv.{level}", "飘字", "" },
            };
            public string ItemName = "Item.Sword";
            public string Mode = "map";
            public string[] Languages = { "zh", "en" };
            public string Fallback = "en";

            public void Write()
            {
                if (Directory.Exists(TextSource)) Directory.Delete(TextSource, true);
                Directory.CreateDirectory(TextSource + "/Datas");
                File.WriteAllText(TextSource + "/luban.conf",
                    "{\"groups\":[{\"names\":[\"c\"],\"default\":true},{\"names\":[\"s\"],\"default\":true},{\"names\":[\"e\"],\"default\":false}]," +
                    "\"schemaFiles\":[{\"fileName\":\"Datas/__tables__.csv\",\"type\":\"table\"}],\"dataDir\":\"Datas\"," +
                    "\"targets\":[{\"name\":\"client\",\"manager\":\"ConfigTables\",\"groups\":[\"c\"],\"topModule\":\"JunoFramework.Generated\"}," +
                    "{\"name\":\"editor\",\"manager\":\"ConfigTables\",\"groups\":[\"c\",\"e\"],\"topModule\":\"JunoFramework.Generated\"}]," +
                    "\"xargs\":[\"l10n.provider=default\",\"l10n.textFile.path=Datas/Text.csv\",\"l10n.textFile.keyFieldName=key\"]}");
                File.WriteAllText(TextSource + "/Datas/__tables__.csv",
                    "##var,full_name,value_type,read_schema_from_file,input,index,mode,group,comment,tags,output\n" +
                    ",Test.TbItem,Test.Item,true,Item.csv,id,map,,,,\n" +
                    $",Text.TbText,Text.TextRow,true,Text.csv,key,{Mode},,,,\n", new UTF8Encoding(false));
                File.WriteAllText(TextSource + "/Datas/Item.csv", $"##var,id,name\n##type,int,text\n##,编号,名字\n,1,{ItemName}\n", new UTF8Encoding(false));
                var sb = new StringBuilder("##var,key,zh,en,usage,max_length\n##type,string,string,string,string,int\n##group,,,,e,e\n##,key,中文,English,用途,最大长度\n");
                foreach (var row in Rows) sb.Append("," + string.Join(",", row.Select(Fixture.CsvValue)) + "\n");
                File.WriteAllText(TextSource + "/Datas/Text.csv", sb.ToString(), new UTF8Encoding(false));
            }

            public TablePipeline.Result Run()
            {
                Write();
                return TablePipeline.Run(TextSource, TextWork, _ => true, _ => null, new TextTableRules.Options { Languages = Languages, Fallback = Fallback }, true);
            }

            public string[] this[string key] => Rows.First(r => r[0] == key);
        }

        static string Text(TablePipeline.Result r, string file) => r.Code.TryGetValue(file, out var b) ? Encoding.UTF8.GetString(b) : "";

        static void TextTable()
        {
            var good = new TextFixture().Run();
            string boot = good.BootTexts != null ? Encoding.UTF8.GetString(good.BootTexts) : "";
            Check(good.Ok && good.TextRows == 4 && good.TextLanguages.SequenceEqual(new[] { "zh", "en" }) && good.Warnings.Count == 0,
                $"文本表 正例：4 条、语言列 zh、en，没有提醒（{Errors(good)}）");
            Check(good.Ok && Text(good, TextTableRules.ColumnsFileName).Contains("case \"zh\": pick = r => r.Zh;") && Text(good, TextTableRules.ColumnsFileName).Contains("case \"en\": pick = r => r.En;"),
                "文本表 正例：生成 TextColumns.cs（按语言取文字）");
            Check(good.Ok && boot.Contains("Boot.Retry") && boot.Contains("重试") && !boot.Contains("Common.Ok"), "文本表 正例：BootTexts.json 只有 Boot. 开头的行（所有语言）");
            var rows = good.Ok ? JSON.Parse(File.ReadAllText(TextWork + "/json/text_tbtext.json", Encoding.UTF8)) : null;
            Check(good.Ok && rows != null && rows[0].HasKey("zh") && !rows[0].HasKey("usage") && !rows[0].HasKey("max_length") && !Text(good, "Text/TextRow.cs").Contains("Usage"),
                "文本表 正例：用途、最大长度不进客户端的数据和代码（e 分组）");

            var f = new TextFixture();
            f["Item.Sword"][3] = "改了用途";
            f["Common.Ok"][4] = "20";
            var r = f.Run();
            uint Hash(TablePipeline.Result x) => x.Tables.First(t => t.FullName == "Text.TbText").Hash;
            Check(r.Ok && good.Ok && Hash(r) == Hash(good) && r.Data["text_tbtext.bytes"].SequenceEqual(good.Data["text_tbtext.bytes"]),
                "文本表：改用途、最大长度，结构 hash 和数据都不变（不用热更）");

            f = new TextFixture();
            f.Rows.Add(new[] { "login.fail", "失败", "Failed", "", "" });
            r = f.Run();
            Check(!r.Ok && r.Errors.Any(e => e.Contains("login.fail") && e.Contains("格式")), $"文本表 反例：key 不是 模块.名字（首字母大写）→ 失败（{Errors(r)}）");

            f = new TextFixture();
            f["Common.Ok"][2] = "";
            r = f.Run();
            Check(!r.Ok && r.Errors.Any(e => e.Contains("Common.Ok") && e.Contains("en 是空的")), $"文本表 反例：上线的语言有一行没填 → 失败（{Errors(r)}）");

            f = new TextFixture { Languages = new[] { "zh" }, Fallback = "zh" };
            f["Common.Ok"][2] = "";
            r = f.Run();
            Check(r.Ok, $"文本表：没上线的语言（翻译到一半）可以空着（{Errors(r)}）");

            f = new TextFixture();
            f["Growth.LevelUp"][2] = "Level up!";
            r = f.Run();
            Check(!r.Ok && r.Errors.Any(e => e.Contains("Growth.LevelUp") && e.Contains("占位符不一样")), $"文本表 反例：各语言的占位符不一样 → 失败（{Errors(r)}）");

            f = new TextFixture();
            f["Growth.LevelUp"][1] = "升级了！Lv.{level";
            f["Growth.LevelUp"][2] = "Level up! Lv.{level";
            r = f.Run();
            Check(!r.Ok && r.Errors.Any(e => e.Contains("Growth.LevelUp") && e.Contains("占位符写错")), $"文本表 反例：占位符的 {{ 没有对应的 }} → 失败（{Errors(r)}）");

            f = new TextFixture();
            f["Common.Ok"][2] = "Confirm the choice";
            r = f.Run();
            Check(r.Ok && r.Warnings.Count == 1 && r.Warnings[0].Contains("Common.Ok") && r.Warnings[0].Contains("长度 18") && r.Warnings[0].Contains("最大长度 8"),
                $"文本表：超过最大长度只提醒、照样转换（{Errors(r)}；{string.Join(" | ", r.Warnings)}）");

            f = new TextFixture();
            f["Common.Ok"][1] = "确定一下";
            r = f.Run();
            Check(r.Ok && r.Warnings.Count == 0, $"文本表：汉字算 2 个半角字符（\"确定一下\" 长度 8，最大长度 8 不提醒；{string.Join(" | ", r.Warnings)}）");

            f = new TextFixture { Languages = new[] { "zh", "en", "ja" } };
            r = f.Run();
            Check(!r.Ok && r.Errors.Any(e => e.Contains("ja")), $"文本表 反例：上线的语言在文本表里没有这一列 → 失败（{Errors(r)}）");

            f = new TextFixture { Fallback = "fr" };
            r = f.Run();
            Check(!r.Ok && r.Errors.Any(e => e.Contains("后备语言")), $"文本表 反例：后备语言不在上线的语言里 → 失败（{Errors(r)}）");

            f = new TextFixture { ItemName = "Item.Shield" };
            r = f.Run();
            Check(!r.Ok && r.Errors.Any(e => e.Contains("Item.Shield") && e.Contains("文本 key")), $"文本表 反例：别的表 text 字段填了文本表里没有的 key → Luban 拦下（{Errors(r)}）");

            f = new TextFixture { Mode = "list" };
            r = f.Run();
            Check(!r.Ok && r.Errors.Any(e => e.Contains("map")), $"文本表 反例：文本表不是 map 表 → 失败（{Errors(r)}）");

            r = new Fixture().Run(requireText: true);
            Check(!r.Ok && r.Errors.Any(e => e.Contains("没有文本表")), $"文本表 反例：工程里没有文本表（GameText 要读它）→ 失败（{Errors(r)}）");

            int w(string text) => TextTableRules.DisplayWidth(text, 6);
            Check(w("设置") == 4 && w("Settings") == 8 && w("{level}x") == 7 && w("ab\ncde") == 3 && w("{{x}}") == 3 && w("确定，") == 6,
                $"最大长度的算法：汉字、全角标点算 2，占位符算 6，花括号本身算 1，按最长的一行（{w("设置")}、{w("Settings")}、{w("{level}x")}、{w("ab\ncde")}、{w("{{x}}")}、{w("确定，")}）");

            // 随包的启动阶段文字和工程里的比
            if (good.Ok)
            {
                string bootPath = Root + "/project/BootTexts.json";
                Write(bootPath, good.BootTexts);
                var problems = TableRules.Compare(good, TextWork + "/none-code", TextWork + "/none-data", null, bootPath)
                    .Where(p => p.Contains("BootTexts")).ToList();
                Check(problems.Count == 0, $"随包的启动阶段文字和转出来的一样：没有问题（{string.Join(" | ", problems)}）");
                File.AppendAllText(bootPath, " ");
                problems = TableRules.Compare(good, TextWork + "/none-code", TextWork + "/none-data", null, bootPath).Where(p => p.Contains("BootTexts")).ToList();
                Check(problems.Count == 1 && problems[0].Contains("不一样"), $"反例：随包的启动阶段文字和文本表转出来的不一样（{string.Join(" | ", problems)}）");
            }
        }

        // ---- 转换的机器设置 ----

        static void MachineSettings()
        {
            var r = new Fixture().Run();
            var rows = JSON.Parse(File.ReadAllText(Work + "/json/test_tbitem.json", Encoding.UTF8));
            Check(r.Ok && rows[0]["when"].AsLong == 1790820000L && rows[1]["when"].AsLong == 1790784000L,
                $"datetime 按北京时间换算（2026-10-01 10:00:00 → 1790820000，和这台机器的时区无关；实际 {rows[0]["when"].Value}）");
            Check(r.Ok && Math.Abs(rows[0]["ratio"].AsFloat - 1.5f) < 1e-6f && Math.Abs(rows[1]["ratio"].AsFloat - 0.25f) < 1e-6f,
                "写成文字的小数按 . 解析（Luban 用 invariant 模式跑，不跟系统区域走）");
        }

        // ---- 发版信息里的表结构（热更构建用） ----

        static void ReleaseChanges()
        {
            var atRelease = new Dictionary<string, string> { { "a.bytes", "1" }, { "b.bytes", "2" } };
            var changes = ReleaseInfo.TableChanges(atRelease, new Dictionary<string, string> { { "a.bytes", "1" }, { "b.bytes", "3" }, { "c.bytes", "4" } });
            Check(changes.Count == 2 && changes.Any(c => c.StartsWith("b.bytes") && c.Contains("结构变了")) && changes.Any(c => c.StartsWith("c.bytes") && c.Contains("新加")),
                $"热更构建：结构变了、新加的表都算（{string.Join(" | ", changes)}）");
            changes = ReleaseInfo.TableChanges(atRelease, new Dictionary<string, string> { { "a.bytes", "1" } });
            bool same = ReleaseInfo.TableChanges(atRelease, new Dictionary<string, string>(atRelease)).Count == 0;
            Check(changes.Count == 1 && changes[0].StartsWith("b.bytes") && changes[0].Contains("删掉") && same, "热更构建：删掉的表也算，一样时没有变化");
        }

        // ---- 同步生成物的事务 ----

        /// <summary>
        /// 转换结果同步是事务：成功时只留下新文件；第二个输出写失败、EnsureEntries 抛异常、写记录失败时，
        /// 目标目录、.meta、SourcesRecord 都原样保留；还原本身也失败时，原始异常放在 InnerException 里。
        /// 全部在 Library/JunoFramework/TableRulesCheck/converter 下做，不碰真实生成物和记录。
        /// </summary>
        static void ConverterTransaction()
        {
            var targets = ConverterTargets();
            try
            {
                SyncSucceeds(targets);
                StageWriteFails(targets);
                RefreshFails(targets);
                EnsureEntriesFails(targets);
                AddressablesSavedFails(targets);
                RecordWriteFails(targets);
                RestoreFailureKeepsOriginal(targets);
            }
            finally
            {
                TableConverter.BeforeStageWriteForTest = null;
                TableConverter.BeforeEnsureEntriesForTest = null;
                TableConverter.AfterEntriesSavedForTest = null;
                TableConverter.BeforeRefreshForTest = null;
                TableConverter.BeforeRestoreForTest = null;
            }
        }

        static void SyncSucceeds(TableConverter.SyncTargets targets)
        {
            SeedConverterTargets(targets);
            bool ok = TableConverter.SyncResult(ConverterResult(), targets, out string report);
            Check(ok && report.Contains("转换完成"), $"同步成功：返回成功并报告完成（{report.Split('\n')[0]}）");
            Check(ReadText(targets.CodeFolder + "/A.cs") == "new-code-a" && ReadText(targets.CodeFolder + "/NewModule/B.cs") == "new-code-b"
                  && !File.Exists(targets.CodeFolder + "/OldModule/Old.cs") && !File.Exists(targets.CodeFolder + "/OldModule/Old.cs.meta")
                  && !Directory.Exists(targets.CodeFolder + "/OldModule") && !File.Exists(targets.CodeFolder + "/OldModule.meta"),
                "同步成功：代码换成新的，多出来的旧代码、空目录和它们的 .meta 都删了");
            Check(ReadText(targets.DataFolder + "/a.bytes") == "new-data-a" && !File.Exists(targets.DataFolder + "/old_extra.bytes")
                  && !File.Exists(targets.DataFolder + "/old_extra.bytes.meta"),
                "同步成功：数据换成新的，多出来的旧数据连 .meta 删了");
            Check(ReadText(targets.BootTextsPath) == "new-boot", "同步成功：启动阶段文字换成新的");
            Check(ReadText(targets.SourcesRecordPath) != "OLD-RECORD" && ReadText(targets.SourcesRecordPath).Contains("\"files\"")
                  && !File.Exists(targets.SourcesRecordPath + ".tmp"),
                "同步成功：记录最后原子写，没有留下 .tmp");
            Check(EmptyOrMissing(targets.StagingFolder) && EmptyOrMissing(targets.BackupFolder), "同步成功：没有留下临时目录和备份目录");
        }

        static void StageWriteFails(TableConverter.SyncTargets targets)
        {
            SeedConverterTargets(targets);
            string before = ConverterTree(targets);
            int staged = 0;
            TableConverter.BeforeStageWriteForTest = path =>
            {
                if (++staged == 2) throw new IOException("模拟第二个输出写失败");
            };
            Exception caught = Capture(() => TableConverter.SyncResult(ConverterResult(), targets, out _));
            TableConverter.BeforeStageWriteForTest = null;

            Check(caught is IOException && caught.Message == "模拟第二个输出写失败",
                $"第二个输出写失败：抛出的还是原始异常（{caught?.GetType().Name}: {caught?.Message}）");
            Check(ConverterTree(targets) == before, "第二个输出写失败：目标目录、.meta、记录都原样保留");
            Check(EmptyOrMissing(targets.StagingFolder) && EmptyOrMissing(targets.BackupFolder), "第二个输出写失败：没有留下临时目录和备份目录");
        }

        static void RefreshFails(TableConverter.SyncTargets targets)
        {
            SeedConverterTargets(targets);
            string before = ConverterTree(targets);
            TableConverter.BeforeRefreshForTest = () => throw new IOException("模拟刷新资源失败");
            Exception caught = Capture(() => TableConverter.SyncResult(ConverterResult(), targets, out _));
            TableConverter.BeforeRefreshForTest = null;

            Check(caught is IOException && caught.Message == "模拟刷新资源失败",
                $"刷新资源失败：抛出的还是原始异常（{caught?.GetType().Name}: {caught?.Message}）");
            Check(ConverterTree(targets) == before, "刷新资源失败：目标目录、.meta、记录都原样保留");
            Check(EmptyOrMissing(targets.StagingFolder) && EmptyOrMissing(targets.BackupFolder), "刷新资源失败：没有留下临时目录和备份目录");
        }

        /// <summary>
        /// Addressables 分组/条目已经改完、保存后失败：EnsureEntries 自己按快照把条目挪回原分组、key 和 label 改回去，
        /// 文件事务也回滚；工程里的 Config 条目必须和测试前一样。
        /// </summary>
        static void AddressablesSavedFails(TableConverter.SyncTargets targets)
        {
            SeedConverterTargets(targets);
            targets.ManageAddressables = true;
            string before = ConverterTree(targets);
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            string path = AssetConventions.TableDataFolder + "/text_tbtext.bytes";
            string guid = AssetDatabase.AssetPathToGUID(path);
            var entry = settings != null ? settings.FindAssetEntry(guid) : null;
            if (entry == null || entry.parentGroup == null)
            {
                targets.ManageAddressables = false;
                Check(false, "Addressables 保存后失败：工程里没有 text_tbtext.bytes 的 Config 条目，跳过");
                return;
            }

            string originalAddress = entry.address;
            var originalGroup = entry.parentGroup;
            var originalLabels = entry.labels.ToList();
            var result = ConverterResult();
            result.Tables.Add(new TablePipeline.TableInfo
            {
                FullName = "Text.TbText",
                File = "text_tbtext",
                Key = "Config/Table/Ticket07-Must-Rollback",
                Mode = "map",
            });

            Exception caught = null;
            bool restored = false;
            try
            {
                TableConverter.AfterEntriesSavedForTest = () => throw new IOException("模拟 Addressables 保存后失败");
                caught = Capture(() => TableConverter.SyncResult(result, targets, out _));
                var after = settings.FindAssetEntry(guid);
                restored = after != null && after.address == originalAddress && after.parentGroup == originalGroup
                           && after.labels.Count == originalLabels.Count && originalLabels.All(after.labels.Contains);
            }
            finally
            {
                TableConverter.AfterEntriesSavedForTest = null;
                targets.ManageAddressables = false;
                // 兜底：回滚有 bug 时也不能把工程的 Config 条目留成测试用的 key。
                RestoreEntry(settings, guid, originalGroup, originalAddress, originalLabels);
            }

            Check(caught is IOException && caught.Message == "模拟 Addressables 保存后失败",
                $"Addressables 保存后失败：抛出的还是原始异常（{caught?.GetType().Name}: {caught?.Message}）");
            Check(restored, "Addressables 保存后失败：条目挪回原分组，key 和 label 改回原样");
            Check(ConverterTree(targets) == before, "Addressables 保存后失败：目标目录、.meta、记录都原样保留");
        }

        static void EnsureEntriesFails(TableConverter.SyncTargets targets)
        {
            SeedConverterTargets(targets);
            targets.ManageAddressables = true;
            string before = ConverterTree(targets);
            TableConverter.BeforeEnsureEntriesForTest = () => throw new IOException("模拟 Addressables 条目失败");
            Exception caught = Capture(() => TableConverter.SyncResult(ConverterResult(), targets, out _));
            TableConverter.BeforeEnsureEntriesForTest = null;
            targets.ManageAddressables = false;

            Check(caught is IOException && caught.Message == "模拟 Addressables 条目失败",
                $"EnsureEntries 抛异常：抛出的还是原始异常（{caught?.GetType().Name}: {caught?.Message}）");
            Check(ConverterTree(targets) == before, "EnsureEntries 抛异常：目标目录、.meta、记录都原样保留");
            Check(EmptyOrMissing(targets.StagingFolder) && EmptyOrMissing(targets.BackupFolder), "EnsureEntries 抛异常：没有留下临时目录和备份目录");
        }

        static void RecordWriteFails(TableConverter.SyncTargets targets)
        {
            SeedConverterTargets(targets);
            string before = ConverterTree(targets);
            string recordBefore = ReadText(targets.SourcesRecordPath);
            Exception caught;
            using (new FileStream(targets.SourcesRecordPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                caught = Capture(() => TableConverter.SyncResult(ConverterResult(), targets, out _));
            }

            Check(caught is IOException, $"写记录失败：抛出文件系统异常（{caught?.GetType().Name}: {caught?.Message}）");
            Check(ConverterTree(targets) == before && ReadText(targets.SourcesRecordPath) == recordBefore,
                "写记录失败：旧记录和目标文件都原样保留");
            Check(!File.Exists(targets.SourcesRecordPath + ".tmp"), "写记录失败：没有留下 .tmp");
            Check(EmptyOrMissing(targets.StagingFolder) && EmptyOrMissing(targets.BackupFolder), "写记录失败：没有留下临时目录和备份目录");
        }

        static void RestoreFailureKeepsOriginal(TableConverter.SyncTargets targets)
        {
            SeedConverterTargets(targets);
            targets.ManageAddressables = true;
            TableConverter.BeforeEnsureEntriesForTest = () => throw new IOException("模拟 Addressables 条目失败");
            TableConverter.BeforeRestoreForTest = _ => throw new IOException("模拟还原失败");
            Exception caught = Capture(() => TableConverter.SyncResult(ConverterResult(), targets, out _));
            TableConverter.BeforeEnsureEntriesForTest = null;
            TableConverter.BeforeRestoreForTest = null;
            targets.ManageAddressables = false;

            Check(caught is IOException && caught.Message.Contains("回滚也没能完全还原") && caught.Message.Contains("模拟还原失败")
                  && caught.Message.Contains("原始错误：模拟 Addressables 条目失败"),
                $"还原也失败：异常文字说明回滚失败和原始错误（{caught?.Message}）");
            Check(caught?.InnerException is IOException && caught.InnerException.Message == "模拟 Addressables 条目失败",
                "还原也失败：原始异常放在 InnerException 里，没有被回滚异常覆盖");
        }

        static TableConverter.SyncTargets ConverterTargets()
        {
            string root = Root + "/converter";
            return new TableConverter.SyncTargets
            {
                CodeFolder = root + "/project/code",
                DataFolder = root + "/project/data",
                BootTextsPath = root + "/project/BootTexts.json",
                SourcesRecordPath = root + "/project/TableSources.json",
                StagingFolder = root + "/staging",
                BackupFolder = root + "/backup",
                ManageAddressables = false,
            };
        }

        static void SeedConverterTargets(TableConverter.SyncTargets targets)
        {
            if (Directory.Exists(Root + "/converter")) Directory.Delete(Root + "/converter", true);
            WriteText(targets.CodeFolder + "/A.cs", "old-a");
            WriteText(targets.CodeFolder + "/A.cs.meta", "meta-a");
            WriteText(targets.CodeFolder + "/OldModule/Old.cs", "old-code");
            WriteText(targets.CodeFolder + "/OldModule/Old.cs.meta", "meta-old-code");
            WriteText(targets.CodeFolder + "/OldModule.meta", "meta-old-dir");
            WriteText(targets.DataFolder + "/a.bytes", "old-data-a");
            WriteText(targets.DataFolder + "/a.bytes.meta", "meta-data-a");
            WriteText(targets.DataFolder + "/old_extra.bytes", "old-extra");
            WriteText(targets.DataFolder + "/old_extra.bytes.meta", "meta-extra");
            WriteText(targets.BootTextsPath, "old-boot");
            WriteText(targets.BootTextsPath + ".meta", "meta-boot");
            WriteText(targets.SourcesRecordPath, "OLD-RECORD");
        }

        static TablePipeline.Result ConverterResult()
        {
            var result = new TablePipeline.Result();
            result.Code["A.cs"] = Encoding.UTF8.GetBytes("new-code-a");
            result.Code["NewModule/B.cs"] = Encoding.UTF8.GetBytes("new-code-b");
            result.Data["a.bytes"] = Encoding.UTF8.GetBytes("new-data-a");
            result.BootTexts = Encoding.UTF8.GetBytes("new-boot");
            return result;
        }

        static string ConverterTree(TableConverter.SyncTargets targets)
        {
            return FolderTree(targets.CodeFolder) + FolderTree(targets.DataFolder) + FileState(targets.BootTextsPath) + FileState(targets.SourcesRecordPath);
        }

        static string FolderTree(string folder)
        {
            var sb = new StringBuilder();
            sb.Append("ROOT ").Append(folder).Append(Directory.Exists(folder) ? " exists" : " missing").Append('\n');
            if (!Directory.Exists(folder)) return sb.ToString();
            foreach (string dir in Directory.GetDirectories(folder, "*", SearchOption.AllDirectories).OrderBy(d => d, StringComparer.Ordinal))
                sb.Append("D ").Append(dir.Substring(folder.Length).Replace('\\', '/')).Append('\n');
            foreach (string file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
                sb.Append("F ").Append(file.Substring(folder.Length).Replace('\\', '/')).Append('=')
                    .Append(Convert.ToBase64String(File.ReadAllBytes(file))).Append('\n');
            return sb.ToString();
        }

        static string FileState(string path) => path + "=" + (File.Exists(path) ? Convert.ToBase64String(File.ReadAllBytes(path)) : "<missing>") + "\n";

        static string ReadText(string path) => File.Exists(path) ? File.ReadAllText(path) : null;

        static void WriteText(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, text);
        }

        static bool EmptyOrMissing(string folder) => !Directory.Exists(folder) || !Directory.EnumerateFileSystemEntries(folder).Any();

        static Exception Capture(Action action)
        {
            try
            {
                action();
                return null;
            }
            catch (Exception e)
            {
                return e;
            }
        }

        /// <summary>测试兜底：把 Config 条目强制改回测试前的位置、key 和 label。</summary>
        static void RestoreEntry(AddressableAssetSettings settings, string guid, AddressableAssetGroup group, string address, List<string> labels)
        {
            if (settings == null || group == null) return;
            var entry = settings.FindAssetEntry(guid);
            if (entry == null || entry.parentGroup != group || entry.address != address
                || entry.labels.Count != labels.Count || labels.Any(l => !entry.labels.Contains(l)))
            {
                entry = settings.CreateOrMoveEntry(guid, group, false, false);
                entry.SetAddress(address, false);
                foreach (string label in entry.labels.ToList())
                {
                    if (!labels.Contains(label)) entry.SetLabel(label, false, false, false);
                }
                foreach (string label in labels)
                {
                    if (!entry.labels.Contains(label)) entry.SetLabel(label, true, false, false);
                }
                settings.SetDirty(AddressableAssetSettings.ModificationEvent.BatchModification, null, true, true);
                AssetDatabase.SaveAssets();
            }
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
