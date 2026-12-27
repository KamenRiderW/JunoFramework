using JunoFramework.Protocol.Login;
using JunoFramework.Protocol.Net;
using JunoFramework.Server.Logic;
using JunoFramework.Server.Logic.Login.Sdk;

namespace JunoFramework.Server.Tests;

/// <summary>
/// SDK 账号服务：注册、登录、刷新、登出、过期；给游戏登录的票据（只能用一次、会过期、长期令牌不认）；
/// 游戏登录时按渠道验证；清理测试账号的开发指令；并发注册、并发刷新（用屏障确定两个请求都过了检查再写）。SQLite 的存储另见 SqliteSdkAccountStoreTests。
/// </summary>
public class SdkTests
{
    const long DayMs = 24L * 3600_000;

    static TestHost Host(Action<LogicOptions>? configure = null) => new(configure, modules: true);

    static SdkAuthResult Registered(TestHost host, string account = "sdk_user", string password = "pw-1")
    {
        var result = host.Sdk.Register(account, password);
        Assert.True(result.Ok, result.Message);
        return result;
    }

    static SdkLogin GameLogin(SdkAuthResult user, string? token = null, string channel = SdkAccounts.ChannelName) =>
        new() { Channel = channel, UserId = user.UserId, Token = token ?? user.Ticket };

    [Fact]
    public void RegisterThenLoginIssueTokensAndTicketsForTheSameUser()
    {
        var host = Host();
        var registered = Registered(host);
        Assert.Equal("10001", registered.UserId); // 编号从 10001 开始
        Assert.False(string.IsNullOrEmpty(registered.Token));
        Assert.False(string.IsNullOrEmpty(registered.Ticket));
        Assert.NotEqual(registered.Token, registered.Ticket);
        Assert.Equal(host.NowMs + TestHost.SdkTokenDays * DayMs, registered.ExpiresAtMs);
        Assert.StartsWith("pbkdf2-sha256$", host.SdkStore.FindByAccount("sdk_user")!.PasswordHash);

        var login = host.Sdk.Login("sdk_user", "pw-1");
        Assert.True(login.Ok);
        Assert.Equal(registered.UserId, login.UserId);
        Assert.NotEqual(registered.Token, login.Token);
        Assert.NotEqual(registered.Ticket, login.Ticket);
        Assert.Equal(2, host.SdkStore.TokenCount);
        Assert.Equal(2, host.SdkStore.TicketCount);
        Assert.True(host.Sdk.Refresh(registered.Token).Ok); // 几台设备的令牌同时有效
        Assert.True(host.Sdk.Refresh(login.Token).Ok);
    }

    [Theory]
    [InlineData("", "pw")]
    [InlineData("a b", "pw")]
    [InlineData("玩家", "pw")]
    [InlineData("ok_name", "")]
    public void InvalidInputIsRejected(string account, string password)
    {
        var host = Host();
        Assert.Equal(SdkError.InvalidInput, host.Sdk.Register(account, password).Error);
        Assert.Equal(SdkError.InvalidInput, host.Sdk.Login(account, password).Error);
        Assert.Null(host.SdkStore.FindByAccount(account));
        Assert.Equal(SdkError.InvalidInput, host.Sdk.Register("ok_name", new string('x', SdkAccounts.MaxPasswordLength + 1)).Error);
    }

    [Fact]
    public void TakenNameAndWrongPasswordAreRefused()
    {
        var host = Host();
        Registered(host);
        Assert.Equal(SdkError.NameTaken, host.Sdk.Register("sdk_user", "other").Error);
        Assert.Equal(SdkError.WrongPassword, host.Sdk.Login("sdk_user", "wrong").Error);
        Assert.Equal(SdkError.WrongPassword, host.Sdk.Login("nobody", "pw-1").Error); // 没有这个账号也回"密码不对"
    }

