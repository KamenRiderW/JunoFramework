using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;

namespace JunoFramework.Game.UI.Controls
{
    /// <summary>
    /// 文字样式表：界面文字的样式都集中定义在这一份资源里，文字上挂 UiTextStyle 按名字引用。
    ///
    /// 一个样式 = 材质（描边、阴影、发光这类效果在 TextMeshPro 的材质里）+ 文字属性（粗体、斜体、下划线、删除线……）+ 颜色；
    /// 字体所有样式共用（主字体，缺的字由 UiFonts 挂上的中文补充字体显示）。
    /// 改这里的样式，所有用它的文字一起变：每个 UiTextStyle 启用时按样式表重新设一遍。
    /// 样式表只有一份（Assets/Fonts/UiTextStyles.asset，key UI/TextStyles，Common 分组），界面预制体都引用它。
    /// </summary>
    [CreateAssetMenu(menuName = "JunoFramework/UI/Text Style Sheet", fileName = "UiTextStyles")]
    public sealed class UiTextStyleSheet : ScriptableObject
    {
        [Serializable]
        public sealed class Style
        {
            [Tooltip("样式名，UiTextStyle 按它引用（区分大小写）。改名后引用旧名字的文字会找不到样式。")]
            public string Name = "";

            [Tooltip("材质：字体自带的材质或它的预设（用同一张字形图），描边、阴影等效果在这里。空 = 字体自带的材质。")]
            public Material Material;

            [Tooltip("粗体、斜体、下划线、删除线、大小写等。")]
            public FontStyles FontStyle = FontStyles.Normal;

            public Color Color = Color.white;
        }

        [Tooltip("所有样式用的字体（主字体）。")]
        [SerializeField] TMP_FontAsset _font;

        [SerializeField] List<Style> _styles = new List<Style>();

        public TMP_FontAsset Font => _font;

        public IReadOnlyList<Style> Styles => _styles;

        /// <summary>按名字找样式；没有时返回 null。</summary>
        public Style Find(string styleName)
        {
            foreach (var style in _styles)
                if (style.Name == styleName) return style;
            return null;
        }
    }
}
