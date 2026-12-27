using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using Google.Protobuf;
using JunoFramework.Protocol.Growth;
using JunoFramework.Protocol.Net;
using JunoFramework.Server.Logic.Players;
using JunoFramework.Server.Tables;
using JunoFramework.Shared;

namespace JunoFramework.Server.Logic.Growth
{
    /// <summary>
    /// 成长（规则沿用数值在表格里，算法是和客户端共用的 GrowthMath）：
    /// - 买经验包：没登录、没有这个包、满级、金币不够都拒绝；否则扣金币、加经验、连续升级。
    /// - 开局要对局编号（玩法要在玩法奖励表里）；领奖消耗一局，同一局只能领一次：带了对局编号就用它（要是这个玩法开着的），
    ///   没带（客户端还没收到开局的回复）就用这个玩法最近开的那一局。成绩 0–单局上限；奖励 = 成绩 × 每次命中的金币（整数相乘，溢出算参数不对）。
    ///   对局编号只在内存里（这一次登录的临时数据，服务器重启、重新登录后那一局领不了），每个玩家最多开着 MaxOpenMatches 局（再开会挤掉最早的）；
    ///   开局、领奖对它的改动登记了撤销（PlayerState.OnRollback：保存失败时那一局还在，重发能再领）。金币加完超出 long 算参数不对。
    /// - 开发指令：add-gold 数量、reset-growth（回到新角色）、set-level 等级 [经验]（经验默认 0，要小于这一级的升级经验），改完推一条 GrowthReply（cause DEV，请求编号 0）。
    /// 构造时向 PlayerModule 登记：存档 GrowthSave（模块名 growth，新玩家是起始等级、0 经验、0 金币）、临时数据（开着的对局）、
    /// 玩家数据里成长那份 GrowthData。数值改在存档上，请求处理完由 PlayerModule 和去重的记录一起保存。
    /// </summary>
    public sealed class GrowthModule
    {
        public const int MaxOpenMatches = 8;

        readonly GameLogic _logic;
        readonly PlayerModule _players;
        readonly Func<ConfigTables> _tables;
        readonly ILogicLog _log;
        readonly SavePart<GrowthSave> _save;
        readonly TempPart<OpenMatchList> _matches;
        ConfigTables _maxLevelOf;
        int _maxLevel;

        public GrowthModule(GameLogic logic, PlayerModule players, Func<ConfigTables> tables, ILogicLog log)
        {
            _logic = logic;
            _players = players;
            _tables = tables;
            _log = log;
            logic.Handle<BuyExpPack>(OnBuy);
            logic.Handle<StartGameplay>(OnStart);
            logic.Handle<ClaimReward>(OnClaim);
            logic.HandleDev("add-gold", OnAddGold);
            logic.HandleDev("reset-growth", OnReset);
            logic.HandleDev("set-level", OnSetLevel);
            _save = players.AddSavePart("growth", () => new GrowthSave { Level = StartLevel });
            _matches = players.AddTempPart(() => new OpenMatchList());
            players.AddDataPart(state => DataOf(_save.Of(state)));
        }

        /// <summary>这一次登录开着的对局（对局编号、玩法 id，开局的先后顺序）。</summary>
        sealed class OpenMatchList
        {
            public readonly List<(string matchId, string gameplayId)> Items = new List<(string, string)>();
        }

        /// <summary>这个玩家的成长存档（别的模块要读等级、发金币时用；改了以后和这次请求一起保存）。</summary>
        public GrowthSave SaveOf(PlayerState state) => _save.Of(state);

        /// <summary>
        /// 别的模块发金币能不能发（每日签到这类）：要大于 0、加上去不超出 long。先查它，再 Grant；
        /// 不能发时回自己的结果码、什么都不改（SERVER_GUIDE 第 7 节"校验不过回结果码"）。
        /// </summary>
        public bool CanGrant(PlayerState state, long gold) => gold > 0 && _save.Of(state).Gold <= long.MaxValue - gold;

        /// <summary>
        /// 别的模块发金币：加到成长存档上（和那个请求一起保存），返回要推给客户端的变化（cause GRANT，在回复之后推：context.AfterReply）。
        /// 不能发时抛异常（调用前先 CanGrant）。
        /// </summary>
        public GrowthReply Grant(PlayerState state, long gold, string why)
        {
            if (!CanGrant(state, gold)) throw new InvalidOperationException($"{state.Record}: {gold} gold cannot be granted ({why})");
            var save = _save.Of(state);
            save.Gold += gold;
            _log.Info($"[Growth] {state.Record} was granted {gold} gold ({why})");
            return Changed(save, GrowthCause.Grant, gold, 0, 0);
        }

