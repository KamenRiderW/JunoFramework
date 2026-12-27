using System;
using JunoFramework.Game.Login;

namespace JunoFramework.Gameplay.Growth.Service
{
    /// <summary>成长的请求种类、失败原因，和数值变了、请求失败这两个事件。
    /// 这个枚举是成长服务的请求种类。</summary>
    public enum GrowthRequest
    {
        BuyExpPack,
        ClaimGameplayReward,

        /// <summary>开发者面板的作弊（加金币、重置），只在 Editor 和开发包里。</summary>
        Dev,

        /// <summary>服务器推的全量同步（断线恢复后、到了换天这类切换时刻等）：以它为准，不是一次"变化"（变化量都是 0）。</summary>
        Sync,

        /// <summary>开局要对局编号（失败时只有日志，结算时不领奖）。</summary>
        StartGameplay,

        /// <summary>别的模块发的金币（每日签到这类，服务器推的）。</summary>
        Grant,
    }

    public enum GrowthFailureReason
    {
        /// <summary>服务器上没有登录的玩家（开发时没登录就进了主场景 / 玩法）。</summary>
        NotLoggedIn,

        /// <summary>金币不够。</summary>
        NotEnoughGold,

        /// <summary>已经满级，不能再买经验。</summary>
        MaxLevel,

        /// <summary>参数不对（没有这个经验包、不认识的玩法、成绩不合理）。</summary>
        InvalidRequest,

        /// <summary>服务器自己出错（例如存档写不进去）。</summary>
        ServerError,
    }

    /// <summary>
    /// 服务器回的"成长数值变化"：请求成功（买经验包、领玩法奖励）、开发者作弊、服务器推的全量同步，带着玩家最新的数值。
    /// NetGrowthService 收到服务器的回复、推送后 Post 到 EventBus.Global；分发之前那一刻成长服务的 Growth 已经是这份数值
    /// 界面显示当前数值绑 IGrowthService.Growth；这个事件用来处理"发生了什么"（升级提示、结算的奖励、上报升级）。
    /// </summary>
    public sealed class GrowthChangedEvent
    {
        public GrowthChangedEvent(string playerId, GrowthState growth, GrowthRequest cause, int requestId, long goldDelta, int expGained, int levelsGained,
            FullSyncReason syncReason = FullSyncReason.None)
        {
            SyncReason = syncReason;
            PlayerId = playerId ?? throw new ArgumentNullException(nameof(playerId));
            Growth = growth ?? throw new ArgumentNullException(nameof(growth));
            Cause = cause;
            RequestId = requestId;
            GoldDelta = goldDelta;
            ExpGained = expGained;
            LevelsGained = levelsGained;
        }

        public string PlayerId { get; }

        /// <summary>变化之后的数值。</summary>
        public GrowthState Growth { get; }

        public GrowthRequest Cause { get; }

        /// <summary>对应的请求（IGrowthService 的方法返回的编号）。</summary>
        public int RequestId { get; }

        /// <summary>金币变化（花掉为负、奖励为正）。</summary>
        public long GoldDelta { get; }

        /// <summary>这次加的经验（升到满级时作废的也算在内）。</summary>
        public int ExpGained { get; }

        /// <summary>这次升了几级。</summary>
        public int LevelsGained { get; }

        /// <summary>Cause 是 Sync 时服务器为什么推的全量（到点、拨时间、恢复会话……）；别的原因时是 None。</summary>
        public FullSyncReason SyncReason { get; }

        public override string ToString() =>
            $"GrowthChanged(#{RequestId} {Cause}{(Cause == GrowthRequest.Sync ? $" {SyncReason}" : "")}: {Growth}, gold {GoldDelta:+0;-0;0}, exp +{ExpGained}, levels +{LevelsGained})";
    }

    /// <summary>成长请求失败。玩家看到的提示由界面按 Reason 决定，Message 是给开发者看的说明。</summary>
    public sealed class GrowthRequestFailedEvent
    {
        public GrowthRequestFailedEvent(GrowthRequest request, int requestId, GrowthFailureReason reason, string message)
        {
            Request = request;
            RequestId = requestId;
            Reason = reason;
            Message = message ?? "";
        }

        public GrowthRequest Request { get; }
        public int RequestId { get; }
        public GrowthFailureReason Reason { get; }
        public string Message { get; }

        public override string ToString() => $"GrowthRequestFailed(#{RequestId} {Request}: {Reason}, {Message})";
    }
}
