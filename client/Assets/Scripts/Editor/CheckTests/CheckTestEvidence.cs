using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 证据型 CheckTest 的共享日志采集：在 action 执行期间收集包含指定标签的控制台行，结束后完整写到 raw 文件。
    /// 用途：Unity Console 有条数上限（4b 的 dependency-entry.log 曾只剩 60 字节），每个证据测试各写一份
    /// logMessageReceived 也容易漏掉 -/+ 配对；统一用这个入口，日志一次落盘，不再依赖 Console 截取。
    /// 用法：CheckTestEvidence.Capture(() => RunCurrentConfig(), "TestOutput/&lt;feature&gt;/checktest.log", Tag)。
    /// 例外归属见 docs/modules/testing-and-dev-tools.md 的「编辑器检查与正反例」：只服务一次证据的 CheckTest 作为评审证据入口，
    /// 不注册常驻 test.* 工具，也不放进默认 Run()。写文件用 UTF-8 BOM、LF 换行，和现有证据日志一致。
    /// </summary>
    public static class CheckTestEvidence
    {
        /// <summary>
        /// 证据输出根覆盖（静态属性优先，其次环境变量 <see cref="OutputRootEnvironmentVariable"/>）。
        /// 设置后，ResolvePath 把记录路径的 "TestOutput/" 前缀换成这个根，重跑不会覆盖冻结证据；
        /// 默认 null/空，路径原样不变。测试/复核用 <see cref="UseOutputRoot"/> /
        /// <see cref="UseOutputRootEnvironment"/> 的 using 作用域，结束后自动恢复进入前的值。
        /// </summary>
        public static string OutputRootOverride { get; private set; }

        public const string OutputRootEnvironmentVariable = "JUNOFRAMEWORK_EVIDENCE_ROOT";

        /// <summary>在 using 作用域内设置静态覆盖；Dispose 时恢复进入前的值（没有外层作用域时就是 null）。</summary>
        public static IDisposable UseOutputRoot(string root)
        {
            string previous = OutputRootOverride;
            OutputRootOverride = string.IsNullOrEmpty(root) ? null : root;
            return EvidenceOutputScope.Restore(() => OutputRootOverride = previous);
        }

        /// <summary>在 using 作用域内设置环境变量覆盖；Dispose 时恢复进入前的环境变量。</summary>
        public static IDisposable UseOutputRootEnvironment(string root)
        {
            string name = OutputRootEnvironmentVariable;
            string previous = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, string.IsNullOrEmpty(root) ? null : root);
            return EvidenceOutputScope.Restore(() => Environment.SetEnvironmentVariable(name, previous));
        }

        /// <summary>清空静态覆盖；返回是否清掉了值。</summary>
        public static bool ResetOutputRoot()
        {
            bool had = !string.IsNullOrEmpty(OutputRootOverride);
            OutputRootOverride = null;
            return had;
        }

        /// <summary>清空环境变量覆盖；返回是否清掉了值。</summary>
        public static bool ResetOutputRootEnvironment()
        {
            string name = OutputRootEnvironmentVariable;
            bool had = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name));
            Environment.SetEnvironmentVariable(name, null);
            return had;
        }

        /// <summary>采集日志的结果：文件路径和写入行数。</summary>
        public sealed class Result
        {
            public Result(string path, int lines)
            {
                Path = path;
                Lines = lines;
            }

            public string Path { get; }

            public int Lines { get; }
        }

        /// <summary>
        /// 解析记录路径：没有覆盖根时原样返回；有覆盖根且路径以 "TestOutput/" 开头时，
        /// 换成 "&lt;覆盖根&gt;/&lt;原 TestOutput 之后的部分&gt;"。其他路径（Assets/、ProjectSettings/）不受影响。
        /// </summary>
        public static string ResolvePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            string root = !string.IsNullOrEmpty(OutputRootOverride)
                ? OutputRootOverride
                : Environment.GetEnvironmentVariable(OutputRootEnvironmentVariable);
            if (string.IsNullOrEmpty(root)) return path;
            string normalized = path.Replace('\\', '/');
            const string testOutputPrefix = "TestOutput/";
            if (!normalized.StartsWith(testOutputPrefix, StringComparison.Ordinal)) return path;
            return root.Replace('\\', '/').TrimEnd('/') + "/" + normalized.Substring(testOutputPrefix.Length);
        }

        /// <summary>
        /// 跑 action，把期间包含 tag 的控制台行（Log/LogWarning/LogError）写到 path；tag 为 null 时收全部行。
        /// 目录不存在会自动建；action 抛异常时仍写已采集的部分，再把异常抛给调用方。</summary>
        public static Result Capture(Action action, string path, string tag = null)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("证据日志路径不能为空", nameof(path));
            path = ResolvePath(path);

            var lines = new List<string>();
            Application.LogCallback handler = (condition, stackTrace, type) =>
            {
                if (condition != null && (tag == null || condition.Contains(tag)))
                    lines.Add($"[{type}] {condition}");
            };
            Application.logMessageReceived += handler;
            try
            {
                action();
            }
            finally
            {
                Application.logMessageReceived -= handler;
                string directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                File.WriteAllText(path, string.Join("\n", lines) + "\n", new UTF8Encoding(true));
            }
            return new Result(path, lines.Count);
        }
    }
}
