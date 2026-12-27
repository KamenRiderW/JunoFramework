using System.Linq;
using JunoFramework.Game.UI.Controls;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;
using Direction = JunoFramework.Game.UI.Controls.UiRecycleList.ScrollDirection;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 滚动复用列表 UiRecycleList 的 Inspector 和创建菜单：提示配置问题，一键建好整套列表结构。
    ///
    /// - Inspector：配置不对时显示问题（和出包前检查同一套）；按现在的视口显示每行几个、一屏几行、最多建几个格子。
    ///   改方向时把 ScrollRect 的轴和 Content 的锚点一起改好。
    ///  首尾相接、自动滚动、翻页吸附单独一组：勾上首尾相接时立刻去掉 ScrollRect 的滚动条（字段留空、物体隐藏，可撤销）；
    ///   之后又配上滚动条时提示（出包前检查也提醒）；自动滚动只有勾了首尾相接才能改。
    ///  Viewport 上是普通的 RectMask2D 时提示、给"换成 UiRecycleListClip"的按钮（性能建议，出包前检查不管）。
    /// - 右键菜单 GameObject/JunoFramework/滚动复用列表（竖向 / 横向）：在选中的界面节点下建好整套结构
    ///   （ScrollRect + UiRecycleList / Viewport（UiRecycleListClip）/ Content（嵌套画布：Canvas + GraphicRaycaster）/ 格子模板（隐藏））。
    ///   格子模板的样子按界面换掉，大小就是格子的大小。
    /// </summary>
    [CustomEditor(typeof(UiRecycleList)), CanEditMultipleObjects]
    public sealed class UiRecycleListEditor : Editor
    {
        /// <summary>
        /// 新建列表的鼠标滚轮速度：滚一格移动多少界面单位（Unity 把一格换成 1，WebGL 上实测浏览器一格 deltaY 100 也是 1；ScrollRect 默认的 1 几乎滚不动）。
        /// 100 大约是 720×1280 设计区高度的 8%，和浏览器一格滚动的比例差不多。
        /// </summary>
        const float DefaultScrollSensitivity = 100f;

        // 首尾相接、自动滚动、翻页吸附的字段单独画：自动滚动只有勾了首尾相接才能改。
        static readonly string[] LoopFields = { "_loop" };
        static readonly string[] AutoScrollFields = { "_autoScroll", "_autoScrollSpeed", "_autoScrollBackward", "_autoScrollResumeDelay", "_autoScrollRampTime" };
        static readonly string[] SnapFields = { "_snap", "_snapAlign", "_snapDuration", "_snapSpeed", "_pageDragRatio", "_pageFlickSpeed", "_wheelSnapDelay" };

        public override void OnInspectorGUI()
        {
            var beforeDirection = new Direction[targets.Length];
            var beforeLoop = new bool[targets.Length];
            for (int i = 0; i < targets.Length; i++)
            {
                beforeDirection[i] = ((UiRecycleList)targets[i]).Direction;
                beforeLoop[i] = ((UiRecycleList)targets[i]).Loop;
            }

            serializedObject.Update();
            var excluded = new System.Collections.Generic.List<string>(LoopFields);
            excluded.AddRange(AutoScrollFields);
            excluded.AddRange(SnapFields);
            DrawPropertiesExcluding(serializedObject, excluded.ToArray());

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("首尾相接", EditorStyles.boldLabel);
            var loop = serializedObject.FindProperty("_loop");
            EditorGUILayout.PropertyField(loop, new GUIContent("首尾相接（Loop）", loop.tooltip));
            using (new EditorGUI.DisabledScope(!loop.boolValue && !loop.hasMultipleDifferentValues))
            {
                var auto = serializedObject.FindProperty("_autoScroll");
                EditorGUILayout.PropertyField(auto, new GUIContent("自动滚动", auto.tooltip));
                using (new EditorGUI.IndentLevelScope())
                    for (int i = 1; i < AutoScrollFields.Length; i++)
                        EditorGUILayout.PropertyField(serializedObject.FindProperty(AutoScrollFields[i]));
            }
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("翻页吸附", EditorStyles.boldLabel);
            var snap = serializedObject.FindProperty("_snap");
            EditorGUILayout.PropertyField(snap, new GUIContent("翻页吸附", snap.tooltip));
            using (new EditorGUI.DisabledScope(snap.enumValueIndex == (int)UiRecycleList.SnapMode.Off && !snap.hasMultipleDifferentValues))
            using (new EditorGUI.IndentLevelScope())
                for (int i = 1; i < SnapFields.Length; i++)
                    EditorGUILayout.PropertyField(serializedObject.FindProperty(SnapFields[i]));
            serializedObject.ApplyModifiedProperties();

            for (int i = 0; i < targets.Length; i++)
            {
                var list = (UiRecycleList)targets[i];
                if (list.Direction != beforeDirection[i]) ApplyDirection(list);
                if (list.Loop && !beforeLoop[i]) RemoveScrollbars(list); // 勾上首尾相接：滚动条立刻去掉（设计时就避开，运行时控件不碰滚动条）
            }
            if (targets.Length != 1) return;

            var target0 = (UiRecycleList)target;
            string problem = target0.FindProblem(true);
            if (problem != null)
            {
                EditorGUILayout.HelpBox(problem + "（出包前检查会拦；运行时什么也不显示）", MessageType.Error);
                return;
            }
            string hint = NestedCanvasHint(target0);
            if (hint != null)
            {
                EditorGUILayout.HelpBox(hint, MessageType.Info);
                if (GUILayout.Button("加上嵌套画布")) AddNestedCanvas(target0);
            }
            string clipHint = ClipHint(target0);
            if (clipHint != null)
            {
                EditorGUILayout.HelpBox(clipHint, MessageType.Info);
                if (GUILayout.Button("换成 UiRecycleListClip")) ReplaceClip(target0);
            }
            if (target0.LoopsWithScrollbar)
            {
                EditorGUILayout.HelpBox("勾了首尾相接，但 ScrollRect 上还配着滚动条（循环时滚动条没有意义；出包前检查会提醒，运行时打 [UI] 警告）。", MessageType.Warning);
                if (GUILayout.Button("去掉滚动条")) RemoveScrollbars(target0);
            }
            var viewport = target0.ScrollRect.viewport.rect.size;
            var geometry = target0.PlanFor(viewport, 100000);
            bool vertical = target0.Direction == Direction.Vertical;
            float pitch = geometry.CellMain + geometry.SpacingMain;
            int perScreen = pitch > 0f ? Mathf.CeilToInt(geometry.ViewportMain / pitch) : 0;
            int most = geometry.Lanes * (perScreen + 1 + 2 * target0.ExtraLines);
            string line = vertical ? "行" : "列";
            EditorGUILayout.HelpBox($"按现在的视口（{viewport.x:F0}×{viewport.y:F0}）：每{line} {geometry.Lanes} 个，一屏约 {perScreen} {line}，" +
                                    $"最多建约 {most} 个格子（看得到的 + 前后各多 {target0.ExtraLines} {line}）。视口大小变了运行时会重新算。", MessageType.Info);
            if (target0.Loop)
            {
                string notes = $"首尾相接：至少 {target0.MinLoopCount(geometry)} 项才会循环（按现在的视口；项少时照普通列表显示），网格每一圈从新的一{line}开始。" +
                               "代码里打开首尾相接时，要自己把 ScrollRect 的滚动条去掉（字段留空、物体隐藏）。";
                if (target0.AutoScroll && target0.Snap != UiRecycleList.SnapMode.Off) notes += "自动滚动在跑时不吸附；不在循环时（项太少）吸附照常。";
                EditorGUILayout.HelpBox(notes, MessageType.Info);
            }
            else if (target0.AutoScroll)
                EditorGUILayout.HelpBox("自动滚动只在首尾相接真的循环时才动：现在没勾首尾相接，不会动。", MessageType.Info);
        }

        /// <summary>
        /// 去掉 ScrollRect 上的滚动条（首尾相接时用）：两个滚动条字段留空，滚动条物体隐藏（可撤销）。
        /// 只隐藏物体不够：滚动条挂在 ScrollRect 上时，ScrollRect 每帧按自己的显示模式重新设它显示不显示。
        /// </summary>
        internal static void RemoveScrollbars(UiRecycleList list)
        {
            var scroll = list.ScrollRect;
            var bars = new System.Collections.Generic.List<Scrollbar>();
            if (scroll.verticalScrollbar != null) bars.Add(scroll.verticalScrollbar);
            if (scroll.horizontalScrollbar != null) bars.Add(scroll.horizontalScrollbar);
            if (bars.Count == 0) return;
            Undo.RecordObject(scroll, "UiRecycleList Loop: remove scrollbars");
            scroll.verticalScrollbar = null;
            scroll.horizontalScrollbar = null;
            EditorUtility.SetDirty(scroll);
            PrefabUtility.RecordPrefabInstancePropertyModifications(scroll);
            foreach (var bar in bars)
            {
                Undo.RecordObject(bar.gameObject, "UiRecycleList Loop: hide scrollbar");
                bar.gameObject.SetActive(false);
                EditorUtility.SetDirty(bar.gameObject);
                PrefabUtility.RecordPrefabInstancePropertyModifications(bar.gameObject);
            }
        }

        /// <summary>改了方向：ScrollRect 只开对应的轴，Content 的锚点按方向摆。</summary>
        static void ApplyDirection(UiRecycleList list)
        {
            var scroll = list.ScrollRect;
            Undo.RecordObject(scroll, "UiRecycleList Direction");
            scroll.vertical = list.Direction == Direction.Vertical;
            scroll.horizontal = list.Direction == Direction.Horizontal;
            EditorUtility.SetDirty(scroll);
            if (scroll.content != null)
            {
                Undo.RecordObject(scroll.content, "UiRecycleList Direction");
                UiRecycleList.PrepareContent(scroll.content, list.Direction);
                EditorUtility.SetDirty(scroll.content);
            }
        }

        /// <summary>
        /// Content 上没有嵌套画布时的提示（有时返回 null）。只是建议，出包前检查不管：
        /// 安卓测试机上量过，列表外面元素多的窗口滚动时整帧主线程每帧省 1.4–1.7 ms，元素少的窗口加不加差不多。
        /// </summary>
        public static string NestedCanvasHint(UiRecycleList list)
        {
            var content = list.ScrollRect.content;
            if (content == null || content.TryGetComponent<Canvas>(out _)) return null;
            return "Content 上没有嵌套画布：滚动时整个窗口的画布都要重新合批。列表外面元素多的窗口建议加上（手机上滚动时每帧省 1–2 毫秒）；元素少的加不加差不多。";
        }

        /// <summary>
        /// Viewport 上是普通的 RectMask2D 时的提示（有时返回 null）。只是建议，出包前检查不管：
        /// 普通的 RectMask2D 在列表静止时也每帧把每个图形重新裁剪一遍，演示背包（120 个图形）在安卓测试机上每帧约 0.6 ms。
        /// </summary>
        public static string ClipHint(UiRecycleList list)
        {
            var viewport = list.ScrollRect.viewport;
            var mask = viewport != null ? viewport.GetComponent<RectMask2D>() : null;
            if (mask == null || mask is UiRecycleListClip) return null;
            return "Viewport 上是普通的 RectMask2D：列表静止时也每帧把每个格子里的图形重新裁剪一遍（图形多时手机上每帧约 1 毫秒）。建议换成 UiRecycleListClip（字段一样，值保留）。";
        }

        /// <summary>把 Viewport 上的 RectMask2D 换成 UiRecycleListClip：改组件的脚本（m_Script），组件本身（fileID、别处对它的引用）和字段值都保留，可撤销。</summary>
        public static void ReplaceClip(UiRecycleList list)
        {
            var mask = list.ScrollRect.viewport != null ? list.ScrollRect.viewport.GetComponent<RectMask2D>() : null;
            if (mask == null || mask is UiRecycleListClip) return;
            var script = MonoImporter.GetAllRuntimeMonoScripts().FirstOrDefault(s => s.GetClass() == typeof(UiRecycleListClip));
            if (script == null)
            {
                Debug.LogError("[UI] UiRecycleListClip's script was not found; the RectMask2D is left as it is.");
                return;
            }
            var serialized = new SerializedObject(mask);
            serialized.FindProperty("m_Script").objectReferenceValue = script;
            serialized.ApplyModifiedProperties();
        }

        /// <summary>Content 上加嵌套画布（Canvas + GraphicRaycaster，可撤销）。</summary>
        static void AddNestedCanvas(UiRecycleList list)
        {
            var content = list.ScrollRect.content.gameObject;
            if (!content.TryGetComponent<Canvas>(out _)) Undo.AddComponent<Canvas>(content);
            if (!content.TryGetComponent<GraphicRaycaster>(out _)) Undo.AddComponent<GraphicRaycaster>(content);
        }

        // ---- 创建菜单 ----

        [MenuItem("GameObject/JunoFramework/滚动复用列表（竖向）", false, 10)]
        static void CreateVertical(MenuCommand command) => Create(command, Direction.Vertical);

        [MenuItem("GameObject/JunoFramework/滚动复用列表（横向）", false, 11)]
        static void CreateHorizontal(MenuCommand command) => Create(command, Direction.Horizontal);

        /// <summary>在 parent 下建一个滚动复用列表（编辑器工具和正反例也用）。返回根节点。</summary>
        public static UiRecycleList Build(Transform parent, Direction direction)
        {
            bool vertical = direction == Direction.Vertical;
            var root = new GameObject(vertical ? "RecycleList" : "RecycleListHorizontal", typeof(RectTransform), typeof(Image), typeof(ScrollRect));
            var rootRect = (RectTransform)root.transform;
            rootRect.SetParent(parent, false);
            rootRect.sizeDelta = vertical ? new Vector2(600f, 800f) : new Vector2(600f, 220f);
            // 透明的底：拖格子之间的空隙也能滚动（只用来接收点击，透明网格不画）。
            var background = root.GetComponent<Image>();
            background.color = new Color(1f, 1f, 1f, 0f);
            root.GetComponent<CanvasRenderer>().cullTransparentMesh = true;

            var viewport = new GameObject("Viewport", typeof(RectTransform), typeof(UiRecycleListClip)); // 静止时不每帧重新裁剪
            var viewportRect = (RectTransform)viewport.transform;
            viewportRect.SetParent(rootRect, false);
            viewportRect.anchorMin = Vector2.zero;
            viewportRect.anchorMax = Vector2.one;
            viewportRect.offsetMin = viewportRect.offsetMax = Vector2.zero;

            // 嵌套画布：滚动时只重新合批列表这一块（默认加、不强制）；GraphicRaycaster 让格子点得到。
            var content = new GameObject("Content", typeof(RectTransform), typeof(Canvas), typeof(GraphicRaycaster));
            var contentRect = (RectTransform)content.transform;
            contentRect.SetParent(viewportRect, false);
            UiRecycleList.PrepareContent(contentRect, direction);

            var item = new GameObject("Item", typeof(RectTransform), typeof(Image));
            var itemRect = (RectTransform)item.transform;
            itemRect.SetParent(contentRect, false);
            itemRect.anchorMin = itemRect.anchorMax = itemRect.pivot = new Vector2(0f, 1f);
            itemRect.sizeDelta = vertical ? new Vector2(560f, 120f) : new Vector2(160f, 200f);
            item.GetComponent<Image>().color = new Color(1f, 1f, 1f, 0.3f);
            item.SetActive(false);

            var scroll = root.GetComponent<ScrollRect>();
            scroll.viewport = viewportRect;
            scroll.content = contentRect;
            scroll.vertical = vertical;
            scroll.horizontal = !vertical;
            scroll.movementType = ScrollRect.MovementType.Elastic;
            scroll.scrollSensitivity = DefaultScrollSensitivity;

            var list = root.AddComponent<UiRecycleList>();
            var so = new SerializedObject(list);
            so.FindProperty("_direction").enumValueIndex = (int)direction;
            so.FindProperty("_template").objectReferenceValue = itemRect;
            so.ApplyModifiedPropertiesWithoutUndo();
            return list;
        }

        static void Create(MenuCommand command, Direction direction)
        {
            var parent = command.context as GameObject;
            if (parent == null) parent = Selection.activeGameObject;
            if (parent == null || !(parent.transform is RectTransform))
            {
                Debug.LogError("[UI] 先在 Hierarchy 里选中一个界面节点（画布下、窗口预制体里），再建滚动复用列表。");
                return;
            }
            var list = Build(parent.transform, direction);
            GameObjectUtility.EnsureUniqueNameForSibling(list.gameObject);
            list.gameObject.layer = parent.layer;
            foreach (var t in list.GetComponentsInChildren<Transform>(true)) t.gameObject.layer = parent.layer;
            Undo.RegisterCreatedObjectUndo(list.gameObject, "Create UiRecycleList");
            Selection.activeGameObject = list.gameObject;
        }
    }
}
