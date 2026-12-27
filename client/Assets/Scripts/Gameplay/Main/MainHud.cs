using System;
using System.Collections.Generic;
using JunoFramework.Core.Events;
using JunoFramework.Game;
using JunoFramework.Game.Localization;
using JunoFramework.Game.UI.Controls;
using JunoFramework.Gameplay.Growth;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Gameplay.Main
{
    /// <summary>
    /// 主界面：标题下是玩家状态条，下面是成长、玩法两块按钮区，按钮按配置生成。
    /// 通用主场景的主界面（UI/MainHud）：标题下是玩家状态条（名字、等级、经验条、金币，GrowthStatusBar），
    /// 成长入口、玩法入口两块按钮区，按钮按配置生成。成长入口打开的界面由 UI 系统管，不在主界面里。有可下载的内容时，状态条下面多一行"全部下载"的入口（FullDownloadEntry），按钮区跟着往下让。
    /// 画布按屏幕模式的设计区缩放（UiScreenFit），内容按安全区排布；两块按钮区横屏模式左右并排、竖屏模式上下排（UiModeLayout）。
    /// 左上角"退出登录"：只发出 LogoutRequested，确认和退出由 MainEntry 做（以后有了设置界面挪进去）。
    /// </summary>
    public sealed class MainHud : MonoBehaviour
    {
        [SerializeField] RectTransform _growthList;
        [SerializeField] RectTransform _gameplayList;
        [SerializeField] Button _buttonTemplate;
        [SerializeField] GrowthStatusBar _status;
        [SerializeField] FullDownloadEntry _fullDownload;
        [SerializeField] Button _logoutButton;

        [Tooltip("\"全部下载\"入口显示时两块按钮区往下让出的高度（入口 52 + 上下间距）。")]
        [SerializeField] float _fullDownloadRowHeight = 64f;

        readonly List<Button> _buttons = new List<Button>();

        /// <summary>点了"退出登录"。</summary>
        public event Action LogoutRequested;

        /// <summary>左上角的"退出登录"按钮（测试用）。</summary>
        public Button LogoutButton => _logoutButton;

        void Awake()
        {
            if (_logoutButton != null) _logoutButton.onClick.AddListener(() => LogoutRequested?.Invoke());
        }

        /// <summary>按配置重新生成按钮。</summary>
        public void Build(IReadOnlyList<MainEntries.GrowthEntry> growth, IReadOnlyList<MainEntries.GameplayEntry> gameplay,
            Action<MainEntries.GrowthEntry> onGrowth, Action<MainEntries.GameplayEntry> onGameplay)
        {
            foreach (var button in _buttons)
                if (button != null) Destroy(button.gameObject);
            _buttons.Clear();

            foreach (var entry in growth) AddButton(_growthList, entry.Title, () => onGrowth(entry));
            foreach (var entry in gameplay) AddButton(_gameplayList, entry.Title, () => onGameplay(entry));
        }

        /// <summary>标题下的玩家状态条。</summary>
        public GrowthStatusBar Status => _status;

        /// <summary>状态条下面"全部下载"的入口。</summary>
        public FullDownloadEntry FullDownload => _fullDownload;

        /// <summary>入口显示时两块按钮区往下让出的高度（预制体上设）。</summary>
        public float FullDownloadRowHeight => _fullDownloadRowHeight;

        RectTransform[] _panels;
        float[] _panelTops;

        /// <summary>
        /// 接上"全部下载"：入口显示时放在状态条正下方，上边贴着画布顶部的按钮区（横屏模式两块都是，竖屏模式只有上面那块）往下让出一行；
        /// 隐藏时回到原来的布局（状态条和按钮区之间只有十几像素，横竖屏都放不下别的位置：竖屏时标题两边太窄）。
        /// </summary>
        public void BindFullDownload(FullDownload download)
        {
            if (_fullDownload == null) return;
            _fullDownload.Bind(download, ShowFullDownloadRow);
            // 入口常常一直隐藏着（从没启用过的物体销毁时不触发它的生命周期），换语言的事件挂在主界面上。
            if (_languageSubscribed) return;
            _languageSubscribed = true;
            EventBus.Global.Subscribe<LanguageChangedEvent>(_ => _fullDownload.Refresh(), destroyCancellationToken);
        }

        bool _languageSubscribed;

        void OnDestroy()
        {
            // 入口常常从没启用过，它自己的 OnDestroy 不会触发；FullDownload 是常驻的，订阅不解开每进一次主场景就多留一个。
            // 用 ReferenceEquals：入口的物体可能已经先销毁了，Unbind 只碰托管字段。
            if (!ReferenceEquals(_fullDownload, null)) _fullDownload.Unbind();
        }

        /// <summary>按"全部下载"那一行显示与否摆按钮区（BindFullDownload 的回调；编辑器的离线排布也用它摆出入口显示时的样子）。</summary>
        public void ShowFullDownloadRow(bool visible)
        {
            if (_panels == null)
            {
                _panels = new[] { (RectTransform)_growthList.parent, (RectTransform)_gameplayList.parent };
                _panelTops = new[] { _panels[0].offsetMax.y, _panels[1].offsetMax.y };
            }
            for (int i = 0; i < _panels.Length; i++)
                if (_panels[i].anchorMax.y >= 1f)
                    _panels[i].offsetMax = new Vector2(_panels[i].offsetMax.x, _panelTops[i] - (visible ? FullDownloadRowHeight : 0f));
        }

        /// <summary>状态条上"名字    Lv.N"那一行（没登录时 "Not logged in"）。</summary>
        public string PlayerText => _status != null ? _status.PlayerText : null;

        /// <summary>按文字找按钮（测试用）；没有时返回 null。</summary>
        public Button FindButton(string label) => _buttons.Find(b => b != null && b.GetComponentInChildren<TMP_Text>(true).text == label);

        public int ButtonCount => _buttons.Count;

        void AddButton(RectTransform parent, TextKey title, Action onClick)
        {
            var button = Instantiate(_buttonTemplate, parent);
            button.name = title.Key;
            button.gameObject.SetActive(true);
            // 按钮文字挂了 UiLocalizedText（由代码设置）：换语言时自己刷新。
            var label = button.GetComponentInChildren<UiLocalizedText>(true);
            if (label != null) label.Set(title);
            else button.GetComponentInChildren<TMP_Text>(true).text = GameText.Get(title);
            button.onClick.AddListener(() => onClick());
            _buttons.Add(button);
        }
    }
}
