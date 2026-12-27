using System;
using JunoFramework.Game.UI;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Gameplay.PlayScene
{
    /// <summary>
    /// 暂停面板（模态窗口）：继续 / 退出两个按钮；返回键和暂停键都相当于"继续"。
    /// 预制体 Assets/Prefabs/Gameplay/GameplayPausePanel.prefab（CC0 公共样式）；
    /// 由 GameplayEntry 的状态机用 UiManager 打开，自己不做决定，只发事件。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class GameplayPausePanel : UiPanel
    {
        [SerializeField] Button _resumeButton;
        [SerializeField] Button _quitButton;

        public event Action ResumeClicked;
        public event Action QuitClicked;

        /// <summary>暂停键由这个窗口处理（继续），不再落到场景入口。</summary>
        public override bool HandlesPauseKey => true;
        public override bool AllowMultiple => false;

        public Button ResumeButton => _resumeButton;
        public Button QuitButton => _quitButton;

        void Awake()
        {
            if (_resumeButton != null) _resumeButton.onClick.AddListener(OnResumeClicked);
            if (_quitButton != null) _quitButton.onClick.AddListener(OnQuitClicked);
        }

        protected override void OnDestroy()
        {
            if (_resumeButton != null) _resumeButton.onClick.RemoveListener(OnResumeClicked);
            if (_quitButton != null) _quitButton.onClick.RemoveListener(OnQuitClicked);
            if (!string.IsNullOrEmpty(Key) || IsClosed) base.OnDestroy();
        }

        protected override void OnOpen(object args)
        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            if (GameplayEntry.DevThrowPausePanelOnOpen)
                throw new InvalidOperationException("GameplayPausePanel: OnOpen throws on purpose (test failure injection).");
#endif
        }

        protected override void OnBack() => ResumeClicked?.Invoke();

        protected override void OnPauseKey() => ResumeClicked?.Invoke();

        void OnResumeClicked() => ResumeClicked?.Invoke();

        void OnQuitClicked() => QuitClicked?.Invoke();
    }
}
