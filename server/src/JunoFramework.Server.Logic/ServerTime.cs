using System;
using System.Collections.Generic;
using System.Globalization;
using JunoFramework.Protocol.Net;

namespace JunoFramework.Server.Logic
{
    /// <summary>ServerTime.Switched 是哪一种。</summary>
    public enum TimeSwitchCause
    {
        /// <summary>到了模块登记的切换时刻。</summary>
        Switch,

        /// <summary>开发指令拨了业务时间。</summary>
        DevCommand,
    }

    /// <summary>
    /// 业务时间（GameLogic.Time）：业务规则看到的时间 = 时钟 + 开发偏移（只有开发指令能拨，平时 0）。
    /// - 业务代码看到的只有它：请求里的 context.NowMs 是请求开始时取的一次，请求以外（组装玩家数据、切换函数）用 NowMs。
    ///   框架自己的计时（心跳超时、会话保留、令牌有效期、stall、等外部结果的时限、delay）照旧用真的时钟：拨时间不会把连接都断掉。
    /// - 换天：按配置的时区和几点换天（LogicOptions.DayTimeZoneMinutes、DayStartHour，固定的时差，不管夏令时）。DayOf / NextDayStartMs。
    /// - 切换时刻：模块用 AddSwitch 登记"它的数据下一次自己变的时刻"（换天、以后活动的开始和结束）。GameLogic.Tick 末尾调 Check：
    ///   只拿 NowMs 和事先算好的最早那个时刻比一次（不分配），到了才重新算、发 Switched（PlayerModule 给在线的玩家推全量）；
    ///   一次跨过好几个时刻只发一次。登记的函数抛异常、返回的时刻不在现在之后：打一条 [Time] 错误，这个登记一分钟以后再算（每次失败打一条）。
    /// - 开发指令（GameLogic 转过来）：time、time-skip 秒数、time-to-switch 秒数、time-reset。拨的是全服的业务时间，偏移只在内存里；
    ///   在回复发出以后才改（保存失败的请求不改），改完重新算所有切换时刻（时间可能往回走），再发一次 Switched。
    /// 只在逻辑线程上用。
    /// </summary>
    public sealed class ServerTime
    {
        public const long DayMs = 86_400_000L;

        /// <summary>time-skip 一次最多拨多少秒（一年）。</summary>
        public const int MaxSkipSeconds = 366 * 86_400;

        /// <summary>time-to-switch 最多离切换多少秒。</summary>
        public const int MaxToSwitchSeconds = 3600;

        /// <summary>登记的切换函数出错以后多久再算。</summary>
        public const long RetryMs = 60_000;

        sealed class Entry
        {
            public string Name;
            public Func<long, long> NextAfter;
            public long NextMs;   // 下一个切换时刻；出错时是重试的时刻
            public bool Failed;
        }

        readonly IClock _clock;
        readonly ILogicLog _log;
        readonly long _dayShiftMs;
        readonly List<Entry> _switches = new List<Entry>();
        long _devOffsetMs;
        long _earliestMs = long.MaxValue;

        public ServerTime(IClock clock, LogicOptions options, ILogicLog log)
        {
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            _log = log ?? throw new ArgumentNullException(nameof(log));
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (options.DayTimeZoneMinutes < -720 || options.DayTimeZoneMinutes > 840)
                throw new ArgumentException($"DayTimeZoneMinutes is {options.DayTimeZoneMinutes}; it must be -720 to 840 (minutes from UTC, 480 = UTC+8)", nameof(options));
            if (options.DayStartHour < 0 || options.DayStartHour > 23)
                throw new ArgumentException($"DayStartHour is {options.DayStartHour}; it must be 0 to 23", nameof(options));
            DayTimeZoneMinutes = options.DayTimeZoneMinutes;
            DayStartHour = options.DayStartHour;
            _dayShiftMs = DayTimeZoneMinutes * 60_000L - DayStartHour * 3_600_000L;
        }

