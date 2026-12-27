using System;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Game.Audio;
using JunoFramework.Game.Localization;
using JunoFramework.Game.Login;
using JunoFramework.Game.UI;
using JunoFramework.Game.UI.Controls;
using JunoFramework.Gameplay.Service;
using JunoFramework.Generated.DailyReward;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Gameplay.DailyReward
{
    /// <summary>
    /// 签到窗口：5 张每天奖励的卡片和一个领取按钮，判断都在它的逻辑类里。
    /// 每日签到窗口（UI/DailyRewardWindow，窗口栈；界面功能自动化的试点；预制体手工维护，不再由 UiPrefabBuilder 生成）。
    /// 主界面的入口打开它（打开参数是入口名字的文本 key，当标题），登录后今天能领时也自动弹一次（DailyRewardPopup）。被动界面：判断都在 DailyRewardWindowLogic。
    /// - 5 张卡片（DailyRewardCard）：领过的黄色（CardYellow）、变淡、盖对勾；今天能领的发光（CardGreenGlow）；以后的绿色（CardGreen）。卡片上的金币图按表格（一枚 / 一摞）。
    /// - 领取按钮：能领黄色；今天领过灰色、显示到下次换天的倒计时；没登录灰色"未登录"（灰的样子由按钮上的 UiButtonLook 换）；请求在路上不能点（按钮自己的禁用颜色变暗）。
    /// - 领到时（窗口开着）播金币音效；关闭按钮、点窗口外面、返回键关窗口。
    /// </summary>
    public sealed class DailyRewardWindow : UiPanel<TextKey>, IDailyRewardWindowView
    {
        [SerializeField] TMP_Text _title;
        [SerializeField] DailyRewardCard[] _cards;
        [SerializeField] Button _claimButton;
        [Tooltip("领取按钮的亮 / 灰（灰底 ButtonGrey、字的样式 ButtonGray，在组件上配）。")]
        [SerializeField] UiButtonLook _claimLook;
        [SerializeField] TMP_Text _claimLabel;
        [SerializeField] Button _closeButton;
        [Tooltip("窗口外面（点了关窗口）。")]
        [SerializeField] Button _backdropButton;
        [Tooltip("以后的几天的卡片（CardGreen）。")]
        [SerializeField] Sprite _cardFuture;
        [Tooltip("今天能领的卡片（CardGreenGlow，四周多出来的是光）。")]
        [SerializeField] Sprite _cardToday;
        [Tooltip("领过的卡片（CardYellow）。")]
        [SerializeField] Sprite _cardClaimed;
        [SerializeField] Sprite _coinSingle;
        [SerializeField] Sprite _coinStack;
        [Tooltip("领到时（窗口开着）播的声音。")]
        [SoundName(SoundKind.Ui)] [SerializeField] string _claimedSound = "Coin";

        public event Action ClaimClicked;

        /// <summary>这个窗口的逻辑类（打开时建）。</summary>
        public DailyRewardWindowLogic Logic { get; private set; }

        public int CardCount => _cards.Length;
        public DailyRewardCard Card(int index) => _cards[index];
        public Button ClaimButton => _claimButton;
        public Button CloseButton => _closeButton;
        public Button BackdropButton => _backdropButton;
        public string TitleText => _title.text;
        public string ClaimText => _claimLabel.text;
        public Sprite CardSprite(DailyRewardCardLook look) => look switch
        {
            DailyRewardCardLook.Today => _cardToday,
            DailyRewardCardLook.Claimed => _cardClaimed,
            _ => _cardFuture,
        };

        /// <summary>领取按钮现在是灰色的（今天领过、没登录）。</summary>
        public bool ButtonLooksInactive => _claimLook.Gray;

        void Awake()
        {
            _closeButton.onClick.AddListener(Close);
            _backdropButton.onClick.AddListener(Close);
            _claimButton.onClick.AddListener(() => ClaimClicked?.Invoke());
        }

        protected override void OnOpen(TextKey title)
        {
            if (!GameplayServices.IsReady)
            {
                GameLog.Error("[UI] DailyRewardWindow: the gameplay services are not ready (see the [Boot] errors); closing the window.");
                Close();
                return;
            }
            Logic = new DailyRewardWindowLogic(this, GameplayServices.DailyReward, PlayerSession.Current, DailyRewardDay.FromTable(),
                () => Time.realtimeSinceStartupAsDouble, Lifetime);
            Logic.SetTitle(title);
        }

        protected override void OnReopen(TextKey title) => Logic?.SetTitle(title);

        void Update() => Logic?.Tick(Time.realtimeSinceStartupAsDouble);

        // ---- IDailyRewardWindowView ----

        public void ShowTitle(TextKey title) => _title.text = title.IsEmpty ? DailyRewardTexts.Title : GameText.Get(title);

        public void ShowCard(int index, DailyRewardDay day, DailyRewardCardLook look) =>
            _cards[index].Show(DailyRewardTexts.Day(day.Day), CardSprite(look), day.Icon == RewardIcon.CoinStack ? _coinStack : _coinSingle,
                look == DailyRewardCardLook.Claimed);

        public void HideCard(int index) => _cards[index].Hide();

        public void ShowButton(DailyRewardButtonLook look, string countdown)
        {
            bool inactive = look == DailyRewardButtonLook.Countdown || look == DailyRewardButtonLook.NotLoggedIn;
            _claimButton.interactable = look == DailyRewardButtonLook.Claim;
            _claimLook.Gray = inactive;
            _claimLabel.text = look switch
            {
                DailyRewardButtonLook.Countdown => countdown ?? "",
                DailyRewardButtonLook.NotLoggedIn => DailyRewardTexts.NotLoggedIn,
                _ => DailyRewardTexts.Claim,
            };
        }

        public void PlayClaimedSound() => GameAudio.Play(_claimedSound);
    }
}
