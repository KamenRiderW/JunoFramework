using JunoFramework.Core.Events;

namespace JunoFramework.Gameplay.DailyReward.Service
{
    /// <summary>
    /// 签到服务的接口：管当前玩家的签到状态，把领取的请求发给游戏服务器，结果以事件回来。
    /// 每日签到服务（游戏层的服务，从持有点 GameplayServices.DailyReward 取）：持有当前玩家的签到状态，把领取的请求发出去，
    /// 结果以事件回来（EventBus.Global 上的 DailyRewardClaimedEvent / DailyRewardClaimFailedEvent，主线程分发）。服务器说了算：今天能不能领、领的是第几天、发多少。
    /// **当前状态是可观察的数据**：State（签到状态）、Busy（忙不忙），和结果事件同一时刻变（EventBus.PostIf 的 beforeDispatch）。
    /// **换天由服务器推**：倒计时到 0 不自己换，等服务器到点推的全量（PlayerSync）换掉整个 State。仅限主线程。
    /// </summary>
    public interface IDailyRewardService
    {
        /// <summary>
        /// 当前玩家的签到状态；没登录时 null。登录成功（进入游戏事件分发之前那一刻）、服务器推的全量（到了换天、恢复会话……）、
        /// 领取的结果、开发指令重置时变；当前玩家离开游戏（PlayerSession.End）时回到 null。
        /// </summary>
        IReadOnlyObservableValue<DailyRewardState> State { get; }

        /// <summary>领取的请求还没有结果（界面据此锁住按钮）。发请求时马上变 true；结果的事件分发之前那一刻变回 false。</summary>
        IReadOnlyObservableValue<bool> Busy { get; }

        /// <summary>领今天的。返回请求编号（结果事件里带着同一个编号）。</summary>
        int Claim();

        /// <summary>
        /// 登录后要不要自动弹一次签到窗口：这次登录第一次调、今天还能领时返回 true，之后都是 false（调一次就用掉；从玩法回主界面不再弹）。
        /// </summary>
        bool TakeAutoOffer();
    }
}
