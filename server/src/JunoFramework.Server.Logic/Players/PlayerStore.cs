using System;
using System.Collections.Generic;

namespace JunoFramework.Server.Logic.Players
{
    /// <summary>
    /// 一个玩家存下来的数据：框架的字段（账号、密码哈希（SDK 账号没有）、名字、登录次数、建号和最后登录的时间），
    /// 请求去重的记录（最近一个会话号、处理过的最大请求编号、最近的回复），和各业务模块存的那份（Modules：
    /// 模块名 → 模块的存档消息编好的字节，PlayerModule.AddSavePart）。数值和去重的记录在同一次保存里写（IRequestJournal）。
    /// </summary>
    public sealed class PlayerRecord
    {
        public long Id;
        public string Account;
        public string PasswordHash;
        public string Name;
        public int LoginCount;
        public long CreatedAtMs;
        public long LastLoginAtMs;
        public string DedupSessionId;
        public uint DedupLastRequestId;
        public byte[] DedupReplies;

        /// <summary>各业务模块存的那份：模块名 → 存下来的字节（读出来时是存储里的样子；库里有、代码里没登记的模块也在这里，原样留着）。</summary>
        public Dictionary<string, byte[]> Modules = new Dictionary<string, byte[]>(StringComparer.Ordinal);

        public PlayerRecord Clone()
        {
            var copy = (PlayerRecord)MemberwiseClone();
            copy.DedupReplies = DedupReplies == null ? null : (byte[])DedupReplies.Clone();
            copy.Modules = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var pair in Modules) copy.Modules[pair.Key] = (byte[])pair.Value.Clone();
            return copy;
        }

        public override string ToString() => $"player {Id} ({Account})";
    }

    /// <summary>
    /// 玩家数据的存储（业务核心不碰具体的数据库：宿主用 SQLite 实现，测试和以后的单机版用别的）。都在逻辑线程上调用。
    /// 读出来的是副本（连同各模块的那份）：改了要 Save 才算数。
    /// </summary>
    public interface IPlayerStore
    {
        /// <summary>按账号找（找不到返回 null）。</summary>
        PlayerRecord FindByAccount(string account);

        /// <summary>按玩家号读（找不到返回 null）。</summary>
        PlayerRecord Load(long playerId);

        /// <summary>新建（连同带着的模块；填好 Id 后返回）。账号已经存在时抛 InvalidOperationException。</summary>
        PlayerRecord Create(PlayerRecord record);

        /// <summary>
        /// 保存框架的字段（含去重的记录）和 changedModules 列出的那几个模块（record.Modules 里的内容）：**一次写完**，要么都存上，要么都没存上。
        /// 没列出的模块不写。
        /// </summary>
        void Save(PlayerRecord record, IReadOnlyCollection<string> changedModules);

        /// <summary>删掉一个账号（连同各模块的那份；开发指令用）。返回有没有删。</summary>
        bool Delete(string account);
    }

    /// <summary>
    /// 放在内存里的存储（测试用）。保存只写列出的模块（和 SQLite 的一样，漏列了的改动不会被存上）；LastSavedModules 是最近一次保存写了哪些模块。
    /// FailNextSave 让下一次保存失败（测回滚），FailNextLoad 让下一次按玩家号读失败（测撤销失败）。
    /// </summary>
    public sealed class MemoryPlayerStore : IPlayerStore
    {
        readonly Dictionary<long, PlayerRecord> _byId = new Dictionary<long, PlayerRecord>();
        long _nextId = 1000;

        public bool FailNextSave { get; set; }

        public bool FailNextLoad { get; set; }

        public int SaveCount { get; private set; }

        /// <summary>最近一次成功的保存写了哪些模块（按传进来的顺序）。</summary>
        public IReadOnlyList<string> LastSavedModules { get; private set; } = Array.Empty<string>();

        public PlayerRecord FindByAccount(string account)
        {
            foreach (var record in _byId.Values)
                if (string.Equals(record.Account, account, StringComparison.Ordinal)) return record.Clone();
            return null;
        }

        public PlayerRecord Load(long playerId)
        {
            if (FailNextLoad)
            {
                FailNextLoad = false;
                throw new InvalidOperationException("simulated load failure");
            }
            return _byId.TryGetValue(playerId, out var record) ? record.Clone() : null;
        }

        public PlayerRecord Create(PlayerRecord record)
        {
            if (FindByAccount(record.Account) != null) throw new InvalidOperationException($"account '{record.Account}' already exists");
            var copy = record.Clone();
            copy.Id = ++_nextId;
            _byId.Add(copy.Id, copy);
            record.Id = copy.Id;
            return record;
        }

        public void Save(PlayerRecord record, IReadOnlyCollection<string> changedModules)
        {
            if (FailNextSave)
            {
                FailNextSave = false;
                throw new InvalidOperationException("simulated save failure");
            }
            if (!_byId.TryGetValue(record.Id, out var stored)) throw new InvalidOperationException($"{record} does not exist");
            foreach (string module in changedModules)
                if (!record.Modules.ContainsKey(module)) throw new InvalidOperationException($"{record}: module '{module}' is listed as changed but has no data");
            var copy = record.Clone();
            copy.Modules = new Dictionary<string, byte[]>(stored.Modules, StringComparer.Ordinal); // 没列出的模块照存储里的
            foreach (string module in changedModules) copy.Modules[module] = (byte[])record.Modules[module].Clone();
            _byId[record.Id] = copy;
            LastSavedModules = new List<string>(changedModules);
            SaveCount++;
        }

        public bool Delete(string account)
        {
            var record = FindByAccount(account);
            return record != null && _byId.Remove(record.Id);
        }
    }
}
