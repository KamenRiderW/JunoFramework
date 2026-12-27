using JunoFramework.Core.Diagnostics;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Game.UI.Controls
{
    /// <summary>
    /// 按钮的亮、灰两种样子：界面代码设 Gray 就换底图和按钮文字的样式，灰不等于不能点。
    /// 挂在 Button 旁边，比如灰底 ButtonGrey + 样式 ButtonGray。
    /// - **灰不等于不能点**：成长窗口"金币不够"是灰的但能点（点了提示），签到"今天领过"是灰的、不能点。要不能点另设 Button.interactable，
    ///   不能点时按钮自己的禁用颜色照样叠上去。Unity 自带的"禁用时换图"只在不能点时生效、也换不了文字样式，所以单独做这个。
    /// - 亮的样子不另配：第一次用的时候记下当时的底图和文字样式。灰的样子在 Inspector 里配（底图、样式名、换样式的文字；文字空着 = 按钮下第一个挂了 UiTextStyle 的）。
    /// - 只挂在有灰色状态的按钮上（布局描述里按钮写了 graySprite / grayStyle 时生成工具挂上）；每个按钮都要的东西（按钮音效）在 UiButtonSound，不放这里。
    /// - 样式名不在样式表里时，界面文字规矩出包前报（第 1 条）；运行时 UiTextStyle 打 [UI] 错误、保持原样。没配灰底图时只换文字样式。
    /// 仅限主线程。
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(Button))]
    public sealed class UiButtonLook : MonoBehaviour
    {
        [Tooltip("灰的时候的底图（换按钮的 Target Graphic 上的 Image）。空 = 底图不换。")]
        [SerializeField] Sprite _graySprite;

        [Tooltip("灰的时候按钮文字的样式（样式表里的名字）。空 = 文字不换样式。")]
        [SerializeField] string _grayStyle = "";

        [Tooltip("换样式的文字。空 = 按钮下第一个挂了 UiTextStyle 的文字。")]
        [SerializeField] UiTextStyle _label;

        Image _image;
        Sprite _normalSprite;
        string _normalStyle;
        bool _captured;
        bool _gray;

        public Sprite GraySprite => _graySprite;

        public string GrayStyle => _grayStyle;

        /// <summary>现在是不是灰的样子。设了马上换底图和文字样式（和现在一样时什么都不做）。</summary>
        public bool Gray
        {
            get => _gray;
            set
            {
                Capture();
                if (_gray == value) return;
                _gray = value;
                Apply();
            }
        }

        /// <summary>换样式的文字（没配时按钮下第一个挂了 UiTextStyle 的）。</summary>
        public UiTextStyle Label
        {
            get
            {
                Capture();
                return _label;
            }
        }

        /// <summary>第一次用时记下亮的样子（当时的底图、文字样式）。</summary>
        void Capture()
        {
            if (_captured) return;
            _captured = true;
            _image = GetComponent<Button>().targetGraphic as Image;
            if (_image == null) GameLog.Error($"[UI] UiButtonLook on '{name}': the button's Target Graphic is not an Image; only the text style changes.", this);
            if (_label == null) _label = GetComponentInChildren<UiTextStyle>(true);
            _normalSprite = _image != null ? _image.sprite : null;
            _normalStyle = _label != null ? _label.Style : null;
        }

        void Apply()
        {
            if (_image != null && _graySprite != null) _image.sprite = _gray ? _graySprite : _normalSprite;
            if (_label != null && !string.IsNullOrEmpty(_grayStyle) && !string.IsNullOrEmpty(_normalStyle)) _label.SetStyle(_gray ? _grayStyle : _normalStyle);
        }
    }
}
