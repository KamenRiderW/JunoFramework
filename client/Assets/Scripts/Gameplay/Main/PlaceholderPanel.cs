using JunoFramework.Core.Events;
using JunoFramework.Game.Localization;
using JunoFramework.Game.UI;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Gameplay.Main
{
    /// <summary>
    /// 占位面板：只有标题、一行正文和关闭按钮，功能还没做好时主界面的按钮先打开它。
    /// 占位面板（UI/PlaceholderPanel，窗口栈）：标题是打开时传的参数（入口的名字：文本 key 或者文字）。具体的系统做好之前，入口先指向它。
    /// 换语言时标题跟着换（订阅挂在 Lifetime 上，关闭的那一刻解开）；已经开着时再打开只换标题。
    /// </summary>
    public sealed class PlaceholderPanel : UiPanel
    {
        [SerializeField] TMP_Text _title;
        [SerializeField] Button _closeButton;

        object _args;

        public string Title => _title != null ? _title.text : null;

        public Button CloseButton => _closeButton;

        void Awake() => _closeButton.onClick.AddListener(Close);

        protected override void OnOpen(object args)
        {
            ShowTitle(args);
            EventBus.Global.Subscribe<LanguageChangedEvent>(_ => _title.text = TitleFor(_args), Lifetime);
        }

        protected override void OnReopen(object args) => ShowTitle(args);

        void ShowTitle(object args)
        {
            _args = args;
            _title.text = TitleFor(args);
        }

        static string TitleFor(object args) => args is TextKey key && !key.IsEmpty ? GameText.Get(key) : args as string ?? "";
    }
}
