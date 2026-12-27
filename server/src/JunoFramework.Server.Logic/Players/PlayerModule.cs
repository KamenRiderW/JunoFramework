using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Google.Protobuf;
using JunoFramework.Protocol;
using JunoFramework.Protocol.Net;
using JunoFramework.Protocol.Player;

namespace JunoFramework.Server.Logic.Players
{
    /// <summary>
    /// 登录了的玩家（挂在会话上）：存储里的数据（Record：框架的字段和去重记录）、各业务模块的存档（AddSavePart 登记的，解析好的消息对象，
    /// 内存里改、处理完请求后保存）和这一次登录的临时数据（AddTempPart 登记的，不存）。
    /// </summary>
    public sealed class PlayerState
    {
        readonly List<Action> _undo = new List<Action>();

        internal PlayerState(PlayerRecord record, Session session, IMessage[] saves, object[] temps)
        {
            Record = record;
            Session = session;
            Saves = saves;
            Temps = temps;
        }

        /// <summary>框架的字段和去重记录（各模块的数据用模块自己的 SavePart 拿，不要改 Record.Modules）。</summary>
        public PlayerRecord Record { get; internal set; }

        public Session Session { get; }

        /// <summary>各模块的存档（按登记的先后；SavePart.Of 取）。撤销时整份换成从存储重新读的。</summary>
        internal IMessage[] Saves;

        /// <summary>各模块这一次登录的临时数据（按登记的先后；TempPart.Of 取）。</summary>
        internal readonly object[] Temps;

        /// <summary>刚登录、还没保存过（登录那次保存失败时要撤销登录）。</summary>
        internal bool JustEntered;

        /// <summary>
        /// 处理请求时改了存档以外、只在内存里的东西（比如临时数据里开着的对局）：登记怎么撤销。请求失败、保存失败时（PlayerModule.Rollback）倒着执行，
        /// 保存成功后清掉。存档不用登记（Rollback 从存储重新读）。
        /// </summary>
        public void OnRollback(Action undo) => _undo.Add(undo ?? throw new ArgumentNullException(nameof(undo)));

        internal void Undo()
        {
            for (int i = _undo.Count - 1; i >= 0; i--) _undo[i]();
            _undo.Clear();
        }

        internal void ClearUndo() => _undo.Clear();
    }

    /// <summary>一个模块登记的存档（PlayerModule.AddSavePart 返回）：Of(state) 拿到这个玩家的那份，直接改，请求处理完和别的一起保存。</summary>
    public sealed class SavePart<T> where T : class, IMessage<T>, new()
    {
        readonly int _index;

        internal SavePart(string name, int index)
        {
            Name = name;
            _index = index;
        }

        /// <summary>存储里的模块名（player_modules.module）。</summary>
        public string Name { get; }

        public T Of(PlayerState state) => (T)(state ?? throw new ArgumentNullException(nameof(state))).Saves[_index];
    }

    /// <summary>一个模块登记的临时数据（PlayerModule.AddTempPart 返回）：Of(state) 拿到这个玩家这一次登录的那份（不存，重新登录时是新的）。</summary>
    public sealed class TempPart<T> where T : class
    {
        readonly int _index;

        internal TempPart(int index) => _index = index;

        public T Of(PlayerState state) => (T)(state ?? throw new ArgumentNullException(nameof(state))).Temps[_index];
    }

