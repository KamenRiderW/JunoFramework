using System;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Core.Events;
using JunoFramework.Game.Contracts;
using JunoFramework.Game.Net;
using JunoFramework.Game.Tables;
using JunoFramework.Protocol.Login;
using JunoFramework.Protocol.Net;
using JunoFramework.Protocol.Player;
using static JunoFramework.Game.Async.Delay;

namespace JunoFramework.Game.Login
{
    /// <summary>
    /// 登录服务的实现：把登录请求经连接发给游戏服务器，回复翻译成登录成功或失败的事件。
    /// 登录服务（ILoginService）的真实现：通过 IProtocolConnection（GameConnection 实现）发登录请求（没连着时自动连），
    /// 服务器的回复翻译成原来的事件 Post 到 EventBus（EnterGameEvent / LoginFailedEvent），登录场景的代码不用改。
    /// - 失败原因：服务器回的（账号或密码不合规则、密码错、SDK 凭证不对、服务器拒绝）；连不上（NetworkError）；要更新（NeedUpdate）；
    ///   服务器维护中（ServerMaintenance：连接被踢、原因维护，含服务器还没更新到这个客户端的协议版本）；
    ///   TimeoutSeconds 内没有结果（Timeout，这时断开连接，排着的请求不要了）。
    /// - 表格数据版本（GameTables.DataVersion）：请求带客户端的，回复带服务器的；对不上时打一条 [Login] 警告，
    ///   照常进游戏（客户端和服务器的表格要一起发）。
    /// - IsLoggingIn：请求发出到结果事件分发之前那一刻（结果已经收到、排在事件队列里的也算登录中，
    ///   这一帧里 SDK 切了账号，登录场景不会在这条已经登录的连接上再登一次）。处理函数里看到的是 false。同一时刻最多一个结果排着。日志打 [Login]。仅限主线程。
    /// - 服务器带下来的玩家数据交给 PlayerDataFeed，按模块分发给登记的游戏层服务（第 22 项）：登录成功时在 EnterGameEvent
    ///   分发之前那一刻、服务器推的全量同步（PlayerSync：断线恢复后、到了换天这类切换时刻等）在 PlayerSyncedEvent 分发之前那一刻（EventBus.PostIf 的 beforeDispatch），
    ///   处理函数看到的已经是各服务的新状态。PlayerInfo 只带玩家本身的数据（编号、账号、名字、登录次数）。
    /// - 收到以后、分发之前会话结束了（GameConnection.SessionEpoch 变了：回过登录界面、被踢……）：数据不交出去；
    ///  全量同步的事件作废，登录成功改报一个登录失败，原因按那次连接结束算（ReasonFor：要更新、维护中，其余是连不上）。
    /// </summary>
    public sealed class NetLoginService : ILoginService
    {
        readonly IProtocolConnection _connection;
        readonly EventBus _events;
        readonly PlayerDataFeed _playerData;
        uint _requestId;               // 在等回复的登录请求（0 = 没有）
        bool _resultQueued;            // 结果已经排进事件队列、还没分发
        ConnectionEndedEvent _lastEnded; // 最近一次连接结束（作废的登录成功按它报原因）
        int _lastEndedEpoch = -1;      // 它发生时（结束之后）的会话代数
        int _attempt;

        /// <param name="playerData">登录成功、全量同步时把服务器带下来的玩家数据交给它（按模块分发给登记的游戏层服务）；null = 自己建一份没人登记的。</param>
        public NetLoginService(IProtocolConnection connection, EventBus events, float timeoutSeconds, PlayerDataFeed playerData = null)
        {
            _connection = connection ?? throw new ArgumentNullException(nameof(connection));
            _events = events ?? throw new ArgumentNullException(nameof(events));
            _playerData = playerData ?? new PlayerDataFeed();
            TimeoutSeconds = timeoutSeconds;
            connection.On<LoginReply>(OnReply);
            connection.On<RequestError>(OnRequestError);
            connection.On<PlayerSync>(OnPlayerSync);
            events.Subscribe<ConnectionEndedEvent>(OnConnectionEnded);
        }

        /// <summary>上一次登录成功时服务器报的表格数据版本（没登录成功过时为 null）。</summary>
        public string ServerTablesVersion { get; private set; }