    [Fact]
    public void RefreshRotatesTheTokenAndLogoutRevokesIt()
    {
        var host = Host();
        var first = Registered(host);
        host.NowMs += 3600_000;
        var refreshed = host.Sdk.Refresh(first.Token);
        Assert.True(refreshed.Ok, refreshed.Message);
        Assert.Equal(first.UserId, refreshed.UserId);
        Assert.Equal(host.NowMs + TestHost.SdkTokenDays * DayMs, refreshed.ExpiresAtMs); // 有效期重新算
        Assert.False(string.IsNullOrEmpty(refreshed.Ticket)); // 自动登录也发新票据
        Assert.NotEqual(first.Ticket, refreshed.Ticket);
        Assert.Equal(1, host.SdkStore.TokenCount); // 旧的作废
        var again = host.Sdk.Refresh(first.Token);
        Assert.Equal(SdkError.TokenInvalid, again.Error);

        Assert.True(host.Sdk.Logout(refreshed.Token).Ok);
        var afterLogout = host.Sdk.Refresh(refreshed.Token);
        Assert.Equal(SdkError.TokenInvalid, afterLogout.Error);
        Assert.Contains("revoked", afterLogout.Message);
        Assert.True(host.Sdk.Logout(refreshed.Token).Ok); // 再登出一次也算成功
        Assert.True(host.Sdk.Logout(null!).Ok);
    }

    [Fact]
    public void ExpiredTokensAndTicketsAreRefusedAndCleanedUp()
    {
        var host = Host();
        var first = Registered(host);
        host.NowMs += TestHost.SdkTokenDays * DayMs; // 正好到期
        var refreshed = host.Sdk.Refresh(first.Token);
        Assert.Equal(SdkError.TokenInvalid, refreshed.Error);
        Assert.Contains("expired", refreshed.Message);
        Assert.Equal(1, host.SdkStore.TokenCount);
        Assert.Equal(1, host.SdkStore.TicketCount);
        Assert.True(host.Sdk.Login("sdk_user", "pw-1").Ok); // 发新令牌时清掉过期的
        Assert.Equal(1, host.SdkStore.TokenCount);
        Assert.Equal(1, host.SdkStore.TicketCount);
    }

    [Fact]
    public void GameLoginAcceptsATicketOnceAndOnlyForItsUser()
    {
        var host = Host(o => o.DevMode = false); // 正式模式也认渠道 junoframework
        var alice = Registered(host, "alice");
        var bob = Registered(host, "bob");

        host.Hello(1);
        host.Receive(1, 1, GameLogin(alice, bob.Ticket)); // 别人的票据：不通过，而且这张票据用掉了
        Assert.Equal(LoginResult.InvalidSdkToken, host.Last<LoginReply>(1).Result);
        Assert.Contains("another user", host.Last<LoginReply>(1).Message);
        host.Receive(1, 2, GameLogin(bob));
        Assert.Contains("already used", host.Last<LoginReply>(1).Message);
        host.Receive(1, 3, GameLogin(alice, "forged"));
        Assert.Equal(LoginResult.InvalidSdkToken, host.Last<LoginReply>(1).Result);
        host.Receive(1, 4, GameLogin(alice, alice.Token)); // 长期令牌不认
        Assert.Equal(LoginResult.InvalidSdkToken, host.Last<LoginReply>(1).Result);
        host.Receive(1, 5, GameLogin(alice, channel: "other")); // 没有验证器的渠道：票据不会被用掉
        Assert.Equal(LoginResult.InvalidSdkToken, host.Last<LoginReply>(1).Result);
        Assert.Contains("no verifier", host.Last<LoginReply>(1).Message);

        host.Receive(1, 6, GameLogin(alice));
        var reply = host.Last<LoginReply>(1);
        Assert.Equal(LoginResult.Ok, reply.Result);
        Assert.Equal($"junoframework:{alice.UserId}", reply.Player.Account);
        Assert.Equal($"Player-{alice.UserId}", reply.Player.Name);
        Assert.True(reply.Player.IsNewPlayer);
        Assert.Null(host.Store.FindByAccount($"junoframework:{alice.UserId}")!.PasswordHash);

        host.Hello(2);
        host.Receive(2, 1, GameLogin(alice)); // 同一张票据再用一次
        Assert.Equal(LoginResult.InvalidSdkToken, host.Last<LoginReply>(2).Result);
        Assert.Contains("already used", host.Last<LoginReply>(2).Message);

        // 拒绝时服务器打原因（[Login]），日志里没有凭证本身
        Assert.Contains(host.Logs, l => l.Contains("[Login]") && l.Contains("not accepted") && l.Contains("another user"));
        foreach (string secret in new[] { alice.Ticket, alice.Token, bob.Ticket, bob.Token })
            Assert.DoesNotContain(host.Logs, l => l.Contains(secret));
    }

