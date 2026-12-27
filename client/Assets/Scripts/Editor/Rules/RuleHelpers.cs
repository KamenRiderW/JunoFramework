using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 几份规矩检查共用的小工具：拼问题清单的文字，进 Play 时提醒源文件改了还没转换。
    /// 问题清单最多列 80 条；"源文件改过、还没转换"的进 Play 提醒由表格规矩、协议规矩各装一个。
    /// </summary>
    internal static class RuleHelpers
    {
        /// <summary>"X 检查有 N 个问题（见 doc）：" 加逐条清单；超过 max 条只列前 max 条、注明总数。</summary>
        public static string ProblemList(string rule, string doc, IReadOnlyList<string> problems, int max = 80) =>
            $"{rule}检查有 {problems.Count} 个问题（见 {doc}）：\n- " + string.Join("\n- ", problems.Take(max)) +
            (problems.Count > max ? $"\n…（一共 {problems.Count} 个）" : "");

        /// <summary>
        /// 进 Play 时提醒"源文件改过、还没转换"（只提醒，Play 照常）。readRecord 读上次转换时记下的 "路径=hash" 列表（null = 这台机器还没转换过：
        /// 这时跑一次 fullCheck，通过就记下来、以后只比 hash，不通过打一条警告）；sourceHashes 算现在的；两者不一样就列出变了的文件。
        /// what 是"表格""协议"，product 是转换出来的"数据""代码"，menu 是转换的菜单；fullCheck 返回问题（null = 通过）。
        /// </summary>
        public static void InstallPlayModeReminder(string tag, string what, string product, string menu,
            Func<List<string>> readRecord, Func<IEnumerable<KeyValuePair<string, string>>> sourceHashes, Func<string> fullCheck)
        {
            EditorApplication.playModeStateChanged += change =>
            {
                if (change != PlayModeStateChange.ExitingEditMode || Application.isBatchMode) return;
                try
                {
                    var record = readRecord();
                    var now = sourceHashes().Select(p => $"{p.Key}={p.Value}").ToList();
                    if (record != null && record.SequenceEqual(now)) return;
                    if (record == null)
                    {
                        string problem = fullCheck();
                        if (problem != null) Debug.LogWarning($"{tag} {what}和工程里的不一致（只是提醒，Play 照常；出包前会拦下）：{problem}");
                        return;
                    }
                    var changed = now.Except(record).Concat(record.Except(now)).Select(l => l.Substring(0, l.LastIndexOf('='))).Distinct().ToList();
                    Debug.LogWarning($"{tag} {what}改过、还没转换（只是提醒，Play 用的还是上次转换的{product}；点菜单 {menu}）：{string.Join("、", changed)}");
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"{tag} 进 Play 前没能检查{what}：{e.Message}");
                }
            };
        }
    }
}
