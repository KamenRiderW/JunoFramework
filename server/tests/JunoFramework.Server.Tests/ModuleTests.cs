using JunoFramework.Protocol;
using JunoFramework.Protocol.Growth;
using JunoFramework.Protocol.Login;
using JunoFramework.Protocol.Net;
using JunoFramework.Protocol.Player;
using JunoFramework.Server.Logic;
using JunoFramework.Server.Logic.Growth;
using JunoFramework.Server.Logic.Players;

namespace JunoFramework.Server.Tests;

/// <summary>业务模块：登录、成长、对局编号、去重的记录持久化（模拟服务器重启）、保存失败时回滚。用内存里的存储和服务器的表格。</summary>
public class ModuleTests
{
    static TestHost Host(Action<LogicOptions>? configure = null) => new(configure, modules: true);

    static PlayerData Login(TestHost host, long connection, uint requestId, string account = "tester", string password = "pw-1")
    {
        host.Receive(connection, requestId, new PasswordLogin { Account = account, Password = password });
        var reply = host.Last<LoginReply>(connection);
        Assert.Equal(LoginResult.Ok, reply.Result);
        return reply.Player;
    }

    // ---- 登录 ----

    [Fact]
    public void FirstLoginRegistersThenPasswordIsChecked()
    {
        var host = Host();
        host.Hello(1);
        var player = Login(host, 1, 1);
        Assert.True(player.IsNewPlayer);
        Assert.Equal("tester", player.Name);
        Assert.Equal(TestHost.Tables.TbGrowthGlobal.StartLevel, GrowthPart(player).Level);
        Assert.Equal(1, player.LoginCount);
        Assert.StartsWith("pbkdf2-sha256$", host.Store.FindByAccount("tester")!.PasswordHash);

        host.Hello(2);
        host.Receive(2, 1, new PasswordLogin { Account = "tester", Password = "wrong" });
        Assert.Equal(LoginResult.WrongPassword, host.Last<LoginReply>(2).Result);
        var again = Login(host, 2, 2);
        Assert.False(again.IsNewPlayer);
        Assert.Equal(2, again.LoginCount);
        Assert.Equal(player.PlayerId, again.PlayerId);
        Assert.Equal(KickReason.LoggedInElsewhere, host.Last<Kicked>(1).Reason); // 旧的会话被踢
    }

    [Fact]
    public void LoginReplyCarriesTheTablesVersionAndWarnsOnMismatch()
    {
        var host = Host();
        string version = TestHost.Tables.TbVersion.Version;
        Assert.False(string.IsNullOrEmpty(version));

        host.Hello(1);
        host.Receive(1, 1, new PasswordLogin { Account = "tester", Password = "pw-1", TablesVersion = version });
        var reply = host.Last<LoginReply>(1);
        Assert.Equal(LoginResult.Ok, reply.Result);
        Assert.Equal(version, reply.TablesVersion);
        Assert.DoesNotContain(host.Logs, l => l.StartsWith("WARN") && l.Contains("table data version"));

        host.Hello(2);
        host.Receive(2, 1, new SdkLogin { Channel = "fake", UserId = "u1", Token = "fake-1", TablesVersion = "9.9.9.9" });
        Assert.Equal(LoginResult.Ok, host.Last<LoginReply>(2).Result); // 对不上照常登录
        Assert.Contains(host.Logs, l => l.StartsWith("WARN") && l.Contains("table data version") && l.Contains("9.9.9.9"));
    }

    [Theory]
    [InlineData("", "pw")]
    [InlineData("a b", "pw")]
    [InlineData("玩家", "pw")]
    [InlineData("ok_name", "")]
    public void InvalidInputIsRejected(string account, string password)
    {
        var host = Host();
        host.Hello(1);
        host.Receive(1, 1, new PasswordLogin { Account = account, Password = password });
        Assert.Equal(LoginResult.InvalidInput, host.Last<LoginReply>(1).Result);
        Assert.Null(host.Store.FindByAccount(account));
    }