    [Fact]
    public void ExpiredTicketIsRefusedAndRefreshGivesANewOne()
    {
        var host = Host();
        var user = Registered(host);
        host.NowMs += TestHost.SdkTicketSeconds * 1000L; // 正好到期
        host.Hello(1);
        host.Receive(1, 1, GameLogin(user));
        Assert.Equal(LoginResult.InvalidSdkToken, host.Last<LoginReply>(1).Result);
        Assert.Contains("expired", host.Last<LoginReply>(1).Message);

        var refreshed = host.Sdk.Refresh(user.Token); // 长期令牌还有效：自动登录换一张新票据
        Assert.True(refreshed.Ok, refreshed.Message);
        host.Receive(1, 2, GameLogin(refreshed));
        Assert.Equal(LoginResult.Ok, host.Last<LoginReply>(1).Result);
    }

    [Fact]
    public void DevDeleteSdkAccountRemovesTheAccountAndItsPlayer()
    {
        var host = Host();
        var user = Registered(host);
        host.Hello(1);
        host.Receive(1, 1, GameLogin(user));
        Assert.Equal(LoginResult.Ok, host.Last<LoginReply>(1).Result);
        Assert.True(host.Sdk.Login("sdk_user", "pw-1").Ok); // 再留一张没用的票据
        Assert.Equal(1, host.SdkStore.TicketCount);

        host.Hello(2);
        host.Receive(2, 1, new DevCommand { Name = "delete-sdk-account", Args = { "sdk_user" } });
        var reply = host.Last<DevCommandReply>(2);
        Assert.True(reply.Ok);
        Assert.Contains($"user {user.UserId}", reply.Message);
        Assert.Null(host.SdkStore.FindByAccount("sdk_user"));
        Assert.Null(host.Store.FindByAccount($"junoframework:{user.UserId}"));
        Assert.Equal(0, host.SdkStore.TokenCount);
        Assert.Equal(0, host.SdkStore.TicketCount);
        Assert.Equal(KickReason.ByDeveloper, host.Last<Kicked>(1).Reason); // 在线的被踢

        host.Receive(2, 2, new DevCommand { Name = "delete-sdk-account", Args = { "sdk_user" } });
        Assert.StartsWith("no SDK account", host.Last<DevCommandReply>(2).Message);
    }

    [Fact]
    public void FailedCleanupOnlyLogs()
    {
        var host = Host();
        var store = new PausingSdkStore(new MemorySdkAccountStore()) { FailCleanup = true };
        var sdk = new SdkAccounts(store, host, host, TestHost.SdkTokenDays, TestHost.SdkTicketSeconds, passwordIterations: 1000);
        var registered = sdk.Register("sdk_user", "pw-1");
        Assert.True(registered.Ok, registered.Message);
        Assert.True(sdk.Login("sdk_user", "pw-1").Ok);
        Assert.True(sdk.Refresh(registered.Token).Ok);
        Assert.Contains(host.Logs, l => l.StartsWith("WARN [Sdk] cleaning up expired"));
    }

