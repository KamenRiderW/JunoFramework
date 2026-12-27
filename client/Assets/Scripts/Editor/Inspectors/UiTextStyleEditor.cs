using System.Linq;
using JunoFramework.Game.UI.Controls;
using UnityEditor;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 文字样式 UiTextStyle 的 Inspector：样式名从样式表里选，不用手打。
    ///
    /// </summary>
    [CustomEditor(typeof(UiTextStyle)), CanEditMultipleObjects]
    public sealed class UiTextStyleEditor : Editor
    {
        public override void OnInspectorGUI()
        {
            serializedObject.Update();
            var sheet = serializedObject.FindProperty("_sheet");
            var style = serializedObject.FindProperty("_style");
            EditorGUILayout.PropertyField(sheet);

            var sheetAsset = sheet.objectReferenceValue as UiTextStyleSheet;
            if (sheetAsset == null)
            {
                EditorGUILayout.HelpBox($"没有样式表：选 {AssetConventions.UiTextStyleSheetPath}。", MessageType.Warning);
            }
            else
            {
                var names = sheetAsset.Styles.Select(s => s.Name).ToArray();
                int index = System.Array.IndexOf(names, style.stringValue);
                EditorGUI.showMixedValue = style.hasMultipleDifferentValues;
                int chosen = EditorGUILayout.Popup("Style", index, names);
                EditorGUI.showMixedValue = false;
                if (chosen != index && chosen >= 0) style.stringValue = names[chosen];
                if (index < 0 && !style.hasMultipleDifferentValues)
                    EditorGUILayout.HelpBox($"样式表里没有 '{style.stringValue}'。", MessageType.Error);
            }
            serializedObject.ApplyModifiedProperties();
        }
    }
}
