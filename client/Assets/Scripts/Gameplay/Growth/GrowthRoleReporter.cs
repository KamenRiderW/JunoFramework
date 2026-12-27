using JunoFramework.Core.Events;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Login;
using JunoFramework.Gameplay.Growth.Service;
using JunoFramework.Gameplay.Service;

namespace JunoFramework.Gameplay.Growth
{
    /// <summary>
    /// 把当前玩家的等级交给框架的角色上报，升级时通知它报给登录 SDK。
    /// 交给的是 SdkRoleReporter（上报挪进框架，等级来自成长）：
    /// 登记"当前玩家的等级"（进游戏、建角色时报），当前玩家升级（GrowthChangedEvent 带升了级）时调 ReportLevelUp。
    /// 只对用 SDK 登录的报由框架判断。启动时自动装上，整个应用期间订阅。仅限主线程。
    /// </summary>
    public static class GrowthRoleReporter
    {
        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            SdkRoleReporting.LevelSource = CurrentLevel;
            EventBus.Global.Subscribe<GrowthChangedEvent>(OnGrowthChanged);
        }

        static int CurrentLevel()
        {
            var growth = GameplayServices.IsReady ? GameplayServices.Growth.Growth.Value : null;
            return growth != null ? growth.Level : 0;
        }

        static void OnGrowthChanged(GrowthChangedEvent e)
        {
            var player = PlayerSession.Player;
            if (e.LevelsGained > 0 && player != null && e.PlayerId == player.PlayerId) SdkRoleReporting.ReportLevelUp(e.Growth.Level);
        }
    }
}
