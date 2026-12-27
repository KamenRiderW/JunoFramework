using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 工作流：从开发者手册的流程页读出每个流程的步骤，和每一步用哪个工具。
    /// 流程页是文档目录下的 flow-*.md，按文件名排。工具面板的"按流程"、每个工具的
    /// "用在哪一步、下一步是什么"、工具一览（ToolListExport）都从这里来，流程只写在这几份文档里。
    /// 文档的写法：每个流程是一个二级标题（各份之间不能重名）；下面顶格的编号列表是步骤（"1. **短标题**：说明"，
    /// 说明另起一行要缩进）；步骤里用反引号写的 JunoFramework/ 菜单路径就是这一步用的工具（"&lt;平台&gt;"这类占位、"…"当通配）；
    /// 三级标题以后的编号列表不算步骤。文件改了（按修改时间）才重新读。
    /// </summary>
    public static class ToolFlows
    {
        /// <summary>开发者手册的文件夹（相对项目根目录）。</summary>
        public const string ManualFolder = "docs";

        /// <summary>流程文档的文件名：flow-*.md。</summary>
        public const string FilePattern = "flow-*.md";

        static string RepoRoot => Path.GetFullPath(Path.Combine(Application.dataPath, "..", ".."));

        public static string ManualPath => Path.Combine(RepoRoot, ManualFolder);

        public sealed class Step
        {
            public int Number;
            public string Title;
            public readonly List<string> ToolIds = new List<string>();
        }

        public sealed class Flow
        {
            public string Name;
            /// <summary>写在哪份文档里（文件名）。</summary>
            public string File;
            public readonly List<Step> Steps = new List<Step>();
        }

        /// <summary>一个工具在某个流程里的一次出现。Next 是下一步（最后一步时为 null）。</summary>
        public readonly struct Use
        {
            public readonly Flow Flow;
            public readonly Step Step;
            public readonly Step Next;

            public Use(Flow flow, Step step, Step next)
            {
                Flow = flow;
                Step = step;
                Next = next;
            }

            public string Describe() => $"「{Flow.Name}」第 {Step.Number} 步" + (Next != null ? $"（下一步：{Next.Title}）" : "（最后一步）");
        }

        static List<Flow> _flows = new List<Flow>();
        static List<string> _problems = new List<string>();
        static string _signature;

        /// <summary>所有流程（文档里的顺序）。没有文档时是空的。</summary>
        public static IReadOnlyList<Flow> All
        {
            get
            {
                Refresh();
                return _flows;
            }
        }

        /// <summary>文档的问题：一个流程都没读出来、流程重名、步骤编号不连续、写了工具清单里没有的菜单。</summary>
        public static IReadOnlyList<string> Problems
        {
            get
            {
                Refresh();
                return _problems;
            }
        }

        public static List<Use> UsesOf(JunoFrameworkTools.Tool tool)
        {
            var uses = new List<Use>();
            foreach (var flow in All)
                for (int i = 0; i < flow.Steps.Count; i++)
                    if (flow.Steps[i].ToolIds.Contains(tool.Id))
                        uses.Add(new Use(flow, flow.Steps[i], i + 1 < flow.Steps.Count ? flow.Steps[i + 1] : null));
            return uses;
        }

        /// <summary>流程文档（按文件名排）。没有手册文件夹时是空的。</summary>
        public static string[] Files() =>
            Directory.Exists(ManualPath)
                ? Directory.GetFiles(ManualPath, FilePattern).OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal).ToArray()
                : Array.Empty<string>();

        static void Refresh()
        {
            var files = Files();
            // 文件名和修改时间都没变就不重读
            string signature = string.Join("|", files.Select(f => Path.GetFileName(f) + ":" + File.GetLastWriteTimeUtc(f).Ticks));
            if (signature == _signature) return;
            _signature = signature;
            _flows = new List<Flow>();
            _problems = new List<string>();
            foreach (string file in files)
            {
                _flows.AddRange(Parse(File.ReadAllText(file, Encoding.UTF8), JunoFrameworkTools.All, Path.GetFileName(file), out var problems));
                _problems.AddRange(problems);
            }
            foreach (var dup in _flows.GroupBy(f => f.Name).Where(g => g.Count() > 1))
                _problems.Add($"流程「{dup.Key}」重名：{string.Join("、", dup.Select(f => f.File))}（工具的\"用在\"按名字认流程）");
            if (_flows.Count == 0 && files.Length > 0)
                _problems.Add($"{ManualFolder}/{FilePattern} 里一个流程都没读出来");
        }

        static readonly Regex StepLine = new Regex(@"^(\d+)\.\s+\*\*(.+?)\*\*");

        static readonly string PlatformAlternatives = "(?:" + string.Join("|",
            new[] { UnityEditor.BuildTarget.StandaloneWindows64, UnityEditor.BuildTarget.Android, UnityEditor.BuildTarget.WebGL }
                .Select(t => Regex.Escape(JunoFrameworkTools.PlatformName(t)) + " ?")) + ")";
        static readonly Regex MenuRef = new Regex(@"`(" + Regex.Escape(JunoFrameworkTools.Root) + @"[^`]+)`");

        /// <summary>按上面的写法解析一份文档（file 是文件名，写进流程和问题里）。拆出来是为了能不读文件测。</summary>
        public static List<Flow> Parse(string text, IReadOnlyList<JunoFrameworkTools.Tool> tools, string file, out List<string> problems)
        {
            problems = new List<string>();
            var flows = new List<Flow>();
            Flow flow = null;
            Step step = null;
            bool stepsClosed = false;
            bool inCode = false;
            string[] lines = text.Replace("\r\n", "\n").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.StartsWith("```"))
                {
                    inCode = !inCode;
                    continue;
                }
                if (inCode) continue;

                if (line.StartsWith("## "))
                {
                    flow = new Flow { Name = line.Substring(3).Trim(), File = file };
                    flows.Add(flow);
                    step = null;
                    stepsClosed = false;
                    continue;
                }
                if (line.StartsWith("# "))
                {
                    flow = null;
                    step = null;
                    continue;
                }
                if (line.StartsWith("###"))
                {
                    step = null;
                    stepsClosed = true;
                    continue;
                }
                if (flow == null) continue;

                var m = StepLine.Match(line);
                if (m.Success && !stepsClosed)
                {
                    step = new Step { Number = flow.Steps.Count + 1, Title = m.Groups[2].Value.Trim() };
                    if (m.Groups[1].Value != step.Number.ToString())
                        problems.Add($"{ManualFolder}/{file}:{i + 1}：「{flow.Name}」的步骤编号是 {m.Groups[1].Value}，按顺序应该是 {step.Number}");
                    flow.Steps.Add(step);
                }
                else if (line.Length > 0 && !char.IsWhiteSpace(line[0]))
                {
                    step = null; // 顶格的别的内容（段落、表格）：步骤列表结束了
                }
                if (step == null) continue;

                foreach (Match r in MenuRef.Matches(line))
                {
                    string menu = r.Groups[1].Value;
                    if (menu.EndsWith("/") || menu == JunoFrameworkTools.MenuPanel) continue; // 菜单文件夹、工具面板本身
                    var pattern = MenuPattern(menu);
                    var matched = tools.Where(t => pattern.IsMatch(t.Menu)).ToList();
                    if (matched.Count == 0)
                        problems.Add($"{ManualFolder}/{file}:{i + 1}：「{flow.Name}」第 {step.Number} 步写的菜单 {menu} 不在工具清单里");
                    foreach (var t in matched)
                        if (!step.ToolIds.Contains(t.Id))
                            step.ToolIds.Add(t.Id);
                }
            }
            flows.RemoveAll(f => f.Steps.Count == 0);
            return flows;
        }

        /// <summary>
        /// 文档里的菜单路径 → 正则：&lt;平台&gt; 是三个平台名之一（拉丁字母的平台名后面可以跟一个空格："Windows 开发包"、"安卓开发包"），
        /// 别的 &lt;占位&gt; 是任意一段文字，… 是任意文字，其余照字面。
        /// </summary>
        static Regex MenuPattern(string menu)
        {
            var sb = new StringBuilder("^");
            int i = 0;
            while (i < menu.Length)
            {
                char c = menu[i];
                if (c == '<')
                {
                    int end = menu.IndexOf('>', i);
                    if (end > i)
                    {
                        sb.Append(menu.Substring(i + 1, end - i - 1) == "平台" ? PlatformAlternatives : ".+?");
                        i = end + 1;
                        continue;
                    }
                }
                sb.Append(c == '…' ? ".*" : Regex.Escape(c.ToString()));
                i++;
            }
            sb.Append('$');
            return new Regex(sb.ToString());
        }
    }
}