        /// <summary>业务时间（Unix 毫秒）。</summary>
        public long NowMs => _clock.NowMs + _devOffsetMs;

        /// <summary>开发指令拨的偏移（毫秒，平时 0）。</summary>
        public long DevOffsetMs => _devOffsetMs;

        public int DayTimeZoneMinutes { get; }

        public int DayStartHour { get; }

        /// <summary>到了切换时刻（含出错后重试成功）、业务时间被开发指令拨过：参数是哪一种、给日志看的原因。</summary>
        public event Action<TimeSwitchCause, string> Switched;

        /// <summary>这个时刻是第几天（从 1970-01-01 那一天起，按配置的时区和几点换天）。</summary>
        public long DayOf(long ms) => FloorDiv(ms + _dayShiftMs, DayMs);

        /// <summary>第 day 天开始的时刻。</summary>
        public long DayStartMs(long day) => day * DayMs - _dayShiftMs;

        /// <summary>ms 之后（不含 ms 那一刻）下一次换天的时刻。</summary>
        public long NextDayStartMs(long ms) => DayStartMs(DayOf(ms) + 1);

        /// <summary>登记的切换里最早的那个（没有登记、都出错时是 long.MaxValue）。</summary>
        public long NextSwitchMs
        {
            get
            {
                long next = long.MaxValue;
                foreach (var entry in _switches)
                    if (!entry.Failed && entry.NextMs < next) next = entry.NextMs;
                return next;
            }
        }

        /// <summary>
        /// 模块登记一个切换：nextAfter(现在的业务时间) 返回它的数据下一次自己变的时刻（要在现在之后；没有就返回 long.MaxValue）。
        /// 到点时框架给在线的玩家推全量，模块不用自己推，也不要在到点时改存档（按"现在是哪天"算出给客户端的样子）。在模块的构造函数里登记。
        /// </summary>
        public void AddSwitch(string name, Func<long, long> nextAfter)
        {
            if (string.IsNullOrEmpty(name)) throw new ArgumentException("a time switch needs a name", nameof(name));
            if (nextAfter == null) throw new ArgumentNullException(nameof(nextAfter));
            foreach (var existing in _switches)
                if (existing.Name == name) throw new InvalidOperationException($"time switch '{name}' is already added");
            var entry = new Entry { Name = name, NextAfter = nextAfter };
            _switches.Add(entry);
            Compute(entry, NowMs);
            UpdateEarliest();
        }

        /// <summary>GameLogic.Tick 末尾调：到了最早的那个时刻才干活。</summary>
        internal void Check()
        {
            long now = NowMs;
            if (now < _earliestMs) return;
            string switched = null;
            foreach (var entry in _switches)
            {
                if (entry.NextMs > now) continue;
                bool wasRetry = entry.Failed;
                bool ok = Compute(entry, now);
                if (!wasRetry || ok) switched = switched == null ? entry.Name : switched + ", " + entry.Name; // 重试成功的也推：出错的这段时间里可能跨过了切换
            }
            UpdateEarliest();
            if (switched != null) Switched?.Invoke(TimeSwitchCause.Switch, $"time switch ({switched})");
        }

        /// <summary>开发指令改偏移（回复发出以后）：重新算所有切换（时间可能往回走），再发一次 Switched。</summary>
        internal void SetDevOffset(long offsetMs, string why)
        {
            _devOffsetMs = offsetMs;
            long now = NowMs;
            foreach (var entry in _switches) Compute(entry, now);
            UpdateEarliest();
            _log.Info($"[Time] {why}: dev offset {offsetMs} ms, business time {Format(now)}, next switch {(NextSwitchMs == long.MaxValue ? "none" : Format(NextSwitchMs))}");
            Switched?.Invoke(TimeSwitchCause.DevCommand, "business time changed by a dev command");
        }

