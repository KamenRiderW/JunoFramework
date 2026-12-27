using System;
using JunoFramework.Game.UI;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Gameplay.PlayScene
{
    /// <summary>
    /// 死亡面板（模态窗口）：标题、一行说明和"重生"按钮；返回键相当于"重生"，暂停键不处理（吞掉）。
    /// 基础玩法没有死亡面板（GameplayEntry.DeathPanelKey 为 null）；示例玩法的 kit 窗口用这个组件。
    /// 打开/重开都按参数刷新文字；自己不做决定，只发事件。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class GameplayDeathPanel : UiPanel<GameplayDeathPanel.Args>
    {
        /// <summary>打开参数：标题、一行说明；null 按 ("","") 处理。</summary>
        public sealed class Args
        {
            public Args(string title = "", string summary = "")
            {
                Title = title ?? "";
                Summary = summary ?? "";
            }

            public string Title { get; }
            public string Summary { get; }
        }

        [SerializeField] TMP_Text _title;
        [SerializeField] TMP_Text _summary;
        [SerializeField] Button _respawnButton;

        public event Action RespawnClicked;

        public Button RespawnButton => _respawnButton;
        public string Title => _title != null ? _title.text : "";
        public string Summary => _summary != null ? _summary.text : "";

        void Awake()
        {
            if (_respawnButton != null) _respawnButton.onClick.AddListener(OnRespawnClicked);
        }

        protected override void OnDestroy()
        {
            if (_respawnButton != null) _respawnButton.onClick.RemoveListener(OnRespawnClicked);
            if (!string.IsNullOrEmpty(Key) || IsClosed) base.OnDestroy();
        }

        protected override void OnOpen(Args args) => Apply(args);

        protected override void OnReopen(Args args) => Apply(args);

        protected override void OnBack() => RespawnClicked?.Invoke();

        void Apply(Args args)
        {
            if (_title != null) _title.text = args?.Title ?? "";
            if (_summary != null) _summary.text = args?.Summary ?? "";
        }

        void OnRespawnClicked() => RespawnClicked?.Invoke();
    }
}