    [Fact]
    public void OneLoginPerConnectionAndTokenCarriesThePlayer()
    {
        var host = Host();
        host.Hello(1);
        var player = Login(host, 1, 1);
        host.Receive(1, 2, new PasswordLogin { Account = "other", Password = "pw" });
        Assert.Equal(LoginResult.Rejected, host.Last<LoginReply>(1).Result);
        Assert.True(new SessionTokens(host.Options.TokenKey, 24).TryRead(host.LatestToken(1), host.NowMs, out _, out long playerId));
        Assert.Equal(player.PlayerId, playerId);
    }

    [Fact]
    public void FakeSdkOnlyInDevMode()
    {
        var dev = Host();
        dev.Hello(1);
        dev.Receive(1, 1, new SdkLogin { Channel = "fake", UserId = "u1", Token = "fake-abc" });
        var reply = dev.Last<LoginReply>(1);
        Assert.Equal(LoginResult.Ok, reply.Result);
        Assert.Equal("fake:u1", reply.Player.Account);
        Assert.Equal("Guest-u1", reply.Player.Name);
        Assert.Null(dev.Store.FindByAccount("fake:u1")!.PasswordHash);
        dev.Receive(1, 2, new SdkLogin { Channel = "fake", UserId = "u1", Token = "forged" });
        Assert.Equal(LoginResult.Rejected, dev.Last<LoginReply>(1).Result); // 已经登录了

        var production = Host(o => o.DevMode = false);
        production.Hello(1);
        production.Receive(1, 1, new SdkLogin { Channel = "fake", UserId = "u1", Token = "fake-abc" });
        Assert.Equal(LoginResult.InvalidSdkToken, production.Last<LoginReply>(1).Result);
    }

    [Fact]
    public void DevCommandsSimulateRejectAndSilence()
    {
        var host = Host();
        host.Hello(1);
        host.Receive(1, 1, new DevCommand { Name = "reject-next-login" });
        host.Receive(1, 2, new PasswordLogin { Account = "tester", Password = "pw" });
        Assert.Equal(LoginResult.Rejected, host.Last<LoginReply>(1).Result);
        host.Receive(1, 3, new DevCommand { Name = "ignore-next-login" });
        int before = host.To(1).Count;
        host.Receive(1, 4, new PasswordLogin { Account = "tester", Password = "pw" });
        Assert.Equal(before, host.To(1).Count); // 不回
        Login(host, 1, 4); // 不回的请求没记进去重：重发时照常处理
    }

