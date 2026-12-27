using System;
using System.Collections.Generic;
using JunoFramework.Game.Localization;
using UnityEditor;
using UnityEditor.IMGUI.Controls;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 文本 key 字段的 Inspector：key 可以手打，也可以从文本表里搜，下面显示预览语言的文字。
    /// TextKey 字段的 Inspector：key 可以手打，也可以点右边的按钮从文本表里搜（按模块分组，显示预览语言的文字）；
    /// 下面一行是预览语言的文字，key 不在表里时标红。
    /// </summary>
    [CustomPropertyDrawer(typeof(TextKey))]
    public sealed class TextKeyDrawer : PropertyDrawer
    {
        const float ButtonWidth = 22f;

        public override float GetPropertyHeight(SerializedProperty property, GUIContent label) =>
            EditorGUIUtility.singleLineHeight * 2 + EditorGUIUtility.standardVerticalSpacing;

        public override void OnGUI(Rect position, SerializedProperty property, GUIContent label)
        {
            var key = property.FindPropertyRelative(TextTableCache.KeyFieldName);
            EditorGUI.BeginProperty(position, label, property);
            var line = new Rect(position.x, position.y, position.width, EditorGUIUtility.singleLineHeight);
            var field = EditorGUI.PrefixLabel(line, label);
            var text = new Rect(field.x, field.y, field.width - ButtonWidth - 2f, field.height);
            var button = new Rect(text.xMax + 2f, field.y, ButtonWidth, field.height);

            EditorGUI.showMixedValue = key.hasMultipleDifferentValues;
            EditorGUI.BeginChangeCheck();
            int indent = EditorGUI.indentLevel;
            EditorGUI.indentLevel = 0;
            string typed = EditorGUI.DelayedTextField(text, key.stringValue);
            if (EditorGUI.EndChangeCheck()) key.stringValue = typed.Trim();
            EditorGUI.showMixedValue = false;
            if (GUI.Button(button, EditorGUIUtility.IconContent("d_Search Icon"), EditorStyles.miniButton))
            {
                var target = key.Copy();
                var serialized = property.serializedObject;
                new KeyDropdown(new AdvancedDropdownState(), chosen =>
                {
                    serialized.Update();
                    target.stringValue = chosen;
                    serialized.ApplyModifiedProperties();
                }).Show(text);
            }

            var preview = new Rect(field.x, line.yMax + EditorGUIUtility.standardVerticalSpacing, field.width, EditorGUIUtility.singleLineHeight);
            if (!key.hasMultipleDifferentValues) DrawPreview(preview, key.stringValue);
            EditorGUI.indentLevel = indent;
            EditorGUI.EndProperty();
        }

        static void DrawPreview(Rect rect, string key)
        {
            if (string.IsNullOrEmpty(key))
            {
                EditorGUI.LabelField(rect, "（没填）", EditorStyles.miniLabel);
                return;
            }
            if (TextTableCache.Error != null)
            {
                EditorGUI.LabelField(rect, new GUIContent("读不了文本表", TextTableCache.Error), EditorStyles.miniLabel);
                return;
            }
            if (!TextTableCache.Has(key))
            {
                var style = new GUIStyle(EditorStyles.miniLabel) { normal = { textColor = new Color(0.9f, 0.3f, 0.3f) } };
                EditorGUI.LabelField(rect, "不在文本表里（Tables/Datas/Text.xlsx）", style);
                return;
            }
            string language = TextTableCache.PreviewLanguage;
            string preview = TextTableCache.Preview(key, language) ?? "（这种语言是空的）";
            EditorGUI.LabelField(rect, new GUIContent($"{TextTableCache.LanguageLabel(language)}：{preview.Replace("\n", " ⏎ ")}", preview), EditorStyles.miniLabel);
        }

        /// <summary>按模块分组、能搜索的 key 下拉。</summary>
        sealed class KeyDropdown : AdvancedDropdown
        {
            readonly Action<string> _chosen;

            public KeyDropdown(AdvancedDropdownState state, Action<string> chosen) : base(state)
            {
                _chosen = chosen;
                minimumSize = new Vector2(420f, 360f);
            }

            protected override AdvancedDropdownItem BuildRoot()
            {
                var root = new AdvancedDropdownItem("文本表的 key");
                var groups = new Dictionary<string, AdvancedDropdownItem>();
                string language = TextTableCache.PreviewLanguage;
                foreach (string key in TextTableCache.Keys)
                {
                    string module = key.Contains('.') ? key.Substring(0, key.IndexOf('.')) : key;
                    if (!groups.TryGetValue(module, out var group))
                    {
                        group = new AdvancedDropdownItem(module);
                        groups[module] = group;
                        root.AddChild(group);
                    }
                    string preview = (TextTableCache.Preview(key, language) ?? "").Replace("\n", " ");
                    if (preview.Length > 30) preview = preview.Substring(0, 30) + "…";
                    group.AddChild(new KeyItem(key, $"{key}    {preview}"));
                }
                return root;
            }

            protected override void ItemSelected(AdvancedDropdownItem item)
            {
                if (item is KeyItem k) _chosen(k.Key);
            }

            sealed class KeyItem : AdvancedDropdownItem
            {
                public readonly string Key;
                public KeyItem(string key, string label) : base(label) => Key = key;
            }
        }
    }
}
