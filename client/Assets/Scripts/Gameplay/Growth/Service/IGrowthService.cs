using JunoFramework.Core.Events;

namespace JunoFramework.Gameplay.Growth.Service
{
    /// <summary>
    /// 成长服务的接口：管当前玩家的等级、经验和金币，把请求发给游戏服务器，结果以事件回来。
    /// 成长服务（游戏层的服务，从持有点 GameplayServices.Growth 取）：持有当前玩家的成长数值，把请求发出去，结果以事件回来
    /// （EventBus.Global 上的 GrowthChangedEvent / GrowthRequestFailedEvent，主线程分发）。
    /// 实现是 NetGrowthService：请求发给游戏服务器，回复和推送翻译成上面的事件，界面和玩法代码不碰协议。
    /// **当前状态是可观察的数据**：Growth（数值）、Busy（忙不忙），界面绑上就自动刷新；它们和对应的结果事件**同一时刻**变
    /// （结果事件分发之前那一刻，EventBus.PostIf 的 beforeDispatch；发请求的那一次登录已经结束的结果作废），绑了状态的界面和事件的处理函数看到的是同一份。
    /// 请求按发出的顺序处理，不会丢；每个请求有编号（方法的返回值），结果事件里带着同一个编号。仅限主线程。
    /// </summary>
    public interface IGrowthService
    {
        /// <summary>
        /// 当前玩家的成长数值；没登录时 null。登录成功（进入游戏事件分发之前那一刻）、全量同步、请求的结果、开发指令改数值时变；
        /// 当前玩家离开游戏（PlayerSession.End）时回到 null。
        /// </summary>
        IReadOnlyObservableValue<GrowthState> Growth { get; }

        /// <summary>还有请求没有结果（界面据此锁住按钮）。发请求时马上变 true；最后一个结果的事件分发之前那一刻变回 false。</summary>
        IReadOnlyObservableValue<bool> Busy { get; }

        /// <summary>买一个经验包（成长表 Growth.TbExpPack 里的 id，GrowthRules.ExpPacks）。返回请求编号。</summary>
        int BuyExpPack(string packId);

        /// <summary>一局玩法开始：向服务器要这一局的对局编号（领奖时自动带上，同一局只能领一次）。返回请求编号。</summary>
        int StartGameplay(string gameplayId);

        /// <summary>领一局玩法的奖励：只报成绩，奖励由服务器按玩法算（带上这个玩法最近一次 StartGameplay 拿到的对局编号）。返回请求编号。</summary>
        int ClaimGameplayReward(string gameplayId, int score);
    }
}