    /// <summary>
    /// 玩家：会话 ↔ 玩家；同一个玩家只在一个会话上（别处登录时踢掉旧的，原因 LOGGED_IN_ELSEWHERE）；
    /// 请求处理完以后把数值和去重的记录一起保存（IRequestJournal）；服务器重启后凭令牌里的会话号、玩家号恢复会话（存下来的去重记录是这个会话的才行）；
    /// 恢复会话后推一次全量（PlayerSync）；到了模块登记的切换时刻（换天、活动开始结束）、开发指令拨了业务时间，给登录着、连着的玩家推一次全量
    /// （ServerTime.Switched；没连着的不推，恢复会话时本来就推）。框架不认识业务模块：
    /// - 各模块存的那份：模块在构造函数里 AddSavePart 登记（模块名 + 存档消息 + 新玩家的默认值），玩家进来时解析存储里的字节
    ///   （没有的用默认值；解析不了时进不来，数据不动），保存时只写序列化后和存储里不一样的那几份，和框架的字段、去重记录在同一次保存里。
    /// - 这一次登录的临时数据：AddTempPart。
    /// - 玩家数据里各模块给客户端的那份：AddDataPart。
    /// </summary>
    public sealed class PlayerModule : IRequestJournal
    {
        const string SessionKey = "player";
        static readonly Regex SaveNamePattern = new Regex("^[a-z][a-z0-9_]{0,63}$", RegexOptions.CultureInvariant);

        sealed class SaveEntry
        {
            public string Name;
            public Func<IMessage> Create;
            public Func<byte[], IMessage> Parse;
        }

        readonly GameLogic _logic;
        readonly IPlayerStore _store;
        readonly ILogicLog _log;
        readonly Dictionary<long, PlayerState> _online = new Dictionary<long, PlayerState>();
        readonly List<(Type Type, Func<PlayerState, IMessage> Part)> _parts = new List<(Type, Func<PlayerState, IMessage>)>();
        readonly List<SaveEntry> _saves = new List<SaveEntry>();
        readonly List<Func<object>> _temps = new List<Func<object>>();
        readonly HashSet<string> _reportedUnknown = new HashSet<string>(StringComparer.Ordinal);
        readonly List<string> _changed = new List<string>();

        public PlayerModule(GameLogic logic, IPlayerStore store, ILogicLog log)
        {
            _logic = logic;
            _store = store;
            _log = log;
            logic.Journal = this;
            logic.RestoreSession = Restore;
            logic.SessionResumed += session => PushSync(session, PlayerSyncReason.Resumed, "after resuming");
            logic.ReplyReplayed += session => PushSync(session, PlayerSyncReason.Replayed, "after a replayed reply"); // 重发的请求回了旧回复之后再推一次全量
            logic.SessionRemoved += OnRemoved;
            logic.Time.Switched += OnTimeSwitched;
        }

        public IPlayerStore Store => _store;

        public int OnlineCount => _online.Count;

        /// <summary>会话上登录的玩家；没登录时为 null。</summary>
        public PlayerState Of(Session session) => session != null && session.Items.TryGetValue(SessionKey, out var state) ? (PlayerState)state : null;

        /// <summary>在线的玩家（找不到返回 null）。</summary>
        public PlayerState Online(long playerId) => _online.TryGetValue(playerId, out var state) ? state : null;

        /// <summary>
        /// 登录，返回给客户端的玩家数据。先在这一次读出来的 record 上做完会出错的几步：解析各模块的存档、建好这个玩家、登录次数加一、组装玩家数据
        /// （任何一步抛异常时什么都还没动：别处登录着的旧会话没被踢、没登记在线，record 不存）；都成了才踢掉别的会话上的同一个玩家、登记在线、
        /// 会话的令牌带上玩家号。数据在这次请求处理完后保存；保存失败时撤销这次登录（Rollback），但旧会话已经踢了（保存会不会失败预先查不了）。
        /// </summary>
        public PlayerData Enter(Session session, PlayerRecord record, bool isNew, long nowMs)
        {
            var state = new PlayerState(record, session, ParseSaves(record), NewTemps()) { JustEntered = true };
            record.LoginCount++;
            record.LastLoginAtMs = nowMs;
            var data = DataOf(state, isNew);
            if (_online.TryGetValue(record.Id, out var existing) && existing.Session != session)
                _logic.Kick(existing.Session, KickReason.LoggedInElsewhere, $"{record} logged in on another connection");
            session.Items[SessionKey] = state;
            _online[record.Id] = state;
            _logic.SetPlayer(session, record.Id);
            _log.Info($"[Login] {record} entered the game (session {session}, login #{record.LoginCount})");
            return data;
        }

