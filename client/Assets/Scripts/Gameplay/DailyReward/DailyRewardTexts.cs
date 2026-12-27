using JunoFramework.Game.Localization;
using JunoFramework.Gameplay.DailyReward.Service;

namespace JunoFramework.Gameplay.DailyReward
{
    /// <summary>签到窗口和签到飘字上的文字，领取失败时按原因选哪一句也在这里。
    /// 每日签到给玩家看的文字在文本表的 DailyReward sheet。签到窗口和签到的全局提示（DailyRewardNotices）共用。</summary>
    public static class DailyRewardTexts
    {
        static readonly TextKey TitleKey = new TextKey("DailyReward.Title");
        static readonly TextKey DayKey = new TextKey("DailyReward.Day");
        static readonly TextKey ClaimKey = new TextKey("DailyReward.Claim");
        static readonly TextKey NotLoggedInKey = new TextKey("DailyReward.NotLoggedIn");
        static readonly TextKey ClaimedKey = new TextKey("DailyReward.Claimed");
        static readonly TextKey AlreadyClaimedKey = new TextKey("DailyReward.AlreadyClaimed");
        static readonly TextKey NotLoggedInNoticeKey = new TextKey("DailyReward.NotLoggedInNotice");
        static readonly TextKey ClaimFailedKey = new TextKey("DailyReward.ClaimFailed");

        /// <summary>窗口标题、主界面入口的名字。</summary>
        public static string Title => GameText.Get(TitleKey);

        /// <summary>卡片上的第几天（"第 1 天" / "Day 1"）。</summary>
        public static string Day(int day) => GameText.Format(DayKey, ("day", day));

        /// <summary>领取按钮。</summary>
        public static string Claim => GameText.Get(ClaimKey);

        /// <summary>没登录时的按钮。</summary>
        public static string NotLoggedIn => GameText.Get(NotLoggedInKey);

        /// <summary>领到时的提示（"获得 100 金币"）。</summary>
        public static string Claimed(long gold) => GameText.Format(ClaimedKey, ("gold", gold));

        /// <summary>领取失败时的提示。</summary>
        public static string MessageFor(DailyRewardFailureReason reason)
        {
            switch (reason)
            {
                case DailyRewardFailureReason.AlreadyClaimed: return GameText.Get(AlreadyClaimedKey);
                case DailyRewardFailureReason.NotLoggedIn: return GameText.Get(NotLoggedInNoticeKey);
                default: return GameText.Get(ClaimFailedKey);
            }
        }
    }
}
