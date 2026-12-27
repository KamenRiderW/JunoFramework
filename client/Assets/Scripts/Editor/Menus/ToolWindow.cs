using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 工具面板：列出所有工具，可以按用途或按流程看，点按钮和点菜单效果一样。
    /// 菜单 JunoFramework/工具面板，来历：列出 JunoFrameworkTools 里的所有工具，
    /// 两种看法：按用途分组，或按流程（文档里的每个流程、每一步用哪个工具，ToolFlows 读）。
    /// 每个工具有说明、标签（只读 / 本机状态 / 耗时 / 改项目文件 / 覆盖产物 / 难以挽回）、用在哪个流程的哪一步、会改什么，
    /// "详情"里是点之前、做完会看到什么、怎么撤销、会被拦下；顶部是当前状态和"打开手册"。
    /// 点按钮和点菜单一样走 JunoFrameworkTools.Run（按分类确认）。打开时顺带更新工具一览（ToolListExport）。
    /// </summary>
    public sealed class ToolWindow : EditorWindow
    {
        internal static readonly string[] GroupOrder = { "出包", "远程内容", "测包", "服务器", "检查", "资源", "自检工具" };

        const string ManualReadme = "docs/manual.md";

        static string RepoRoot => Path.GetFullPath(Path.Combine(Application.dataPath, "..", ".."));

        string _filter = "";
        [SerializeField] bool _byFlow;
        Vector2 _scroll;
        readonly Dictionary<string, bool> _folded = new Dictionary<string, bool>();
        readonly Dictionary<string, bool> _details = new Dictionary<string, bool>();
        // 这些都是缓存：[NonSerialized]，域重载后重新建（Unity 会在域重载时保存、恢复编辑器窗口的私有字段，旧的样式会被恢复回来）。
        [System.NonSerialized] string _gitSummary = "";
        [System.NonSerialized] GUIStyle _wrap;
        [System.NonSerialized] GUIStyle _grayWrap;
        [System.NonSerialized] GUIStyle _tag;

        // IMGUI 只在空格处换行，中文句子里没有空格就不会换，长说明会被窗口右边截掉；这里按宽度自己断行（结果按宽度缓存）。
        [System.NonSerialized] readonly Dictionary<string, string> _wrapped = new Dictionary<string, string>();
        [System.NonSerialized] readonly Dictionary<char, float> _charWidth = new Dictionary<char, float>();
        [System.NonSerialized] float _wrapWidth;

        public static void Open()
        {
            var window = GetWindow<ToolWindow>("JunoFramework 工具");
            window.minSize = new Vector2(520, 360); // 工作区状态 OnEnable / OnFocus 已经刷新过
        }

        void OnEnable()
        {
            RefreshGit();
            ToolListExport.WriteIfChanged();
        }

        void OnFocus() => RefreshGit();

        void RefreshGit()
        {
            var dirty = JunoFrameworkTools.GitDirty(new[] { "." });
            _gitSummary = dirty.Count == 0 ? "没有没提交的改动" : $"{dirty.Count} 个文件有没提交的改动";
        }

        void OnGUI()
        {
            if (_wrap == null || _grayWrap == null || _tag == null)
            {
                _wrap = new GUIStyle(EditorStyles.miniLabel) { wordWrap = false };
                _grayWrap = new GUIStyle(_wrap);
                _grayWrap.normal.textColor = new Color(0.55f, 0.55f, 0.55f);
                _tag = new GUIStyle(EditorStyles.miniLabel) { richText = true };
            }
            float width = position.width - 30;
            if (Mathf.Abs(width - _wrapWidth) > 1)
            {
                _wrapWidth = width;
                _wrapped.Clear();
            }

            DrawStatus();
            EditorGUILayout.Space(4);
            using (new EditorGUILayout.HorizontalScope())
            {
                _byFlow = GUILayout.Toolbar(_byFlow ? 1 : 0, new[] { "按用途", "按流程" }, GUILayout.Width(140)) == 1;
                GUILayout.Space(8);
                EditorGUILayout.LabelField("筛选", GUILayout.Width(32));
                _filter = EditorGUILayout.TextField(_filter);
                string manual = Path.Combine(RepoRoot, ManualReadme);
                using (new EditorGUI.DisabledScope(!File.Exists(manual)))
                    if (GUILayout.Button(new GUIContent("打开手册", ManualReadme), EditorStyles.miniButton, GUILayout.Width(64)))
                        EditorUtility.OpenWithDefaultApp(manual);
            }
            EditorGUILayout.LabelField(
                $"{Tag(JunoFrameworkTools.Kind.ReadOnly)} 直接执行　{Tag(JunoFrameworkTools.Kind.LocalState)} 直接执行　{Tag(JunoFrameworkTools.Kind.Slow)}、{Tag(JunoFrameworkTools.Kind.ModifiesProject)}、" +
                $"{Tag(JunoFrameworkTools.Kind.OverwritesOutput)} 先确认　{Tag(JunoFrameworkTools.Kind.Irreversible)} 确认两次", _tag);
            EditorGUILayout.Space(2);

            _scroll = EditorGUILayout.BeginScrollView(_scroll, false, false, GUIStyle.none, GUI.skin.verticalScrollbar, GUIStyle.none);
            if (_byFlow) DrawByFlow();
            else DrawByGroup();
            EditorGUILayout.EndScrollView();
        }

        void DrawByGroup()
        {
            foreach (string group in GroupOrder)
            {
                var tools = JunoFrameworkTools.All.Where(t => t.Group == group && Matches(t)).ToList();
                if (tools.Count == 0) continue;
                if (!Section(group, $"{group}（{tools.Count}）")) continue;
                foreach (var tool in tools) DrawTool(tool);
                EditorGUILayout.Space(6);
            }
        }

        /// <summary>按流程：flow-*.md 的每个流程、每一步；没写进任何流程的工具放在最后。</summary>
        void DrawByFlow()
        {
            foreach (string problem in ToolFlows.Problems)
                EditorGUILayout.HelpBox(problem, MessageType.Warning);
            foreach (var flow in ToolFlows.All)
            {
                bool any = string.IsNullOrEmpty(_filter) || flow.Name.Contains(_filter) ||
                           flow.Steps.Any(s => s.Title.Contains(_filter) || s.ToolIds.Any(id => Matches(JunoFrameworkTools.Get(id))));
                if (!any) continue;
                if (!Section("flow:" + flow.Name, $"{flow.Name}（{flow.Steps.Count} 步）")) continue;
                foreach (var step in flow.Steps)
                {
                    GUILayout.Label($"{step.Number}. {step.Title}", EditorStyles.miniBoldLabel);
                    if (step.ToolIds.Count == 0) GUILayout.Label($"    （这一步不用工具，做法见手册 {flow.File}）", _grayWrap);
                    foreach (string id in step.ToolIds) DrawTool(JunoFrameworkTools.Get(id));
                }
                EditorGUILayout.Space(6);
            }
            var others = JunoFrameworkTools.All.Where(t => ToolFlows.UsesOf(t).Count == 0 && Matches(t)).ToList();
            if (others.Count > 0 && Section("flow:(others)", $"没写进流程的工具（{others.Count}）"))
                foreach (var tool in others) DrawTool(tool);
        }

        /// <summary>可折叠的一节，返回是不是展开着。</summary>
        bool Section(string key, string title)
        {
            _folded.TryGetValue(key, out bool folded);
            folded = !EditorGUILayout.Foldout(!folded, title, true, EditorStyles.foldoutHeader);
            _folded[key] = folded;
            return !folded;
        }

        void DrawStatus()
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            string profile = settings == null ? "?" : settings.profileSettings.GetProfileName(settings.activeProfileId);
            string playMode = settings == null ? "?" : settings.ActivePlayModeDataBuilder?.Name;
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                EditorGUILayout.LabelField($"当前平台：{JunoFrameworkTools.PlatformName(EditorUserBuildSettings.activeBuildTarget)}　　active profile：{profile}", EditorStyles.miniBoldLabel);
                EditorGUILayout.LabelField($"Play Mode Script：{playMode}", EditorStyles.miniLabel);
                EditorGUILayout.LabelField($"资源服务器：{LocalServer.ShortStatus()}", EditorStyles.miniLabel);
                EditorGUILayout.LabelField($"游戏服务器：{GameServer.ShortStatus()}", EditorStyles.miniLabel);
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.LabelField($"工作区：{_gitSummary}", EditorStyles.miniLabel);
                    if (GUILayout.Button("刷新", EditorStyles.miniButton, GUILayout.Width(48))) RefreshGit();
                }
            }
        }

        void DrawTool(JunoFrameworkTools.Tool tool)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                var content = new GUIContent(tool.Title, $"菜单：{tool.Menu}\n{tool.Description}");
                if (tool.IsOn != null)
                {
                    bool on = tool.IsOn();
                    bool clicked = GUILayout.Button(new GUIContent($"{(on ? "☑" : "☐")} {tool.Title}", content.tooltip), GUILayout.Width(300));
                    if (clicked)
                    {
                        JunoFrameworkTools.Run(tool.Id);
                        GUIUtility.ExitGUI();
                    }
                }
                else if (GUILayout.Button(content, GUILayout.Width(300)))
                {
                    JunoFrameworkTools.Run(tool.Id);
                    GUIUtility.ExitGUI(); // 确认框是模态的，弹完以后这一帧的界面布局不能再继续画
                }
                GUILayout.Label($"{Tag(tool.Kind)}　<color=#888888>{tool.Duration}</color>", _tag);
            }
            GUILayout.Label(Wrap(tool.Description), _wrap);
            foreach (var use in ToolFlows.UsesOf(tool)) GUILayout.Label(Wrap($"用在：{use.Describe()}"), _wrap);
            if (!string.IsNullOrEmpty(tool.When)) GUILayout.Label(Wrap($"什么时候用：{tool.When}"), _wrap);
            if (!string.IsNullOrEmpty(tool.Changes)) GUILayout.Label(Wrap($"会改 / 覆盖：{tool.Changes}"), _grayWrap);

            var details = new List<string>();
            if (!string.IsNullOrEmpty(tool.Before)) details.Add($"点之前：{tool.Before}");
            if (!string.IsNullOrEmpty(tool.Result)) details.Add($"你会看到：{tool.Result}");
            if (!string.IsNullOrEmpty(tool.Undo)) details.Add($"怎么撤销：{tool.Undo}");
            if (!string.IsNullOrEmpty(tool.Stops)) details.Add($"会被拦下：{tool.Stops}");
            if (details.Count > 0)
            {
                _details.TryGetValue(tool.Id, out bool open);
                open = EditorGUILayout.Foldout(open, "详情", true);
                _details[tool.Id] = open;
                if (open)
                    foreach (string line in details)
                        GUILayout.Label(Wrap(line), _grayWrap);
            }
            EditorGUILayout.Space(3);
        }

        /// <summary>按窗口宽度断行：中文可以在任意字之间断，英文单词、路径（字母、数字、/ . _ - 等）尽量不从中间断。</summary>
        string Wrap(string text)
        {
            if (_wrapped.TryGetValue(text, out string cached)) return cached;
            var sb = new System.Text.StringBuilder();
            foreach (string paragraph in text.Split('\n'))
            {
                if (sb.Length > 0) sb.Append('\n');
                int lineStart = sb.Length;
                int lastBreak = -1; // 可以在这个位置之前断行（它前面是空格、中文或标点）
                float x = 0;
                foreach (char c in paragraph)
                {
                    float w = CharWidth(c);
                    if (x + w > _wrapWidth && sb.Length > lineStart)
                    {
                        if (IsWordChar(c) && lastBreak > lineStart)
                        {
                            sb.Insert(lastBreak, '\n');
                            lineStart = lastBreak + 1;
                        }
                        else
                        {
                            sb.Append('\n');
                            lineStart = sb.Length;
                        }
                        lastBreak = -1;
                        x = 0;
                        for (int i = lineStart; i < sb.Length; i++) x += CharWidth(sb[i]);
                    }
                    sb.Append(c);
                    x += w;
                    if (!IsWordChar(c)) lastBreak = sb.Length;
                }
            }
            string result = sb.ToString();
            _wrapped[text] = result;
            return result;
        }

        static bool IsWordChar(char c) => c < 0x80 && (char.IsLetterOrDigit(c) || c == '/' || c == '.' || c == '_' || c == '-' || c == '<' || c == '>');

        float CharWidth(char c)
        {
            if (_charWidth.TryGetValue(c, out float w)) return w;
            w = _wrap.CalcSize(new GUIContent(c.ToString())).x - _wrap.padding.horizontal;
            _charWidth[c] = w;
            return w;
        }

        bool Matches(JunoFrameworkTools.Tool tool) =>
            string.IsNullOrEmpty(_filter) || tool.Menu.Contains(_filter) || tool.Description.Contains(_filter) ||
            (tool.When ?? "").Contains(_filter);

        static string Tag(JunoFrameworkTools.Kind kind)
        {
            string color;
            switch (kind)
            {
                case JunoFrameworkTools.Kind.ReadOnly: color = "#4CAF50"; break;
                case JunoFrameworkTools.Kind.LocalState: color = "#5B9BD5"; break;
                case JunoFrameworkTools.Kind.Slow: color = "#9E9E9E"; break;
                case JunoFrameworkTools.Kind.ModifiesProject: color = "#D4A017"; break;
                case JunoFrameworkTools.Kind.OverwritesOutput: color = "#E07B24"; break;
                default: color = "#E04040"; break;
            }
            return $"<color={color}><b>[{JunoFrameworkTools.KindLabel(kind)}]</b></color>";
        }
    }
}