        /// <summary>这个会话不再登录着玩家（不保存；开发指令删账号时用）。</summary>
        public void Leave(Session session)
        {
            var state = Of(session);
            if (state == null) return;
            session.Items.Remove(SessionKey);
            if (_online.TryGetValue(state.Record.Id, out var online) && online == state) _online.Remove(state.Record.Id);
        }

        // ---- 各模块的存档、临时数据 ----

        /// <summary>
        /// 业务模块登记自己存的那份：name 是存储里的模块名（小写字母开头，小写字母、数字、下划线，最多 64 个字符；**以后不能改**——改名等于换了一份数据，
        /// 要写迁移），T 是模块的存档消息（服务器自己的 .proto，同步工具生成），create 给新玩家（和后加的模块）的默认值。
        /// 名字不对、登记过了、已经有玩家进来了时抛异常（服务器起不来）：在模块的构造函数里登记。返回的句柄用 Of(state) 取这个玩家的那份。
        /// </summary>
        public SavePart<T> AddSavePart<T>(string name, Func<T> create) where T : class, IMessage<T>, new()
        {
            if (create == null) throw new ArgumentNullException(nameof(create));
            if (name == null || !SaveNamePattern.IsMatch(name))
                throw new ArgumentException($"save part name '{name}' is invalid: lower-case letters, digits and '_', starting with a letter, at most 64 characters", nameof(name));
            foreach (var existing in _saves)
                if (existing.Name == name) throw new InvalidOperationException($"save part '{name}' is already added; each module has its own name.");
            if (_online.Count > 0) throw new InvalidOperationException($"save part '{name}' is added after players entered; add it in the module's constructor.");
            var parser = new MessageParser<T>(() => new T());
            _saves.Add(new SaveEntry
            {
                Name = name,
                Create = () => create() ?? throw new InvalidOperationException($"the default of save part '{name}' is null"),
                Parse = bytes => parser.ParseFrom(bytes),
            });
            return new SavePart<T>(name, _saves.Count - 1);
        }

        /// <summary>业务模块登记这一次登录的临时数据（不存；玩家进来时用 create 新建一份）。在模块的构造函数里登记。</summary>
        public TempPart<T> AddTempPart<T>(Func<T> create) where T : class
        {
            if (create == null) throw new ArgumentNullException(nameof(create));
            if (_online.Count > 0) throw new InvalidOperationException("a temp part is added after players entered; add it in the module's constructor.");
            _temps.Add(() => create() ?? throw new InvalidOperationException("the temp part's create returned null"));
            return new TempPart<T>(_temps.Count - 1);
        }

        /// <summary>按登记的先后解析存储里的每一份，没有的用默认值。解析不了时打 [Store] 错误、抛异常（数据不动，不悄悄换成默认值）。</summary>
        IMessage[] ParseSaves(PlayerRecord record)
        {
            var saves = new IMessage[_saves.Count];
            for (int i = 0; i < _saves.Count; i++)
            {
                var entry = _saves[i];
                if (!record.Modules.TryGetValue(entry.Name, out var data))
                {
                    saves[i] = entry.Create();
                    continue;
                }
                try
                {
                    saves[i] = entry.Parse(data);
                }
                catch (Exception e)
                {
                    _log.Error($"[Store] {record}: the saved data of module '{entry.Name}' ({data.Length} bytes) cannot be read, so the player cannot enter; the data is left as it is: {e.Message}");
                    throw new InvalidOperationException($"{record}: the saved data of module '{entry.Name}' cannot be read", e);
                }
            }
            if (record.Modules.Count > 0)
                foreach (string name in record.Modules.Keys)
                    if (!IsRegistered(name) && _reportedUnknown.Add(name))
                        _log.Info($"[Store] {record} has saved data of module '{name}', which no module adds; it is kept as it is (reported once per module name)");
            return saves;
        }

