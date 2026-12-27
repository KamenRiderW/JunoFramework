using System;
using System.Collections.Generic;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Core.Events;
using JunoFramework.Game.Contracts;
using JunoFramework.Game.Login;
using JunoFramework.Protocol.DailyReward;
using JunoFramework.Protocol.Net;
using UnityEngine;

namespace JunoFramework.Gameplay.DailyReward.Service
{
    /// <summary>
    /// 签到服务的实现：领取的请求经连接发给游戏服务器，回复和推送翻译成事件。
    /// 签到服务（IDailyRewardService）的真实现（照成长服务 NetGrowthService）：领取的请求通过 IProtocolConnection（GameConnection 实现）发给服务器
    /// （断线时排着、重连后按原编号重发，服务器不会发两次），回复翻译成事件 Post 到 EventBus（DailyRewardClaimedEvent / DailyRewardClaimFailedEvent）。
    /// - State、Busy 是可观察的数据，和结果事件同一时刻变：PostIf 的 beforeDispatch 里先改状态、再清"忙"，然后分发事件。
    /// - **结果只在发请求的那一次登录里生效**：发请求时记下 IProtocolConnection.SessionEpoch，分发前对不上（回过登录界面）就作废，只清"忙"。
    /// - 登录、服务器推的全量（到了换天、恢复会话……）：向 PlayerDataFeed 登记签到那一份（DailyRewardData），在进入游戏 / 同步事件分发之前那一刻改好 State。
    ///   **换天不自己换**：倒计时由 State 按本机单调时钟算，到 0 以后等服务器推。登录时记下"要自动弹一次"（今天能领时）。
    /// - 推送（请求编号 0）：开发指令 daily-reset。和结果一样用 PostIf 排进队列（DailyRewardPushedEvent），分发前那一刻改 State。
    /// - 已经领过（ALREADY_CLAIMED）、发不了（FAILED）的回复里带着最新的状态，照样改 State，再发失败事件。
    /// 当前玩家离开游戏时（GameplayServices.PlayerLeft）State 回到 null。日志打 [DailyReward]。仅限主线程。
    /// </summary>
    public sealed class NetDailyRewardService : IDailyRewardService
    {
        readonly IProtocolConnection _connection;
        readonly EventBus _events;
        readonly Func<double> _now;
        readonly Dictionary<uint, int> _pending = new Dictionary<uint, int>(); // 发出去、回复还没到的请求 → 发出时的会话
        readonly ObservableValue<DailyRewardState> _state = new ObservableValue<DailyRewardState>(null, "DailyReward.State");
        readonly ObservableValue<bool> _busy = new ObservableValue<bool>(false, "DailyReward.Busy");
        int _unsettled;
        bool _autoOffer;
        string _playerId = "";

        /// <param name="connection">发请求、收回复的连接（GameServices.Net；测试传自己建的）。</param>
        /// <param name="events">结果事件发到哪（EventBus.Global；测试传自己的）。</param>
        /// <param name="playerData">同一个连接上登录服务交出来的玩家数据（GameServices.PlayerData；测试自己建连接时传自己的）。</param>
        /// <param name="now">本机单调时钟（秒）；null = Time.realtimeSinceStartupAsDouble（测试换成假时钟）。</param>
        public NetDailyRewardService(IProtocolConnection connection, EventBus events, IPlayerDataFeed playerData, Func<double> now = null)
        {
            _connection = connection ?? throw new ArgumentNullException(nameof(connection));
            _events = events ?? throw new ArgumentNullException(nameof(events));
            if (playerData == null) throw new ArgumentNullException(nameof(playerData));
            _now = now ?? (() => Time.realtimeSinceStartupAsDouble);
            // 先登记玩家数据（会抛异常的放前面）、再挂连接的处理函数：登记失败时不留一个半挂在连接上的服务
            playerData.Subscribe<DailyRewardData>(OnData);
            connection.On<DailyRewardReply>(OnReply);
            connection.On<RequestError>(OnRequestError);
        }

        public IReadOnlyObservableValue<DailyRewardState> State => _state;

        public IReadOnlyObservableValue<bool> Busy => _busy;

        public int Claim()
        {
            uint id = _connection.Send(new ClaimDailyReward());
            _pending[id] = _connection.SessionEpoch;
            _unsettled++;
            _busy.Value = true;
            GameLog.Info($"[DailyReward] Request #{id} sent (claim).");
            return (int)id;
        }

        public bool TakeAutoOffer()
        {
            bool offer = _autoOffer && _state.Value != null && _state.Value.CanClaim;
            _autoOffer = false;
            return offer;
        }

