using System;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Game.Hot;
using JunoFramework.Game.Localization;
using JunoFramework.Game.Login;
using JunoFramework.Game.UI;
using JunoFramework.Game.UI.Controls;
using JunoFramework.Gameplay.Growth.Service;
using JunoFramework.Gameplay.Service;
using JunoFramework.Generated.Growth;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace JunoFramework.Gameplay.Growth
{
    /// <summary>
    /// 成长窗口：显示等级、经验和金币，玩家在这里花金币买经验包。
    /// 成长窗口（UI/GrowthWindow，窗口栈；主场景的成长入口打开它，打开参数是入口名字的文本 key，当标题）。UI 系统的第一个真实用户；
    /// 改成"被动界面 + 逻辑类"的样板：这里只管显示（IGrowthWindowView）和把点击发出去，判断都在 GrowthWindowLogic。
    /// - 显示等级、经验条（当前 / 升级所需）、金币，两个经验包按钮（价格和经验在表格 Growth.TbExpPack 里；表里没有这个包时按钮不可用）。
    /// - 按钮的样子由逻辑类定（GrowthPackLook）：金币不够是灰的但能点（按钮上的 UiButtonLook 换灰底和灰字的样式）；满级不可用、显示 MAX；
    ///   没登录、请求在路上、正在确认时不可用（交给按钮自己的禁用颜色）。
    /// - 返回键：关窗口（UI 系统默认）。
    /// </summary>
    public sealed class GrowthWindow : UiPanel<TextKey>, IGrowthWindowView
    {
        static readonly TextKey TitleKey = new TextKey("Growth.Title");
        static readonly TextKey MaxLevelHintKey = new TextKey("Growth.MaxLevelHint");
        static readonly TextKey BusyHintKey = new TextKey("Growth.BusyHint");
        static readonly TextKey NotLoggedInHintKey = new TextKey("Growth.NotLoggedInHint");
        static readonly TextKey PackKey = new TextKey("Growth.Pack");
        static readonly TextKey PackMaxKey = new TextKey("Growth.PackMax");

        public static string DefaultTitle => GameText.Get(TitleKey);
        public static string MaxLevelHint => GameText.Get(MaxLevelHintKey);
        public static string BusyHint => GameText.Get(BusyHintKey);
        public static string NotLoggedInHint => GameText.Get(NotLoggedInHintKey);

        [SerializeField] TMP_Text _title;
        [SerializeField] TMP_Text _level;
        [SerializeField] RectTransform _expFill;
        [SerializeField] TMP_Text _exp;
        [SerializeField] TMP_Text _gold;
        [SerializeField] TMP_Text _hint;
        [SerializeField] Button _smallPackButton;
        [SerializeField] Button _largePackButton;
        [SerializeField] Button _closeButton;
        [Tooltip("两个经验包按钮的亮 / 灰（金币不够时灰：灰底 ButtonGrey、字的样式 ButtonGray，在组件上配）。")]
        [SerializeField] UiButtonLook _smallPackLook;
        [SerializeField] UiButtonLook _largePackLook;

        public event Action<GrowthPackSlot> PackClicked;

        /// <summary>这个窗口的逻辑类（打开时建）。</summary>
        public GrowthWindowLogic Logic { get; private set; }

        public Button SmallPackButton => _smallPackButton;
        public Button LargePackButton => _largePackButton;
        public Button CloseButton => _closeButton;
        public string TitleText => _title.text;
        public string LevelText => _level.text;
        public string ExpText => _exp.text;
        public string GoldText => _gold.text;
        public string HintText => _hint.text;
        public float ExpFill => _expFill.anchorMax.x;

        /// <summary>按钮显示成"金币不够"的灰色（仍然能点）：按钮上的 UiButtonLook 是灰的，底图、文字样式是它配的那套。</summary>
        public bool LooksUnaffordable(Button button)
        {
            var look = button == _smallPackButton ? _smallPackLook : button == _largePackButton ? _largePackLook : null;
            return look != null && look.Gray && button.targetGraphic is Image image && image.sprite == look.GraySprite && look.Label != null && look.Label.Style == look.GrayStyle;
        }

        void Awake()
        {
            _closeButton.onClick.AddListener(Close);
            _smallPackButton.onClick.AddListener(() => PackClicked?.Invoke(GrowthPackSlot.Small));
            _largePackButton.onClick.AddListener(() => PackClicked?.Invoke(GrowthPackSlot.Large));
        }

        /// <summary>打开（一个实例只调一次）：建逻辑类，绑定、订阅都挂在这一次打开的生命周期（Lifetime，关闭的那一刻结束）上。</summary>
        protected override void OnOpen(TextKey title)
        {
            if (!GameplayServices.IsReady)
            {
                // 游戏层的服务没建好（建的时候出错只打了 [Boot] 错误）：按打不开处理，不留一个点了没反应的窗口。
                GameLog.Error("[UI] GrowthWindow: the gameplay services are not ready (see the [Boot] errors); closing the window.");
                Close();
                return;
            }
            Logic = new GrowthWindowLogic(this, GameplayServices.Growth, PlayerSession.Current, GrowthWindowLogic.UiConfirm, text => NoticeCenter.Show(text), Lifetime);
            Logic.SetTitle(title);
        }

        /// <summary>已经开着时又被打开（主场景的入口再点一次）：只换标题，逻辑类还是那一个。</summary>
        protected override void OnReopen(TextKey title) => Logic?.SetTitle(title);

        // ---- IGrowthWindowView ----

        public void ShowTitle(TextKey title) => _title.text = title.IsEmpty ? DefaultTitle : GameText.Get(title);

        public void ShowGrowth(GrowthState growth)
        {
            _level.text = growth != null ? GrowthFormat.Level(growth) : GrowthFormat.NotLoggedIn;
            _exp.text = GrowthFormat.Exp(growth);
            _gold.text = GrowthFormat.Gold(growth);
            GrowthFormat.SetFill(_expFill, growth != null ? growth.ExpProgress : 0f);
        }

        public void ShowPack(GrowthPackSlot slot, ExpPack pack, GrowthPackLook look)
        {
            var button = slot == GrowthPackSlot.Small ? _smallPackButton : _largePackButton;
            var label = button.GetComponentInChildren<TMP_Text>(true);
            button.interactable = look == GrowthPackLook.Usable || look == GrowthPackLook.Unaffordable;
            if (pack == null)
            {
                label.text = "";
                return;
            }
            label.text = look == GrowthPackLook.Max ? GameText.Get(PackMaxKey) : GameText.Format(PackKey, ("exp", pack.Exp), ("price", GrowthFormat.Number(pack.Price)));
            // 金币不够：灰色按钮但能点（点了提示）；不可用时交给按钮自己的禁用颜色。
            (slot == GrowthPackSlot.Small ? _smallPackLook : _largePackLook).Gray = look == GrowthPackLook.Unaffordable;
        }

        public void ShowHint(GrowthWindowHint hint)
        {
            _hint.text = hint switch
            {
                GrowthWindowHint.NotLoggedIn => NotLoggedInHint,
                GrowthWindowHint.MaxLevel => MaxLevelHint,
                GrowthWindowHint.Busy => BusyHint,
                _ => "",
            };
        }
    }
}
