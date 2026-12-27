using System.Linq;
using JunoFramework.Game.UI.Controls;
using TMPro;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 多语言文字 UiLocalizedText 的 Inspector：选文字来源和 key，还能切换预览语言看界面。
    /// 选来源、选 key；固定文字选好 key 后把预览语言的文字写进 TextMeshPro（编辑器里看到的就是真的文字）。
    /// 上面一排按钮切换预览语言：把当前打开的场景、预制体里所有固定文字换成那种语言（只是看，不存盘；保存预制体时存的是当时显示的文字，运行时会重新取）。
    /// </summary>
    [CustomEditor(typeof(UiLocalizedText)), CanEditMultipleObjects]
    public sealed class UiLocalizedTextEditor : Editor
    {
        public override void OnInspectorGUI()
        {
            serializedObject.Update();
            DrawPreviewLanguage();

            var source = serializedObject.FindProperty("_source");
            var key = serializedObject.FindProperty("_key");
            var possible = serializedObject.FindProperty("_possibleKeys");
            EditorGUILayout.PropertyField(source, new GUIContent("来源"));
            bool byKey = !source.hasMultipleDifferentValues && source.enumValueIndex == (int)UiLocalizedText.Source.Key;
            bool byCode = !source.hasMultipleDifferentValues && source.enumValueIndex == (int)UiLocalizedText.Source.Code;

            if (byKey)
            {
                EditorGUI.BeginChangeCheck();
                EditorGUILayout.PropertyField(key, new GUIContent("Key"));
                bool changed = EditorGUI.EndChangeCheck();
                serializedObject.ApplyModifiedProperties();
                if (changed || GUILayout.Button("把预览语言的文字写进 TextMeshPro")) ApplyPreview(targets.Cast<UiLocalizedText>(), true);
                string typed = TextTableCache.KeyOf(key);
                if (!string.IsNullOrEmpty(typed) && !TextTableCache.Has(typed))
                    EditorGUILayout.HelpBox("这个 key 不在文本表里：出包前的文本 key 检查会拦下。先在 Tables/Datas/Text.xlsx 里加一行、转换表格。", MessageType.Error);
            }
            else if (byCode)
            {
                EditorGUILayout.HelpBox("由代码设置：代码调 Set(key, 参数) 显示（换语言时自动重新取），不翻译的文字用 SetRaw。下面列出代码可能显示的 key，出包前的排版检查会按每种语言排一遍。",
                    MessageType.None);
                EditorGUILayout.PropertyField(possible, new GUIContent("可能显示的 key"), true);
                serializedObject.ApplyModifiedProperties();
            }
            else serializedObject.ApplyModifiedProperties();
        }

        static void DrawPreviewLanguage()
        {
            var shipped = TextTableCache.ShippedLanguages;
            if (shipped.Count == 0) return;
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.PrefixLabel("预览语言");
                string current = TextTableCache.PreviewLanguage;
                foreach (string language in shipped)
                {
                    bool on = GUILayout.Toggle(language == current, TextTableCache.LanguageLabel(language), EditorStyles.miniButton);
                    if (on && language != current)
                    {
                        TextTableCache.PreviewLanguage = language;
                        PreviewOpenContent();
                    }
                }
            }
        }

        /// <summary>把当前打开的场景、预制体里所有固定文字换成预览语言（不标记修改）。</summary>
        public static void PreviewOpenContent()
        {
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            var texts = stage != null
                ? stage.prefabContentsRoot.GetComponentsInChildren<UiLocalizedText>(true)
                : Object.FindObjectsByType<UiLocalizedText>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            ApplyPreview(texts, false);
        }

        /// <summary>按预览语言设 TextMeshPro 的文字（只管固定文字）。record = true 时记 Undo、标记修改（Inspector 里改 key 时）。</summary>
        public static void ApplyPreview(System.Collections.Generic.IEnumerable<UiLocalizedText> texts, bool record)
        {
            foreach (var localized in texts)
            {
                if (localized == null || localized.Mode != UiLocalizedText.Source.Key) continue;
                string preview = TextTableCache.Preview(localized.Key.Key);
                var tmp = localized.GetComponent<TMP_Text>();
                if (preview == null || tmp == null || tmp.text == preview) continue;
                if (record) Undo.RecordObject(tmp, "预览文字");
                tmp.text = preview;
                if (record) PrefabUtility.RecordPrefabInstancePropertyModifications(tmp);
            }
            if (!record) SceneView.RepaintAll(); // 只是看：不标记修改
        }
    }
}