    [Fact]
    public void LoginModuleRefusesAmbiguousVerifiers()
    {
        var host = new TestHost();
        var players = new JunoFramework.Server.Logic.Players.PlayerModule(host.Logic, host.Store, host);
        Assert.Throws<ArgumentException>(() => new JunoFramework.Server.Logic.Login.LoginModule(host.Logic, players, () => "", host,
            new ISdkTokenVerifier[] { host.Sdk, host.Sdk }, null!));
        Assert.Throws<ArgumentException>(() => new JunoFramework.Server.Logic.Login.LoginModule(host.Logic, players, () => "", host,
            new ISdkTokenVerifier[] { new FixedVerifier(JunoFramework.Server.Logic.Login.LoginModule.FakeSdkChannel) }, null!));
    }

    [Fact]
    public void OtherChannelsUseTheirOwnVerifier()
    {
        var host = new TestHost(o => o.DevMode = false);
        var modules = new ServerModules(host.Logic, host.Store, () => TestHost.Tables, host, passwordIterations: 1000,
            sdkVerifiers: new ISdkTokenVerifier[] { new FixedVerifier("acme") });
        Assert.Null(modules.Sdk);
        host.Hello(1);
        host.Receive(1, 1, new SdkLogin { Channel = SdkAccounts.ChannelName, UserId = "1", Token = "x" }); // 没装本项目的 SDK
        Assert.Contains("no verifier", host.Last<LoginReply>(1).Message);
        host.Receive(1, 2, new SdkLogin { Channel = "acme", UserId = "u7", Token = "wrong" });
        Assert.Contains("acme says no", host.Last<LoginReply>(1).Message);
        host.Receive(1, 3, new SdkLogin { Channel = "acme", UserId = "u7", Token = "good" });
        var reply = host.Last<LoginReply>(1);
        Assert.Equal(LoginResult.Ok, reply.Result);
        Assert.Equal("acme:u7", reply.Player.Account);
        Assert.Equal("Player-u7", reply.Player.Name);
    }

