using System;

namespace JunoFramework.Gameplay.DailyReward.Service
{
    /// <summary>
    /// 签到状态的一份快照：这一轮领了几天、今天领没领、还有多久换天。
    /// 只读，是服务器给的样子；下一次换天记成本机单调时钟的哪一刻。
    /// 当前玩家的最新值在签到服务上（GameplayServices.DailyReward.State，可观察的数据）。**到点不自己换**：倒计时到 0 以后 SecondsUntilReset 一直是 0，
    /// 等服务器推的全量换成新的一份。
    /// </summary>
    public sealed class DailyRewardState
    {
        /// <param name="resetAt">下一次换天在本机单调时钟（Time.realtimeSinceStartupAsDouble，秒）的哪一刻：收到时的读数 + 服务器给的"还有多久"。</param>
        public DailyRewardState(int claimedDays, bool claimedToday, double resetAt)
        {
            ClaimedDays = claimedDays < 0 ? 0 : claimedDays;
            ClaimedToday = claimedToday;
            ResetAt = resetAt;
        }

        /// <summary>这一轮已经领了几天（一轮领完、到了新的一天时服务器给 0）。</summary>
        public int ClaimedDays { get; }

        /// <summary>今天领过了。</summary>
        public bool ClaimedToday { get; }

        /// <summary>今天还能领。</summary>
        public bool CanClaim => !ClaimedToday;

        /// <summary>今天是这一轮的第几天（今天领过的是 ClaimedDays，还没领的是 ClaimedDays + 1）。</summary>
        public int TodayDay => ClaimedToday ? ClaimedDays : ClaimedDays + 1;

        /// <summary>下一次换天在本机单调时钟的哪一刻（秒）。</summary>
        public double ResetAt { get; }

        /// <summary>离下一次换天还有几秒（到了以后是 0：等服务器推）。</summary>
        public double SecondsUntilReset(double now) => Math.Max(0, ResetAt - now);

        public override string ToString() => $"{ClaimedDays} day(s) claimed, {(ClaimedToday ? "claimed today" : "can claim today")}";
    }
}
