using System;
using System.Collections.Generic;
using System.Linq;

namespace JunoFramework.Server.Logic.Login.Sdk
{
    /// <summary>一个 SDK 账号：账号名、密码哈希。Id 就是给游戏的 userId。</summary>
    public sealed class SdkAccountRecord
    {
        public long Id;
        public string Account;
        public string PasswordHash;
        public long CreatedAtMs;

        public SdkAccountRecord Clone() => (SdkAccountRecord)MemberwiseClone();

        public override string ToString() => $"SDK account {Id} ({Account})";
    }

    /// <summary>一个发出去的长期令牌（SDK 自己存着，自动登录用）：只存哈希（SHA-256），哪个账号的，什么时候过期（Unix 毫秒）。</summary>
    public sealed class SdkTokenRecord
    {
        public string TokenHash;
        public long AccountId;
        public long ExpiresAtMs;

        public SdkTokenRecord Clone() => (SdkTokenRecord)MemberwiseClone();
    }

    /// <summary>一张发出去的票据（给游戏登录用一次，几分钟内有效）：只存哈希（SHA-256），哪个账号的，什么时候过期（Unix 毫秒）。</summary>
    public sealed class SdkTicketRecord
    {
        public string TicketHash;
        public long AccountId;
        public long ExpiresAtMs;

        public SdkTicketRecord Clone() => (SdkTicketRecord)MemberwiseClone();
    }

    /// <summary>新建 SDK 账号时账号名已经有了（ISdkAccountStore.Create 抛）。</summary>
    public sealed class SdkAccountNameTakenException : Exception
    {
        public SdkAccountNameTakenException(string account, Exception inner = null)
            : base($"SDK account '{account}' already exists", inner)
        {
        }
    }

    /// <summary>
    /// SDK 账号的存储（宿主用 SQLite 实现，独立的数据库文件）。
    /// **要线程安全**：SDK 的 HTTP 请求在请求线程上并发调用，游戏登录的验证在逻辑线程上调用。读出来的是副本。
    /// </summary>
    public interface ISdkAccountStore
    {
        /// <summary>按账号名找（找不到返回 null）。</summary>
        SdkAccountRecord FindByAccount(string account);

        /// <summary>按编号读（找不到返回 null）。</summary>
        SdkAccountRecord Load(long id);

        /// <summary>新建（填好 Id 后返回）。账号名已经存在时抛 SdkAccountNameTakenException。</summary>
        SdkAccountRecord Create(SdkAccountRecord record);

        /// <summary>删掉账号和它所有的令牌、票据。返回有没有删。</summary>
        bool Delete(long id);

        /// <summary>
        /// 发令牌，一步完成（要么全写上，要么什么都没变）：replacedTokenHash 不是 null 时先删掉这个旧令牌（刷新），再写新令牌和票据。
        /// 旧令牌已经不在了（两个请求同时用同一个令牌刷新，另一个先删了）时什么都不写，返回 false。
        /// </summary>
        bool IssueTokens(string replacedTokenHash, SdkTokenRecord token, SdkTicketRecord ticket);

        /// <summary>按令牌哈希找（找不到返回 null；过期的也返回，由调用方判断）。</summary>
        SdkTokenRecord FindToken(string tokenHash);

        /// <summary>删掉一个令牌（登出）。返回有没有删。</summary>
        bool DeleteToken(string tokenHash);

        /// <summary>取走一张票据：删掉并返回它（找不到返回 null；过期的也返回，由调用方判断）。同一张票据只有一次能取到。</summary>
        SdkTicketRecord TakeTicket(string ticketHash);

        /// <summary>删掉所有在 nowMs 之前过期的令牌和票据，返回删了几个。</summary>
        int DeleteExpired(long nowMs);
    }

    /// <summary>放在内存里的存储（测试用；加锁，线程安全）。</summary>
    public sealed class MemorySdkAccountStore : ISdkAccountStore
    {
        readonly object _lock = new object();
        readonly Dictionary<long, SdkAccountRecord> _accounts = new Dictionary<long, SdkAccountRecord>();
        readonly Dictionary<string, SdkTokenRecord> _tokens = new Dictionary<string, SdkTokenRecord>(StringComparer.Ordinal);
        readonly Dictionary<string, SdkTicketRecord> _tickets = new Dictionary<string, SdkTicketRecord>(StringComparer.Ordinal);
        long _nextId = 10000;

        public int TokenCount
        {
            get
            {
                lock (_lock) return _tokens.Count;
            }
        }

        public int TicketCount
        {
            get
            {
                lock (_lock) return _tickets.Count;
            }
        }

        public SdkAccountRecord FindByAccount(string account)
        {
            lock (_lock)
                return _accounts.Values.FirstOrDefault(a => string.Equals(a.Account, account, StringComparison.Ordinal))?.Clone();
        }

        public SdkAccountRecord Load(long id)
        {
            lock (_lock) return _accounts.TryGetValue(id, out var record) ? record.Clone() : null;
        }

        public SdkAccountRecord Create(SdkAccountRecord record)
        {
            lock (_lock)
            {
                if (_accounts.Values.Any(a => string.Equals(a.Account, record.Account, StringComparison.Ordinal)))
                    throw new SdkAccountNameTakenException(record.Account);
                var copy = record.Clone();
                copy.Id = ++_nextId;
                _accounts.Add(copy.Id, copy);
                record.Id = copy.Id;
                return record;
            }
        }

        public bool Delete(long id)
        {
            lock (_lock)
            {
                foreach (var hash in _tokens.Values.Where(t => t.AccountId == id).Select(t => t.TokenHash).ToList()) _tokens.Remove(hash);
                foreach (var hash in _tickets.Values.Where(t => t.AccountId == id).Select(t => t.TicketHash).ToList()) _tickets.Remove(hash);
                return _accounts.Remove(id);
            }
        }

        public bool IssueTokens(string replacedTokenHash, SdkTokenRecord token, SdkTicketRecord ticket)
        {
            lock (_lock)
            {
                if (replacedTokenHash != null && !_tokens.Remove(replacedTokenHash)) return false;
                _tokens[token.TokenHash] = token.Clone();
                _tickets[ticket.TicketHash] = ticket.Clone();
                return true;
            }
        }

        public SdkTokenRecord FindToken(string tokenHash)
        {
            lock (_lock) return _tokens.TryGetValue(tokenHash, out var token) ? token.Clone() : null;
        }

        public bool DeleteToken(string tokenHash)
        {
            lock (_lock) return _tokens.Remove(tokenHash);
        }

        public SdkTicketRecord TakeTicket(string ticketHash)
        {
            lock (_lock)
            {
                if (!_tickets.TryGetValue(ticketHash, out var ticket)) return null;
                _tickets.Remove(ticketHash);
                return ticket.Clone();
            }
        }

        public int DeleteExpired(long nowMs)
        {
            lock (_lock)
            {
                var tokens = _tokens.Values.Where(t => t.ExpiresAtMs <= nowMs).Select(t => t.TokenHash).ToList();
                foreach (var hash in tokens) _tokens.Remove(hash);
                var tickets = _tickets.Values.Where(t => t.ExpiresAtMs <= nowMs).Select(t => t.TicketHash).ToList();
                foreach (var hash in tickets) _tickets.Remove(hash);
                return tokens.Count + tickets.Count;
            }
        }
    }
}
