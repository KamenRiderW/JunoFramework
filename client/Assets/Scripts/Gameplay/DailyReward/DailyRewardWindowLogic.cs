using System;
using System.Collections.Generic;
using System.Threading;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Core.Events;
using JunoFramework.Game.Localization;
using JunoFramework.Game.Login;
using JunoFramework.Game.Tables;
using JunoFramework.Gameplay.DailyReward.Service;
using JunoFramework.Generated.DailyReward;

namespace JunoFramework.Gameplay.DailyReward
{
    /// <summary>一张卡片的样子（逻辑类决定，界面照着显示）。</summary>
    public enum DailyRewardCardLook
    {
        /// <summary>以后的几天（没登录时全部是这样）：蓝绿色卡片。</summary>
        Future,

        /// <summary>今天能领的那一天：发光的卡片。</summary>
        Today,

        /// <summary>领过的：棕色卡片，宝箱、金币变淡，盖一个对勾。</summary>
        Claimed,
    }

    /// <summary>领取按钮的样子。</summary>
    public enum DailyRewardButtonLook
    {
        /// <summary>能领：黄色、能点，"领取"。</summary>
        Claim,

        /// <summary>请求在路上：不能点（按钮自己的禁用颜色把它变暗，和成长窗口一样）。</summary>
        Busy,

        /// <summary>今天领过（含一轮领完）：灰色、不能点，字是到下次换天的倒计时。</summary>
        Countdown,

        /// <summary>没登录：灰色、不能点，"未登录"。</summary>
        NotLoggedIn,
    }

    /// <summary>表格里的一天（DailyReward.TbDailyReward 客户端那份：第几天、卡片上的金币图）。</summary>
    public readonly struct DailyRewardDay
    {
        public DailyRewardDay(int day, RewardIcon icon)
        {
            Day = day;
            Icon = icon;
        }

        public int Day { get; }

        public RewardIcon Icon { get; }

        /// <summary>表格里的所有天（按第几天排好）。表格读不了时是空的（GameTables 打过错误）。</summary>
        public static IReadOnlyList<DailyRewardDay> FromTable()
        {
            var list = new List<DailyRewardDay>();
            var table = GameTables.Current?.TbDailyReward;
            if (table != null)
                foreach (var row in table.DataList)
                    list.Add(new DailyRewardDay(row.Day, row.Icon));
            list.Sort((a, b) => a.Day.CompareTo(b.Day));
            return list;
        }
    }

    /// <summary>签到窗口的被动界面（写法）：只管显示和把玩家的操作发出去。逻辑类 DailyRewardWindowLogic 通过它说话；测试换成假的。</summary>
    public interface IDailyRewardWindowView
    {
        /// <summary>玩家点了领取。</summary>
        event Action ClaimClicked;

        /// <summary>界面上有几张卡片（预制体里固定的，照示例图 5 张）。</summary>
        int CardCount { get; }

        /// <summary>标题（空的 key 显示默认标题）。</summary>
        void ShowTitle(TextKey title);

        /// <summary>第 index 张卡片显示表格里的哪一天、什么样子。</summary>
        void ShowCard(int index, DailyRewardDay day, DailyRewardCardLook look);

        /// <summary>藏起第 index 张卡片（表格的天数比卡片少时）。</summary>
        void HideCard(int index);

        /// <summary>领取按钮：样子；Countdown 时 countdown 是"时:分:秒"。</summary>
        void ShowButton(DailyRewardButtonLook look, string countdown);

        /// <summary>领到了（窗口开着时）：播金币音效。</summary>
        void PlayClaimedSound();
    }

