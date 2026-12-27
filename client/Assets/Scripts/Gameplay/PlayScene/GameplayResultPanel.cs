using System;
using JunoFramework.Game.UI;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Gameplay.PlayScene
{
    /// <summary>
    /// 结算面板（模态窗口）：标题、一行结果、奖励行和返回按钮；返回键相当于"返回"。
    /// 每次打开/重开都刷新标题和结果并清空奖励行；领奖文字由 GameplayEntry 通过 <see cref="ShowReward"/> 写入。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class GameplayResultPanel : UiPanel<GameplayResultPanel.Args>
    {
        /// <summary>打开参数：标题、一行结果；null 按 ("","") 处理。</summary>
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
        [SerializeField] TMP_Text _reward;
        [SerializeField] Button _backButton;

        public event Action BackClicked;

        public Button BackButton => _backButton;
        public string Title => _title != null ? _title.text : "";
        public string Summary => _summary != null ? _summary.text : "";
        public string RewardText => _reward != null ? _reward.text : "";

        void Awake()
        {
            if (_backButton != null) _backButton.onClick.AddListener(OnBackClicked);
        }

        protected override void OnDestroy()
        {
            if (_backButton != null) _backButton.onClick.RemoveListener(OnBackClicked);
            if (!string.IsNullOrEmpty(Key) || IsClosed) base.OnDestroy();
        }

        protected override void OnOpen(Args args) => Apply(args);

        protected override void OnReopen(Args args) => Apply(args);

        protected override void OnBack() => BackClicked?.Invoke();

        /// <summary>结算面板上的奖励行（"Claiming reward..." / "+N Gold" / 失败文案；不领奖时为空）。</summary>
        public void ShowReward(string text)
        {
            if (_reward != null) _reward.text = text ?? "";
        }

        void Apply(Args args)
        {
            if (_title != null) _title.text = args?.Title ?? "";
            if (_summary != null) _summary.text = args?.Summary ?? "";
            ShowReward("");
        }

        void OnBackClicked() => BackClicked?.Invoke();
    }
}
