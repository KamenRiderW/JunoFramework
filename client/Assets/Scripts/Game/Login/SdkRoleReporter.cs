using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Game.Hot;
using JunoFramework.Game.HotUpdate;

namespace JunoFramework.Game.Login
{
    /// <summary>
    /// 用 SDK 登录的玩家进游戏、建角色、升级时，把角色信息报给登录 SDK。
    /// 国内渠道普遍要求。用 SDK 登录进游戏时报 EnterGame（新角色先报 CreateRole），
    /// 当前玩家升级时报 LevelUp。账号密码登录的不报（SDK 里没有这个账号）。区服的编号、名字在 SystemSettings 的登录 SDK 一组（现在只有一台服务器）。
    /// 不等结果；失败只打日志（ILoginSdk 的实现打），不影响游戏。启动时自动装上，整个应用期间订阅。
    /// 等级来自游戏（从游戏层挪进框架，等级的部分留给游戏）：契约在 Contracts 的 SdkRoleReporting
    /// （游戏层登记 LevelSource，当前玩家升级时调 ReportLevelUp；这个游戏在 JunoFramework.Gameplay.Growth.GrowthRoleReporter），
    /// 这里订阅它的 LevelUp，用 SDK 登录的玩家才上报。没有等级的游戏不用管，报 0 级。仅限主线程。
    /// </summary>
    public static class SdkRoleReporter
    {
        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            PlayerSession.Began += OnBegan;
            SdkRoleReporting.LevelUp += OnLevelUp;
        }

        /// <summary>当前玩家升级到 level（游戏层经 SdkRoleReporting.ReportLevelUp 发）：用 SDK 登录的报 LevelUp，别的什么也不做。</summary>
        static void OnLevelUp(int level)
        {
            var player = PlayerSession.Player;
            if (player == null || !PlayerSession.ViaSdk || !GameServices.HasLoginSdk) return;
            ReportAsync(GameServices.LoginSdk, RoleOf(player, level), SdkRoleEvent.LevelUp).Forget();
        }

        static void OnBegan()
        {
            var player = PlayerSession.Player;
            if (player == null || !PlayerSession.ViaSdk || !GameServices.HasLoginSdk) return;
            var role = RoleOf(player, SdkRoleReporting.LevelSource?.Invoke() ?? 0);
            if (player.IsNewPlayer) ReportAsync(GameServices.LoginSdk, role, SdkRoleEvent.CreateRole, SdkRoleEvent.EnterGame).Forget();
            else ReportAsync(GameServices.LoginSdk, role, SdkRoleEvent.EnterGame).Forget();
        }

        static SdkRoleInfo RoleOf(PlayerInfo player, int level)
        {
            var settings = SystemSettings.Current;
            return new SdkRoleInfo(player.PlayerId, player.Name, level, settings.SdkServerId, settings.SdkServerName);
        }

        /// <summary>按顺序报（建角色在进游戏前面）。</summary>
        static async UniTaskVoid ReportAsync(ILoginSdk sdk, SdkRoleInfo role, params SdkRoleEvent[] events)
        {
            foreach (var roleEvent in events)
            {
                try
                {
                    await sdk.ReportRoleAsync(roleEvent, role, CancellationToken.None);
                }
                catch (Exception e)
                {
                    // ILoginSdk 约定不抛异常；真抛了也只打日志
                    GameLog.Warn($"[Login] Reporting {roleEvent} ({role}) to the login SDK threw: {e.Message}");
                }
            }
        }
    }
}
