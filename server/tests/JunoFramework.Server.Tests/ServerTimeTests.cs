using JunoFramework.Protocol;
using JunoFramework.Protocol.Growth;
using JunoFramework.Protocol.Login;
using JunoFramework.Protocol.Net;
using JunoFramework.Protocol.Player;
using JunoFramework.Server.Logic;

namespace JunoFramework.Server.Tests;

/// <summary>
/// 业务时间和定时切换（GameLogic.Time = ServerTime）：按配置的时区换天、配置出界起不来；到了登记的切换时刻给登录着、连着的玩家推一次全量，
/// 跨过好几个只推一次，登记的函数出错一分钟后再试；拨时间的开发指令只动业务时间（心跳、令牌、会话保留、stall 照真的时钟），拨完推一次全量，保存失败的不改。
/// </summary>
public class ServerTimeTests
{
    static TestHost Host(Action<LogicOptions>? configure = null) => new(configure, modules: true);

    static void Login(TestHost host, long connection, uint requestId, string account = "tester")
    {
        host.Receive(connection, requestId, new PasswordLogin { Account = account, Password = "pw-1" });
        Assert.Equal(LoginResult.Ok, host.Last<LoginReply>(connection).Result);
    }

    static int Syncs(TestHost host, long connection) => host.To(connection).Count(m => m.body is PlayerSync);

    static DevCommandReply Dev(TestHost host, long connection, uint requestId, string name, params string[] args)
    {
        host.Receive(connection, requestId, new DevCommand { Name = name, Args = { args } });
        return host.Last<DevCommandReply>(connection);
    }

    static long Ms(int year, int month, int day, int hour, int offsetHours) =>
        new DateTimeOffset(year, month, day, hour, 0, 0, TimeSpan.FromHours(offsetHours)).ToUnixTimeMilliseconds();

    // ---- 换天 ----

    [Fact]
    public void TheDayChangesAtMidnightBeijingTimeByDefault()
    {
        var time = new TestHost().Logic.Time;
        long midnight = Ms(2026, 10, 25, 0, 8);
        Assert.Equal(time.DayOf(midnight - 1) + 1, time.DayOf(midnight));
        Assert.Equal(midnight, time.NextDayStartMs(midnight - 1));
        Assert.Equal(midnight + ServerTime.DayMs, time.NextDayStartMs(midnight));
        Assert.Equal(midnight, time.DayStartMs(time.DayOf(midnight)));
        Assert.Equal(0, time.DayOf(Ms(1970, 1, 1, 0, 8))); // 1970-01-01 北京时间 0 点是第 0 天
        Assert.Equal(-1, time.DayOf(Ms(1970, 1, 1, 0, 8) - 1)); // 之前的按向下取整
    }

    [Fact]
    public void OtherTimeZonesAndStartHoursMoveTheDayChange()
    {
        var fiveUtc = new TestHost(o => { o.DayTimeZoneMinutes = 0; o.DayStartHour = 5; }).Logic.Time;
        long at5 = Ms(2026, 10, 25, 5, 0);
        Assert.Equal(fiveUtc.DayOf(at5 - 1) + 1, fiveUtc.DayOf(at5));
        Assert.Equal(at5, fiveUtc.NextDayStartMs(at5 - 1));

        var newYork = new TestHost(o => o.DayTimeZoneMinutes = -300).Logic.Time; // UTC−5 的 0 点 = UTC 5 点
        Assert.Equal(at5, newYork.NextDayStartMs(at5 - 1));
        Assert.Equal(newYork.DayOf(at5 - 1) + 1, newYork.DayOf(at5));
    }

    [Theory]
    [InlineData(841, 0)]
    [InlineData(-721, 0)]
    [InlineData(480, 24)]
    [InlineData(480, -1)]
    public void ADayConfigOutOfRangeStopsTheServer(int zoneMinutes, int startHour)
    {
        var e = Assert.Throws<ArgumentException>(() => new TestHost(o => { o.DayTimeZoneMinutes = zoneMinutes; o.DayStartHour = startHour; }));
        Assert.Contains(zoneMinutes is < -720 or > 840 ? "DayTimeZoneMinutes" : "DayStartHour", e.Message);
    }

    // ---- 定时切换 ----

