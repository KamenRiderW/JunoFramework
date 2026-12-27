using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Events;
using JunoFramework.Game;
using JunoFramework.Game.Localization;
using JunoFramework.Game.Login;
using JunoFramework.Gameplay.Growth.Service;
using JunoFramework.Generated.Growth;

namespace JunoFramework.Gameplay.Growth
{
    /// <summary>成长窗口的两个经验包按钮。</summary>
    public enum GrowthPackSlot
    {
        Small,
        Large,
    }

    /// <summary>经验包按钮的样子（逻辑类决定，界面照着显示）。</summary>
    public enum GrowthPackLook
    {
        /// <summary>表格里没有这个包：不可用、不显示文字。</summary>
        Missing,

        /// <summary>能买：正常的按钮。</summary>
        Usable,

        /// <summary>金币不够：灰色按钮但能点（点了提示"金币不够"）。</summary>
        Unaffordable,

        /// <summary>暂时不能买（没登录、请求在路上、正在确认）：不可用，样子照旧。</summary>
        Locked,

        /// <summary>满级：不可用，显示 MAX。</summary>
        Max,
    }

    /// <summary>成长窗口下面那一行提示。</summary>
    public enum GrowthWindowHint
    {
        None,
        NotLoggedIn,
        MaxLevel,
        Busy,
    }

    /// <summary>
    /// 成长窗口的被动界面（有流程的界面 = 被动界面 + 逻辑类）：只管显示和把玩家的操作发出去，不调服务、不订阅全局事件、不做判断。
    /// 逻辑类 GrowthWindowLogic 通过它说话；测试换成假的（GrowthLogicSmokeTest）。
    /// </summary>
    public interface IGrowthWindowView
    {
        /// <summary>玩家点了一个经验包按钮。</summary>
        event Action<GrowthPackSlot> PackClicked;

        /// <summary>标题（空的 key 显示默认标题）。</summary>
        void ShowTitle(TextKey title);

        /// <summary>等级、经验条、金币；null = 没登录。</summary>
        void ShowGrowth(GrowthState growth);

        /// <summary>一个经验包按钮：显示哪个包（null = 表格里没有）、什么样子。</summary>
        void ShowPack(GrowthPackSlot slot, ExpPack pack, GrowthPackLook look);

        void ShowHint(GrowthWindowHint hint);
    }

    /// <summary>
    /// 成长窗口的逻辑类：决定窗口显示什么，玩家点经验包时判断能不能买再请求成长服务。
    /// 的样板，纯 C#。界面打开时由界面建、界面关闭（lifetime 取消，关闭的那一刻）时一起结束。
    /// 持有窗口的状态（标题、正在确认），绑可观察的数据（当前玩家、成长数值、忙不忙）、订阅换语言，决定界面显示什么；
    /// 玩家点经验包时判断能不能买、金币够不够（不够提示、不发请求）、大包先确认，再调成长服务。
    /// 请求在路上（Busy）时按钮锁住，关了再开也还锁着；结果回来时成长服务先改数值再清"忙"，这里只是跟着绑定刷新。
    /// 升级、请求被拒的飘字由游戏层的 GrowthNotices 负责（经 NoticeCenter 显示），这里不管。仅限主线程。
    /// </summary>
    public sealed class GrowthWindowLogic
    {
        static readonly TextKey BuyTitleKey = new TextKey("Growth.BuyTitle");
        static readonly TextKey BuyKey = new TextKey("Growth.Buy");
        static readonly TextKey BuyMessageKey = new TextKey("Growth.BuyMessage");

        /// <summary>大包确认框的标题、确定按钮、说明。</summary>
        public static string ConfirmTitle => GameText.Get(BuyTitleKey);

        public static string ConfirmOk => GameText.Get(BuyKey);

        public static string ConfirmMessage(ExpPack pack) =>
            GameText.Format(BuyMessageKey, ("price", GrowthFormat.Number(pack.Price)), ("exp", pack.Exp));

        /// <summary>确认框（标题、说明、确定按钮的文字、ct）：确定返回 true。正式是 UI 系统的确认弹窗，测试换成假的。</summary>
        public delegate UniTask<bool> ConfirmFunc(string title, string message, string ok, CancellationToken ct);

        /// <summary>UI 系统的确认弹窗（取消按钮用默认文字）。</summary>
        public static readonly ConfirmFunc UiConfirm = (title, message, ok, ct) => Services.Ui.ConfirmAsync(title, message, ok, null, ct);

        readonly IGrowthWindowView _view;
        readonly IGrowthService _growth;
        readonly IReadOnlyObservableValue<PlayerInfo> _player;
        readonly ConfirmFunc _confirm;
        readonly Action<string> _notice;
        readonly CancellationToken _lifetime;
        TextKey _title;
        bool _ready;

