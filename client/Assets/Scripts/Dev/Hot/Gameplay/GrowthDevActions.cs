using JunoFramework.Game.Hot;
using JunoFramework.Game.HotUpdate;
using UnityEngine;

namespace JunoFramework.Dev.Hot
{
    /// <summary>
    /// 开发者面板 Gameplay 组里成长的作弊按钮：给当前账号加 1000 金币，或回到起始等级、0 经验、0 金币。
    /// "Growth: +1000 Gold"、"Growth: Reset"（当前账号回到起始等级、0 经验、0 金币）。
    /// 发给游戏服务器的开发指令（add-gold、reset-growth，开发模式的服务器才认），服务器改完推一条成长变化，
    /// 和正常请求一样变成 GrowthChangedEvent，界面自动刷新。要先登录。
    /// </summary>
    public static class GrowthDevActions
    {
        public const string AddGoldAction = "Growth: +1000 Gold";
        public const string ResetAction = "Growth: Reset";
        public const long AddGoldAmount = 1000;

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            DevOverlay.RegisterAction(DevGroups.Gameplay, AddGoldAction, $"The server adds {AddGoldAmount} gold to this account.", () => Run("add-gold", AddGoldAmount.ToString()));
            DevOverlay.RegisterAction(DevGroups.Gameplay, ResetAction, "Start level, 0 exp, 0 gold.", () => Run("reset-growth"));
        }

        static void Run(string command, params string[] args)
        {
            if (!GameServices.HasNet)
            {
                Debug.Log($"[Growth] Cannot run '{command}': this run has no connection.");
                return;
            }
            GameServices.Net.DevServerCommand(command, (ok, message) => Debug.Log($"[Growth] Dev command '{command}': {(ok ? "ok" : "failed")} — {message}"), args);
        }
    }
}
