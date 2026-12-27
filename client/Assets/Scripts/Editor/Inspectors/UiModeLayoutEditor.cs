using JunoFramework.Game;
using JunoFramework.Game.UI.Controls;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 横竖两套摆法 UiModeLayout 的 Inspector：把节点摆好后点"记下"，点"套用"切换着看。
    /// UiModeLayout 让节点按屏幕模式换位置，
    /// 项目现在用哪个模式写在上面（SystemSettings）；改完记得把节点摆回项目模式的样子（菜单 JunoFramework/资源/整理屏幕适配设置 也会摆回去）。
    /// </summary>
    [CustomEditor(typeof(UiModeLayout)), CanEditMultipleObjects]
    public sealed class UiModeLayoutEditor : Editor
    {
        public override void OnInspectorGUI()
        {
            var project = ScreenFitSetup.ProjectMode;
            EditorGUILayout.HelpBox($"项目的屏幕模式：{project}（设计区 {GameScreen.DesignSizeOf(project).x:F0}×{GameScreen.DesignSizeOf(project).y:F0}）。" +
                                    "把节点摆成某个模式的样子，点\"记下\"；两套都要记。", MessageType.None);
            foreach (ScreenMode mode in new[] { ScreenMode.Landscape, ScreenMode.Portrait })
            {
                EditorGUILayout.BeginHorizontal();
                bool recorded = true;
                foreach (var t in targets) recorded &= ((UiModeLayout)t).Has(mode);
                EditorGUILayout.LabelField(mode == ScreenMode.Landscape ? "横屏" : "竖屏", recorded ? "已记" : "没记", GUILayout.MinWidth(120));
                if (GUILayout.Button("记下当前为" + (mode == ScreenMode.Landscape ? "横屏" : "竖屏")))
                    foreach (var t in targets)
                    {
                        var layout = (UiModeLayout)t;
                        Undo.RecordObject(layout, "Record UiModeLayout");
                        layout.Record(mode);
                        EditorUtility.SetDirty(layout);
                    }
                using (new EditorGUI.DisabledScope(!recorded))
                {
                    if (GUILayout.Button("套用"))
                        foreach (var t in targets)
                        {
                            var layout = (UiModeLayout)t;
                            var rt = (RectTransform)layout.transform;
                            Undo.RecordObject(rt, "Apply UiModeLayout");
                            if (layout.Apply(mode)) EditorUtility.SetDirty(rt);
                        }
                }
                EditorGUILayout.EndHorizontal();
            }
        }
    }
}
