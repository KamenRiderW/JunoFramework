using JunoFramework.Protocol;
using JunoFramework.Protocol.DailyReward;
using JunoFramework.Protocol.Growth;
using JunoFramework.Protocol.Login;
using JunoFramework.Protocol.Net;
using JunoFramework.Protocol.Player;
using JunoFramework.Server.Logic.DailyReward;

namespace JunoFramework.Server.Tests;

/// <summary>
/// 每日签到：新账号第 1 天领 50、同一天只能领一次、重发不领两次、保存失败什么都不变、金币超上限回 FAILED、
/// 北京时间 0 点换天、漏签不补不重置、一轮领完从第 1 天重来、拨快领了再拨回算领过、到点推的全量里能领了而且没写库、daily-reset、
/// 没登录、表的天要从 1 连着；全量同步带的原因。表格用服务器那份（DailyReward.TbDailyReward：50、100、150、200、300）。
/// </summary>
public class DailyRewardTests
{
    /// <summary>拨真的时钟跨好几天：心跳超时、令牌、会话保留放宽到 30 天，连接不会因为测试里没发心跳被断开。</summary>
    static TestHost Host() => new(o =>
    {
        o.HeartbeatTimeoutSeconds = 30 * 86_400;
        o.SessionKeepSeconds = 30 * 86_400;
        o.TokenLifetimeHours = 30 * 24;
    }, modules: true);

    static PlayerData Login(TestHost host, long connection, uint requestId)
    {
        host.Receive(connection, requestId, new PasswordLogin { Account = "tester", Password = "pw-1" });
        var reply = host.Last<LoginReply>(connection);
        Assert.Equal(LoginResult.Ok, reply.Result);
        return reply.Player;
    }

    static DailyRewardData Part(PlayerData data) => Assert.IsType<DailyRewardData>(PlayerDataParts.Find(data, typeof(DailyRewardData)));

    static DailyRewardReply Claim(TestHost host, long connection, uint requestId)
    {
        host.Receive(connection, requestId, new ClaimDailyReward());
        return host.Last<DailyRewardReply>(connection);
    }

    static long GoldOf(int day) => TestHost.Tables.TbDailyReward.Get(day).Gold;

    /// <summary>业务时间拨到下一次换天（拨真的时钟再 Tick，到点的推送会发出去）。</summary>
    static void ToNextDay(TestHost host)
    {
        var time = host.Logic.Time;
        host.Advance(time.NextDayStartMs(time.NowMs) - time.NowMs);
    }

    [Fact]
    public void ANewPlayerClaimsDay1AndTheGoldFollowsTheReply()
    {
        var host = Host();
        host.Hello(1);
        var part = Part(Login(host, 1, 1));
        Assert.Equal(0, part.ClaimedDays);
        Assert.False(part.ClaimedToday);
        var time = host.Logic.Time;
        Assert.Equal(time.NextDayStartMs(time.NowMs) - time.NowMs, part.MsUntilReset);

        int before = host.To(1).Count;
        var reply = Claim(host, 1, 2);
        Assert.Equal(DailyRewardResult.Ok, reply.Result);
        Assert.Equal(DailyRewardCause.Claim, reply.Cause);
        Assert.Equal(1, reply.Day);
        Assert.Equal(GoldOf(1), reply.Gold);
        Assert.Equal(50, reply.Gold); // 设计文档：第 1 天 50
        Assert.Equal(1, reply.Data.ClaimedDays);
        Assert.True(reply.Data.ClaimedToday);
        var after = host.To(1).Skip(before).ToList();
        Assert.Equal(2, after.Count); // 回复，后面跟着成长的推送
        Assert.Equal(2u, after[0].requestId);
        Assert.Equal(0u, after[1].requestId);
        var growth = Assert.IsType<GrowthReply>(after[1].body);
        Assert.Equal(GrowthCause.Grant, growth.Cause);
        Assert.Equal(50, growth.GoldDelta);
        Assert.Equal(50, growth.Growth.Gold);
        Assert.Equal(50, host.StoredGrowth("tester").Gold);
        Assert.Equal(new[] { "growth", "daily_reward" }, host.Store.LastSavedModules); // 两个模块一次保存

        var again = Claim(host, 1, 3);
        Assert.Equal(DailyRewardResult.AlreadyClaimed, again.Result);
        Assert.True(again.Data.ClaimedToday);
        Assert.Equal(50, host.StoredGrowth("tester").Gold);
    }

