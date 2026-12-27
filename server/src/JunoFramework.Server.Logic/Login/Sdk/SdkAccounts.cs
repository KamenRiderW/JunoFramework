using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using JunoFramework.Server.Logic.Players;
using JunoFramework.Shared;

namespace JunoFramework.Server.Logic.Login.Sdk
{
    /// <summary>
    /// 验证游戏登录用的凭证（SdkLogin.token；可能是一次性的票据，验证时会用掉）。游戏登录时由登录模块按渠道（SdkLogin.channel）选一个调。
    /// 一个渠道一个实现：本项目自己的 SDK 是 SdkAccounts（验证并用掉它发的票据）；开发模式的假 SDK 是登录模块自己装的；
    /// 换真渠道时写一个向渠道服务器发验证请求（HTTP）的实现，放在宿主里（ServerModules 的 sdkVerifiers）。
    /// **VerifyAsync 在逻辑线程上调，只发起、不等**（登录模块用 RequestContext.ReplyAfter 等它的结果）：
    /// HTTP 用异步的写法，要算的、读库的放到线程池上；返回的 Task 在别的线程上完成没关系。到时限（GameServer:ExternalWaitSeconds）
    /// 或者会话没了时 ct 取消。抛异常、超时都按"渠道验证不可用"回 REJECTED（玩家看到"服务器拒绝了登录，请稍后再试"）。
    /// </summary>
    public interface ISdkTokenVerifier
    {
        /// <summary>这个验证器管的渠道（SdkLogin.channel）。</summary>
        string Channel { get; }

        /// <summary>凭证是不是这个 userId 的、还有效。不通过时结果里写原因（给开发者看，不含凭证本身）。</summary>
        Task<SdkVerifyResult> VerifyAsync(string userId, string token, CancellationToken ct);
    }

    /// <summary>SDK 凭证的验证结果：通过，或者不通过和原因（给开发者看，不含凭证本身）。</summary>
    public sealed class SdkVerifyResult
    {
        SdkVerifyResult(bool accepted, string reason)
        {
            Accepted = accepted;
            Reason = reason;
        }

        public bool Accepted { get; }

        /// <summary>不通过的原因；通过时为 null。</summary>
        public string Reason { get; }

        public static SdkVerifyResult Accept() => new SdkVerifyResult(true, null);

        public static SdkVerifyResult Reject(string reason) => new SdkVerifyResult(false, string.IsNullOrEmpty(reason) ? "no reason given" : reason);

        public override string ToString() => Accepted ? "accepted" : $"rejected ({Reason})";
    }

    /// <summary>SDK 账号接口的失败原因。HTTP 回复里是 snake_case 的错误码（宿主转换）。</summary>
    public enum SdkError
    {
        None,
        InvalidInput,
        NameTaken,
        WrongPassword,
        TokenInvalid,
    }

    /// <summary>注册、登录、刷新、登出的结果。成功时有 userId、长期令牌和它的过期时间、给游戏登录用的票据（登出只有 Ok）。</summary>
    public sealed class SdkAuthResult
    {
        public SdkError Error;
        public string UserId;

        /// <summary>长期令牌：SDK 自己存着，自动登录时拿它换新的（Refresh）。不交给游戏。</summary>
        public string Token;

        public long ExpiresAtMs;

        /// <summary>票据：交给游戏，游戏登录时发给游戏服务器验证一次（用掉就作废，没用的 ticketSeconds 秒后过期）。</summary>
        public string Ticket;

        /// <summary>给开发者看的说明。</summary>
        public string Message;

        public bool Ok => Error == SdkError.None;
    }

    /// <summary>
    /// SDK 账号服务：本项目自己写的"渠道 SDK"的服务器那一半——SDK 自己的账号注册、登录、令牌的刷新和吊销，
    /// 以及给游戏登录用的票据的验证。真项目里这是渠道方的服务器，游戏服务器只做"拿凭证去验证"那一步；这里为了少开一个进程放在游戏服务器里，
    /// 但和游戏状态无关：
    /// - 不在逻辑线程上：宿主的 HTTP 请求直接在请求线程上调（密码哈希不拖慢游戏消息）。本类没有可变状态，线程安全靠存储（ISdkAccountStore 线程安全）。
    /// - 游戏登录时逻辑线程调 VerifyAsync，验证（取走票据、读账号，两次按主键的操作）放到线程池上做，逻辑线程不碰 SDK 的库。
    ///   SDK 账号服务只在服务器进程里（以后的单机版没有它），所以可以用线程池。
    /// 账号名规则和游戏一样（AccountName），密码 1–64 个字符、PBKDF2。
    /// 两种凭证（都是随机 32 字节，库里只存 SHA-256）：
    /// - **长期令牌**：SDK 自己存着，自动登录时换新的（旧的作废、有效期重新算），有效期 tokenDays 天；一个账号可以同时有几个（几台设备）。不交给游戏。
    /// - **票据**：注册、登录、刷新时和令牌一起发，SDK 交给游戏，游戏登录时游戏服务器验证一次就作废；没用的 ticketSeconds 秒后过期。
    ///   和真渠道一样：游戏那边只经手一次性的短期凭证。
    /// 发令牌和票据一步完成（ISdkAccountStore.IssueTokens）；顺手清掉过期的令牌和票据，清理出错只打日志。
    /// userId 是 SDK 账号的数字编号（字符串）；游戏里这个玩家的账号是 "junoframework:userId"（GameAccount）。日志打 [Sdk]。
    /// </summary>
    public sealed class SdkAccounts : ISdkTokenVerifier
    {
        public const string ChannelName = "junoframework";
        public const int MaxPasswordLength = 64;
        const int SecretBytes = 32;

