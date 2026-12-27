using System;
using System.Collections.Generic;
using Google.Protobuf;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Protocol;
using JunoFramework.Protocol.Player;
using UnityEngine;

namespace JunoFramework.Game.Login
{
    /// <summary>
    /// 把服务器带下来的玩家数据按模块分给游戏层的各个服务。
    /// 协议类型 PlayerData。PlayerData 里框架只认玩家本身的字段，
    /// 各业务模块的那份在 modules 里（模块数据消息的编号 → 内容，PlayerDataParts）。
    /// - 模块（游戏层的服务，JunoFramework.Gameplay.Service，能引用协议）在建的时候用 Subscribe&lt;T&gt; 登记"我收哪种数据"：T 是它那份的消息，要写 msg_id；
    ///   一种数据只能有一个模块收（各模块的数据归各自的系统，别的地方要用就读那个服务上的可观察的数据）。
    /// - 交数据的时机：登录成功的 EnterGameEvent、全量同步的 PlayerSyncedEvent 分发之前那一刻（NetLoginService 调 Publish，EventBus.PostIf 的 beforeDispatch；
    ///   这一次登录已经结束的不交）。按登记的先后，每个模块拿到按编号解析好的自己那份；这次没带的交 null（模块回到默认值），解析不了的打错误、交 null。
    ///   处理函数里只改自己的状态，自己的事件放 PlayerDataContext.AfterAll——进入游戏、同步的处理函数和绑了状态的界面看到的是同一份新数据。
    /// - 两边对不上（带了没人登记的、登记了这次没带的）：reportMismatches 打开时各打一条 [Login] 错误（游戏的全局那份由 GameEntry 打开；
    ///   测试自己建的、NetLoginService 没传时自己建的那份只登记一部分模块，不打开）。
    /// 一个登录服务一份（GameEntry 建、交给 NetLoginService，发布在 GameServices.PlayerData；测试自己建连接时也自己建一份）。
    /// 框架不认识任何模块；界面、玩法用不到它（JunoFramework.Gameplay 不引用协议）。处理函数抛异常只打 [Login] 错误日志，不影响别的模块。仅限主线程。
    /// </summary>
    public sealed class PlayerDataFeed : IPlayerDataFeed
    {
        sealed class Entry
        {
            public uint Id;
            public string Name;
            public Action<IMessage, PlayerDataContext> Handler;
            public bool Removed;
        }

        readonly List<Entry> _entries = new List<Entry>();
        readonly bool _reportMismatches;
        readonly Action<LogType, string> _log;
        bool _handedOut;

        /// <param name="reportMismatches">带了没人登记的、登记了这次没带的各打一条错误（游戏的全局那份打开）。</param>
        /// <param name="log">日志出口（测试把日志打成自己的）；null = GameLog。</param>
        public PlayerDataFeed(bool reportMismatches = false, Action<LogType, string> log = null)
        {
            _reportMismatches = reportMismatches;
            _log = log ?? DefaultLog;
        }

        /// <summary>
        /// 登记"我收这种数据"（游戏层的服务在建的时候登记，和服务一样长；服务的构造函数里**先登记、再挂连接的处理函数**，登记抛异常时不留半挂的服务）。
        /// 返回的凭证 Dispose 后不再收（马上生效，交数据的途中也是）。
        /// T 没写 msg_id 抛 ArgumentException，这种数据已经有模块收了抛 InvalidOperationException。交数据的途中新登记的，这一次不收。
        /// 交过数据以后才登记的（服务建晚了，比如进场景时才建），这一次登录的那份已经错过了、要等下一次全量：reportMismatches 打开时打一条 [Login] 错误
        /// （游戏层的服务在 GameplayServices.Create 里建，docs/decisions/events-and-services.md 第 3 节）。
        /// </summary>
        public IDisposable Subscribe<T>(Action<T, PlayerDataContext> handler) where T : class
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            if (!typeof(IMessage).IsAssignableFrom(typeof(T)))
                throw new ArgumentException($"{typeof(T).Name} is not a protocol message (IMessage); a player data part must be a message with a msg_id.", nameof(T));
            uint id = PlayerDataParts.IdOf(typeof(T));
            foreach (var existing in _entries)
                if (existing.Id == id)
                    throw new InvalidOperationException($"{typeof(T).Name} (msg_id {id}) already has a module receiving it; each part of the player data has one owner.");
            if (_reportMismatches && _handedOut)
                _log(LogType.Error, $"[Login] {typeof(T).Name} (msg_id {id}) is subscribed after player data was already handed out: its module missed this login's part " +
                                    "and gets it only with the next full sync (create gameplay services in GameplayServices.Create, before logging in).");
            var entry = new Entry { Id = id, Name = typeof(T).Name, Handler = (part, context) => handler((T)part, context) };
            _entries.Add(entry);
            return new Subscription(this, entry);
        }

