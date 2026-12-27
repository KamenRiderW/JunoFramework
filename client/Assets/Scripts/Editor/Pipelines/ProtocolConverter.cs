using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 转换协议菜单：把协议转成代码，没问题才同步进工程，有问题就列出每一处、什么都不写。
    /// 菜单 JunoFramework/服务器/转换协议，docs/modules/network-and-login.md。用 ProtocolPipeline 转换，有问题就什么都不写、列出每一处；
    /// 没问题就把生成的代码同步进 Assets/Scripts/Shared/Protocol/Generated/（只写有变化的文件、删多出来的，.meta 留着）。
    /// server/ 不跑 protoc：它用同步脚本从这里拷生成好的代码。
    /// 同步是一个事务：新内容先写进临时目录，全部成功才换进工程；换文件、刷新资源、写记录任何一步失败，
    /// 旧文件、.meta 和 SourcesRecord 原样还原，抛出的仍是原始异常；还原也失败时原始异常放在 InnerException 里。
    /// 转换成功后记下源文件的 hash（Library/JunoFramework/ProtocolSources.json），进 Play 时 ProtocolRules 用它提醒"协议改了还没转换"。
    /// </summary>
    public static class ProtocolConverter
    {
        public const string SourcesRecordPath = "Library/JunoFramework/ProtocolSources.json";

        internal const string DefaultStagingFolder = "Library/JunoFramework/ProtocolConverter/staging";
        internal const string DefaultBackupFolder = "Library/JunoFramework/ProtocolConverter/backup";

        /// <summary>同步目标；测试换成 Library 下的临时目录，不碰真实生成物。</summary>
        internal sealed class SyncTargets
        {
            public string CodeFolder = ProtocolPipeline.CodeFolder;
            public string SourcesRecordPath = ProtocolConverter.SourcesRecordPath;
            public string StagingFolder = DefaultStagingFolder;
            public string BackupFolder = DefaultBackupFolder;
        }

        internal static void ConvertMenu() => Convert(out _);

        /// <summary>转换并同步进工程。返回是否成功；report 是改了什么（失败时是问题清单）。</summary>
        public static bool Convert(out string report)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                report = "先退出 Play 再转换协议。";
                Debug.LogError("[Protocol] " + report);
                return false;
            }
            var result = ProtocolPipeline.RunForProject();
            if (!result.Ok)
            {
                ProtocolPipeline.LogErrors("转换没做（工程里的文件没动）", result);
                report = string.Join("\n", result.Errors);
                return false;
            }
            return SyncResult(result, new SyncTargets(), out report);
        }

        /// <summary>把已经转换好的结果同步进工程（事务）。失败抛异常，工程里的文件、.meta、记录保持原样。</summary>
        internal static bool SyncResult(ProtocolPipeline.Result result, SyncTargets targets, out string report)
        {
            var changes = new List<string>();
            string codeFolder = BuildPaths.Resolve(targets.CodeFolder);
            string sourcesRecordPath = BuildPaths.Resolve(targets.SourcesRecordPath);
            var transaction = new ContentFileTransaction(targets.StagingFolder, targets.BackupFolder);
            int code = TableConverter.PlanFolder(transaction, codeFolder, "*.cs", result.Code, changes);
            try
            {
                transaction.Stage();
                transaction.Apply();
                TableConverter.BeforeRefreshForTest?.Invoke();
                AssetDatabase.Refresh();
                WriteSourcesRecord(sourcesRecordPath);
                transaction.Commit();
            }
            catch (Exception original)
            {
                string rollbackProblem;
                try
                {
                    rollbackProblem = transaction.Rollback();
                }
                catch (Exception rollbackException)
                {
                    rollbackProblem = $"还原文件：{rollbackException.Message}";
                }
                try
                {
                    AssetDatabase.Refresh();
                }
                catch (Exception refreshException)
                {
                    rollbackProblem = string.IsNullOrEmpty(rollbackProblem) ? $"还原后刷新资源：{refreshException.Message}" : rollbackProblem + $"；还原后刷新资源：{refreshException.Message}";
                }
                if (string.IsNullOrEmpty(rollbackProblem)) throw;
                throw new IOException($"转换失败，回滚也没能完全还原（{rollbackProblem}）。原始错误：{original.Message}", original);
            }

            var sb = new StringBuilder();
            sb.Append($"[Protocol] 转换完成（protoc {result.Seconds:F1} 秒）：{result.Files.Count} 个协议文件，{result.Messages.Count} 条带编号的消息，协议版本 {result.Version}；");
            sb.Append(code > 0 ? $"代码 {code} 个文件有变化（会重新编译；服务器代码需要重新同步）。" : "代码没变。");
            if (changes.Count > 0) sb.Append("\n- " + string.Join("\n- ", changes));
            report = sb.ToString();
            Debug.Log(report);
            return true;
        }

        [Serializable]
        class SourcesRecord
        {
            public List<string> files = new List<string>();
        }

        public static void WriteSourcesRecord() => WriteSourcesRecord(SourcesRecordPath);

        /// <summary>记录最后写、原子写：临时文件写好后替换正式记录；失败时删临时文件、旧记录原样保留。</summary>
        internal static void WriteSourcesRecord(string path)
        {
            var record = new SourcesRecord();
            foreach (var pair in ProtocolPipeline.SourceHashes()) record.files.Add($"{pair.Key}={pair.Value}");
            TableConverter.WriteAtomicText(path, JsonUtility.ToJson(record, true));
        }

        /// <summary>上次转换（或检查通过）时记下的源文件 hash；没有记录时返回 null。</summary>
        public static List<string> ReadSourcesRecord()
        {
            string fullPath = BuildPaths.Resolve(SourcesRecordPath);
            if (!File.Exists(fullPath)) return null;
            try
            {
                return JsonUtility.FromJson<SourcesRecord>(File.ReadAllText(fullPath))?.files;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