        readonly ISdkAccountStore _store;
        readonly IClock _clock;
        readonly ILogicLog _log;
        readonly PasswordHasher _hasher;
        readonly long _tokenLifetimeMs;
        readonly long _ticketLifetimeMs;

        /// <param name="tokenDays">长期令牌的有效期（天）。</param>
        /// <param name="ticketSeconds">票据的有效期（秒）。</param>
        public SdkAccounts(ISdkAccountStore store, IClock clock, ILogicLog log, int tokenDays, int ticketSeconds,
            int passwordIterations = PasswordHasher.DefaultIterations)
        {
            if (tokenDays < 1) throw new ArgumentOutOfRangeException(nameof(tokenDays));
            if (ticketSeconds < 1) throw new ArgumentOutOfRangeException(nameof(ticketSeconds));
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _clock = clock;
            _log = log;
            _hasher = new PasswordHasher(passwordIterations);
            _tokenLifetimeMs = tokenDays * 24L * 3600_000L;
            _ticketLifetimeMs = ticketSeconds * 1000L;
        }

        public string Channel => ChannelName;

        public ISdkAccountStore Store => _store;

        /// <summary>这个 SDK 账号在游戏里的账号名。</summary>
        public static string GameAccount(string userId) => $"{ChannelName}:{userId}";

        public SdkAuthResult Register(string account, string password)
        {
            account = (account ?? "").Trim();
            if (!Valid(account, password, out var invalid)) return invalid;
            if (_store.FindByAccount(account) != null) return Fail(SdkError.NameTaken, $"account '{account}' is taken");
            var record = new SdkAccountRecord { Account = account, PasswordHash = _hasher.Hash(password), CreatedAtMs = _clock.NowMs };
            try
            {
                _store.Create(record);
            }
            catch (SdkAccountNameTakenException)
            {
                return Fail(SdkError.NameTaken, $"account '{account}' is taken"); // 两个请求同时注册同一个名字
            }
            _log.Info($"[Sdk] registered {record}");
            return Issue(record, null);
        }

        public SdkAuthResult Login(string account, string password)
        {
            account = (account ?? "").Trim();
            if (!Valid(account, password, out var invalid)) return invalid;
            var record = _store.FindByAccount(account);
            // 没有这个账号和密码错回同一种结果：登录接口本身不区分这两种（注册接口会回"名字被占了"，所以挡不住有人试出账号名；防试探要靠限流，见待做）
            if (record == null || !PasswordHasher.Verify(password, record.PasswordHash))
            {
                _log.Info($"[Sdk] login failed for '{account}'");
                return Fail(SdkError.WrongPassword, "wrong account or password");
            }
            return Issue(record, null);
        }

        /// <summary>自动登录：用存着的令牌换一个新的（旧的作废、有效期重新算），同时发一张新票据。</summary>
        public SdkAuthResult Refresh(string token)
        {
            if (!TryFindValidToken(token, out var stored, out var account, out string reason)) return Fail(SdkError.TokenInvalid, reason);
            return Issue(account, stored.TokenHash);
        }

        /// <summary>登出：吊销这个令牌。令牌本来就无效也算成功。</summary>
        public SdkAuthResult Logout(string token)
        {
            if (!string.IsNullOrEmpty(token)) _store.DeleteToken(Hash(token));
            return new SdkAuthResult();
        }