        bool IsRegistered(string name)
        {
            foreach (var entry in _saves)
                if (entry.Name == name) return true;
            return false;
        }

        object[] NewTemps()
        {
            var temps = new object[_temps.Count];
            for (int i = 0; i < temps.Length; i++) temps[i] = _temps[i]();
            return temps;
        }

        // ---- 保存（IRequestJournal） ----

        /// <summary>框架的字段、去重的记录和变了的模块（序列化后和存储里的不一样）一次保存。</summary>
        public void Commit(Session session, uint requestId)
        {
            var state = Of(session);
            if (state == null) return; // 没登录：只有内存里的去重
            var record = state.Record;
            record.DedupSessionId = session.Id;
            record.DedupLastRequestId = session.LastRequestId;
            record.DedupReplies = session.SaveReplies();
            _changed.Clear();
            for (int i = 0; i < _saves.Count; i++)
            {
                string name = _saves[i].Name;
                byte[] data = state.Saves[i].ToByteArray();
                if (record.Modules.TryGetValue(name, out var stored) && stored.AsSpan().SequenceEqual(data)) continue;
                record.Modules[name] = data; // 保存失败时 Rollback 整个换成从存储重新读的
                _changed.Add(name);
            }
            _store.Save(record, _changed);
            state.JustEntered = false;
            state.ClearUndo();
        }

        public void Rollback(Session session)
        {
            var state = Of(session);
            if (state == null) return;
            if (state.JustEntered)
            {
                // 登录那次就没存上：撤销登录
                state.ClearUndo();
                session.Items.Remove(SessionKey);
                if (_online.TryGetValue(state.Record.Id, out var online) && online == state) _online.Remove(state.Record.Id);
                session.PlayerId = 0;
                return;
            }
            state.Undo();
            // 丢掉内存里没存上的改动（各模块的存档也重新解析）。读不了（抛异常、存储里没有了）时业务核心踢掉这个会话
            var record = _store.Load(state.Record.Id) ?? throw new InvalidOperationException($"{state.Record} is no longer in the store");
            state.Saves = ParseSaves(record);
            state.Record = record;
        }

        // ---- 恢复会话 ----

        Session Restore(string sessionId, long playerId)
        {
            // 读库、解析出错时接住（GameLogic 调这里时不接异常）：客户端马上收到"会话过期"，不用等超时
            PlayerRecord record;
            IMessage[] saves;
            try
            {
                record = _store.Load(playerId);
                if (record == null || record.DedupSessionId != sessionId)
                {
                    _log.Info($"[Net] cannot restore session {sessionId.Substring(0, 8)} of player {playerId}: {(record == null ? "no such player" : "the player logged in again since")}");
                    return null;
                }
                if (_online.ContainsKey(playerId))
                {
                    _log.Info($"[Net] cannot restore session {sessionId.Substring(0, 8)}: player {playerId} is online in another session");
                    return null;
                }
                saves = ParseSaves(record);
            }
            catch (Exception e)
            {
                _log.Error($"[Net] cannot restore session {sessionId.Substring(0, 8)} of player {playerId}: reading the player failed: {e.Message}");
                return null;
            }
            var session = _logic.CreateSession(sessionId);
            session.LoadReplies(record.DedupLastRequestId, record.DedupReplies, _logic.Options.ReplyCacheSize);
            var state = new PlayerState(record, session, saves, NewTemps());
            session.Items[SessionKey] = state;
            _online[playerId] = state;
            return session;
        }

        /// <summary>给这个会话推一次全量（带原因）。组装失败时这次不推（推半份会把客户端那个模块清成默认值），客户端留着原来的。</summary>
        void PushSync(Session session, PlayerSyncReason reason, string when)
        {
            var state = Of(session);
            if (state == null) return;
            PlayerData data;
            try
            {
                data = DataOf(state, false);
            }
            catch (Exception e)
            {
                _log.Error($"[Net] {state.Record}: could not build the player data for the full sync {when} (session {session}); not pushed: {e}");
                return;
            }
            _logic.Push(session, new PlayerSync { Player = data, Reason = reason });
        }