    /// <summary>
    /// 签到窗口的逻辑类：决定每张卡片和领取按钮的样子，玩家点领取时判断能不能领再请求。
    /// 纯 C#，照 GrowthWindowLogic。界面打开时由界面建、关闭（lifetime 取消）时一起结束。
    /// 绑可观察的数据（当前玩家、签到状态、忙不忙）、订阅换语言和"领到了"，决定每张卡片和领取按钮的样子；玩家点领取时判断能不能领，再调签到服务。
    /// - **倒计时**：界面每帧调 Tick(now)，显示的秒数变了才改字（平时不分配）；到 0 停在 00:00:00，**不自己换天**，等服务器推的全量换掉签到状态
    ///   （绑定会重画）。到 0 以后 StuckWarnSeconds 秒还没换，打一条 [DailyReward] 警告（每份状态一次）：到点的推送丢了、服务器那边组装失败时看得出来。
    ///  这 10 秒从**看到剩 0 秒的那一帧**算，中间隔了 1 秒以上没走帧（切后台、卡住）就重新算：回前台、重连以后的全量还在路上，不误报。
    /// - 表格的天数和卡片数对不上：打一条 [DailyReward] 错误，按少的那个显示，多出来的卡片藏起来。
    /// 领到、失败的提示由全局提示（DailyRewardNotices）负责；这里只在窗口开着时播金币音效。仅限主线程。
    /// </summary>
    public sealed class DailyRewardWindowLogic
    {
        /// <summary>倒计时到 0 以后多久还没收到新的签到状态就打警告（秒；诊断用的门槛，留在代码里的约定；见 docs/architecture.md）。</summary>
        public const double StuckWarnSeconds = 10;

        /// <summary>两帧之间隔了这么久（秒）算切过后台、卡住过：到 0 以后的计时重新算。</summary>
        const double FrameGapSeconds = 1;

        readonly IDailyRewardWindowView _view;
        readonly IDailyRewardService _service;
        readonly IReadOnlyObservableValue<PlayerInfo> _player;
        readonly IReadOnlyList<DailyRewardDay> _days;
        readonly Func<double> _now;
        readonly CancellationToken _lifetime;
        readonly int _cardCount;
        TextKey _title;
        readonly bool _ready; // 构造函数最后才设：绑定时马上来的回调先不画
        long _shownSeconds = -1;
        DailyRewardState _warnedFor;
        DailyRewardState _zeroState; // 看到剩 0 秒时的那份状态
        double _zeroSince;
        double _lastTickAt = double.NegativeInfinity;

        /// <param name="view">界面（正式是 DailyRewardWindow）。</param>
        /// <param name="service">签到服务（GameplayServices.DailyReward）。</param>
        /// <param name="player">当前玩家（PlayerSession.Current）。</param>
        /// <param name="days">表格里的天（DailyRewardDay.FromTable()）。</param>
        /// <param name="now">本机单调时钟（秒；正式是 Time.realtimeSinceStartupAsDouble，和签到服务的一样）。</param>
        /// <param name="lifetime">界面这一次打开的生命周期（关闭的那一刻取消）：取消后解绑、不再刷新、不再发请求。</param>
        public DailyRewardWindowLogic(IDailyRewardWindowView view, IDailyRewardService service, IReadOnlyObservableValue<PlayerInfo> player,
            IReadOnlyList<DailyRewardDay> days, Func<double> now, CancellationToken lifetime)
        {
            _view = view ?? throw new ArgumentNullException(nameof(view));
            _service = service ?? throw new ArgumentNullException(nameof(service));
            _player = player ?? throw new ArgumentNullException(nameof(player));
            _days = days ?? throw new ArgumentNullException(nameof(days));
            _now = now ?? throw new ArgumentNullException(nameof(now));
            _lifetime = lifetime;
            _cardCount = Math.Min(view.CardCount, days.Count);
            if (view.CardCount != days.Count)
                GameLog.Error($"[DailyReward] The window has {view.CardCount} card(s) but the table DailyReward.TbDailyReward has {days.Count} day(s); " +
                              $"showing {_cardCount} (changing the number of days needs the prefab changed too).");
            if (lifetime.IsCancellationRequested) return;

            view.ClaimClicked += OnClaimClicked;
            lifetime.Register(() => view.ClaimClicked -= OnClaimClicked);
            service.State.Bind(_ => Refresh(), lifetime);
            service.Busy.Bind(_ => Refresh(), lifetime);
            player.Bind(_ => Refresh(), lifetime);
            EventBus.Global.Subscribe<LanguageChangedEvent>(_ =>
            {
                _view.ShowTitle(_title);
                Refresh();
            }, lifetime);
            EventBus.Global.Subscribe<DailyRewardClaimedEvent>(OnClaimed, lifetime);
            _ready = true;
            Refresh();
        }

