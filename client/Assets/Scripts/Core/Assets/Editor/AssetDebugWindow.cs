using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.Core.Assets.Editor
{
    /// <summary>
    /// 已加载资源窗口：列出现在加载着哪些资源、各是什么类型、被用了几次，排查泄漏用。
    /// 显示的是各 IAssetManager 当前已加载的资源、类型与引用数。
    /// 数据来自 AssetDebugRegistry，运行中约 10 次/秒自动刷新。
    /// </summary>
    public sealed class AssetDebugWindow : EditorWindow
    {
        enum SortMode
        {
            Key,
            RefCount,
        }

        const float RefColumnWidth = 50f;
        const float TypeColumnWidth = 110f;

        string _filter = "";
        SortMode _sort = SortMode.RefCount;
        Vector2 _scroll;
        GUIStyle _clippedLabel;

        /// <summary>菜单路径（JunoFramework.EditorTools.JunoFrameworkTools 的工具清单也引用它；这个程序集引用不到那边，菜单只好定义在这里）。</summary>
        public const string MenuPath = "JunoFramework/资源/已加载资源窗口";

        [MenuItem(MenuPath, false, 560)]
        public static void Open() => GetWindow<AssetDebugWindow>("Loaded Assets");

        void OnEnable()
        {
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
        }

        void OnDisable()
        {
            EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
        }

        // 关闭 Domain Reload 时，退出 Play 后静态注册表不会自动清空。
        static void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.EnteredEditMode) AssetDebugRegistry.Clear();
        }

        void OnInspectorUpdate()
        {
            if (Application.isPlaying) Repaint();
        }

        void OnGUI()
        {
            DrawToolbar();

            var registrations = AssetDebugRegistry.Registrations;
            if (registrations.Count == 0)
            {
                EditorGUILayout.HelpBox("没有已登记的 IAssetManager。进入 Play 模式并创建 AddressablesAssetManager 后会显示在这里。", MessageType.Info);
                return;
            }

            // 只允许纵向滚动；过长的 Key 在列内裁剪，悬停可看全名。
            _scroll = EditorGUILayout.BeginScrollView(_scroll, GUIStyle.none, GUI.skin.verticalScrollbar);
            for (int i = 0; i < registrations.Count; i++)
                DrawManager(registrations[i]);
            EditorGUILayout.EndScrollView();
        }

        void DrawToolbar()
        {
            using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
            {
                _filter = GUILayout.TextField(_filter, EditorStyles.toolbarSearchField, GUILayout.MinWidth(120f));
                GUILayout.Label("排序", EditorStyles.miniLabel, GUILayout.Width(30f));
                _sort = (SortMode)EditorGUILayout.EnumPopup(_sort, EditorStyles.toolbarPopup, GUILayout.Width(80f));
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("刷新", EditorStyles.toolbarButton, GUILayout.Width(50f))) Repaint();
            }
        }

        void DrawManager(AssetDebugRegistry.Registration registration)
        {
            var snapshot = new List<AssetInfo>(registration.Manager.Snapshot());

            int totalRefs = 0;
            foreach (var info in snapshot) totalRefs += info.RefCount;
            EditorGUILayout.LabelField($"{registration.Name}    {snapshot.Count} 个资源 / {totalRefs} 个引用", EditorStyles.boldLabel);

            snapshot.RemoveAll(info => !Matches(info));
            if (_sort == SortMode.RefCount) snapshot.Sort((a, b) => b.RefCount != a.RefCount ? b.RefCount.CompareTo(a.RefCount) : string.CompareOrdinal(a.Key, b.Key));
            else snapshot.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));

            using (new EditorGUILayout.HorizontalScope(EditorStyles.helpBox))
            {
                GUILayout.Label("Key", EditorStyles.miniBoldLabel);
                GUILayout.Label("类型", EditorStyles.miniBoldLabel, GUILayout.Width(TypeColumnWidth));
                GUILayout.Label("引用数", EditorStyles.miniBoldLabel, GUILayout.Width(RefColumnWidth));
            }

            if (snapshot.Count == 0)
            {
                GUILayout.Label(string.IsNullOrEmpty(_filter) ? "（空）" : "（没有匹配的资源）", EditorStyles.centeredGreyMiniLabel);
            }

            if (_clippedLabel == null)
                _clippedLabel = new GUIStyle(EditorStyles.label) { clipping = TextClipping.Clip };

            foreach (var info in snapshot)
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.Label(new GUIContent(info.Key, info.Key), _clippedLabel, GUILayout.ExpandWidth(true));
                    GUILayout.Label(info.Type != null ? info.Type.Name : "?", _clippedLabel, GUILayout.Width(TypeColumnWidth));
                    GUILayout.Label(info.RefCount.ToString(), GUILayout.Width(RefColumnWidth));
                }
            }

            EditorGUILayout.Space();
        }

        bool Matches(AssetInfo info)
        {
            if (string.IsNullOrEmpty(_filter)) return true;
            return info.Key.IndexOf(_filter, StringComparison.OrdinalIgnoreCase) >= 0
                || (info.Type != null && info.Type.Name.IndexOf(_filter, StringComparison.OrdinalIgnoreCase) >= 0);
        }
    }
}
