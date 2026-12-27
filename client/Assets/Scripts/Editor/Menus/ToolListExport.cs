using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 生成工具一览：把工具清单和工作流写成工具一览文件（TestOutput/tool-list.md），和工具面板显示的是同一份说明。
    /// 工具一览 TestOutput/tool-list.md：由工具清单 JunoFrameworkTools 和工作流 ToolFlows 生成，和工具面板上显示的是同一份说明
    /// （工具的说明只写在工具清单里）。编译完（域重载后）、打开工具面板时自动重写，内容没变不写；输出目录不存在时不写。
    /// 工具清单的自检（JunoFramework/自检工具/检查：工具清单和菜单一致）查它是不是最新的。
    /// </summary>
    [InitializeOnLoad]
    public static class ToolListExport
    {
        public const string FilePath = "TestOutput/tool-list.md";

        static ToolListExport()
        {
            EditorApplication.delayCall += () => WriteIfChanged();
        }

        static string FullPath => Path.Combine(Path.GetDirectoryName(Application.dataPath) ?? ".", FilePath);

        static string RepoRoot => Path.GetFullPath(Path.Combine(Application.dataPath, "..", ".."));

        static string DocLink(string doc) =>
            Path.GetRelativePath(Path.GetDirectoryName(FullPath) ?? ".", Path.Combine(RepoRoot, doc)).Replace('\\', '/');

        /// <summary>写了返回 true（内容变了）。</summary>
        public static bool WriteIfChanged()
        {
            try
            {
                string path = FullPath;
                if (!Directory.Exists(Path.GetDirectoryName(path))) return false;
                string text = Build();
                if (File.Exists(path) && File.ReadAllText(path, Encoding.UTF8) == text) return false;
                File.WriteAllText(path, text, new UTF8Encoding(false));
                Debug.Log($"[Tools] 工具一览已更新：{FilePath}");
                return true;
            }
            catch (System.Exception e)
            {
                Debug.LogWarning($"[Tools] 工具一览没写成（{FilePath}）：{e.Message}");
                return false;
            }
        }

        /// <summary>文件不存在、或和现在生成的不一样时返回说明；一样时返回 null。输出目录不存在时不查。</summary>
        public static string Problem()
        {
            string path = FullPath;
            if (!Directory.Exists(Path.GetDirectoryName(path))) return null;
            if (!File.Exists(path)) return $"没有 {FilePath}（打开工具面板或重新编译会生成）";
            return File.ReadAllText(path, Encoding.UTF8) == Build() ? null : $"{FilePath} 不是最新的（打开工具面板或重新编译会自动更新）";
        }

        public static string Build()
        {
            var sb = new StringBuilder();
            sb.Append("# 工具一览\n\n");
            sb.Append("<!-- 自动生成，不要手改：工具的说明改 Assets/Scripts/Editor/Menus/JunoFrameworkTools.cs，用在哪一步改流程文档。Unity 编译完、打开工具面板时自动更新。 -->\n\n");
            sb.Append("工具面板（菜单 `").Append(JunoFrameworkTools.MenuPanel).Append("`）里每个工具的全部说明，和面板上显示的是同一份。");
            sb.Append("工具怎么配合着用见 docs/manual.md，面板怎么看、标签是什么意思见 docs/modules/testing-and-dev-tools.md。\n");

            foreach (string group in ToolWindow.GroupOrder)
            {
                var tools = JunoFrameworkTools.All.Where(t => t.Group == group).ToList();
                if (tools.Count == 0) continue;
                sb.Append("\n## ").Append(group).Append('\n');
                foreach (var tool in tools)
                {
                    sb.Append("\n### ").Append(Md(tool.Title)).Append("\n\n");
                    sb.Append('`').Append(tool.Menu).Append("` · ").Append(JunoFrameworkTools.KindLabel(tool.Kind)).Append(" · ").Append(Md(tool.Duration)).Append("\n\n");
                    sb.Append(Md(tool.Description)).Append("\n\n");
                    var uses = ToolFlows.UsesOf(tool);
                    foreach (var use in uses) Item(sb, "用在", use.Describe());
                    if (uses.Count == 0 && string.IsNullOrEmpty(tool.When)) Item(sb, "用在", "（还没写进流程）");
                    Item(sb, "什么时候用", tool.When);
                    Item(sb, "点之前", tool.Before);
                    Item(sb, "你会看到", tool.Result);
                    Item(sb, "会改 / 覆盖", tool.Changes);
                    Item(sb, "怎么撤销", tool.Undo);
                    Item(sb, "会被拦下", tool.Stops);
                    if (!string.IsNullOrEmpty(tool.Doc) && File.Exists(Path.Combine(RepoRoot, tool.Doc)))
                        sb.Append("- **细讲**：[").Append(tool.Doc).Append("](").Append(DocLink(tool.Doc)).Append(")\n");
                }
            }
            return sb.ToString();
        }

        static void Item(StringBuilder sb, string label, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            sb.Append("- **").Append(label).Append("**：").Append(Md(text)).Append('\n');
        }

        /// <summary>说明里的 &lt;平台&gt; 这类占位在 Markdown 里会被当成 HTML 标签吞掉，换成实体；换行并成空格。</summary>
        static string Md(string text) => (text ?? "").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\n", " ");
    }
}
