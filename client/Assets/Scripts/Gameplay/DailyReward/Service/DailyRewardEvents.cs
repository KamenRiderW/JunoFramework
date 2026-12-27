using System;

namespace JunoFramework.Gameplay.DailyReward.Service
{
    /// <summary>
    /// 签到的几个事件：领到了、服务器推了新状态、领取失败，还有领取失败的原因。
    /// 这个枚举是领取失败的原因。
    /// </summary>
    public enum DailyRewardFailureReason
    {
        /// <summary>今天已经领过（别的设备领了、请求重复了）。回复里带着最新的状态，State 已经改好。</summary>
        AlreadyClaimed,

        /// <summary>服务器上没有登录的玩家（开发时没登录就进了主场景）。</summary>
        NotLoggedIn,

        /// <summary>服务器出错、发不了（金币超出上限这类）、连接结束。</summary>
        ServerError,
    }

    /// <summary>
    /// 领到了（NetDailyRewardService 收到服务器的回复后 Post 到 EventBus.Global）：第几天、多少金币、新的状态。分发之前那一刻签到服务的 State 已经是新的；
    /// 金币另外由成长服务的 GrowthChangedEvent（原因 Grant）改，跟在后面到。
    /// </summary>
    public sealed class DailyRewardClaimedEvent
    {
        public DailyRewardClaimedEvent(string playerId, int requestId, int day, long gold, DailyRewardState state)
        {
            PlayerId = playerId ?? "";
            RequestId = requestId;
            Day = day;
            Gold = gold;
            State = state ?? throw new ArgumentNullException(nameof(state));
        }

        public string PlayerId { get; }

        public int RequestId { get; }

        /// <summary>领的是第几天。</summary>
        public int Day { get; }

        /// <summary>发了多少金币。</summary>
        public long Gold { get; }

        public DailyRewardState State { get; }

        public override string ToString() => $"DailyRewardClaimed(#{RequestId}: day {Day}, +{Gold} gold, {State})";
    }

    /// <summary>
    /// 服务器主动推了签到的状态（请求编号 0：开发指令 daily-reset）。和领取的结果一样排进队列，分发之前那一刻签到服务的 State 已经是新的；
    /// 回过登录界面以后才分发的作废（不改 State、不分发）。
    /// </summary>
    public sealed class DailyRewardPushedEvent
    {
        public DailyRewardPushedEvent(string playerId, string cause, DailyRewardState state)
        {
            PlayerId = playerId ?? "";
            Cause = cause ?? "";
            State = state ?? throw new ArgumentNullException(nameof(state));
        }

        public string PlayerId { get; }

        /// <summary>服务器写的原因（DailyRewardReply.cause）。</summary>
        public string Cause { get; }

        public DailyRewardState State { get; }

        public override string ToString() => $"DailyRewardPushed({Cause}: {State})";
    }

    /// <summary>领取失败。玩家看到的提示由界面按 Reason 决定，Message 是给开发者看的说明。</summary>
    public sealed class DailyRewardClaimFailedEvent
    {
        public DailyRewardClaimFailedEvent(int requestId, DailyRewardFailureReason reason, string message)
        {
            RequestId = requestId;
            Reason = reason;
            Message = message ?? "";
        }

        public int RequestId { get; }

        public DailyRewardFailureReason Reason { get; }

        public string Message { get; }

        public override string ToString() => $"DailyRewardClaimFailed(#{RequestId}: {Reason}, {Message})";
    }
}