        /// <summary>这个玩家这一次登录开着的对局（测试用）。</summary>
        public IReadOnlyList<(string matchId, string gameplayId)> OpenMatchesOf(PlayerState state) => _matches.Of(state).Items;

        ConfigTables Tables => _tables();

        public int StartLevel => Tables.TbGrowthGlobal.StartLevel;

        /// <summary>满级（升级经验表里最大的等级，至少是开始等级）。按表格对象缓存：升级时每一级都要用，不每次扫一遍表。</summary>
        public int MaxLevel
        {
            get
            {
                var tables = Tables;
                if (!ReferenceEquals(tables, _maxLevelOf))
                {
                    int max = tables.TbGrowthGlobal.StartLevel;
                    foreach (var row in tables.TbLevelExp.DataList) max = Math.Max(max, row.Level);
                    _maxLevel = max;
                    _maxLevelOf = tables;
                }
                return _maxLevel;
            }
        }

        public int ExpToNext(int level)
        {
            if (level >= MaxLevel) return 0;
            var row = Tables.TbLevelExp.GetOrDefault(Math.Max(level, StartLevel));
            return row != null ? row.ExpToNext : 0;
        }

        IMessage OnBuy(RequestContext context, BuyExpPack request)
        {
            var state = _players.Of(context.Session);
            if (state == null) return Fail(GrowthCause.BuyExpPack, GrowthResult.NotLoggedIn, "no player is logged in");
            var record = _save.Of(state);
            var pack = request.PackId != null ? Tables.TbExpPack.GetOrDefault(request.PackId) : null;
            if (pack == null) return Fail(GrowthCause.BuyExpPack, GrowthResult.InvalidRequest, $"no exp pack '{request.PackId}'");
            int maxLevel = MaxLevel;
            if (record.Level >= maxLevel) return Fail(GrowthCause.BuyExpPack, GrowthResult.MaxLevel, $"already at level {record.Level} (max)");
            if (record.Gold < pack.Price) return Fail(GrowthCause.BuyExpPack, GrowthResult.NotEnoughGold, $"exp pack '{pack.Id}' needs {pack.Price} gold, the player has {record.Gold}");

            int level = record.Level, exp = record.Exp;
            int levels = GrowthMath.AddExp(ref level, ref exp, pack.Exp, maxLevel, ExpToNext);
            record.Level = level;
            record.Exp = exp;
            record.Gold -= pack.Price;
            _log.Info($"[Growth] {state.Record} bought '{pack.Id}': -{pack.Price} gold, +{pack.Exp} exp, +{levels} level(s)");
            return Changed(record, GrowthCause.BuyExpPack, -pack.Price, pack.Exp, levels);
        }

        IMessage OnStart(RequestContext context, StartGameplay request)
        {
            var state = _players.Of(context.Session);
            if (state == null) return new StartGameplayReply { Result = GrowthResult.NotLoggedIn, Message = "no player is logged in" };
            if (request.GameplayId == null || Tables.TbGameplayReward.GetOrDefault(request.GameplayId) == null)
                return new StartGameplayReply { Result = GrowthResult.InvalidRequest, Message = $"unknown gameplay '{request.GameplayId}'" };
            var open = _matches.Of(state).Items;
            if (open.Count >= MaxOpenMatches)
            {
                var oldest = open[0];
                open.RemoveAt(0);
                state.OnRollback(() => open.Insert(0, oldest));
            }
            var match = (NewMatchId(), request.GameplayId);
            open.Add(match);
            state.OnRollback(() => open.Remove(match));
            return new StartGameplayReply { Result = GrowthResult.Ok, MatchId = match.Item1 };
        }