        /// <summary>
        /// 到了切换时刻、业务时间被拨过：给登录着、连着的玩家各推一次全量。某个玩家组装失败就这次不推他（不补推：组装失败是要修的 bug，
        /// 他重连、重新登录时照常拿到全量）；常见的是一个模块对所有人都出错，所以只有第一个带堆栈打出来，后面的只计数，最后一行汇总
        /// （每人一条带堆栈的错误在人多时会卡住逻辑线程）。
        /// </summary>
        void OnTimeSwitched(TimeSwitchCause cause, string why)
        {
            var reason = cause == TimeSwitchCause.DevCommand ? PlayerSyncReason.DevTime : PlayerSyncReason.TimeSwitch;
            int pushed = 0, failed = 0;
            foreach (var state in _online.Values)
            {
                if (!state.Session.IsConnected) continue; // 恢复会话时本来就推全量
                PlayerData data;
                try
                {
                    data = DataOf(state, false);
                }
                catch (Exception e)
                {
                    if (failed++ == 0) _log.Error($"[Time] {state.Record}: could not build the player data for the full sync ({why}); not pushed: {e}");
                    continue;
                }
                _logic.Push(state.Session, new PlayerSync { Player = data, Reason = reason });
                pushed++;
            }
            if (failed == 0) _log.Info($"[Time] {why}: pushed the full sync to {pushed} player(s)");
            else _log.Error($"[Time] {why}: pushed the full sync to {pushed} player(s); {failed} player(s) not pushed because building their player data failed (the first one is logged above with its stack)");
        }

        void OnRemoved(Session session)
        {
            var state = Of(session);
            if (state != null && _online.TryGetValue(state.Record.Id, out var online) && online == state) _online.Remove(state.Record.Id);
        }

        // ---- 玩家数据（转成协议） ----

        /// <summary>
        /// 业务模块登记自己那份玩家数据：登录回复、恢复会话后的全量同步里带上（PlayerData.modules，按消息编号放，
        /// 客户端按编号分发给收它的模块）。T 要写 msg_id，一种只能登记一次——不对就抛异常（服务器起不来）。在模块的构造函数里登记。
        /// 登记了的每次都要放：part 返回 null 当成错（客户端收不到会把那个模块清成默认值）。
        /// </summary>
        public void AddDataPart<T>(Func<PlayerState, T> part) where T : class, IMessage
        {
            if (part == null) throw new ArgumentNullException(nameof(part));
            PlayerDataParts.IdOf(typeof(T)); // 没写 msg_id 抛异常
            foreach (var existing in _parts)
                if (existing.Type == typeof(T)) throw new InvalidOperationException($"{typeof(T).Name} is already added as a part of the player data; each part has one module.");
            _parts.Add((typeof(T), state => part(state)));
        }

        /// <summary>
        /// 这个玩家的玩家数据：玩家本身的字段，加上各模块登记的那份（按登记的先后）。某个模块抛异常、返回 null 时抛异常
        /// （登录时照"处理函数抛异常"走：回 SERVER_ERROR，这时还没登记登录、别处的旧会话没被踢）。
        /// </summary>
        public PlayerData DataOf(PlayerState state, bool isNew)
        {
            if (state == null) throw new ArgumentNullException(nameof(state));
            var record = state.Record;
            var data = new PlayerData
            {
                PlayerId = record.Id,
                Account = record.Account ?? "",
                Name = record.Name ?? "",
                LoginCount = record.LoginCount,
                IsNewPlayer = isNew,
            };
            foreach (var (type, part) in _parts)
            {
                var message = part(state) ?? throw new InvalidOperationException($"The {type.Name} part of {record}'s player data is null (a module that adds a part must always fill it)");
                PlayerDataParts.Put(data, message);
            }
            return data;
        }
    }
}
