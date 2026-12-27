using JunoFramework.Core.Events;
using JunoFramework.Game.Hot;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Login;
using JunoFramework.Gameplay.Growth.Service;

namespace JunoFramework.Gameplay.Growth
{
    /// <summary>
    /// 成长的飘字：升级时飘"Level up!"，买经验包被服务器拒绝时按原因飘一句。
    /// 成长的全局提示（从全局提示处理里拆出来，框架的 NoticeCenter 只管通用的部分）。
    /// 启动时自动装上，整个应用期间订阅，不依赖哪个窗口开着：当前玩家升级（GrowthChangedEvent）→ "Level up! Lv.N"；
    /// 买经验包被服务器拒绝（GrowthRequestFailedEvent）→ 按原因提示。都经 NoticeCenter.Show 显示。领奖失败不在这里提示（结算面板上显示）。仅限主线程。
    /// </summary>
    public static class GrowthNotices
    {
        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            var bus = EventBus.Global;
            bus.Subscribe<GrowthChangedEvent>(OnGrowthChanged);
            bus.Subscribe<GrowthRequestFailedEvent>(OnGrowthRequestFailed);
        }

        static void OnGrowthChanged(GrowthChangedEvent e)
        {
            var player = PlayerSession.Player;
            if (e.LevelsGained > 0 && player != null && e.PlayerId == player.PlayerId) NoticeCenter.Show(GrowthTexts.LevelUp(e.Growth.Level));
        }

        static void OnGrowthRequestFailed(GrowthRequestFailedEvent e)
        {
            if (e.Request == GrowthRequest.BuyExpPack) NoticeCenter.Show(GrowthTexts.MessageFor(e.Reason));
        }
    }
}
