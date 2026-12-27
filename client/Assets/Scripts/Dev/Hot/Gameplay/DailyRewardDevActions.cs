using JunoFramework.Game.Hot;
using JunoFramework.Game.HotUpdate;
using UnityEngine;

namespace JunoFramework.Dev.Hot
{
    /// <summary>
    /// 开发者面板 Gameplay 组里签到的按钮：把当前账号的签到清零，今天又能领第 1 天。
    /// "Daily: Reset"（当前账号的签到清 0，今天又能领第 1 天）。发给游戏服务器的开发指令 daily-reset
    /// （开发模式的服务器才认），服务器改完推一条签到的状态，界面自动刷新。要先登录。拨时间用 ServerTimeDevActions 的几个按钮
    /// （拨快以后领了再 Server Time: Reset，存下的"最后领的那天"比今天晚，会一直显示今天领过：用这个按钮清掉）。
    /// </summary>
    public static class DailyRewardDevActions
    {
        public const string ResetAction = "Daily: Reset";

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            DevOverlay.RegisterAction(DevGroups.Gameplay, ResetAction, "Daily reward back to day 1, claimable again.", () =>
            {
                if (!GameServices.HasNet)
                {
                    Debug.Log("[DailyReward] Cannot run 'daily-reset': this run has no connection.");
                    return;
                }
                GameServices.Net.DevServerCommand("daily-reset", (ok, message) => Debug.Log($"[DailyReward] Dev command 'daily-reset': {(ok ? "ok" : "failed")} — {message}"));
            });
        }
    }
}