        /// <summary>现在能不能领（登录了、今天没领、没有请求在路上、界面还开着）。</summary>
        public bool CanClaim
        {
            get
            {
                var state = _service.State.Value;
                return !_lifetime.IsCancellationRequested && _player.Value != null && state != null && state.CanClaim && !_service.Busy.Value;
            }
        }

        /// <summary>打开、再次打开时界面交来的标题（主场景入口配置里的文本 key）。</summary>
        public void SetTitle(TextKey title)
        {
            _title = title;
            if (!_lifetime.IsCancellationRequested) _view.ShowTitle(title);
        }

        /// <summary>界面每帧调：今天领过时，倒计时的秒数变了才改字；到 0 以后等服务器推，太久没来打警告。</summary>
        public void Tick(double now)
        {
            if (!_ready || _lifetime.IsCancellationRequested) return;
            var state = _service.State.Value;
            if (_player.Value == null || state == null || !state.ClaimedToday) return;
            double left = state.SecondsUntilReset(now);
            long seconds = (long)Math.Ceiling(left);
            if (seconds != _shownSeconds)
            {
                _shownSeconds = seconds;
                _view.ShowButton(DailyRewardButtonLook.Countdown, FormatCountdown(seconds));
            }
            bool resumed = now - _lastTickAt > FrameGapSeconds;
            _lastTickAt = now;
            if (left > 0) return;
            if (_zeroState != state || resumed)
            {
                _zeroState = state;
                _zeroSince = now;
            }
            if (now - _zeroSince > StuckWarnSeconds && _warnedFor != state)
            {
                _warnedFor = state;
                GameLog.Warn($"[DailyReward] The countdown reached 0 over {StuckWarnSeconds:0} s ago but no new state came from the server " +
                             "(the time-switch push is lost, or the server could not build this player's data); it comes with the next full sync.");
            }
        }

        /// <summary>"时:分:秒"（超过 99 小时按小时数显示）。</summary>
        public static string FormatCountdown(long seconds)
        {
            if (seconds < 0) seconds = 0;
            long hours = seconds / 3600;
            int minutes = (int)(seconds / 60 % 60);
            int secs = (int)(seconds % 60);
            return $"{hours:00}:{minutes:00}:{secs:00}";
        }

        void Refresh()
        {
            if (!_ready || _lifetime.IsCancellationRequested) return;
            var state = _service.State.Value;
            bool loggedIn = _player.Value != null && state != null;
            for (int i = 0; i < _view.CardCount; i++)
            {
                if (i >= _cardCount)
                {
                    _view.HideCard(i);
                    continue;
                }
                var day = _days[i];
                DailyRewardCardLook look;
                if (!loggedIn) look = DailyRewardCardLook.Future;
                else if (day.Day <= state.ClaimedDays) look = DailyRewardCardLook.Claimed;
                else if (state.CanClaim && day.Day == state.ClaimedDays + 1) look = DailyRewardCardLook.Today;
                else look = DailyRewardCardLook.Future;
                _view.ShowCard(i, day, look);
            }

            _shownSeconds = -1;
            if (!loggedIn) _view.ShowButton(DailyRewardButtonLook.NotLoggedIn, null);
            else if (state.ClaimedToday) Tick(_now());
            else _view.ShowButton(_service.Busy.Value ? DailyRewardButtonLook.Busy : DailyRewardButtonLook.Claim, null);
        }

        void OnClaimClicked()
        {
            if (!CanClaim) return;
            _service.Claim(); // 忙不忙马上变成 true，绑定会刷新界面、锁住按钮
        }

        void OnClaimed(DailyRewardClaimedEvent e)
        {
            var player = _player.Value;
            if (player != null && e.PlayerId == player.PlayerId) _view.PlayClaimedSound();
        }
    }
}
