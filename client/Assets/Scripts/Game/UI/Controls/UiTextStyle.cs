using JunoFramework.Core.Diagnostics;
using TMPro;
using UnityEngine;

namespace JunoFramework.Game.UI.Controls
{
    /// <summary>
    /// 文字样式：挂在 TextMeshPro 文字旁边，按名字从样式表取字体、材质和颜色。
    /// 样式表是 UiTextStyleSheet，取的是字体、材质、文字属性和颜色。
    /// 启用时（Awake）设一遍，所以改样式表后运行时自动跟着变；编辑器里改样式名时马上设。
    /// 代码要换样式就调 SetStyle（比如买不起时换成灰色），不要直接改文字的颜色和材质：样式表是唯一的来源。
    /// 找不到样式时打 [UI] 错误日志、保持原样（本地配置类失败，只打日志）。
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(TMP_Text))]
    public sealed class UiTextStyle : MonoBehaviour
    {
        [SerializeField] UiTextStyleSheet _sheet;
        [SerializeField] string _style = "";

        TMP_Text _text;

        public UiTextStyleSheet Sheet => _sheet;

        /// <summary>当前的样式名。</summary>
        public string Style => _style;

        public TMP_Text Text => _text != null ? _text : _text = GetComponent<TMP_Text>();

        void Awake() => Apply();

        /// <summary>换成另一个样式并马上生效。样式不存在时打错误日志、保持原样，返回 false。</summary>
        public bool SetStyle(string style)
        {
            if (_sheet == null || _sheet.Find(style) == null)
            {
                LogMissing(style);
                return false;
            }
            _style = style;
            return Apply();
        }

        /// <summary>按样式表设字体、材质、文字属性、颜色。</summary>
        public bool Apply()
        {
            var style = _sheet != null ? _sheet.Find(_style) : null;
            if (style == null)
            {
                LogMissing(_style);
                return false;
            }
            ApplyTo(Text, _sheet, style);
            return true;
        }

        /// <summary>把样式设到文字上（编辑器工具也用）。</summary>
        public static void ApplyTo(TMP_Text text, UiTextStyleSheet sheet, UiTextStyleSheet.Style style)
        {
            if (text == null || sheet == null || style == null) return;
            if (sheet.Font != null && text.font != sheet.Font) text.font = sheet.Font;
            var material = style.Material != null ? style.Material : sheet.Font != null ? sheet.Font.material : null;
            if (material != null && text.fontSharedMaterial != material) text.fontSharedMaterial = material;
            if (text.fontStyle != style.FontStyle) text.fontStyle = style.FontStyle;
            if (text.color != style.Color) text.color = style.Color;
        }

        void LogMissing(string style) =>
            GameLog.Error($"[UI] Text style '{style}' not found in {(_sheet != null ? _sheet.name : "(no style sheet)")} on '{name}'.", this);

#if UNITY_EDITOR
        void OnValidate()
        {
            // 编辑器里改了样式名（或样式表）马上看到效果；样式名还没填时不报错。
            if (_sheet == null || string.IsNullOrEmpty(_style)) return;
            var style = _sheet.Find(_style);
            if (style != null) ApplyTo(Text, _sheet, style);
        }

        void Reset()
        {
            // 新挂上时自动找到项目里的样式表（只有一份），样式名先用第一个。
            foreach (var guid in UnityEditor.AssetDatabase.FindAssets("t:" + nameof(UiTextStyleSheet)))
            {
                _sheet = UnityEditor.AssetDatabase.LoadAssetAtPath<UiTextStyleSheet>(UnityEditor.AssetDatabase.GUIDToAssetPath(guid));
                if (_sheet != null) break;
            }
            if (_sheet != null && _sheet.Styles.Count > 0) _style = _sheet.Styles[0].Name;
            OnValidate();
        }
#endif
    }
}