        /// <summary>等登录结果最多多少秒（真实时间；含连接服务器的时间）。</summary>
        public float TimeoutSeconds { get; set; }

        public bool IsLoggingIn => _requestId != 0 || _resultQueued;

        public bool Login(string account, string password)
        {
            if (IsLoggingIn) return false;
            account = account?.Trim() ?? "";
            Start($"account '{account}'", new PasswordLogin { Account = account, Password = password ?? "", TablesVersion = GameTables.DataVersion });
            return true;
        }

        public bool LoginWithSdk(SdkCredential credential)
        {
            if (credential == null) throw new ArgumentNullException(nameof(credential));
            if (IsLoggingIn) return false;
            Start($"SDK {credential}", new SdkLogin { Channel = credential.Channel, UserId = credential.UserId, Token = credential.Token, TablesVersion = GameTables.DataVersion });
            return true;
        }

        void Start(string what, Google.Protobuf.IMessage request)
        {
            _requestId = _connection.Send(request);
            int attempt = ++_attempt;
            GameLog.Info($"[Login] Login request #{_requestId} sent ({what}) to {_connection.Url}.");
            TimeoutAsync(attempt, _requestId).Forget();
        }

        async UniTaskVoid TimeoutAsync(int attempt, uint requestId)
        {
            await DelayOrNextFrame(TimeoutSeconds);
            if (attempt != _attempt || _requestId != requestId) return;
            GameLog.Warn($"[Login] No login result within {TimeoutSeconds:0.##} s; closing the connection.");
            Fail(new LoginFailedEvent(LoginFailureReason.Timeout, $"No response within {TimeoutSeconds:0.##} s ({_connection.LastError ?? "no error"})."));
            _connection.Close(); // 没登录上：连接不要了，排着的请求也不要了（下次登录重新连）
        }

        void OnReply(LoginReply reply, uint requestId)
        {
            if (requestId == 0 || requestId != _requestId) return;
            if (reply.Result == LoginResult.Ok && reply.Player != null)
            {
                var player = ToPlayerInfo(reply.Player);
                GameLog.Info($"[Login] Login succeeded: {player}.");
                ServerTablesVersion = reply.TablesVersion ?? "";
                if (ServerTablesVersion != GameTables.DataVersion)
                    GameLog.Warn($"[Login] Table data version differs: this client has '{GameTables.DataVersion}', the server has '{ServerTablesVersion}' " +
                                 "(Version.TbVersion; the client's and the server's tables should be released together).");
                Succeed(new EnterGameEvent(player), reply.Player, _connection.SessionEpoch);
                return;
            }
            var reason = reply.Result switch
            {
                LoginResult.InvalidInput => LoginFailureReason.InvalidInput,
                LoginResult.WrongPassword => LoginFailureReason.WrongPassword,
                LoginResult.InvalidSdkToken => LoginFailureReason.InvalidSdkToken,
                _ => LoginFailureReason.ServerRejected,
            };
            GameLog.Info($"[Login] Login failed: {reason}, {reply.Message}");
            Fail(new LoginFailedEvent(reason, reply.Message));
        }

        void OnPlayerSync(PlayerSync sync, uint requestId)
        {
            var data = sync.Player;
            if (data == null) return;
            var reason = ToReason(sync.Reason);
            GameLog.Info($"[Login] Full sync from the server (player {data.PlayerId}, {reason}).");
            int epoch = _connection.SessionEpoch;
            _events.PostIf(new PlayerSyncedEvent(data.PlayerId.ToString(), reason), () =>
            {
                if (epoch != _connection.SessionEpoch)
                {
                    GameLog.Info($"[Login] The full sync of player {data.PlayerId} ({reason}) arrived for a session that has ended; dropped.");
                    return false;
                }
                _playerData.Publish(data, PlayerDataSource.Sync, reason);
                return true;
            });
        }

