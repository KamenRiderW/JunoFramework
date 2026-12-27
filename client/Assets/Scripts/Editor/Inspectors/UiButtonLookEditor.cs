using System.Linq;
using JunoFramework.Game.UI.Controls;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 按钮亮、灰两种样子 UiButtonLook 的 Inspector：灰的文字样式从样式表里选，不用手打。
    ///
    /// </summary>
    [CustomEditor(typeof(UiButtonLook)), CanEditMultipleObjects]
    public sealed class UiButtonLookEditor : Editor
    {
        public override void OnInspectorGUI()
        {
            serializedObject.Update();
            EditorGUILayout.PropertyField(serializedObject.FindProperty("_graySprite"));
            var label = serializedObject.FindProperty("_label");
            EditorGUILayout.PropertyField(label);

            var style = serializedObject.FindProperty("_grayStyle");
            var sheet = AssetDatabase.LoadAssetAtPath<UiTextStyleSheet>(AssetConventions.UiTextStyleSheetPath);
            if (sheet == null)
            {
                EditorGUILayout.PropertyField(style);
                EditorGUILayout.HelpBox($"找不到样式表 {AssetConventions.UiTextStyleSheetPath}，样式名只能手打。", MessageType.Warning);
            }
            else
            {
                var names = new[] { "(不换样式)" }.Concat(sheet.Styles.Select(s => s.Name)).ToArray();
                int index = string.IsNullOrEmpty(style.stringValue) ? 0 : System.Array.IndexOf(names, style.stringValue);
                EditorGUI.showMixedValue = style.hasMultipleDifferentValues;
                int chosen = EditorGUILayout.Popup(new GUIContent("Gray Style", "灰的时候按钮文字的样式"), index, names);
                EditorGUI.showMixedValue = false;
                if (chosen != index && chosen >= 0) style.stringValue = chosen == 0 ? "" : names[chosen];
                if (index < 0 && !style.hasMultipleDifferentValues)
                    EditorGUILayout.HelpBox($"样式表里没有 '{style.stringValue}'。", MessageType.Error);
            }
            if (!serializedObject.isEditingMultipleObjects && serializedObject.FindProperty("_graySprite").objectReferenceValue == null && string.IsNullOrEmpty(style.stringValue))
                EditorGUILayout.HelpBox("灰底图和灰的文字样式都没配：设 Gray 时什么都不变。", MessageType.Warning);
            serializedObject.ApplyModifiedProperties();
        }
    }
}