    [Fact]
    public void AtASwitchConnectedPlayersGetOneFullSync()
    {
        var host = Host();
        var time = host.Logic.Time;
        time.AddSwitch("test_day", now => time.NextDayStartMs(now));
        long next = time.NextDayStartMs(host.NowMs);
        Assert.Equal(next, time.NextSwitchMs);
        host.Hello(1);
        Login(host, 1, 1, "alice");
        host.Hello(2);
        Login(host, 2, 1, "bob");
        string bobToken = host.LatestToken(2);
        host.Disconnect(2); // bob 断线，会话还在
        host.Hello(3); // 没登录

        host.Advance(next - 1 - host.NowMs);
        Assert.Equal(0, Syncs(host, 1));
        host.Advance(1);
        Assert.Equal(1, Syncs(host, 1));
        Assert.NotNull(PlayerDataParts.Find(host.Last<PlayerSync>(1).Player, typeof(GrowthData))); // 和恢复会话推的一样是整份
        Assert.Equal(0, Syncs(host, 3));
        Assert.Contains(host.Logs, l => l.StartsWith("INFO [Time] time switch (") && l.Contains("test_day") && l.EndsWith("): pushed the full sync to 1 player(s)"));
        Assert.Equal(next + ServerTime.DayMs, time.NextSwitchMs);

        host.Connect(4); // bob 恢复会话：照常推全量（断线时到点的就靠它）
        host.Receive(4, 0, new Resume { SessionToken = bobToken, ProtocolVersion = ProtocolFiles.Version });
        Assert.Equal(ResumeResult.Ok, host.Last<ResumeReply>(4).Result);
        Assert.Equal(1, Syncs(host, 4));

        host.Advance(ServerTime.DayMs - 1); // 下一个是明天的
        Assert.Equal(1, Syncs(host, 1));
        host.Advance(1);
        Assert.Equal(2, Syncs(host, 1));
        Assert.Equal(2, Syncs(host, 4));
    }

    [Fact]
    public void CrossingSeveralSwitchesAtOncePushesOnce()
    {
        var host = Host();
        var time = host.Logic.Time;
        time.AddSwitch("test_day", now => time.NextDayStartMs(now));
        host.Hello(1);
        Login(host, 1, 1);
        host.Advance(3 * ServerTime.DayMs); // 逻辑线程卡住这么久
        Assert.Equal(1, Syncs(host, 1));
        Assert.Equal(time.NextDayStartMs(host.NowMs), time.NextSwitchMs);
    }

    [Fact]
    public void ABrokenSwitchIsReportedAndTriedAgainAfterAMinute()
    {
        var host = Host();
        var time = host.Logic.Time;
        host.Hello(1);
        Login(host, 1, 1);
        bool broken = true;
        time.AddSwitch("flaky", now => broken ? throw new InvalidOperationException("test: broken") : now + 5000);
        int Errors() => host.Logs.Count(l => l.StartsWith("ERROR [Time] time switch 'flaky' threw"));
        Assert.Equal(1, Errors());
        Assert.Equal(time.NextDayStartMs(host.NowMs), time.NextSwitchMs); // 出错的不算，剩下签到登记的换天
        for (int i = 0; i < 10; i++) host.Advance(1000); // 一分钟以内不再算、不推
        Assert.Equal(1, Errors());
        host.Advance(50_000); // 到一分钟：再算，还是错
        Assert.Equal(2, Errors());
        Assert.Equal(0, Syncs(host, 1));

        broken = false;
        host.Advance(ServerTime.RetryMs); // 再算成功：推一次（出错的这段时间里可能跨过了切换）
        Assert.Equal(1, Syncs(host, 1));
        Assert.Equal(2, Errors());
        host.Advance(5000); // 之后照常
        Assert.Equal(2, Syncs(host, 1));
    }

