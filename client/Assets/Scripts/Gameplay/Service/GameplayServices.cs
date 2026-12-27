using System;
using System.Runtime.CompilerServices;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Core.Events;
using JunoFramework.Game.Hot;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Login;
using JunoFramework.Gameplay.DailyReward.Service;
using JunoFramework.Gameplay.Growth.Service;

[assembly: InternalsVisibleTo("JunoFramework.Tests.Framework")]
[assembly: InternalsVisibleTo("JunoFramework.Tests.Gameplay")]

namespace JunoFramework.Gameplay.Service
{
    /// <summary>
    /// 游戏层服务的持有点：框架的服务就绪时建出成长、签到这些服务，这一次登录结束时让它们清掉玩家数据。
    /// 框架层和游戏层分开。游戏自己的服务（数据和协议收发）在各功能文件夹的 Service/ 子文件夹里，
    /// 归进热更程序集 JunoFramework.Gameplay.Service（能引用协议）；界面、玩法在 JunoFramework.Gameplay（引用不到协议）。
    /// 框架（GameServices、PlayerSession）不知道有哪些游戏层的服务：这里在 [GameInit] 里向 GameServices.WhenReady 登记，框架的服务发布时把游戏层的服务建出来；
    /// 向 PlayerSession.Ended 登记，这一次登录结束时（回到登录界面，没进到游戏也算）各服务清掉玩家的数据。
    /// 服务各自从 GameServices.PlayerData 取登录、同步带下来的那份玩家数据。
    /// 加一个服务：加字段和属性，在 Create 里建、PlayerLeft 里清、ResetOnLoad 里置空。仅限主线程。
    /// </summary>
    public static class GameplayServices
    {
        static NetGrowthService _growth;
        static NetDailyRewardService _dailyReward;

        /// <summary>游戏层的服务都建好了（框架的 GameServices 发布之后）。</summary>
        public static bool IsReady => _growth != null && _dailyReward != null;

        /// <summary>成长服务（NetGrowthService）：请求发给游戏服务器；当前的成长数值、忙不忙是可观察的数据，结果以事件回到 EventBus.Global。</summary>
        public static IGrowthService Growth => Get(_growth);

        /// <summary>每日签到服务（NetDailyRewardService）：领取的请求发给游戏服务器；签到状态、忙不忙是可观察的数据，结果以事件回到 EventBus.Global。</summary>
        public static IDailyRewardService DailyReward => Get(_dailyReward);

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            GameServices.WhenReady(Create);
            PlayerSession.Ended += PlayerLeft;
        }

        /// <summary>框架的服务发布后建出游戏层的服务；这次运行没提供 Net 或 PlayerData（可选服务子集）时不建，游戏层的取用方先用 IsReady 判断。</summary>
        internal static void Create()
        {
            if (!GameServices.HasNet || !GameServices.HasPlayerData)
            {
                GameLog.Info($"[Boot] Gameplay services not created: GameServices published a subset without " +
                             $"{(GameServices.HasNet ? "PlayerData" : GameServices.HasPlayerData ? "Net" : "Net and PlayerData")}.");
                return;
            }
            _growth = new NetGrowthService(GameServices.Net, EventBus.Global, GameServices.PlayerData);
            _dailyReward = new NetDailyRewardService(GameServices.Net, EventBus.Global, GameServices.PlayerData);
            GameLog.Info("[Boot] Gameplay services created (growth, daily reward).");
        }

        /// <summary>这一次登录结束（PlayerSession.Ended）：各服务清掉这个玩家的数据（成长数值、签到状态回到 null）。还没建好时什么也不做。</summary>
        static void PlayerLeft()
        {
            _growth?.PlayerLeft();
            _dailyReward?.PlayerLeft();
        }

        static T Get<T>(T value) where T : class =>
            value ?? throw new InvalidOperationException("GameplayServices 尚未就绪。请从 Boot 场景启动，并等热更入口发布 GameServices（游戏层的服务随后建好）。");

        [GameInit(GameInitStage.Reset)]
        internal static void ResetOnLoad()
        {
            _growth = null;
            _dailyReward = null;
        }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        /// <summary>
        /// 测试用（3a-1 子集测试）：把游戏层服务恢复成 ResetOnLoad 之前的引用。重建会重复向 PlayerDataFeed/GameConnection 订阅，所以必须恢复原实例。
        /// 传 null 表示保持没有服务。
        /// </summary>
        internal static void DevRestoreServices(NetGrowthService growth, NetDailyRewardService dailyReward)
        {
            _growth = growth;
            _dailyReward = dailyReward;
        }
#endif
    }
}
