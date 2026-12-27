using System.Collections.Generic;
using JunoFramework.Game.Audio;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 标了 [SoundName] 的字段在 Inspector 里从音效表的名字里选，不用手打。
    /// 这类字段有按钮音效、场景音乐等，
    /// 第一项是"(不出声)"（音乐字段是"(没有音乐)"）= 空字符串。名字不在任何音效表里时标红（出包前声音规矩会拦下）。
    /// </summary>
    [CustomPropertyDrawer(typeof(SoundNameAttribute))]
    public sealed class SoundNameDrawer : PropertyDrawer
    {
        public const string SilentLabel = "(不出声)";
        public const string NoMusicLabel = "(没有音乐)";

        public override void OnGUI(Rect position, SerializedProperty property, GUIContent label)
        {
            if (property.propertyType != SerializedPropertyType.String)
            {
                EditorGUI.LabelField(position, label.text, "[SoundName] 只能标在 string 字段上");
                return;
            }
            var kinds = ((SoundNameAttribute)attribute).Kinds;
            var names = SoundTables.Names(kinds);
            string empty = kinds.Count == 1 && kinds[0] == SoundKind.Music ? NoMusicLabel : SilentLabel;
            string value = property.stringValue;
            var options = new List<string> { empty };
            options.AddRange(names);
            int index = string.IsNullOrEmpty(value) ? 0 : options.IndexOf(value);
            bool missing = index < 0;
            if (missing)
            {
                options.Add(value + "（找不到）");
                index = options.Count - 1;
            }

            EditorGUI.BeginProperty(position, label, property);
            var color = GUI.color;
            if (missing) GUI.color = new Color(1f, 0.55f, 0.55f);
            EditorGUI.showMixedValue = property.hasMultipleDifferentValues;
            EditorGUI.BeginChangeCheck();
            int chosen = EditorGUI.Popup(position, label.text, index, options.ToArray());
            if (EditorGUI.EndChangeCheck() && chosen != index && !(missing && chosen == options.Count - 1))
                property.stringValue = chosen == 0 ? "" : options[chosen];
            EditorGUI.showMixedValue = false;
            GUI.color = color;
            EditorGUI.EndProperty();
        }
    }
}
