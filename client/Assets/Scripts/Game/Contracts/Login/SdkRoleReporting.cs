using System;
using JunoFramework.Core.Diagnostics;
using UnityEngine;

namespace JunoFramework.Game.Login
{
    /// <summary>
    /// 游戏层和 SDK 角色上报之间的契约：游戏层登记等级来源，升级时通知 Login 模块上报。
    /// 上报实现挪进框架，等级来自游戏。
    /// 游戏层登记 LevelSource（取当前玩家的等级），当前玩家升级时调 ReportLevelUp；Login 模块的 SdkRoleReporter 订阅 LevelUp，
    /// 用 SDK 登录的玩家才上报。没有 Login 模块时 ReportLevelUp 没人订阅，什么也不做（不抛异常）。
    /// 状态在 Contracts（游戏层不引用 Login 实现程序集），每次进 Play 在 SubsystemRegistration 重置。仅限主线程。
    /// </summary>
    public static class SdkRoleReporting
    {
        /// <summary>游戏层登记：取当前玩家的等级（进游戏、建角色时报给 SDK）。没登记时报 0。</summary>
        public static Func<int> LevelSource { get; set; }

        /// <summary>当前玩家升级到某个等级（游戏层在升级时调）；SdkRoleReporter 在 Login 模块里订阅。</summary>
        public static event Action<int> LevelUp;

        /// <summary>当前玩家升级到 level（游戏层在升级时调）。订阅者抛异常只打日志，不影响游戏。</summary>
        public static void ReportLevelUp(int level)
        {
            var handlers = LevelUp;
            if (handlers == null) return;
            foreach (var handler in handlers.GetInvocationList())
            {
                try
                {
                    ((Action<int>)handler)(level);
                }
                catch (Exception e)
                {
                    GameLog.Error($"[Login] A handler of SdkRoleReporting.LevelUp threw ({handler.Method.DeclaringType?.Name}.{handler.Method.Name}): {e}");
                }
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad()
        {
            LevelSource = null;
            LevelUp = null;
        }
    }
}
