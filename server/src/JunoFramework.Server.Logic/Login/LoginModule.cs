using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using JunoFramework.Protocol.Login;
using JunoFramework.Protocol.Net;
using JunoFramework.Server.Logic.Login.Sdk;
using JunoFramework.Server.Logic.Players;
using JunoFramework.Shared;

namespace JunoFramework.Server.Logic.Login
{
    /// <summary>
    /// 登录：
    /// - 账号密码：账号名规则 AccountName（两边共用），密码 1–64 个字符；第一次用某个账号登录时自动注册（角色名 = 账号），之后校验密码（PBKDF2）。
    /// - SDK：按渠道（SdkLogin.channel）交给装进来的 ISdkTokenVerifier 验证（本项目自己的 SDK 是渠道 "junoframework" 的 SdkAccounts；
    ///   换真渠道时装真渠道的验证器），开发模式、正式模式都认，第一次时建角色 "Player-用户 ID"；开发模式下还认 FakeLoginSdk 的令牌
    ///   （渠道 "fake"、"fake-" 开头，登录模块自己装的验证器），第一次时建角色 "Guest-用户 ID"。游戏里的账号都是 "渠道:用户 ID"（AccountName 不允许冒号，不会和账号密码的账号撞）。
    ///   没有验证器的渠道一律 INVALID_SDK_TOKEN。不通过时回复和日志（[Login]）写原因，不写凭证本身。
    /// - SDK 的验证都等外部结果（RequestContext.ReplyAfter）：验证器抛异常、到时限没结果 → REJECTED（"渠道验证不可用"）。
    ///   同一个账号在等验证时别的连接上又开始了登录：以最后开始的为准，旧的那个验证回来后不进游戏、回 REJECTED（不然过时的结果会把新登录踢掉）。
    /// - 一条连接（会话）只能登录一次；同一个账号在别处登录时旧的被踢（PlayerModule）。
    /// - 表格数据版本（Version.TbVersion）：登录成功的回复带上服务器的；请求里客户端报的和它对不上时打一条警告，照常登录。
    /// - 开发指令：reject-next-login（下一次登录回 REJECTED）、ignore-next-login（下一次登录不回，测客户端的超时）、delete-account 账号（测试清理用）、
    ///   delete-sdk-account SDK 账号名（删掉 SDK 账号和它在游戏里的角色，测试清理用；有 SDK 账号服务时才有）。
    ///   SDK 验证慢、出错、不回用业务核心的 next-external（GameLogic）。
    /// </summary>
    public sealed class LoginModule
    {
        public const int MaxPasswordLength = 64;
        public const string FakeSdkChannel = "fake";
        const string FakeTokenPrefix = "fake-";

        readonly GameLogic _logic;
        readonly PlayerModule _players;
        readonly IPlayerStore _store;
        readonly PasswordHasher _hasher;
        readonly Func<string> _tablesVersion;
        readonly ILogicLog _log;
        readonly Dictionary<string, ISdkTokenVerifier> _sdkVerifiers = new Dictionary<string, ISdkTokenVerifier>(StringComparer.Ordinal);
        readonly SdkAccounts _sdkAccounts;
        // 在等 SDK 验证的登录：账号 → 最后开始的那一次的编号（以最后开始的为准）
        readonly Dictionary<string, long> _latestSdkLogin = new Dictionary<string, long>(StringComparer.Ordinal);
        long _sdkLoginAttempts;
        bool _rejectNext;
        bool _ignoreNext;

        /// <param name="sdkVerifiers">各渠道的验证器（一个渠道一个；渠道名不能重复，也不能是开发用的 "fake"：开发模式下登录模块自己装假 SDK 的）。空的时只认开发模式的假 SDK。</param>
        /// <param name="sdkAccounts">本项目自己的 SDK 账号服务，开发指令 delete-sdk-account 用（null 时没有这条指令）；验证它的票据要另外放进 sdkVerifiers。</param>
        public LoginModule(GameLogic logic, PlayerModule players, Func<string> tablesVersion, ILogicLog log,
            IEnumerable<ISdkTokenVerifier> sdkVerifiers, SdkAccounts sdkAccounts, int passwordIterations = PasswordHasher.DefaultIterations)
        {
            foreach (var verifier in sdkVerifiers ?? Array.Empty<ISdkTokenVerifier>())
            {
                if (verifier == null) throw new ArgumentException("an SDK verifier is null", nameof(sdkVerifiers));
                if (string.IsNullOrEmpty(verifier.Channel) || verifier.Channel == FakeSdkChannel)
                    throw new ArgumentException($"SDK verifier {verifier.GetType().Name} has an invalid channel '{verifier.Channel}'", nameof(sdkVerifiers));
                if (_sdkVerifiers.ContainsKey(verifier.Channel)) throw new ArgumentException($"two SDK verifiers for channel '{verifier.Channel}'", nameof(sdkVerifiers));
                _sdkVerifiers.Add(verifier.Channel, verifier);
            }
            if (logic.Options.DevMode) _sdkVerifiers.Add(FakeSdkChannel, new FakeSdkVerifier());
            _sdkAccounts = sdkAccounts;
            _tablesVersion = tablesVersion;
            _logic = logic;
            _players = players;
            _store = players.Store;
            _hasher = new PasswordHasher(passwordIterations);
            _log = log;
            logic.Handle<PasswordLogin>(OnPasswordLogin);
            logic.Handle<SdkLogin>(OnSdkLogin);
            logic.HandleDev("reject-next-login", (context, args) => Dev(() => _rejectNext = true, "the next login will be rejected"));
            logic.HandleDev("ignore-next-login", (context, args) => Dev(() => _ignoreNext = true, "the next login will not be answered"));
            logic.HandleDev("delete-account", OnDeleteAccount);
            if (sdkAccounts != null) logic.HandleDev("delete-sdk-account", OnDeleteSdkAccount);
        }

