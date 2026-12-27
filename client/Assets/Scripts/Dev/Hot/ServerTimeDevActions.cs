using JunoFramework.Game.Hot;
using JunoFramework.Game.HotUpdate;
using UnityEngine;

namespace JunoFramework.Dev.Hot
{
    /// <summary>
    /// 开发者面板 Server Time 组的按钮：把游戏服务器的业务时间往后拨一天、拨到下一个切换时刻前 5 秒，或回到真的时间。
    /// 服务器的 ServerTime，"Server Time: +1 Day"、
    /// "Server Time: Switch in 5 s"（拨到离下一个切换时刻还有 5 秒，测"开着界面到了换天"）、"Server Time: Reset"（回到真的时间）。
    /// 从 "Time: …" 改名，和客户端的 GameTime（Status 组的 Game Time）分开。**拨的是全服的业务时间**：连着这台开发服务器的客户端都受影响；
    /// 心跳、令牌照真的时钟，连接不会断。拨完服务器给在线的玩家推一次全量（PlayerSync，原因 DevTime），到点再推一次（原因 TimeSwitch）。
    /// 发给游戏服务器的开发指令（time-skip、time-to-switch、time-reset，开发模式的服务器才认），不用登录。
    /// </summary>
    public static class ServerTimeDevActions
    {
        public const string NextDayAction = "Server Time: +1 Day";
        public const string SwitchSoonAction = "Server Time: Switch in 5 s";
        public const string ResetAction = "Server Time: Reset";

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            var group = DevGroups.ServerTime;
            DevOverlay.RegisterAction(group, NextDayAction, "Move the server's business time 1 day forward (whole server).", () => Run("time-skip", "86400"));
            DevOverlay.RegisterAction(group, SwitchSoonAction, "Move to 5 s before the next time switch.", () => Run("time-to-switch", "5"));
            DevOverlay.RegisterAction(group, ResetAction, "Back to the real time.", () => Run("time-reset"));
        }

        static void Run(string command, params string[] args)
        {
            if (!GameServices.HasNet)
            {
                Debug.Log($"[Time] Cannot run '{command}': this run has no connection.");
                return;
            }
            GameServices.Net.DevServerCommand(command, (ok, message) => Debug.Log($"[Time] Dev command '{command}': {(ok ? "ok" : "failed")} — {message}"), args);
        }
    }
}