        /// <param name="view">界面（正式是 GrowthWindow）。</param>
        /// <param name="growth">成长服务（GameplayServices.Growth）。</param>
        /// <param name="player">当前玩家（PlayerSession.Current）。</param>
        /// <param name="confirm">大包的确认框（UiConfirm）。</param>
        /// <param name="notice">提示一句话（NoticeCenter.Show）。</param>
        /// <param name="lifetime">界面这一次打开的生命周期（UiPanel.Lifetime，关闭的那一刻取消）：取消后解绑、不再刷新、不再发请求。</param>
        public GrowthWindowLogic(IGrowthWindowView view, IGrowthService growth, IReadOnlyObservableValue<PlayerInfo> player, ConfirmFunc confirm,
            Action<string> notice, CancellationToken lifetime)
        {
            _view = view ?? throw new ArgumentNullException(nameof(view));
            _growth = growth ?? throw new ArgumentNullException(nameof(growth));
            _player = player ?? throw new ArgumentNullException(nameof(player));
            _confirm = confirm ?? throw new ArgumentNullException(nameof(confirm));
            _notice = notice ?? throw new ArgumentNullException(nameof(notice));
            _lifetime = lifetime;
            if (lifetime.IsCancellationRequested) return;

            view.PackClicked += OnPackClicked;
            lifetime.Register(() => view.PackClicked -= OnPackClicked);
            growth.Growth.Bind(_ => Refresh(), lifetime);
            growth.Busy.Bind(_ => Refresh(), lifetime);
            player.Bind(_ => Refresh(), lifetime);
            EventBus.Global.Subscribe<LanguageChangedEvent>(_ =>
            {
                _view.ShowTitle(_title);
                Refresh();
            }, lifetime);
            _ready = true;
            Refresh();
        }

        /// <summary>正在等大包的确认（这时按钮锁住）。</summary>
        public bool IsConfirming { get; private set; }

        /// <summary>打开、再次打开时界面交来的标题（主场景入口配置里的文本 key）。</summary>
        public void SetTitle(TextKey title)
        {
            _title = title;
            if (!_lifetime.IsCancellationRequested) _view.ShowTitle(title);
        }

        /// <summary>现在能不能买（登录了、没满级、没有请求在路上、不在确认、界面还开着）。</summary>
        public bool CanBuy
        {
            get
            {
                var growth = _growth.Growth.Value;
                return !_lifetime.IsCancellationRequested && _player.Value != null && growth != null && !growth.IsMaxLevel && !_growth.Busy.Value && !IsConfirming;
            }
        }

        void Refresh()
        {
            if (!_ready || _lifetime.IsCancellationRequested) return;
            var growth = _growth.Growth.Value;
            bool loggedIn = _player.Value != null && growth != null;
            bool busy = _growth.Busy.Value;
            _view.ShowGrowth(loggedIn ? growth : null);
            bool usable = loggedIn && !growth.IsMaxLevel && !busy && !IsConfirming;
            ShowPack(GrowthPackSlot.Small, GrowthRules.SmallPack, loggedIn ? growth : null, usable);
            ShowPack(GrowthPackSlot.Large, GrowthRules.LargePack, loggedIn ? growth : null, usable);
            _view.ShowHint(!loggedIn ? GrowthWindowHint.NotLoggedIn : growth.IsMaxLevel ? GrowthWindowHint.MaxLevel : busy ? GrowthWindowHint.Busy : GrowthWindowHint.None);
        }

        void ShowPack(GrowthPackSlot slot, ExpPack pack, GrowthState growth, bool usable)
        {
            GrowthPackLook look;
            if (pack == null) look = GrowthPackLook.Missing;
            else if (growth != null && growth.IsMaxLevel) look = GrowthPackLook.Max;
            else if (!usable) look = GrowthPackLook.Locked;
            else look = growth.Gold < pack.Price ? GrowthPackLook.Unaffordable : GrowthPackLook.Usable;
            _view.ShowPack(slot, pack, look);
        }

        void OnPackClicked(GrowthPackSlot slot) => BuyAsync(slot).Forget();

        async UniTaskVoid BuyAsync(GrowthPackSlot slot)
        {
            var pack = slot == GrowthPackSlot.Small ? GrowthRules.SmallPack : GrowthRules.LargePack;
            if (pack == null || !CanBuy) return;
            if (_growth.Growth.Value.Gold < pack.Price)
            {
                _notice(GrowthTexts.NotEnoughGold);
                return;
            }

            if (pack.Id == GrowthRules.LargePackId)
            {
                bool ok;
                IsConfirming = true;
                Refresh();
                try
                {
                    ok = await _confirm(ConfirmTitle, ConfirmMessage(pack), ConfirmOk, _lifetime);
                }
                catch (OperationCanceledException)
                {
                    return; // 界面关了（切场景）
                }
                finally
                {
                    IsConfirming = false;
                }
                if (_lifetime.IsCancellationRequested) return;
                Refresh();
                if (!ok || !CanBuy) return;
                // 等确认的时候数值可能变了（别的请求的结果回来了）。
                if (_growth.Growth.Value.Gold < pack.Price)
                {
                    _notice(GrowthTexts.NotEnoughGold);
                    return;
                }
            }

            _growth.BuyExpPack(pack.Id); // 忙不忙马上变成 true，绑定会刷新界面、锁住按钮
        }
    }
}
