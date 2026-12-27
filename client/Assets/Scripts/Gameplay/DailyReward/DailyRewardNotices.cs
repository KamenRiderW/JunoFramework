using JunoFramework.Core.Events;
using JunoFramework.Game.Hot;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Login;
using JunoFramework.Gameplay.DailyReward.Service;

namespace JunoFramework.Gameplay.DailyReward
{
    /// <summary>
    /// 签到的飘字：领到时飘"获得 N 金币"，领取失败时按原因飘一句，签到窗口关着也照样飘。
    /// 每日签到的全局提示（照 GrowthNotices）：启动时自动装上，整个应用期间订阅，不依赖签到窗口开着——
    /// 当前玩家领到了（DailyRewardClaimedEvent）→ "获得 N 金币"；领取失败（DailyRewardClaimFailedEvent）→ 按原因提示。都经 NoticeCenter.Show 显示。
    /// 金币音效在签到窗口上（声音名字要放在 Inspector 字段上、出包前查），窗口关着时只有提示。仅限主线程。
    /// </summary>
    public static class DailyRewardNotices
    {
        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            var bus = EventBus.Global;
            bus.Subscribe<DailyRewardClaimedEvent>(OnClaimed);
            bus.Subscribe<DailyRewardClaimFailedEvent>(OnClaimFailed);
        }

        static void OnClaimed(DailyRewardClaimedEvent e)
        {
            var player = PlayerSession.Player;
            if (player != null && e.PlayerId == player.PlayerId) NoticeCenter.Show(DailyRewardTexts.Claimed(e.Gold));
        }

        static void OnClaimFailed(DailyRewardClaimFailedEvent e) => NoticeCenter.Show(DailyRewardTexts.MessageFor(e.Reason));
    }
}