        IMessage OnClaim(RequestContext context, ClaimReward request)
        {
            var state = _players.Of(context.Session);
            if (state == null) return Fail(GrowthCause.ClaimReward, GrowthResult.NotLoggedIn, "no player is logged in");
            var open = _matches.Of(state).Items;
            int match = string.IsNullOrEmpty(request.MatchId)
                ? open.FindLastIndex(m => m.gameplayId == request.GameplayId)
                : open.FindIndex(m => m.matchId == request.MatchId && m.gameplayId == request.GameplayId);
            if (match < 0)
                return Fail(GrowthCause.ClaimReward, GrowthResult.InvalidRequest, $"no open match{(string.IsNullOrEmpty(request.MatchId) ? "" : $" '{request.MatchId}'")} of '{request.GameplayId}' (never started, or already claimed)");
            string gameplayId = request.GameplayId;
            int maxScore = Tables.TbGrowthGlobal.MaxScorePerRound;
            if (request.Score < 0 || request.Score > maxScore)
                return Fail(GrowthCause.ClaimReward, GrowthResult.InvalidRequest, $"score {request.Score} is out of range (0-{maxScore})");
            var reward = Tables.TbGameplayReward.GetOrDefault(gameplayId);
            if (reward == null) return Fail(GrowthCause.ClaimReward, GrowthResult.InvalidRequest, $"unknown gameplay '{gameplayId}'");

            var record = _save.Of(state);
            long gold = (long)request.Score * reward.GoldPerHit; // int × int 放得进 long
            long newGold;
            try
            {
                newGold = checked(record.Gold + gold);
            }
            catch (OverflowException)
            {
                return Fail(GrowthCause.ClaimReward, GrowthResult.InvalidRequest, "reward overflow");
            }
            var claimed = open[match];
            open.RemoveAt(match);
            state.OnRollback(() => open.Insert(Math.Min(match, open.Count), claimed));
            record.Gold = newGold;
            _log.Info($"[Growth] {state.Record} claimed {gold} gold for '{gameplayId}' (score {request.Score})");
            return Changed(record, GrowthCause.ClaimReward, gold, 0, 0);
        }

        // ---- 开发指令 ----

        DevCommandReply OnAddGold(RequestContext context, IList<string> args)
        {
            var state = _players.Of(context.Session);
            if (state == null) return new DevCommandReply { Ok = false, Message = "no player is logged in" };
            if (args.Count != 1 || !long.TryParse(args[0], out long amount) || amount <= 0) return new DevCommandReply { Ok = false, Message = "usage: add-gold <positive amount>" };
            var record = _save.Of(state);
            if (amount > long.MaxValue - record.Gold) return new DevCommandReply { Ok = false, Message = $"the player has {record.Gold} gold; adding {amount} would overflow" };
            record.Gold += amount;
            context.AfterReply = () => _logic.Push(context.Session, Changed(record, GrowthCause.Dev, amount, 0, 0));
            return new DevCommandReply { Ok = true, Message = $"+{amount} gold, now {record.Gold}" };
        }

        DevCommandReply OnReset(RequestContext context, IList<string> args)
        {
            var state = _players.Of(context.Session);
            if (state == null) return new DevCommandReply { Ok = false, Message = "no player is logged in" };
            var record = _save.Of(state);
            long goldBefore = record.Gold;
            record.Level = StartLevel;
            record.Exp = 0;
            record.Gold = 0;
            context.AfterReply = () => _logic.Push(context.Session, Changed(record, GrowthCause.Dev, -goldBefore, 0, 0));
            return new DevCommandReply { Ok = true, Message = "growth reset" };
        }

        DevCommandReply OnSetLevel(RequestContext context, IList<string> args)
        {
            var state = _players.Of(context.Session);
            if (state == null) return new DevCommandReply { Ok = false, Message = "no player is logged in" };
            int maxLevel = MaxLevel;
            int exp = 0;
            if (args.Count < 1 || args.Count > 2 || !int.TryParse(args[0], out int level) || level < StartLevel || level > maxLevel
                || args.Count == 2 && (!int.TryParse(args[1], out exp) || exp < 0 || exp > 0 && exp >= ExpToNext(level)))
                return new DevCommandReply { Ok = false, Message = $"usage: set-level <{StartLevel}-{maxLevel}> [exp, less than the exp to the next level]" };
            var record = _save.Of(state);
            record.Level = level;
            record.Exp = exp;
            context.AfterReply = () => _logic.Push(context.Session, Changed(record, GrowthCause.Dev, 0, 0, 0));
            return new DevCommandReply { Ok = true, Message = $"level {level}, {exp} exp" };
        }

        // ---- 工具 ----

        /// <summary>成长的数值（玩家数据里成长那份、回复里变化之后的数值）。</summary>
        public static GrowthData DataOf(GrowthSave save) => new GrowthData { Level = save.Level, Exp = save.Exp, Gold = save.Gold };

        static GrowthReply Changed(GrowthSave record, GrowthCause cause, long goldDelta, int expGained, int levels) => new GrowthReply
        {
            Result = GrowthResult.Ok,
            Cause = cause,
            Growth = DataOf(record),
            GoldDelta = goldDelta,
            ExpGained = expGained,
            LevelsGained = levels,
        };

        static GrowthReply Fail(GrowthCause cause, GrowthResult result, string message) => new GrowthReply { Result = result, Cause = cause, Message = message };

        static string NewMatchId()
        {
            var bytes = new byte[8];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
            return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
        }
    }
}