    [Fact]
    public void PlayersWhoseDataCannotBeBuiltAreSkippedAndTheOthersArePushed()
    {
        var host = Host();
        bool broken = false;
        host.Modules!.Players.AddDataPart(state => broken && state.Record.Account.StartsWith("bad", StringComparison.Ordinal)
            ? throw new InvalidOperationException("test: this module fails") : new DevCommandReply { Ok = true });
        host.Hello(1);
        Login(host, 1, 1, "alice");
        host.Hello(2);
        Login(host, 2, 1, "bad_one");
        host.Hello(3);
        Login(host, 3, 1, "bad_two");

        broken = true;
        var time = host.Logic.Time;
        host.Advance(time.NextDayStartMs(time.NowMs) - time.NowMs); // 签到登记的换天
        Assert.Equal(1, Syncs(host, 1));
        Assert.Equal(0, Syncs(host, 2));
        Assert.Equal(0, Syncs(host, 3));
        var errors = host.Logs.Where(l => l.StartsWith("ERROR [Time]")).ToList();
        Assert.Equal(2, errors.Count); // 只有第一个带堆栈，最后汇总一行（不是每人一条）
        Assert.Contains("could not build the player data", errors[0]);
        Assert.Contains("test: this module fails", errors[0]);
        Assert.Contains(" at ", errors[0]);
        Assert.Contains("pushed the full sync to 1 player(s); 2 player(s) not pushed", errors[1]);

        host.Advance(5 * 60_000); // 不补推（组装失败是要修的 bug；重连、重新登录时照常拿到全量）
        Assert.Equal(0, Syncs(host, 2));
    }

    [Fact]
    public void ASwitchFunctionFailingAtItsMomentStillPushesOnce()
    {
        var host = Host();
        var time = host.Logic.Time;
        host.Hello(1);
        Login(host, 1, 1);
        long at = host.NowMs + 10_000;
        bool broken = false;
        time.AddSwitch("once", _ => broken ? throw new InvalidOperationException("test: broken") : at);
        broken = true; // 到点那一刻算下一个时出错（不是重试）：切换本身到了，照样推
        int Errors() => host.Logs.Count(l => l.StartsWith("ERROR [Time] time switch 'once' threw"));
        host.Advance(10_000);
        Assert.Equal(1, Syncs(host, 1));
        Assert.Equal(1, Errors());
        host.Advance(ServerTime.RetryMs); // 重试还是错：不推
        Assert.Equal(1, Syncs(host, 1));
        Assert.Equal(2, Errors());
    }