        internal void Publish(PlayerData data, PlayerDataSource source, FullSyncReason syncReason)
        {
            if (data == null) return;
            _handedOut = true;
            var afterAll = new List<Action>();
            var context = new PlayerDataContext(data.PlayerId, source, syncReason, afterAll);
            var entries = _entries.ToArray();
            foreach (var entry in entries)
            {
                if (entry.Removed) continue;
                IMessage part = null;
                if (PlayerDataParts.TryGetBody(data, entry.Id, out var body))
                {
                    try
                    {
                        part = PlayerDataParts.Parse(entry.Id, body);
                    }
                    catch (Exception e)
                    {
                        _log(LogType.Error, $"[Login] Could not parse {entry.Name} (msg_id {entry.Id}) in the player data ({source}); its module gets null: {e.Message}");
                    }
                }
                else if (_reportMismatches)
                {
                    _log(LogType.Error, $"[Login] The player data from the server ({source}) has no {entry.Name} (msg_id {entry.Id}), but a module receives it " +
                                        "(does the server module add its part?); its module gets null.");
                }
                try
                {
                    entry.Handler(part, context);
                }
                catch (Exception e)
                {
                    _log(LogType.Error, $"[Login] A PlayerDataFeed handler threw ({entry.Name}, {source}): {e}");
                }
            }
            if (_reportMismatches) ReportUnclaimed(data, entries, source);
            _log(LogType.Log, $"[Login] Player data handed out ({source}{(source == PlayerDataSource.Sync ? $" {syncReason}" : "")}, player {data.PlayerId}): {Describe(data)}.");
            // 按下标走：动作里再登记的接着跑（foreach 遇到列表变了会抛异常，后面模块的事件就丢了）
            for (int i = 0; i < afterAll.Count; i++)
            {
                try
                {
                    afterAll[i]();
                }
                catch (Exception e)
                {
                    _log(LogType.Error, $"[Login] A PlayerDataFeed AfterAll action threw ({source}): {e}");
                }
            }
            context.Finish();
        }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        /// <summary>开发用：不经过登录服务直接交一份玩家数据（框架的测试不连服务器测分发）。</summary>
        public void DevPublish(PlayerData data, PlayerDataSource source, FullSyncReason syncReason = FullSyncReason.None) => Publish(data, source, syncReason);
#endif

        void ReportUnclaimed(PlayerData data, Entry[] entries, PlayerDataSource source)
        {
            foreach (uint id in PlayerDataParts.Ids(data))
            {
                bool claimed = false;
                foreach (var entry in entries)
                    if (entry.Id == id && !entry.Removed) claimed = true;
                if (!claimed)
                    _log(LogType.Error, $"[Login] The player data from the server ({source}) has {PlayerDataParts.NameOf(id)} (msg_id {id}), but no module receives it " +
                                        "(does the client module subscribe to it?).");
            }
        }

        static string Describe(PlayerData data)
        {
            var ids = PlayerDataParts.Ids(data);
            if (ids.Length == 0) return "no module parts";
            var names = new string[ids.Length];
            for (int i = 0; i < ids.Length; i++) names[i] = PlayerDataParts.NameOf(ids[i]);
            return string.Join(", ", names);
        }

        static void DefaultLog(LogType type, string message)
        {
            switch (type)
            {
                case LogType.Error:
                case LogType.Exception:
                case LogType.Assert:
                    GameLog.Error(message);
                    break;
                case LogType.Warning:
                    GameLog.Warn(message);
                    break;
                default:
                    GameLog.Info(message);
                    break;
            }
        }

        sealed class Subscription : IDisposable
        {
            readonly PlayerDataFeed _feed;
            Entry _entry;

            public Subscription(PlayerDataFeed feed, Entry entry)
            {
                _feed = feed;
                _entry = entry;
            }

            public void Dispose()
            {
                if (_entry == null) return;
                _entry.Removed = true;
                _feed._entries.Remove(_entry);
                _entry = null;
            }
        }
    }
}
