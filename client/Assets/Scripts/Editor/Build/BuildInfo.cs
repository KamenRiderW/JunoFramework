using System.Diagnostics;
using System.IO;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 构建日志里的代码标识：项目根目录的 git 短提交号。
    /// 出包、完整构建、热更构建的完成日志都带它，出过的包和内容存档能对应到哪一版代码；取不到时返回 "unknown"，不影响构建。
    /// 每次构建重新读，不缓存；已跟踪文件有改动时加 "+dirty"。未跟踪的新文件不算，免得 Builds/、Library/ 这类目录把每次构建都标成 dirty。
    /// </summary>
    internal static class BuildInfo
    {
        internal static string CommitHash
        {
            get
            {
                string root = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
                string hash = RunGit(root, "rev-parse --short HEAD");
                if (string.IsNullOrEmpty(hash)) return "unknown";
                return HasTrackedChanges(root) ? hash + "+dirty" : hash;
            }
        }

        static bool HasTrackedChanges(string root)
        {
            string output = RunGit(root, "status --porcelain --untracked-files=no");
            return !string.IsNullOrEmpty(output);
        }

        static string RunGit(string root, string arguments)
        {
            try
            {
                var start = new ProcessStartInfo("git", arguments)
                {
                    WorkingDirectory = root,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                using (var process = Process.Start(start))
                {
                    if (process == null) return null;
                    // 两个流同时异步读：先同步读 stdout 再读 stderr 时，git 往 stderr 写得多、
                    // 管道缓冲区满了，git 等 stderr 被读走、这边等 stdout 读到结尾，构建日志就卡在这里。
                    var outputTask = process.StandardOutput.ReadToEndAsync();
                    var errorTask = process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(5000))
                    {
                        try { process.Kill(); } catch { }
                        UnityEngine.Debug.LogWarning($"[Build] git {arguments} 超过 5 秒没有结束，已中止，构建照常继续（提交号记为 unknown）。");
                        return null;
                    }
                    string output = outputTask.GetAwaiter().GetResult().Trim();
                    string error = errorTask.GetAwaiter().GetResult().Trim();
                    if (process.ExitCode != 0)
                    {
                        if (error.Length > 0) UnityEngine.Debug.LogWarning($"[Build] git {arguments} failed: {error}");
                        return null;
                    }
                    return output;
                }
            }
            catch (System.Exception e)
            {
                UnityEngine.Debug.LogWarning($"[Build] git {arguments} failed: {e.Message}");
                return null;
            }
        }
    }
}