        IMessage OnPasswordLogin(RequestContext context, PasswordLogin request)
        {
            string account = (request.Account ?? "").Trim();
            if (Simulated(context, $"account '{account}'", out var simulated)) return simulated;
            if (_players.Of(context.Session) != null) return Fail(LoginResult.Rejected, "this connection is already logged in");
            if (!AccountName.IsValid(account))
                return Fail(LoginResult.InvalidInput, $"account must be 1-{AccountName.MaxLength} characters: letters, digits and '{AccountName.AllowedSymbols}'");
            string password = request.Password ?? "";
            if (password.Length == 0 || password.Length > MaxPasswordLength) return Fail(LoginResult.InvalidInput, $"password must be 1-{MaxPasswordLength} characters");

            var record = _store.FindByAccount(account);
            bool isNew = record == null;
            if (isNew)
            {
                record = _store.Create(new PlayerRecord
                {
                    Account = account,
                    PasswordHash = _hasher.Hash(password),
                    Name = account,
                    CreatedAtMs = context.NowMs,
                });
                _log.Info($"[Login] registered {record}");
            }
            else if (!PasswordHasher.Verify(password, record.PasswordHash))
            {
                _log.Info($"[Login] wrong password for '{account}'");
                return Fail(LoginResult.WrongPassword, $"wrong password for account '{account}'");
            }
            return EnterGame(context, record, isNew, request.TablesVersion);
        }

        IMessage OnSdkLogin(RequestContext context, SdkLogin request)
        {
            if (Simulated(context, $"SDK {request.Channel}:{request.UserId}", out var simulated)) return simulated;
            if (_players.Of(context.Session) != null) return Fail(LoginResult.Rejected, "this connection is already logged in");
            string channel = request.Channel ?? "";
            string userId = request.UserId ?? "";
            string reason = null;
            ISdkTokenVerifier verifier = null;
            if (userId.Length == 0) reason = "no user id";
            else if (!_sdkVerifiers.TryGetValue(channel, out verifier))
                reason = channel == FakeSdkChannel ? "the fake SDK is only accepted in dev mode" : "no verifier for this channel";
            if (verifier == null) return SdkRejected(channel, userId, reason);

            string account = $"{channel}:{userId}";
            long attempt = ++_sdkLoginAttempts;
            _latestSdkLogin[account] = attempt; // 同一个账号之前开始、还在等的登录从此作废
            string token = request.Token ?? "";
            string tablesVersion = request.TablesVersion;
            return context.ReplyAfter(ct => verifier.VerifyAsync(userId, token, ct),
                (done, result) => OnSdkVerified(done, channel, userId, account, attempt, tablesVersion, result));
        }

        IMessage OnSdkVerified(RequestContext context, string channel, string userId, string account, long attempt, string tablesVersion, ExternalResult<SdkVerifyResult> result)
        {
            bool latest = _latestSdkLogin.TryGetValue(account, out long last) && last == attempt;
            if (latest) _latestSdkLogin.Remove(account);
            if (!result.Succeeded)
            {
                string message = $"SDK verification of {channel}:{userId} is unavailable: {result.FailureReason}";
                _log.Warn($"[Login] {message}");
                return Fail(LoginResult.Rejected, message);
            }
            if (!latest)
            {
                string message = $"SDK login of {channel}:{userId} was replaced by a newer login of the same account";
                _log.Info($"[Login] {message}");
                return Fail(LoginResult.Rejected, message);
            }
            var verdict = result.Value ?? SdkVerifyResult.Reject("the verifier returned no result");
            if (!verdict.Accepted) return SdkRejected(channel, userId, verdict.Reason);
            if (_players.Of(context.Session) != null) return Fail(LoginResult.Rejected, "this connection is already logged in");

            var record = _store.FindByAccount(account);
            bool isNew = record == null;
            if (isNew)
            {
                record = _store.Create(new PlayerRecord
                {
                    Account = account,
                    Name = (channel == FakeSdkChannel ? "Guest-" : "Player-") + userId,
                    CreatedAtMs = context.NowMs,
                });
                _log.Info($"[Login] created {record} for an SDK account");
            }
            return EnterGame(context, record, isNew, tablesVersion);
        }