    public static TheoryData<string> StoreKinds => new() { "memory", "sqlite" };

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task RacingRegistrationsOfOneNameMakeOneAccount(string kind)
    {
        using var stores = new StoreUnderTest(kind);
        var host = new TestHost();
        var sdk = new SdkAccounts(stores.Pausing, host, host, TestHost.SdkTokenDays, TestHost.SdkTicketSeconds, passwordIterations: 1000);
        stores.Pausing.AfterFindByAccount = new Barrier(2); // 两个请求都查过"名字没人用"以后才往下走
        var results = await RunTwice(() => sdk.Register("racer", "pw"));
        Assert.Equal(1, results.Count(r => r.Ok));
        var loser = results.Single(r => !r.Ok);
        Assert.Equal(SdkError.NameTaken, loser.Error);
        Assert.Equal(2, stores.Pausing.CreateCalls); // 两个都走到了建账号那一步：是存储的唯一约束挡住的
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task RacingRefreshesOfOneTokenRotateItOnce(string kind)
    {
        using var stores = new StoreUnderTest(kind);
        var host = new TestHost();
        var sdk = new SdkAccounts(stores.Pausing, host, host, TestHost.SdkTokenDays, TestHost.SdkTicketSeconds, passwordIterations: 1000);
        var registered = sdk.Register("racer", "pw");
        Assert.True(registered.Ok, registered.Message);
        stores.Pausing.BeforeReplacingToken = new Barrier(2); // 两个请求都验过旧令牌以后才去换
        var results = await RunTwice(() => sdk.Refresh(registered.Token));
        var winner = Assert.Single(results, r => r.Ok);
        var loser = results.Single(r => !r.Ok);
        Assert.Equal(SdkError.TokenInvalid, loser.Error);
        Assert.Contains("already used", loser.Message);
        stores.Pausing.BeforeReplacingToken = null;
        Assert.True(sdk.Refresh(winner.Token).Ok); // 赢的那个的新令牌能用，输的那个什么都没写
        Assert.Equal(SdkError.TokenInvalid, sdk.Refresh(registered.Token).Error);
    }

    /// <summary>在两个线程上同时做（屏障在存储里），最多等 30 秒。</summary>
    static Task<SdkAuthResult[]> RunTwice(Func<SdkAuthResult> work) => Task.WhenAll(Task.Run(work), Task.Run(work)).WaitAsync(TimeSpan.FromSeconds(30));

    /// <summary>测试用的渠道验证器：令牌是 "good" 就通过。</summary>
    sealed class FixedVerifier(string channel) : ISdkTokenVerifier
    {
        public string Channel => channel;

        public Task<SdkVerifyResult> VerifyAsync(string userId, string token, CancellationToken ct) =>
            Task.FromResult(token == "good" ? SdkVerifyResult.Accept() : SdkVerifyResult.Reject($"{channel} says no"));
    }

    /// <summary>内存或 SQLite（临时文件）的存储，外面包一层 PausingSdkStore。</summary>
    sealed class StoreUnderTest : IDisposable
    {
        readonly TempSqliteFile? _file;

        public StoreUnderTest(string kind)
        {
            ISdkAccountStore inner;
            if (kind == "sqlite")
            {
                _file = new TempSqliteFile();
                inner = new JunoFramework.Server.Hosting.SqliteSdkAccountStore(_file.Path, new ListLog());
            }
            else inner = new MemorySdkAccountStore();
            Pausing = new PausingSdkStore(inner);
        }

        public PausingSdkStore Pausing { get; }

        public void Dispose() => _file?.Dispose();
    }
}

/// <summary>包一层存储，在指定的地方用屏障停下（让并发的两个请求确定都过了检查再写），或者让清理出错。</summary>
sealed class PausingSdkStore(ISdkAccountStore inner) : ISdkAccountStore
{
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    int _createCalls;

    /// <summary>不是 null 时：FindByAccount 查完后在这里等齐。</summary>
    public Barrier? AfterFindByAccount { get; set; }

    /// <summary>不是 null 时：换令牌（IssueTokens 带旧令牌）之前在这里等齐。</summary>
    public Barrier? BeforeReplacingToken { get; set; }

    public bool FailCleanup { get; set; }

    public int CreateCalls => Volatile.Read(ref _createCalls);

    public SdkAccountRecord FindByAccount(string account)
    {
        var record = inner.FindByAccount(account);
        if (AfterFindByAccount is { } barrier) Assert.True(barrier.SignalAndWait(Wait), "the other request did not reach the check");
        return record;
    }

    public SdkAccountRecord Load(long id) => inner.Load(id);

    public SdkAccountRecord Create(SdkAccountRecord record)
    {
        Interlocked.Increment(ref _createCalls);
        return inner.Create(record);
    }

    public bool Delete(long id) => inner.Delete(id);

    public bool IssueTokens(string replacedTokenHash, SdkTokenRecord token, SdkTicketRecord ticket)
    {
        if (replacedTokenHash != null && BeforeReplacingToken is { } barrier) Assert.True(barrier.SignalAndWait(Wait), "the other request did not reach the replace");
        return inner.IssueTokens(replacedTokenHash, token, ticket);
    }

    public SdkTokenRecord FindToken(string tokenHash) => inner.FindToken(tokenHash);

    public bool DeleteToken(string tokenHash) => inner.DeleteToken(tokenHash);

    public SdkTicketRecord TakeTicket(string ticketHash) => inner.TakeTicket(ticketHash);

    public int DeleteExpired(long nowMs) => FailCleanup ? throw new InvalidOperationException("cleanup failed (test)") : inner.DeleteExpired(nowMs);
}