        static FullSyncReason ToReason(JunoFramework.Protocol.Player.PlayerSyncReason reason) => reason switch
        {
            JunoFramework.Protocol.Player.PlayerSyncReason.Resumed => FullSyncReason.Resumed,
            JunoFramework.Protocol.Player.PlayerSyncReason.Replayed => FullSyncReason.Replayed,
            JunoFramework.Protocol.Player.PlayerSyncReason.TimeSwitch => FullSyncReason.TimeSwitch,
            JunoFramework.Protocol.Player.PlayerSyncReason.DevTime => FullSyncReason.DevTime,
            _ => FullSyncReason.Unknown,
        };

        void OnRequestError(RequestError error, uint requestId)
        {
            if (requestId == 0 || requestId != _requestId) return;
            var reason = error.Code == RequestErrorCode.ConnectionLost ? LoginFailureReason.NetworkError : LoginFailureReason.ServerRejected;
            GameLog.Info($"[Login] Login failed: {reason} ({error.Code}: {error.Message})");
            Fail(new LoginFailedEvent(reason, $"{error.Code}: {error.Message}"));
        }

        void OnConnectionEnded(ConnectionEndedEvent e)
        {
            // 连接在 Close / EndSession 一开头就把会话代数加一，之后才同步发这个事件：记下的代数就是结束之后的（作废的登录成功按它报原因）。
            _lastEnded = e;
            _lastEndedEpoch = _connection.SessionEpoch;
            // 连接结束的事件比"请求失败"先到：要更新、服务器维护时按它们报，其他的等请求失败（CONNECTION_LOST）按连不上报。
            // 只看在等回复的请求（_requestId），不看 IsLoggingIn：结果已经排着时再报一次失败，就成了两个结果。
            if (_requestId == 0) return;
            var reason = ReasonFor(e);
            if (reason == LoginFailureReason.NetworkError) return;
            GameLog.Info($"[Login] Login failed: {reason} ({e}).");
            Fail(new LoginFailedEvent(reason, e.ToString()));
        }

        /// <summary>
        /// 连接结束时登录按什么失败（纯函数）：要更新 → NeedUpdate；被踢、原因是维护 → ServerMaintenance；
        /// 其余（自己关的、被踢的其他原因、过期、连不上、null）→ NetworkError。
        /// </summary>
        public static LoginFailureReason ReasonFor(ConnectionEndedEvent e)
        {
            if (e == null) return LoginFailureReason.NetworkError;
            if (e.Reason == ConnectionEndReason.NeedUpdate) return LoginFailureReason.NeedUpdate;
            if (e.Reason == ConnectionEndReason.Kicked && e.KickReason == ConnectionKickReason.ServerMaintenance) return LoginFailureReason.ServerMaintenance;
            return LoginFailureReason.NetworkError;
        }

        /// <summary>登录成功：结果排进队列（分发之前那一刻交数据；发请求的那一次会话已经结束就作废、改报失败）。</summary>
        void Succeed(EnterGameEvent enter, PlayerData data, int epoch)
        {
            BeginResult();
            _events.PostIf(enter, () =>
            {
                _resultQueued = false;
                if (epoch != _connection.SessionEpoch)
                {
                    var reason = _lastEndedEpoch == _connection.SessionEpoch ? ReasonFor(_lastEnded) : LoginFailureReason.NetworkError;
                    GameLog.Info($"[Login] Logged in as {enter.Player}, but the connection's session ended before the result was handled; reported as {reason}.");
                    _events.Publish(new LoginFailedEvent(reason, "The connection ended before the login result was handled."));
                    return false;
                }
                _playerData.Publish(data, PlayerDataSource.Login, FullSyncReason.None);
                return true;
            });
        }

        /// <summary>登录失败：结果排进队列（分发之前那一刻 IsLoggingIn 变回 false）。</summary>
        void Fail(LoginFailedEvent failed)
        {
            BeginResult();
            _events.Post(failed, () => _resultQueued = false);
        }

        void BeginResult()
        {
            if (_resultQueued) GameLog.Error("[Login] A login result was queued while another one had not been dispatched yet (there should be only one at a time).");
            _requestId = 0;
            _attempt++;
            _resultQueued = true;
        }

        public static PlayerInfo ToPlayerInfo(PlayerData data) =>
            new PlayerInfo(data.PlayerId.ToString(), data.Account, data.Name, data.LoginCount, data.IsNewPlayer);
    }
}