    [Fact]
    public void DevDeleteAccountLogsOutTheCaller()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        host.Receive(1, 2, new DevCommand { Name = "delete-account", Args = { "tester" } });
        Assert.True(host.Last<DevCommandReply>(1).Ok);
        Assert.Null(host.Store.FindByAccount("tester"));
        host.Receive(1, 3, new BuyExpPack { PackId = "exp_small" });
        Assert.Equal(GrowthResult.NotLoggedIn, host.Last<GrowthReply>(1).Result);
    }

    // ---- 成长 ----

    [Fact]
    public void BuyExpPackFollowsTheRules()
    {
        var host = Host();
        host.Hello(1);
        host.Receive(1, 1, new BuyExpPack { PackId = "exp_small" });
        Assert.Equal(GrowthResult.NotLoggedIn, host.Last<GrowthReply>(1).Result);
        Login(host, 1, 2);
        var small = TestHost.Tables.TbExpPack.Get("exp_small");
        host.Receive(1, 3, new BuyExpPack { PackId = "exp_small" });
        Assert.Equal(GrowthResult.NotEnoughGold, host.Last<GrowthReply>(1).Result);
        host.Receive(1, 4, new BuyExpPack { PackId = "nope" });
        Assert.Equal(GrowthResult.InvalidRequest, host.Last<GrowthReply>(1).Result);

        host.Receive(1, 5, new DevCommand { Name = "add-gold", Args = { "1000" } });
        var pushed = host.To(1).Last(m => m.body is GrowthReply);
        Assert.Equal(0u, pushed.requestId);
        Assert.Equal(GrowthCause.Dev, ((GrowthReply)pushed.body).Cause);
        Assert.Equal(1000, ((GrowthReply)pushed.body).Growth.Gold);

        host.Receive(1, 6, new BuyExpPack { PackId = "exp_small" });
        var bought = host.Last<GrowthReply>(1);
        Assert.Equal(GrowthResult.Ok, bought.Result);
        Assert.Equal(GrowthCause.BuyExpPack, bought.Cause);
        Assert.Equal(1000 - small.Price, bought.Growth.Gold);
        Assert.Equal(-small.Price, bought.GoldDelta);
        Assert.Equal(small.Exp, bought.ExpGained);
        Assert.Equal(1000 - small.Price, host.StoredGrowth("tester").Gold); // 已经保存

        var growth = host.Modules!.Growth.SaveOf(host.OnlineState("tester"));
        growth.Level = host.Modules.Growth.MaxLevel;
        growth.Exp = 0;
        host.Receive(1, 7, new BuyExpPack { PackId = "exp_small" });
        Assert.Equal(GrowthResult.MaxLevel, host.Last<GrowthReply>(1).Result);
    }

    [Fact]
    public void RewardNeedsAnOpenMatchAndIsClaimedOnce()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        string gameplay = TestHost.Tables.TbGameplayReward.DataList[0].Id;
        int perHit = TestHost.Tables.TbGameplayReward.DataList[0].GoldPerHit;

        host.Receive(1, 2, new ClaimReward { GameplayId = gameplay, MatchId = "none", Score = 3 });
        Assert.Equal(GrowthResult.InvalidRequest, host.Last<GrowthReply>(1).Result);
        host.Receive(1, 3, new StartGameplay { GameplayId = "Unknown" });
        Assert.Equal(GrowthResult.InvalidRequest, host.Last<StartGameplayReply>(1).Result);

        host.Receive(1, 4, new StartGameplay { GameplayId = gameplay });
        string match = host.Last<StartGameplayReply>(1).MatchId;
        Assert.False(string.IsNullOrEmpty(match));
        host.Receive(1, 5, new ClaimReward { GameplayId = gameplay, MatchId = match, Score = TestHost.Tables.TbGrowthGlobal.MaxScorePerRound + 1 });
        Assert.Equal(GrowthResult.InvalidRequest, host.Last<GrowthReply>(1).Result);
        host.Receive(1, 6, new ClaimReward { GameplayId = gameplay, MatchId = match, Score = 7 });
        var claimed = host.Last<GrowthReply>(1);
        Assert.Equal(GrowthResult.Ok, claimed.Result);
        Assert.Equal(7L * perHit, claimed.GoldDelta);
        host.Receive(1, 7, new ClaimReward { GameplayId = gameplay, MatchId = match, Score = 7 });
        Assert.Equal(GrowthResult.InvalidRequest, host.Last<GrowthReply>(1).Result); // 同一局只能领一次
        Assert.Equal(7L * perHit, host.StoredGrowth("tester").Gold);
    }

    [Fact]
    public void ClaimWithoutMatchIdUsesTheLatestOpenMatch()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        string gameplay = TestHost.Tables.TbGameplayReward.DataList[0].Id;
        host.Receive(1, 2, new StartGameplay { GameplayId = gameplay });
        host.Receive(1, 3, new ClaimReward { GameplayId = gameplay, Score = 1 }); // 客户端还没收到对局编号就结算了
        Assert.Equal(GrowthResult.Ok, host.Last<GrowthReply>(1).Result);
        host.Receive(1, 4, new ClaimReward { GameplayId = gameplay, Score = 1 });
        Assert.Equal(GrowthResult.InvalidRequest, host.Last<GrowthReply>(1).Result); // 那一局已经领过
    }

    [Fact]
    public void DevSetLevelPushesTheChange()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        int max = host.Modules!.Growth.MaxLevel;
        host.Receive(1, 2, new DevCommand { Name = "set-level", Args = { max.ToString() } });
        Assert.True(host.Last<DevCommandReply>(1).Ok);
        var pushed = host.Last<GrowthReply>(1);
        Assert.Equal(max, pushed.Growth.Level);
        Assert.Equal(GrowthCause.Dev, pushed.Cause);
        host.Receive(1, 3, new DevCommand { Name = "set-level", Args = { (max + 1).ToString() } });
        Assert.False(host.Last<DevCommandReply>(1).Ok);
        int next = host.Modules.Growth.ExpToNext(max - 1);
        host.Receive(1, 4, new DevCommand { Name = "set-level", Args = { (max - 1).ToString(), (next - 1).ToString() } });
        Assert.True(host.Last<DevCommandReply>(1).Ok);
        Assert.Equal(next - 1, host.Last<GrowthReply>(1).Growth.Exp);
        host.Receive(1, 5, new DevCommand { Name = "set-level", Args = { (max - 1).ToString(), next.ToString() } }); // 够升级了
        Assert.False(host.Last<DevCommandReply>(1).Ok);
        host.Receive(1, 6, new DevCommand { Name = "set-level", Args = { max.ToString(), "1" } }); // 满级的经验只能是 0
        Assert.False(host.Last<DevCommandReply>(1).Ok);
    }

    [Fact]
    public void FailedHandlerLeavesNoHalfDoneChange()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        var players = host.Modules!.Players;
        var growthModule = host.Modules.Growth;
        host.Logic.HandleDev("half-done", (context, args) =>
        {
            growthModule.SaveOf(players.Of(context.Session)!).Gold += 500; // 改到一半出错
            throw new InvalidOperationException("simulated failure");
        });
        host.Receive(1, 2, new DevCommand { Name = "half-done" });
        Assert.Equal(RequestErrorCode.ServerError, host.Last<RequestError>(1).Code);
        host.Receive(1, 3, new DevCommand { Name = "add-gold", Args = { "5" } });
        Assert.True(host.Last<DevCommandReply>(1).Ok);
        Assert.Equal(5, host.Last<GrowthReply>(1).Growth.Gold);
        Assert.Equal(5, host.StoredGrowth("tester").Gold);
    }

    [Fact]
    public void DevDelayHoldsRepliesUntilTick()
    {
        var host = Host();
        host.Hello(1);
        host.Receive(1, 1, new DevCommand { Name = "delay", Args = { "500" } });
        int before = host.To(1).Count;
        host.Receive(1, 2, new DevCommand { Name = "echo", Args = { "late" } });
        Assert.Equal(before, host.To(1).Count);
        host.NowMs += 400;
        host.Logic.Tick();
        Assert.Equal(before, host.To(1).Count);
        host.NowMs += 200;
        host.Logic.Tick();
        Assert.Equal("late", host.Last<DevCommandReply>(1).Message);
        host.Receive(1, 3, new DevCommand { Name = "delay", Args = { "0" } }); // 关掉这条的回复还在延迟里
        host.NowMs += 600;
        host.Logic.Tick();
        host.Receive(1, 4, new DevCommand { Name = "echo", Args = { "now" } });
        Assert.Equal("now", host.Last<DevCommandReply>(1).Message);
    }

    // ---- 玩家数据里各模块的那份 ----

    static GrowthData GrowthPart(PlayerData data) => Assert.IsType<GrowthData>(PlayerDataParts.Find(data, typeof(GrowthData)));

    [Fact]
    public void PlayerDataCarriesTheAddedModulePartsOnly()
    {
        var host = Host();
        host.Hello(1);
        var player = Login(host, 1, 1);
        Assert.True(ProtocolFiles.Registry.TryGetId(typeof(GrowthData), out uint growthId));
        Assert.True(ProtocolFiles.Registry.TryGetId(typeof(JunoFramework.Protocol.DailyReward.DailyRewardData), out uint dailyId));
        Assert.Equal(new[] { growthId, dailyId }.OrderBy(i => i), PlayerDataParts.Ids(player).OrderBy(i => i)); // 只有登记了的成长、签到
        var stored = GrowthModule.DataOf(host.StoredGrowth("tester"));
        Assert.Equal(stored, GrowthPart(player));

        string token = host.LatestToken(1);
        host.Disconnect(1);
        host.Connect(2);
        host.Receive(2, 0, new Resume { SessionToken = token, ProtocolVersion = ProtocolFiles.Version });
        var synced = host.Last<PlayerSync>(2).Player;
        Assert.Equal(new[] { growthId, dailyId }.OrderBy(i => i), PlayerDataParts.Ids(synced).OrderBy(i => i));
        Assert.Equal(stored, GrowthPart(synced));
    }

    [Fact]
    public void AddingAPartNeedsAMessageIdAndOneModulePerMessage()
    {
        var players = Host().Modules!.Players;
        Assert.Throws<ArgumentException>(() => players.AddDataPart(_ => new PlayerData())); // PlayerData 没写 msg_id
        Assert.Throws<InvalidOperationException>(() => players.AddDataPart(_ => new GrowthData())); // 成长模块已经登记了
    }

    [Fact]
    public void AModuleThatCannotFillItsPartFailsTheLogin()
    {
        var host = Host();
        host.Modules!.Players.AddDataPart<DevCommandReply>(_ => null!); // 登记了却不放
        host.Hello(1);
        host.Receive(1, 1, new PasswordLogin { Account = "tester", Password = "pw-1" });
        Assert.Equal(RequestErrorCode.ServerError, host.Last<RequestError>(1).Code);
        Assert.Empty(host.To(1).Select(m => m.body).OfType<LoginReply>());
        Assert.Equal(0, host.Modules.Players.OnlineCount); // 没登录上（先组装、成了才登记）
    }

    [Fact]
    public void ALoginThatFailsWhileThePlayerIsOnlineElsewhereLeavesThatSessionAlone()
    {
        var host = Host();
        bool fail = false;
        host.Modules!.Players.AddDataPart(_ => fail ? throw new InvalidOperationException("test: this module fails") : new DevCommandReply { Ok = true });
        host.Hello(1);
        Login(host, 1, 1);
        int logins = host.Store.FindByAccount("tester")!.LoginCount;

        // 组装玩家数据出错：先组装、成了才踢，所以旧会话照常
        fail = true;
        host.Hello(2);
        host.Receive(2, 1, new PasswordLogin { Account = "tester", Password = "pw-1" });
        Assert.Equal(RequestErrorCode.ServerError, host.Last<RequestError>(2).Code);
        Assert.Empty(host.To(1).Select(m => m.body).OfType<Kicked>());
        Assert.False(host.Closed.ContainsKey(1));
        Assert.Equal(1, host.Modules.Players.OnlineCount);
        Assert.Equal(logins, host.Store.FindByAccount("tester")!.LoginCount); // 登录次数没存
        host.Receive(1, 2, new DevCommand { Name = "add-gold", Args = { "5" } }); // 旧会话还登录着
        Assert.True(host.Last<DevCommandReply>(1).Ok);

        // 保存失败预先查不了：旧会话已经踢了，这次登录也撤销（两边都要重新登录）
        fail = false;
        host.Store.FailNextSave = true;
        host.Receive(2, 2, new PasswordLogin { Account = "tester", Password = "pw-1" });
        Assert.Equal(RequestErrorCode.ServerError, host.Last<RequestError>(2).Code);
        Assert.Equal(KickReason.LoggedInElsewhere, host.Last<Kicked>(1).Reason);
        Assert.Equal(0, host.Modules.Players.OnlineCount);
        Login(host, 2, 3); // 重新登录照常
        Assert.Equal(logins + 1, host.Store.FindByAccount("tester")!.LoginCount);
    }

    [Fact]
    public void AModuleFailingWhileResumingSkipsTheFullSyncButKeepsTheSession()
    {
        var host = Host();
        bool fail = false;
        host.Modules!.Players.AddDataPart(_ => fail ? throw new InvalidOperationException("test: this module fails") : new DevCommandReply { Ok = true });
        host.Hello(1);
        var player = Login(host, 1, 1);
        Assert.Equal(3, PlayerDataParts.Ids(player).Length); // 成长、签到、这个测试的
        string token = host.LatestToken(1);

        fail = true;
        host.Disconnect(1);
        host.Connect(2);
        host.Receive(2, 0, new Resume { SessionToken = token, ProtocolVersion = ProtocolFiles.Version });
        Assert.Equal(ResumeResult.Ok, host.Last<ResumeReply>(2).Result);
        Assert.Empty(host.To(2).Select(m => m.body).OfType<PlayerSync>()); // 推半份会把客户端那个模块清成默认值：这次不推
        Assert.Contains(host.Logs, l => l.StartsWith("ERROR [Net]") && l.Contains("not pushed"));

        fail = false;
        host.Receive(2, 2, new BuyExpPack { PackId = "exp_small" }); // 会话照常
        Assert.NotNull(host.Last<GrowthReply>(2));
    }

    // ---- 去重的记录持久化、重启后恢复 ----

    [Fact]
    public void AfterARestartAResentRequestIsNotHandledTwice()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        host.Receive(1, 2, new DevCommand { Name = "add-gold", Args = { "100" } });
        host.Receive(1, 3, new BuyExpPack { PackId = "exp_small" });
        long goldAfterBuy = host.Last<GrowthReply>(1).Growth.Gold;
        string token = host.LatestToken(1);

        host.Restart(); // 服务器重启：内存里的会话都没了
        host.NowMs += 5_000;
        host.Connect(2);
        host.Receive(2, 0, new Resume { SessionToken = token, ProtocolVersion = ProtocolFiles.Version });
        var resumed = host.Last<ResumeReply>(2);
        Assert.Equal(ResumeResult.Ok, resumed.Result);
        Assert.Equal(3u, resumed.LastRequestId);
        Assert.Equal(goldAfterBuy, GrowthPart(host.Last<PlayerSync>(2).Player).Gold); // 恢复后推全量

        host.Receive(2, 3, new BuyExpPack { PackId = "exp_small" }); // 断线前的请求重发：回原来的结果，不再扣钱
        Assert.Equal(goldAfterBuy, host.Last<GrowthReply>(2).Growth.Gold);
        Assert.Equal(goldAfterBuy, host.StoredGrowth("tester").Gold);
        host.Receive(2, 4, new BuyExpPack { PackId = "exp_small" }); // 新的请求照常处理
        Assert.True(host.Last<GrowthReply>(2).Growth.Gold < goldAfterBuy);
    }

    [Fact]
    public void AReplayedReplyIsFollowedByAFreshFullSync()
    {
        // 买经验包的回复丢了，之后服务器主动改了一次数值（开发指令加金币）、通知也丢了；
        // 恢复会话后客户端重发买经验包，拿到的是缓存的原回复（旧数值），之后要再收到一次最新的全量，最后看到的才是最新的。
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        host.Receive(1, 2, new DevCommand { Name = "add-gold", Args = { "100" } });
        host.Receive(1, 3, new BuyExpPack { PackId = "exp_small" });
        long goldAfterBuy = host.Last<GrowthReply>(1).Growth.Gold;
        host.Receive(1, 4, new DevCommand { Name = "add-gold", Args = { "1000" } });
        long latest = host.StoredGrowth("tester").Gold;
        Assert.Equal(goldAfterBuy + 1000, latest);
        string token = host.LatestToken(1);

        host.Disconnect(1);
        host.Connect(2);
        host.Receive(2, 0, new Resume { SessionToken = token, ProtocolVersion = ProtocolFiles.Version });
        Assert.Equal(ResumeResult.Ok, host.Last<ResumeReply>(2).Result);
        Assert.Equal(latest, GrowthPart(host.Last<PlayerSync>(2).Player).Gold); // 恢复后推全量

        int before = host.To(2).Count;
        host.Receive(2, 3, new BuyExpPack { PackId = "exp_small" }); // 重发：回缓存的原回复（旧数值）
        var after = host.To(2).Skip(before).Select(m => m.body).ToList();
        Assert.Equal(2, after.Count);
        Assert.Equal(goldAfterBuy, Assert.IsType<GrowthReply>(after[0]).Growth.Gold);
        Assert.Equal(latest, GrowthPart(Assert.IsType<PlayerSync>(after[1]).Player).Gold); // 紧跟着最新的全量
        Assert.Equal(latest, host.StoredGrowth("tester").Gold); // 没有处理两次
    }

    [Fact]
    public void DevExpireAfterLoginIsNotRestored()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        string token = host.LatestToken(1);
        host.Receive(1, 2, new DevCommand { Name = "expire" });
        host.Disconnect(1);
        host.Connect(2);
        host.Receive(2, 0, new Resume { SessionToken = token, ProtocolVersion = ProtocolFiles.Version });
        Assert.Equal(ResumeResult.Expired, host.Last<ResumeReply>(2).Result); // 不会被当成"服务器重启"恢复回来
    }

    [Fact]
    public void RestoreIsRefusedAfterLoggingInAgainElsewhere()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        string oldToken = host.LatestToken(1);
        host.Restart();
        host.Hello(2);
        Login(host, 2, 1); // 别处又登录了：存下来的去重记录换成新会话的
        host.Connect(3);
        host.Receive(3, 0, new Resume { SessionToken = oldToken, ProtocolVersion = ProtocolFiles.Version });
        Assert.Equal(ResumeResult.Expired, host.Last<ResumeReply>(3).Result);
    }

    [Fact]
    public void FailedSaveRollsBackAndAnswersServerError()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        host.Receive(1, 2, new DevCommand { Name = "add-gold", Args = { "100" } });
        host.Store.FailNextSave = true;
        host.Receive(1, 3, new BuyExpPack { PackId = "exp_small" });
        Assert.Equal(RequestErrorCode.ServerError, host.Last<RequestError>(1).Code);
        Assert.Equal(100, host.Modules!.Growth.SaveOf(host.OnlineState("tester")).Gold); // 内存里的改动丢掉了
        host.Receive(1, 3, new BuyExpPack { PackId = "exp_small" }); // 没记进去重：重发时照常处理
        Assert.Equal(GrowthResult.Ok, host.Last<GrowthReply>(1).Result);
    }

    [Fact]
    public void KickedSessionIsNotRestoredFromItsToken()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        string token = host.LatestToken(1);
        host.Receive(1, 2, new DevCommand { Name = "kick" });
        Assert.Equal(KickReason.ByDeveloper, host.Last<Kicked>(1).Reason);
        host.Disconnect(1);
        host.Connect(2);
        host.Receive(2, 0, new Resume { SessionToken = token, ProtocolVersion = ProtocolFiles.Version });
        Assert.Equal(ResumeResult.Expired, host.Last<ResumeReply>(2).Result); // 令牌带着玩家号，但被踢的会话不会被当成"服务器重启"恢复回来
        Assert.Equal(0, host.Modules!.Players.OnlineCount);
    }

    [Fact]
    public void FailedRollbackKicksTheSessionInsteadOfKeepingUnsavedChanges()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        host.Receive(1, 2, new DevCommand { Name = "add-gold", Args = { "100" } });
        host.Store.FailNextSave = true;
        host.Store.FailNextLoad = true; // 存储坏了：保存失败，撤销时也读不了
        host.Receive(1, 3, new BuyExpPack { PackId = "exp_small" });
        Assert.Equal(KickReason.Unspecified, host.Last<Kicked>(1).Reason);
        Assert.True(host.Closed.ContainsKey(1));
        Assert.Equal(0, host.Modules!.Players.OnlineCount); // 没存上的改动跟着会话一起丢掉
        Assert.Equal(100, host.StoredGrowth("tester").Gold);

        host.Disconnect(1);
        host.Hello(2);
        var player = Login(host, 2, 1); // 重新登录时从存储读
        Assert.Equal(100, GrowthPart(player).Gold);
    }

    [Fact]
    public void FailedSaveKeepsTheMatchClaimable()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        string gameplay = TestHost.Tables.TbGameplayReward.DataList[0].Id;
        host.Receive(1, 2, new StartGameplay { GameplayId = gameplay });
        string match = host.Last<StartGameplayReply>(1).MatchId;
        host.Store.FailNextSave = true;
        host.Receive(1, 3, new ClaimReward { GameplayId = gameplay, MatchId = match, Score = 2 });
        Assert.Equal(RequestErrorCode.ServerError, host.Last<RequestError>(1).Code);
        host.Receive(1, 3, new ClaimReward { GameplayId = gameplay, MatchId = match, Score = 2 }); // 重发：那一局还在，照常领
        Assert.Equal(GrowthResult.Ok, host.Last<GrowthReply>(1).Result);
        Assert.Equal(2L * TestHost.Tables.TbGameplayReward.DataList[0].GoldPerHit, host.StoredGrowth("tester").Gold);
    }

    [Fact]
    public void FailedSaveDropsTheStartedMatch()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        string gameplay = TestHost.Tables.TbGameplayReward.DataList[0].Id;
        var state = host.Modules!.Players.Online(host.Store.FindByAccount("tester")!.Id)!;
        for (int i = 0; i < GrowthModuleMax; i++) host.Receive(1, (uint)(2 + i), new StartGameplay { GameplayId = gameplay });
        var before = host.Modules.Growth.OpenMatchesOf(state).ToList();
        host.Store.FailNextSave = true;
        host.Receive(1, (uint)(2 + GrowthModuleMax), new StartGameplay { GameplayId = gameplay }); // 满了：会挤掉最早的一局
        Assert.Equal(RequestErrorCode.ServerError, host.Last<RequestError>(1).Code);
        Assert.Equal(before, host.Modules.Growth.OpenMatchesOf(state)); // 新开的那一局撤掉，挤掉的那一局放回去
    }

    const int GrowthModuleMax = JunoFramework.Server.Logic.Growth.GrowthModule.MaxOpenMatches;

    [Fact]
    public void GoldThatWouldOverflowIsRefused()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        host.Receive(1, 2, new DevCommand { Name = "add-gold", Args = { long.MaxValue.ToString() } });
        Assert.True(host.Last<DevCommandReply>(1).Ok);
        host.Receive(1, 3, new DevCommand { Name = "add-gold", Args = { "1" } });
        Assert.False(host.Last<DevCommandReply>(1).Ok);
        string gameplay = TestHost.Tables.TbGameplayReward.DataList[0].Id;
        host.Receive(1, 4, new StartGameplay { GameplayId = gameplay });
        host.Receive(1, 5, new ClaimReward { GameplayId = gameplay, Score = 1 });
        Assert.Equal(GrowthResult.InvalidRequest, host.Last<GrowthReply>(1).Result);
        Assert.Equal(long.MaxValue, host.StoredGrowth("tester").Gold);
    }

    [Fact]
    public void TruncatedSavedRepliesCountAsNone()
    {
        var host = Host();
        var session = host.Logic.CreateSession("0123456789abcdef0123456789abcdef");
        var data = new List<byte>();
        data.AddRange(BitConverter.GetBytes(1)); // 1 条
        data.AddRange(BitConverter.GetBytes(5u)); // 编号 5
        data.AddRange(BitConverter.GetBytes(10)); // 说是 10 字节
        data.AddRange(new byte[] { 1, 2, 3 }); // 只有 3 字节
        session.LoadReplies(5, data.ToArray(), 64);
        Assert.Equal(5u, session.LastRequestId);
        Assert.Equal(0, BitConverter.ToInt32(session.SaveReplies(), 0)); // 坏了就当没有最近的回复
    }

    [Fact]
    public void FailedLoginSaveUndoesTheLogin()
    {
        var host = Host();
        host.Hello(1);
        host.Store.FailNextSave = true;
        host.Receive(1, 1, new PasswordLogin { Account = "tester", Password = "pw" });
        Assert.Equal(RequestErrorCode.ServerError, host.Last<RequestError>(1).Code);
        Assert.Equal(0, host.Modules!.Players.OnlineCount);
        Login(host, 1, 2, password: "pw"); // 账号已经建了（注册在保存之前），再登录照常
    }
}
