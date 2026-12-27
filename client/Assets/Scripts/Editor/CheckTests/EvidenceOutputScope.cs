using System;
using System.Collections.Generic;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 证据输出根和资源矩阵报告目录的 using 作用域，以及菜单/构建入口的覆盖清理。
    /// 测试和复核用作用域重定向输出，结束自动恢复；菜单入口先清掉进程里遗留的覆盖，保证写回 canonical 目录。
    /// </summary>
    public static class EvidenceOutputScope
    {
        public static IDisposable UseRoot(string root) => CheckTestEvidence.UseOutputRoot(root);

        public static IDisposable UseRootEnvironment(string root) =>
            CheckTestEvidence.UseOutputRootEnvironment(root);

        public static IDisposable UseReportFolder(string folder) =>
            ResourceMatrixScanner.UseReportFolder(folder);

        /// <summary>
        /// 清掉当前进程里遗留的测试覆盖（静态证据根、环境变量证据根、资源矩阵报告目录），
        /// 返回清掉的设置摘要；没有覆盖时返回 null。菜单/构建入口调用，日志用 tag 标出是谁清的。
        /// </summary>
        public static string ClearForMenu(string tag)
        {
            var cleared = new List<string>();
            string outputRoot = CheckTestEvidence.OutputRootOverride;
            if (!string.IsNullOrEmpty(outputRoot))
            {
                cleared.Add("CheckTestEvidence.OutputRootOverride=" + outputRoot);
                CheckTestEvidence.ResetOutputRoot();
            }

            string environmentRoot = Environment.GetEnvironmentVariable(
                CheckTestEvidence.OutputRootEnvironmentVariable);
            if (!string.IsNullOrEmpty(environmentRoot))
            {
                cleared.Add(CheckTestEvidence.OutputRootEnvironmentVariable + "=" + environmentRoot);
                CheckTestEvidence.ResetOutputRootEnvironment();
            }

            string reportFolder = ResourceMatrixScanner.ReportFolderOverride;
            if (!string.IsNullOrEmpty(reportFolder))
            {
                cleared.Add("ResourceMatrixScanner.ReportFolderOverride=" + reportFolder);
                ResourceMatrixScanner.ResetReportFolderOverride();
            }

            if (cleared.Count == 0) return null;
            string summary = string.Join("；", cleared);
            Debug.LogWarning($"{tag} 菜单/构建入口清掉了测试输出覆盖：{summary}；报告写 {ResourceMatrixScanner.ReportFolder}");
            return summary;
        }

        /// <summary>创建一个恢复动作；Dispose 只执行一次。</summary>
        internal static IDisposable Restore(Action restore)
        {
            if (restore == null) throw new ArgumentNullException(nameof(restore));
            return new RestoreAction(restore);
        }

        sealed class RestoreAction : IDisposable
        {
            Action _restore;

            public RestoreAction(Action restore)
            {
                _restore = restore;
            }

            public void Dispose()
            {
                Action restore = _restore;
                _restore = null;
                restore?.Invoke();
            }
        }
    }
}