        LoginReply SdkRejected(string channel, string userId, string reason)
        {
            string message = $"SDK credential {channel}:{userId} was not accepted: {reason ?? "no reason given"}";
            _log.Info($"[Login] {message}");
            return Fail(LoginResult.InvalidSdkToken, message);
        }

        IMessage EnterGame(RequestContext context, PlayerRecord record, bool isNew, string clientTablesVersion)
        {
            var player = _players.Enter(context.Session, record, isNew, context.NowMs);
            string tablesVersion = _tablesVersion() ?? "";
            if ((clientTablesVersion ?? "") != tablesVersion)
                _log.Warn($"[Login] {record}: table data version differs: the client has '{clientTablesVersion}', this server has '{tablesVersion}' " +
                          "(Version.TbVersion; the client's and the server's tables should be released together)");
            return new LoginReply { Result = LoginResult.Ok, Player = player, TablesVersion = tablesVersion };
        }

        /// <summary>开发指令模拟的拒绝、不回。</summary>
        bool Simulated(RequestContext context, string what, out IMessage reply)
        {
            reply = null;
            if (_ignoreNext)
            {
                _ignoreNext = false;
                context.NoReply = true;
                _log.Info($"[Login] login of {what} deliberately not answered (dev)");
                return true;
            }
            if (_rejectNext)
            {
                _rejectNext = false;
                reply = Fail(LoginResult.Rejected, "the server is under maintenance (simulated)");
                _log.Info($"[Login] login of {what} rejected (dev)");
                return true;
            }
            return false;
        }

        DevCommandReply OnDeleteAccount(RequestContext context, IList<string> args)
        {
            if (args.Count != 1) return new DevCommandReply { Ok = false, Message = "usage: delete-account <account>" };
            string deleted = DeleteGameAccount(context, args[0]);
            return new DevCommandReply { Ok = true, Message = deleted != null ? $"deleted {deleted}" : $"no account '{args[0]}'" };
        }

        DevCommandReply OnDeleteSdkAccount(RequestContext context, IList<string> args)
        {
            if (args.Count != 1) return new DevCommandReply { Ok = false, Message = "usage: delete-sdk-account <SDK account>" };
            if (!_sdkAccounts.DeleteAccount(args[0], out string userId)) return new DevCommandReply { Ok = true, Message = $"no SDK account '{args[0]}'" };
            string game = DeleteGameAccount(context, SdkAccounts.GameAccount(userId));
            return new DevCommandReply { Ok = true, Message = $"deleted SDK account '{args[0]}' (user {userId}){(game != null ? $" and {game}" : "")}" };
        }

        /// <summary>删掉游戏里的一个账号：在线的踢掉（是发指令的这个会话就退出登录）。返回删掉的玩家（没有这个账号返回 null）。</summary>
        string DeleteGameAccount(RequestContext context, string account)
        {
            var record = _store.FindByAccount(account);
            if (record == null) return null;
            var online = _players.Online(record.Id);
            if (online != null && online.Session == context.Session) _players.Leave(context.Session);
            else if (online != null) _logic.Kick(online.Session, KickReason.ByDeveloper, "account deleted");
            _store.Delete(account);
            return record.ToString();
        }

        static DevCommandReply Dev(Action action, string message)
        {
            action();
            return new DevCommandReply { Ok = true, Message = message };
        }

        static LoginReply Fail(LoginResult result, string message) => new LoginReply { Result = result, Message = message };

        /// <summary>开发模式的假 SDK（客户端 FakeLoginSdk）：令牌 "fake-" 开头就通过，当场有结果（照样走"等外部结果"的路）。</summary>
        sealed class FakeSdkVerifier : ISdkTokenVerifier
        {
            public string Channel => FakeSdkChannel;

            public Task<SdkVerifyResult> VerifyAsync(string userId, string token, CancellationToken ct) =>
                Task.FromResult(token != null && token.StartsWith(FakeTokenPrefix, StringComparison.Ordinal) && token.Length > FakeTokenPrefix.Length
                    ? SdkVerifyResult.Accept()
                    : SdkVerifyResult.Reject("not a fake SDK token"));
        }
    }
}
