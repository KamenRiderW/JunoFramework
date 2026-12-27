using System;
using System.Collections.Generic;
using Google.Protobuf;
using JunoFramework.Protocol.DailyReward;
using JunoFramework.Protocol.Net;
using JunoFramework.Server.Logic.Growth;
using JunoFramework.Server.Logic.Players;
using JunoFramework.Server.Tables;

namespace JunoFramework.Server.Logic.DailyReward
{
    /// <summary>
    /// 每日签到（界面功能自动化的试点；设计文档在客户端仓库 docs/modules/public-demo-layer.md）：
    /// - 每天领一次金币，一轮的天数 = 表 DailyReward.TbDailyReward 的行数（day 从 1 连着，不对时服务器不启动），金币在表里（只给服务器）。
    /// - 今天 = 业务时间的 DayOf（按配置的时区换天，ServerTime）；今天 > 最后领的那天才能领（等于、小于都算今天领过：拨快以后又拨回、
    ///   服务器时间往回调了也不会领两次）；能领时这一轮领满了先归 0；漏掉的天不补、不重置。
    /// - 存档 DailyRewardSave（模块名 daily_reward）：这一轮领了几天、最后领的是哪一天。到点不改存档：登记了换天的切换时刻，
    ///   到点框架给在线的玩家推全量（PlayerSync），玩家数据里签到那份按新的"今天"算出能领。
    /// - 领取：先查金币能不能加（GrowthModule.CanGrant），不能回 FAILED、什么都不改；能就改签到的存档、成长加金币，
    ///   签到、成长、去重记录在同一次保存里；回复之后推成长的变化（cause GRANT）。
    /// - 开发指令：daily-reset（签到的存档清 0，推一条 DailyRewardReply，cause DEV）。拨时间用框架的 time-skip 这类（ServerTime）。
    /// </summary>
    public sealed class DailyRewardModule
    {
        /// <summary>存储里的模块名，也是切换时刻的名字。</summary>
        public const string SaveName = "daily_reward";

        readonly GameLogic _logic;
        readonly PlayerModule _players;
        readonly GrowthModule _growth;
        readonly Func<ConfigTables> _tables;
        readonly ILogicLog _log;
        readonly SavePart<DailyRewardSave> _save;

        public DailyRewardModule(GameLogic logic, PlayerModule players, GrowthModule growth, Func<ConfigTables> tables, ILogicLog log)
        {
            _logic = logic;
            _players = players;
            _growth = growth;
            _tables = tables;
            _log = log;
            var days = new List<int>();
            foreach (var row in tables().TbDailyReward.DataList) days.Add(row.Day);
            CheckDays(days);
            _save = players.AddSavePart(SaveName, () => new DailyRewardSave());
            players.AddDataPart(state => DataOf(state, logic.Time.NowMs));
            logic.Handle<ClaimDailyReward>(OnClaim);
            logic.HandleDev("daily-reset", OnReset);
            logic.Time.AddSwitch(SaveName, now => logic.Time.NextDayStartMs(now));
        }

        ConfigTables Tables => _tables();

        /// <summary>一轮几天（表的行数）。</summary>
        public int Days => Tables.TbDailyReward.DataList.Count;

        /// <summary>表里的天要从 1 连着（顺序不限）、至少一天；不对抛异常（服务器不启动）。</summary>
        public static void CheckDays(IReadOnlyCollection<int> days)
        {
            if (days.Count == 0) throw new InvalidOperationException("DailyReward.TbDailyReward has no rows; a daily reward needs at least one day.");
            var seen = new HashSet<int>();
            foreach (int day in days)
                if (day < 1 || day > days.Count || !seen.Add(day))
                    throw new InvalidOperationException($"DailyReward.TbDailyReward: days must be 1 to {days.Count} with no gaps or repeats (found {day}).");
        }

        /// <summary>这个玩家给客户端的那份（玩家数据里、回复里）：按 nowMs 那一天算。</summary>
        public DailyRewardData DataOf(PlayerState state, long nowMs)
        {
            var save = _save.Of(state);
            bool claimedToday = _logic.Time.DayOf(nowMs) <= save.LastClaimDay;
            int claimed = Math.Min(Math.Max(save.ClaimedDays, 0), Days);
            if (!claimedToday && claimed >= Days) claimed = 0; // 一轮领完、到了新的一天：从第 1 天开始
            return new DailyRewardData
            {
                ClaimedDays = claimed,
                ClaimedToday = claimedToday,
                MsUntilReset = _logic.Time.NextDayStartMs(nowMs) - nowMs,
            };
        }

        IMessage OnClaim(RequestContext context, ClaimDailyReward request)
        {
            var state = _players.Of(context.Session);
            if (state == null) return Reply(DailyRewardResult.NotLoggedIn, null, "no player is logged in");
            long now = context.NowMs;
            long today = _logic.Time.DayOf(now);
            var save = _save.Of(state);
            if (today <= save.LastClaimDay)
                return Reply(DailyRewardResult.AlreadyClaimed, DataOf(state, now), $"already claimed today (day {today}; last claim on day {save.LastClaimDay})");
            int claimed = save.ClaimedDays >= Days || save.ClaimedDays < 0 ? 0 : save.ClaimedDays;
            int day = claimed + 1;
            var row = Tables.TbDailyReward.GetOrDefault(day);
            if (row == null) return Reply(DailyRewardResult.Failed, DataOf(state, now), $"no row for day {day} in DailyReward.TbDailyReward");
            long gold = row.Gold;
            if (!_growth.CanGrant(state, gold)) return Reply(DailyRewardResult.Failed, DataOf(state, now), $"{gold} gold cannot be added (the player has too much)");

            save.ClaimedDays = day;
            save.LastClaimDay = today;
            var growthChange = _growth.Grant(state, gold, $"daily reward, day {day}");
            context.AfterReply = () => _logic.Push(context.Session, growthChange);
            _log.Info($"[DailyReward] {state.Record} claimed day {day}: +{gold} gold (game day {today})");
            var reply = Reply(DailyRewardResult.Ok, DataOf(state, now), null);
            reply.Day = day;
            reply.Gold = gold;
            return reply;
        }

        DevCommandReply OnReset(RequestContext context, IList<string> args)
        {
            var state = _players.Of(context.Session);
            if (state == null) return new DevCommandReply { Ok = false, Message = "no player is logged in" };
            if (args.Count != 0) return new DevCommandReply { Ok = false, Message = "usage: daily-reset" };
            var save = _save.Of(state);
            save.ClaimedDays = 0;
            save.LastClaimDay = 0;
            context.AfterReply = () => _logic.Push(context.Session, new DailyRewardReply
            {
                Result = DailyRewardResult.Ok,
                Cause = DailyRewardCause.Dev,
                Data = DataOf(state, _logic.Time.NowMs),
            });
            _log.Info($"[DailyReward] {state.Record}: reset (dev)");
            return new DevCommandReply { Ok = true, Message = "daily reward reset: day 1 can be claimed" };
        }

        static DailyRewardReply Reply(DailyRewardResult result, DailyRewardData data, string message) => new DailyRewardReply
        {
            Result = result,
            Cause = DailyRewardCause.Claim,
            Data = data,
            Message = message ?? "",
        };
    }
}
