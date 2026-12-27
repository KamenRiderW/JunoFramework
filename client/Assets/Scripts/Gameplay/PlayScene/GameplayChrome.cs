using System;
using JunoFramework.Game.UI;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Gameplay.PlayScene
{
    /// <summary>
    /// 玩法场景常驻的暂停按钮窗口（非阻塞窗口）：只显示右上角的暂停按钮，按下发 <see cref="PauseClicked"/>。
    /// 由 GameplayEntry 在 LoadAsync 末尾打开、一直留在窗口栈底部；暂停/死亡/结算期间按钮隐藏，
    /// 模态窗口打不开时保持可见作为屏幕出口（按当前状态继续/重生/退出）。
    /// 预制体 Assets/Prefabs/Gameplay/GameplayChrome.prefab（CC0 公共样式）；根按窗口模板（全屏拉伸、无 Canvas），
    /// 只有 PauseButton 接收射线。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class GameplayChrome : UiPanel
    {
        [SerializeField] Button _pauseButton;

        /// <summary>屏幕暂停按钮被点了（GameplayEntry 按当前状态处理：对局中暂停；失败出口时继续/重生/退出）。</summary>
        public event Action PauseClicked;

        public override bool BlocksGameplayInput => false;
        public override bool HandlesBack => false;
        public override bool NeedsCursor => false;
        public override bool AllowMultiple => false;

        public Button PauseButton => _pauseButton;
        public bool IsPauseButtonVisible => _pauseButton != null && _pauseButton.gameObject.activeSelf;

        void Awake()
        {
            if (_pauseButton != null) _pauseButton.onClick.AddListener(OnPauseButtonClicked);
        }

        protected override void OnDestroy()
        {
            if (_pauseButton != null) _pauseButton.onClick.RemoveListener(OnPauseButtonClicked);
            if (!string.IsNullOrEmpty(Key) || IsClosed) base.OnDestroy();
        }

        protected override void OnOpen(object args) => ShowPauseButton(true);

        public void ShowPauseButton(bool visible)
        {
            if (_pauseButton != null) _pauseButton.gameObject.SetActive(visible);
        }

        void OnPauseButtonClicked() => PauseClicked?.Invoke();
    }
}