        /// <summary>当前玩家离开游戏（GameplayServices.PlayerLeft，PlayerSession.Ended 时）：状态回到 null，"自动弹一次"清掉。</summary>
        internal void PlayerLeft()
        {
            _state.Value = null;
            _autoOffer = false;
        }

        /// <summary>服务器给的那份转成快照（收到的这一刻按本机单调时钟算换天的时刻；没带时当成没领过、马上换天）。</summary>
        DailyRewardState ToState(DailyRewardData data)
        {
            double now = _now();
            return data == null
                ? new DailyRewardState(0, false, now)
                : new DailyRewardState(data.ClaimedDays, data.ClaimedToday, now + data.MsUntilReset / 1000.0);
        }

        void Settle()
        {
            if (_unsettled > 0) _unsettled--;
            if (_unsettled == 0) _busy.Value = false;
        }

        bool IsCurrent(int epoch, uint requestId)
        {
            if (epoch == _connection.SessionEpoch) return true;
            GameLog.Info($"[DailyReward] Request #{requestId}: its login session has ended (back to the login screen); the result is dropped.");
            return false;
        }

        /// <summary>登录、全量同步带下来的签到那份。</summary>
        void OnData(DailyRewardData data, PlayerDataContext context)
        {
            _playerId = context.PlayerId.ToString();
            var state = ToState(data);
            _state.Value = state;
            if (context.Source == PlayerDataSource.Login)
            {
                _autoOffer = state.CanClaim;
                GameLog.Info($"[DailyReward] Entered the game: {state}.");
            }
            else
            {
                GameLog.Info($"[DailyReward] Full sync from the server ({context.SyncReason}): {state}.");
            }
        }

        void OnReply(DailyRewardReply reply, uint requestId)
        {
            if (requestId == 0)
            {
                // 推送（开发指令 daily-reset；以后活动、邮件的推送照这样）：和结果、全量同步一样排进队列，按收到的先后生效——
                // 收到时就改的话，排在它前面的旧结果下一帧会把它盖回去。也只在收到它的这一次登录里生效。
                if (reply.Data == null) return;
                var pushed = new DailyRewardPushedEvent(_playerId, reply.Cause.ToString(), ToState(reply.Data));
                int pushEpoch = _connection.SessionEpoch;
                GameLog.Info($"[DailyReward] {pushed}.");
                _events.PostIf(pushed, () =>
                {
                    if (pushEpoch != _connection.SessionEpoch) return false;
                    _state.Value = pushed.State;
                    return true;
                });
                return;
            }
            if (!_pending.TryGetValue(requestId, out int epoch)) return;
            _pending.Remove(requestId);
            var state = reply.Data != null ? ToState(reply.Data) : null;

            if (reply.Result == DailyRewardResult.Ok && state != null)
            {
                var claimed = new DailyRewardClaimedEvent(_playerId, (int)requestId, reply.Day, reply.Gold, state);
                GameLog.Info($"[DailyReward] {claimed}.");
                _events.PostIf(claimed, () =>
                {
                    bool current = IsCurrent(epoch, requestId);
                    if (current) _state.Value = state; // 先改状态、再清"忙"
                    Settle();
                    return current;
                });
                return;
            }
            var reason = reply.Result switch
            {
                DailyRewardResult.AlreadyClaimed => DailyRewardFailureReason.AlreadyClaimed,
                DailyRewardResult.NotLoggedIn => DailyRewardFailureReason.NotLoggedIn,
                _ => DailyRewardFailureReason.ServerError,
            };
            GameLog.Info($"[DailyReward] Request #{requestId} failed: {reason}, {reply.Message}");
            _events.PostIf(new DailyRewardClaimFailedEvent((int)requestId, reason, reply.Message), () =>
            {
                bool current = IsCurrent(epoch, requestId);
                if (current && state != null) _state.Value = state; // 回复里带着最新的状态（比如别的设备已经领了）
                Settle();
                return current;
            });
        }

        void OnRequestError(RequestError error, uint requestId)
        {
            if (!_pending.TryGetValue(requestId, out int epoch)) return;
            _pending.Remove(requestId);
            var reason = error.Code == RequestErrorCode.NotLoggedIn ? DailyRewardFailureReason.NotLoggedIn : DailyRewardFailureReason.ServerError;
            GameLog.Info($"[DailyReward] Request #{requestId} failed: {reason} ({error.Code}: {error.Message})");
            _events.PostIf(new DailyRewardClaimFailedEvent((int)requestId, reason, $"{error.Code}: {error.Message}"), () =>
            {
                Settle();
                return IsCurrent(epoch, requestId);
            });
        }
    }
}