    [Fact]
    public void ASwitchThatIsNotInTheFutureDoesNotPushEveryTick()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        host.Logic.Time.AddSwitch("stuck", now => now);
        Assert.Contains(host.Logs, l => l.StartsWith("ERROR [Time] time switch 'stuck' returned"));
        for (int i = 0; i < 20; i++) host.Advance(100);
        Assert.Equal(0, Syncs(host, 1));
        Assert.Single(host.Logs, l => l.StartsWith("ERROR [Time]"));
    }

    // ---- 拨时间 ----

    [Fact]
    public void TimeSkipMovesOnlyTheBusinessTime()
    {
        var host = Host();
        var time = host.Logic.Time;
        host.Logic.HandleDev("now", (context, args) => new DevCommandReply { Ok = true, Message = context.NowMs.ToString() });
        host.Hello(1);
        Login(host, 1, 1);
        string token = host.LatestToken(1);

        Assert.True(Dev(host, 1, 2, "time-skip", "172800").Ok); // 两天
        Assert.Equal(172_800_000, time.DevOffsetMs);
        Assert.Equal(host.NowMs + 172_800_000, time.NowMs);
        Assert.Equal(1, Syncs(host, 1)); // 拨完推一次全量
        Assert.Contains(host.Logs, l => l.StartsWith("INFO [Time] time-skip 172800: dev offset 172800000 ms"));
        Assert.Equal(time.NowMs.ToString(), Dev(host, 1, 3, "now").Message); // 请求里的时间是业务时间
        host.Hello(2);
        Assert.Equal(time.NowMs, host.Last<HelloReply>(2).ServerTimeMs); // 回复里的服务器时间也是

        // 框架的计时照真的时钟：令牌（24 小时）照样有效、心跳没超时、会话还留着
        host.Advance(20_000);
        Assert.False(host.Closed.ContainsKey(1));
        host.Disconnect(1);
        host.Connect(3);
        host.Receive(3, 0, new Resume { SessionToken = token, ProtocolVersion = ProtocolFiles.Version });
        Assert.Equal(ResumeResult.Ok, host.Last<ResumeReply>(3).Result);

        // stall 照真的时钟：2 秒后照常回
        Assert.True(Dev(host, 3, 4, "stall", "2").Ok);
        host.Advance(2_100);
        Assert.Equal("x", Dev(host, 3, 5, "echo", "x").Message);
    }

    [Fact]
    public void TimeToSwitchMovesRightBeforeTheNextSwitch()
    {
        var host = Host();
        var time = host.Logic.Time;
        time.AddSwitch("test_day", now => time.NextDayStartMs(now));
        host.Hello(1);
        Login(host, 1, 1);
        Assert.True(Dev(host, 1, 2, "time-to-switch", "3").Ok);
        Assert.Equal(3000, time.NextSwitchMs - time.NowMs);
        Assert.Equal(1, Syncs(host, 1)); // 拨完推一次
        var tooFar = Dev(host, 1, 3, "time-to-switch", "10"); // 只剩 3 秒了：不往回拨
        Assert.False(tooFar.Ok);
        Assert.Contains("only 3 s away", tooFar.Message);
        host.Advance(2999);
        Assert.Equal(1, Syncs(host, 1));
        host.Advance(1); // 到点
        Assert.Equal(2, Syncs(host, 1));
        Assert.Contains("in 86400 s", Dev(host, 1, 4, "time").Message); // 下一个是明天的
    }

    [Fact]
    public void TimeToSwitchNeedsAComingSwitch()
    {
        var host = new TestHost(); // 不装业务模块：没有登记的切换
        host.Hello(1);
        var reply = Dev(host, 1, 1, "time-to-switch", "3");
        Assert.False(reply.Ok);
        Assert.Contains("no time switch", reply.Message);
    }

    [Fact]
    public void TimeResetGoesBackAndRecomputesTheNextSwitch()
    {
        var host = Host();
        var time = host.Logic.Time;
        time.AddSwitch("test_day", now => time.NextDayStartMs(now));
        host.Hello(1);
        Login(host, 1, 1);
        Assert.True(Dev(host, 1, 2, "time-skip", "172800").Ok);
        Assert.Equal(time.NextDayStartMs(host.NowMs + 172_800_000), time.NextSwitchMs);
        Assert.True(Dev(host, 1, 3, "time-reset").Ok);
        Assert.Equal(host.NowMs, time.NowMs);
        Assert.Equal(time.NextDayStartMs(host.NowMs), time.NextSwitchMs); // 时间往回走：下一个切换跟着往回
        Assert.Equal(2, Syncs(host, 1));
        host.Advance(time.NextSwitchMs - host.NowMs);
        Assert.Equal(3, Syncs(host, 1));
    }

    [Fact]
    public void DevTimeCommandsCheckTheirArguments()
    {
        var host = Host();
        host.Hello(1);
        uint id = 1;
        foreach (string bad in new[] { "0", "-5", "abc", (ServerTime.MaxSkipSeconds + 1).ToString() })
            Assert.False(Dev(host, 1, id++, "time-skip", bad).Ok, bad);
        Assert.False(Dev(host, 1, id++, "time-skip").Ok);
        Assert.False(Dev(host, 1, id++, "time-to-switch", "3601").Ok);
        Assert.False(Dev(host, 1, id++, "time", "x").Ok);
        Assert.False(Dev(host, 1, id++, "time-reset", "x").Ok);
        var info = Dev(host, 1, id++, "time");
        Assert.True(info.Ok);
        Assert.Contains("business time", info.Message);
        Assert.Contains("next switch", info.Message);
        Assert.Equal(0, host.Logic.Time.DevOffsetMs);

        var release = Host(o => o.DevMode = false);
        release.Hello(1);
        Assert.Contains("disabled", Dev(release, 1, 1, "time-skip", "60").Message);
        Assert.Equal(0, release.Logic.Time.DevOffsetMs);
    }

    [Fact]
    public void TheOffsetChangesOnlyAfterTheRequestIsSaved()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        host.Store.FailNextSave = true;
        host.Receive(1, 2, new DevCommand { Name = "time-skip", Args = { "100" } });
        Assert.Equal(RequestErrorCode.ServerError, host.Last<RequestError>(1).Code);
        Assert.Equal(0, host.Logic.Time.DevOffsetMs);
        Assert.Equal(0, Syncs(host, 1));
    }
}