        /// <summary>游戏登录时验证票据（ISdkTokenVerifier）：在线程池上做 Verify。</summary>
        public Task<SdkVerifyResult> VerifyAsync(string userId, string token, CancellationToken ct) =>
            Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                return Verify(userId, token, out string reason) ? SdkVerifyResult.Accept() : SdkVerifyResult.Reject(reason);
            }, ct);

        /// <summary>验证票据：先取走它（不管通过不通过，这张票据都不能再用），再看过期、账号还在、是不是这个 userId 的。长期令牌不认。线程安全。</summary>
        public bool Verify(string userId, string token, out string reason)
        {
            if (string.IsNullOrEmpty(token))
            {
                reason = "no ticket";
                return false;
            }
            var ticket = _store.TakeTicket(Hash(token));
            if (ticket == null)
            {
                reason = "unknown or already used ticket";
                return false;
            }
            if (ticket.ExpiresAtMs <= _clock.NowMs)
            {
                reason = "the ticket has expired";
                return false;
            }
            var account = _store.Load(ticket.AccountId);
            if (account == null)
            {
                reason = "the account no longer exists";
                return false;
            }
            if (account.Id.ToString(CultureInfo.InvariantCulture) != userId)
            {
                reason = "the ticket belongs to another user";
                return false;
            }
            reason = null;
            return true;
        }

        /// <summary>删掉一个 SDK 账号和它的令牌、票据（开发指令用）。返回有没有这个账号；有的话 userId 是它的编号。</summary>
        public bool DeleteAccount(string account, out string userId)
        {
            userId = null;
            var record = _store.FindByAccount(account ?? "");
            if (record == null) return false;
            _store.Delete(record.Id);
            userId = record.Id.ToString(CultureInfo.InvariantCulture);
            _log.Info($"[Sdk] deleted {record}");
            return true;
        }

        bool TryFindValidToken(string token, out SdkTokenRecord stored, out SdkAccountRecord account, out string reason)
        {
            stored = null;
            account = null;
            if (string.IsNullOrEmpty(token))
            {
                reason = "no token";
                return false;
            }
            stored = _store.FindToken(Hash(token));
            if (stored == null)
            {
                reason = "unknown or revoked token";
                return false;
            }
            if (stored.ExpiresAtMs <= _clock.NowMs)
            {
                reason = "the token has expired";
                return false;
            }
            account = _store.Load(stored.AccountId);
            if (account == null)
            {
                reason = "the account no longer exists";
                return false;
            }
            reason = null;
            return true;
        }

        /// <summary>发新令牌和票据（一步完成）；replacedTokenHash 不是 null 时同时作废这个旧令牌，旧令牌已经被别的请求换掉了就回 TokenInvalid。</summary>
        SdkAuthResult Issue(SdkAccountRecord account, string replacedTokenHash)
        {
            long now = _clock.NowMs;
            string token = NewSecret();
            string ticket = NewSecret();
            long expires = now + _tokenLifetimeMs;
            bool issued = _store.IssueTokens(replacedTokenHash,
                new SdkTokenRecord { TokenHash = Hash(token), AccountId = account.Id, ExpiresAtMs = expires },
                new SdkTicketRecord { TicketHash = Hash(ticket), AccountId = account.Id, ExpiresAtMs = now + _ticketLifetimeMs });
            if (!issued) return Fail(SdkError.TokenInvalid, "the token was already used"); // 同一个令牌并发刷新，只有一个成
            CleanUp(now);
            return new SdkAuthResult { UserId = account.Id.ToString(CultureInfo.InvariantCulture), Token = token, ExpiresAtMs = expires, Ticket = ticket };
        }

        /// <summary>顺手清掉过期的令牌和票据（量很小，不另开定时任务）。出错只打日志：不影响这次注册、登录、刷新的结果。</summary>
        void CleanUp(long now)
        {
            try
            {
                _store.DeleteExpired(now);
            }
            catch (Exception e)
            {
                _log.Warn($"[Sdk] cleaning up expired tokens and tickets failed (tried again next time): {e.GetType().Name}: {e.Message}");
            }
        }

        static bool Valid(string account, string password, out SdkAuthResult invalid)
        {
            invalid = null;
            if (!AccountName.IsValid(account))
                invalid = Fail(SdkError.InvalidInput, $"account must be 1-{AccountName.MaxLength} characters: letters, digits and '{AccountName.AllowedSymbols}'");
            else if (string.IsNullOrEmpty(password) || password.Length > MaxPasswordLength)
                invalid = Fail(SdkError.InvalidInput, $"password must be 1-{MaxPasswordLength} characters");
            return invalid == null;
        }

        /// <summary>随机 32 字节，base64url（不带补齐的 =）。</summary>
        static string NewSecret()
        {
            var bytes = new byte[SecretBytes];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        static string Hash(string secret)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(secret));
                var text = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) text.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return text.ToString();
            }
        }

        static SdkAuthResult Fail(SdkError error, string message) => new SdkAuthResult { Error = error, Message = message };
    }
}