    [Fact]
    public void AResentClaimIsHandledOnce()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        Assert.Equal(DailyRewardResult.Ok, Claim(host, 1, 2).Result);
        int before = host.To(1).Count;
        host.Receive(1, 2, new ClaimDailyReward()); // 回复丢了、客户端重发
        var after = host.To(1).Skip(before).Select(m => m.body).ToList();
        Assert.Equal(1, Assert.IsType<DailyRewardReply>(after[0]).Day); // 原来的回复
        Assert.Equal(PlayerSyncReason.Replayed, Assert.IsType<PlayerSync>(after[1]).Reason); // 紧跟最新的全量
        Assert.Equal(50, host.StoredGrowth("tester").Gold); // 没领两次
    }

    [Fact]
    public void AFailedSaveChangesNeitherTheRewardNorTheGold()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        host.Store.FailNextSave = true;
        int before = host.To(1).Count;
        host.Receive(1, 2, new ClaimDailyReward());
        var sent = Assert.Single(host.To(1).Skip(before)); // 只有错误，没有成长的推送（GRANT 在回复发出以后才推，保存失败的不推）
        Assert.Equal(RequestErrorCode.ServerError, Assert.IsType<RequestError>(sent.body).Code);
        var state = host.OnlineState("tester");
        Assert.Equal(0, host.Modules!.Growth.SaveOf(state).Gold);
        Assert.False(host.Modules.DailyReward.DataOf(state, host.Logic.Time.NowMs).ClaimedToday);
        Assert.Equal(0, host.StoredGrowth("tester").Gold);
        Assert.Equal(DailyRewardResult.Ok, Claim(host, 1, 2).Result); // 没记进去重：重发照常领
        Assert.Equal(50, host.StoredGrowth("tester").Gold);
    }

    [Fact]
    public void GoldThatWouldOverflowFailsWithoutChangingAnything()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        host.Receive(1, 2, new DevCommand { Name = "add-gold", Args = { (long.MaxValue - 10).ToString() } });
        var reply = Claim(host, 1, 3);
        Assert.Equal(DailyRewardResult.Failed, reply.Result);
        Assert.Equal(0, reply.Data.ClaimedDays);
        Assert.False(reply.Data.ClaimedToday);
        Assert.Equal(long.MaxValue - 10, host.StoredGrowth("tester").Gold);
    }

    [Fact]
    public void NotLoggedInIsRefused()
    {
        var host = Host();
        host.Hello(1);
        Assert.Equal(DailyRewardResult.NotLoggedIn, Claim(host, 1, 1).Result);
    }

    [Fact]
    public void TheDayChangesAtMidnightBeijingTime()
    {
        var host = Host();
        var midnight = new DateTimeOffset(2027, 1, 16, 0, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
        host.NowMs = midnight - 1;
        host.Hello(1);
        Login(host, 1, 1);
        Assert.Equal(1, Claim(host, 1, 2).Day); // 23:59:59.999 领第 1 天
        Assert.Equal(1, Claim(host, 1, 3).Data.ClaimedDays);
        Assert.Equal(DailyRewardResult.AlreadyClaimed, host.Last<DailyRewardReply>(1).Result);
        host.Advance(1); // 0 点
        var sync = host.Last<PlayerSync>(1);
        Assert.Equal(PlayerSyncReason.TimeSwitch, sync.Reason);
        Assert.False(Part(sync.Player).ClaimedToday);
        var reply = Claim(host, 1, 4);
        Assert.Equal(2, reply.Day);
        Assert.Equal(100, reply.Gold);
    }

    [Fact]
    public void MissedDaysAreNotMadeUpAndDoNotReset()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        Assert.Equal(1, Claim(host, 1, 2).Day);
        host.Advance(3 * 86_400_000L); // 漏了两天
        Assert.Equal(2, Claim(host, 1, 3).Day);
    }

    [Fact]
    public void AfterAFullCycleTheNextDayStartsAgainAtDay1()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        uint id = 2;
        long total = 0;
        for (int day = 1; day <= 5; day++)
        {
            if (day > 1) ToNextDay(host);
            var reply = Claim(host, 1, id++);
            Assert.Equal(day, reply.Day);
            total += reply.Gold;
        }
        Assert.Equal(50 + 100 + 150 + 200 + 300, total);
        var done = Claim(host, 1, id++); // 一轮领完的那天
        Assert.Equal(DailyRewardResult.AlreadyClaimed, done.Result);
        Assert.Equal(5, done.Data.ClaimedDays);
        Assert.True(done.Data.ClaimedToday);

        ToNextDay(host);
        var next = Part(host.Last<PlayerSync>(1).Player);
        Assert.Equal(0, next.ClaimedDays); // 新的一轮
        Assert.False(next.ClaimedToday);
        Assert.Equal(1, Claim(host, 1, id).Day);
        Assert.Equal(total + 50, host.StoredGrowth("tester").Gold);
    }

    [Fact]
    public void ClaimingWhileTimeIsSkippedStillCountsAsClaimedAfterGoingBack()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        Assert.True(host.Receive2(1, 2, "time-skip", "86400").Ok);
        Assert.Equal(1, Claim(host, 1, 3).Day); // 拨快的那一天领了
        Assert.True(host.Receive2(1, 4, "time-reset").Ok); // 拨回：存下的"最后领的那天"比今天晚
        var reply = Claim(host, 1, 5);
        Assert.Equal(DailyRewardResult.AlreadyClaimed, reply.Result);
        Assert.True(reply.Data.ClaimedToday);
        Assert.Equal(50, host.StoredGrowth("tester").Gold);
    }

    [Fact]
    public void AtMidnightThePushedFullSyncShowsTheRewardCanBeClaimedWithoutWritingTheStore()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        Claim(host, 1, 2);
        int saves = host.Store.SaveCount;
        ToNextDay(host);
        var sync = host.Last<PlayerSync>(1);
        Assert.Equal(PlayerSyncReason.TimeSwitch, sync.Reason);
        var part = Part(sync.Player);
        Assert.Equal(1, part.ClaimedDays);
        Assert.False(part.ClaimedToday);
        Assert.Equal(86_400_000, part.MsUntilReset); // 正好在 0 点推的
        Assert.Equal(saves, host.Store.SaveCount); // 到点不写库
    }

    [Fact]
    public void DevResetLetsTheSameDayBeClaimedAgain()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        Claim(host, 1, 2);
        Assert.True(host.Receive2(1, 3, "daily-reset").Ok);
        var pushed = host.To(1).Last(m => m.body is DailyRewardReply);
        Assert.Equal(0u, pushed.requestId);
        var reset = (DailyRewardReply)pushed.body;
        Assert.Equal(DailyRewardCause.Dev, reset.Cause);
        Assert.Equal(0, reset.Data.ClaimedDays);
        Assert.False(reset.Data.ClaimedToday);
        Assert.Equal(1, Claim(host, 1, 4).Day);
        Assert.Equal(100, host.StoredGrowth("tester").Gold);
    }

    [Fact]
    public void TheTableMustListDaysFromOne()
    {
        Assert.Throws<InvalidOperationException>(() => DailyRewardModule.CheckDays(Array.Empty<int>()));
        Assert.Throws<InvalidOperationException>(() => DailyRewardModule.CheckDays(new[] { 1, 3 }));
        Assert.Throws<InvalidOperationException>(() => DailyRewardModule.CheckDays(new[] { 1, 1 }));
        Assert.Throws<InvalidOperationException>(() => DailyRewardModule.CheckDays(new[] { 0, 1 }));
        DailyRewardModule.CheckDays(new[] { 2, 1 });
        Assert.Equal(5, Host().Modules!.DailyReward.Days); // 设计文档：5 天一轮
    }

    [Fact]
    public void FullSyncsSayWhyTheyWerePushed()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        string token = host.LatestToken(1);
        Claim(host, 1, 2);

        Assert.True(host.Receive2(1, 3, "time-skip", "60").Ok);
        Assert.Equal(PlayerSyncReason.DevTime, host.Last<PlayerSync>(1).Reason);

        host.Disconnect(1);
        host.Connect(2);
        host.Receive(2, 0, new Resume { SessionToken = token, ProtocolVersion = ProtocolFiles.Version });
        Assert.Equal(PlayerSyncReason.Resumed, host.Last<PlayerSync>(2).Reason);

        host.Receive(2, 2, new ClaimDailyReward()); // 重发处理过的
        Assert.Equal(PlayerSyncReason.Replayed, host.Last<PlayerSync>(2).Reason);

        ToNextDay(host);
        Assert.Equal(PlayerSyncReason.TimeSwitch, host.Last<PlayerSync>(2).Reason);
    }
}

static class DailyRewardTestHostExtensions
{
    /// <summary>发一条开发指令，返回它的回复。</summary>
    public static DevCommandReply Receive2(this TestHost host, long connection, uint requestId, string name, params string[] args)
    {
        host.Receive(connection, requestId, new DevCommand { Name = name, Args = { args } });
        return host.Last<DevCommandReply>(connection);
    }
}
