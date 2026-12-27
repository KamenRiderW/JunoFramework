using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using JunoFramework.Game.Tables;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 表格规矩：构建前在临时目录重新转一遍表格、查表的约定，并确认工程里的代码和数据是最新的。
    /// docs/modules/tables-text-and-localization.md。出包前（AddressablesBuild 的构建前检查）和菜单 JunoFramework/检查/表格规矩：
    /// 在临时目录重新转一遍（TablePipeline），Luban 的检查（类型、主键重复、#ref、#range……）和 #asset / #sound 都要过；
    /// 转出来的代码和数据要和工程里的一模一样（表格改了没转换、生成的代码被手改、多出来的文件都算问题）；
    /// 每个数据文件在 Config 分组（常驻层）、key 对，Config 分组里只放表格数据；文本表的检查也在转换里，随包的 BootTexts.json 也要一样。
    /// 文本超过最大长度只提醒（打警告）。不在构建时自动转换：改表结构会改代码，要重新编译才能接着构建。
    /// 进 Play 时也查一次（只比源文件的 hash，只提醒）。
    /// </summary>
    public static class TableRules
    {
        internal static void CheckMenu()
        {
            if (Check(out string problem, out string report)) Debug.Log("[Tables] " + report);
            else Debug.LogError("[Tables] " + problem);
        }

        public static bool Check(out string problem, out string report)
        {
            var result = TablePipeline.RunForProject();
            var problems = Compare(result, AssetConventions.TableCodeFolder, AssetConventions.TableDataFolder, AddressableAssetSettingsDefaultObject.Settings,
                AssetConventions.BootTextsPath);
            TablePipeline.LogWarnings(result);
            report = $"表格规矩检查通过（{result.Tables.Count} 张表，#asset {result.AssetReferences} 处、#sound {result.SoundReferences} 处，" +
                     $"文本 {result.TextRows} 条{(result.Warnings.Count > 0 ? $"、{result.Warnings.Count} 条超过最大长度（只提醒）" : "")}，Luban {result.Seconds:F1} 秒）";
            if (problems.Count == 0)
            {
                problem = null;
                TableConverter.WriteSourcesRecord();
                return true;
            }
            problem = RuleHelpers.ProblemList("表格规矩", "docs/modules/tables-text-and-localization.md", problems);
            return false;
        }

        /// <summary>转换结果和工程里的比（正反例也用它，传自己的目录和设置；settings 为 null 时不查分组；bootTextsPath 为 null 时不查随包的启动文字）。返回问题清单。</summary>
        public static List<string> Compare(TablePipeline.Result result, string codeFolder, string dataFolder, AddressableAssetSettings settings,
            string bootTextsPath = null)
        {
            var problems = new List<string>();
            if (!result.Ok)
            {
                problems.AddRange(result.Errors);
                return problems;
            }
            string fix = $"点菜单 {JunoFrameworkTools.MenuConvertTables}";
            CompareFolder(codeFolder, "*.cs", result.Code, "生成的代码", fix, problems);
            CompareFolder(dataFolder, "*.bytes", result.Data, "表格数据", fix, problems);
            if (result.HasServerExport && codeFolder == AssetConventions.TableCodeFolder)
            {
                CompareFolder(AssetConventions.ServerExportTablesFolder + "/Code", "*.cs", result.ServerCode, "服务器的读表代码", fix, problems);
                CompareFolder(AssetConventions.ServerExportTablesFolder + "/Data", "*.bytes", result.ServerData, "服务器的表格数据", fix, problems);
            }
            if (bootTextsPath != null)
            {
                bool exists = File.Exists(bootTextsPath);
                if (result.BootTexts == null && exists) problems.Add($"多出来的 {bootTextsPath}（没有文本表了？{fix} 会删掉它）");
                else if (result.BootTexts != null && !exists) problems.Add($"缺随包的启动文字 {bootTextsPath}（{fix}）");
                else if (result.BootTexts != null && !File.ReadAllBytes(bootTextsPath).SequenceEqual(result.BootTexts))
                    problems.Add($"随包的启动文字 {bootTextsPath} 和文本表转出来的不一样（文本表改了没转换，或者文件被手改了；{fix}）");
            }
            if (settings == null) return problems;

            var group = settings.FindGroup(AssetConventions.ConfigGroup);
            if (group == null)
            {
                problems.Add($"没有 {AssetConventions.ConfigGroup} 分组（{fix} 会建）");
                return problems;
            }
            if (Array.IndexOf(AssetConventions.ResidentGroups, AssetConventions.ConfigGroup) < 0)
                problems.Add($"{AssetConventions.ConfigGroup} 分组要在常驻层（AssetConventions.ResidentGroups）");
            foreach (var info in result.Tables)
            {
                string path = $"{dataFolder}/{info.File}.bytes";
                var entry = settings.FindAssetEntry(AssetDatabase.AssetPathToGUID(path));
                if (entry == null || entry.parentGroup != group)
                    problems.Add($"{path} 不在 {group.Name} 分组（{fix}）");
                else if (entry.address != info.Key)
                    problems.Add($"{path} 的 key 是 {entry.address}，应该是 {info.Key}（{fix}）");
                else if (entry.labels.Count > 0)
                    problems.Add($"{path} 不要打 label（{string.Join("、", entry.labels)}）：表格在第一次进场景时按 key 下载、加载");
            }
            foreach (var entry in group.entries)
                if (!AssetConventions.IsTableDataFile(entry.AssetPath))
                    problems.Add($"{group.Name} 分组只放表格数据（{AssetConventions.TableDataFolder}/ 下的 .bytes），{entry.AssetPath} 不该在这里");
            return problems;
        }

        /// <summary>
        /// 工程里的生成物和这次转出来的逐个比：缺的、不一样的、多出来的各记一条。source 是生成物从哪转出来的（表格、协议），写进提示；
        /// removed 是"多出来的"最可能的原因（表删了、协议文件删了）。协议规矩也用它。
        /// </summary>
        internal static void CompareFolder(string folder, string pattern, IReadOnlyDictionary<string, byte[]> wanted, string what, string fix, List<string> problems,
                                           string source = "表格", string removed = "表删了")
        {
            foreach (var pair in wanted)
            {
                string path = $"{folder}/{pair.Key}";
                if (!File.Exists(path)) problems.Add($"缺{what} {path}（{source}改了没转换？{fix}）");
                else if (!File.ReadAllBytes(path).SequenceEqual(pair.Value)) problems.Add($"{what} {path} 和{source}转出来的不一样（{source}改了没转换，或者文件被手改了；{fix}）");
            }
            if (!Directory.Exists(folder)) return;
            foreach (string file in Directory.GetFiles(folder, pattern, SearchOption.AllDirectories))
            {
                string relative = file.Substring(folder.Length + 1).Replace('\\', '/');
                if (!wanted.ContainsKey(relative)) problems.Add($"多出来的{what} {folder}/{relative}（{removed}？{fix} 会删掉它）");
            }
        }

        /// <summary>工程里每个表格数据文件头里的结构 hash：文件名 → hash（发版信息和热更构建用）。不是表格数据的文件记成 "invalid"。</summary>
        public static Dictionary<string, string> DataHashes()
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!Directory.Exists(AssetConventions.TableDataFolder)) return result;
            foreach (string file in Directory.GetFiles(AssetConventions.TableDataFolder, "*.bytes", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
            {
                string name = file.Substring(AssetConventions.TableDataFolder.Length + 1).Replace('\\', '/');
                result[name] = TableData.TryReadHash(File.ReadAllBytes(file), out uint hash) ? hash.ToString("x8") : "invalid";
            }
            return result;
        }

        // ---- 进 Play 时的提醒（和协议规矩共用 RuleHelpers.InstallPlayModeReminder）----

        [InitializeOnLoadMethod]
        static void InstallPlayModeReminder() =>
            RuleHelpers.InstallPlayModeReminder("[Tables]", "表格", "数据", JunoFrameworkTools.MenuConvertTables,
                TableConverter.ReadSourcesRecord, TableConverter.SourceHashes, () => Check(out string problem, out _) ? null : problem);
    }
}
