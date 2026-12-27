using System;
using System.Collections.Generic;

namespace JunoFramework.Game.Login
{
    /// <summary>
    /// 一次交数据的情况：哪个玩家、什么时机（PlayerDataFeed 交给每个模块）。
    /// 对应玩家数据里各模块的那份。模块在处理函数里只改自己的状态；自己的事件放 AfterAll，等所有模块都交完再发，
    /// 订阅者看到的是所有模块的新数据。
    /// 契约在 Contracts（游戏层不引用 Login 实现程序集）；PlayerDataFeed 的实现也在同一个命名空间。
    /// </summary>
    public sealed class PlayerDataContext
    {
        readonly List<Action> _afterAll;

        internal PlayerDataContext(long playerId, PlayerDataSource source, FullSyncReason syncReason, List<Action> afterAll)
        {
            PlayerId = playerId;
            Source = source;
            SyncReason = syncReason;
            _afterAll = afterAll;
        }

        public long PlayerId { get; }

        public PlayerDataSource Source { get; }

        /// <summary>全量同步时服务器为什么推（登录时是 None）。</summary>
        public FullSyncReason SyncReason { get; }

        /// <summary>
        /// 所有模块都交完以后调（同一时刻，仍在进入游戏 / 同步事件分发之前）：模块发自己的事件放这里。按登记的先后调；AfterAll 的动作里再登记的也会调（排在最后）。
        /// 只能在交数据的处理函数里（或 AfterAll 的动作里）调：这一次交完以后再调抛 InvalidOperationException（不会悄悄不执行）。
        /// </summary>
        public void AfterAll(Action action)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));
            if (_finished)
                throw new InvalidOperationException("PlayerDataContext.AfterAll is only for the handler (or another AfterAll action) of this hand-out; " +
                                                    "it has already finished, so the action would never run. Do not keep the context.");
            _afterAll.Add(action);
        }

        bool _finished;

        /// <summary>这一次交完了（AfterAll 的动作都跑过）：之后再登记 AfterAll 抛异常。</summary>
        internal void Finish() => _finished = true;
    }
}