        bool Compute(Entry entry, long now)
        {
            string problem;
            try
            {
                long next = entry.NextAfter(now);
                if (next > now)
                {
                    entry.NextMs = next;
                    entry.Failed = false;
                    return true;
                }
                problem = $"returned {next}, which is not after now ({now})";
            }
            catch (Exception e)
            {
                problem = $"threw {e.GetType().Name}: {e.Message}";
            }
            _log.Error($"[Time] time switch '{entry.Name}' {problem}; trying again in {RetryMs / 1000} s (no full sync is pushed for it meanwhile)");
            entry.NextMs = now + RetryMs;
            entry.Failed = true;
            return false;
        }

        void UpdateEarliest()
        {
            long earliest = long.MaxValue;
            foreach (var entry in _switches)
                if (entry.NextMs < earliest) earliest = entry.NextMs;
            _earliestMs = earliest;
        }

        // ---- 开发指令 ----

        internal DevCommandReply OnDevCommand(RequestContext context, string name, IList<string> args)
        {
            switch (name)
            {
                case "time":
                    if (args.Count != 0) return Usage("time");
                    return new DevCommandReply { Ok = true, Message = Describe() };
                case "time-skip":
                {
                    if (args.Count != 1 || !int.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) || seconds < 1 || seconds > MaxSkipSeconds)
                        return Usage($"time-skip <seconds 1-{MaxSkipSeconds}>");
                    long offset = _devOffsetMs + seconds * 1000L;
                    context.AfterReply = () => SetDevOffset(offset, $"time-skip {seconds}");
                    return new DevCommandReply { Ok = true, Message = $"business time moves {seconds} s forward" };
                }
                case "time-to-switch":
                {
                    if (args.Count != 1 || !int.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) || seconds > MaxToSwitchSeconds)
                        return Usage($"time-to-switch <seconds 0-{MaxToSwitchSeconds}>");
                    long next = NextSwitchMs;
                    if (next == long.MaxValue) return new DevCommandReply { Ok = false, Message = "no time switch is coming (none is added, or they failed)" };
                    long left = next - NowMs;
                    if (left < seconds * 1000L)
                        return new DevCommandReply { Ok = false, Message = $"the next time switch is only {left / 1000.0:0.###} s away; time-skip past it first (time does not go back)" };
                    long offset = _devOffsetMs + left - seconds * 1000L;
                    context.AfterReply = () => SetDevOffset(offset, $"time-to-switch {seconds}");
                    return new DevCommandReply { Ok = true, Message = $"business time moves {(left - seconds * 1000L) / 1000.0:0.###} s forward; the next time switch comes in {seconds} s" };
                }
                case "time-reset":
                    if (args.Count != 0) return Usage("time-reset");
                    context.AfterReply = () => SetDevOffset(0, "time-reset");
                    return new DevCommandReply { Ok = true, Message = "business time goes back to the clock" };
                default:
                    return null;
            }
        }

        string Describe()
        {
            long now = NowMs;
            long earliest = NextSwitchMs;
            string next = "none";
            if (earliest != long.MaxValue)
            {
                foreach (var entry in _switches)
                {
                    if (entry.Failed || entry.NextMs != earliest) continue;
                    next = $"{Format(entry.NextMs)} ({entry.Name}, in {(entry.NextMs - now) / 1000.0:0.###} s)";
                    break;
                }
            }
            return $"clock {Format(_clock.NowMs)}, business time {Format(now)} (dev offset {_devOffsetMs} ms), day {DayOf(now)}, next switch {next}";
        }

        string Format(long ms) =>
            DateTimeOffset.FromUnixTimeMilliseconds(ms).ToOffset(TimeSpan.FromMinutes(DayTimeZoneMinutes)).ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);

        static DevCommandReply Usage(string usage) => new DevCommandReply { Ok = false, Message = "usage: " + usage };

        static long FloorDiv(long a, long b)
        {
            long q = a / b;
            return (a % b != 0 && (a < 0) != (b < 0)) ? q - 1 : q;
        }
    }
}
