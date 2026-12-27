using JunoFramework.Protocol;
using JunoFramework.Protocol.Growth;
using JunoFramework.Protocol.Login;
using JunoFramework.Protocol.Net;
using JunoFramework.Protocol.Player;
using JunoFramework.Server.Logic.Growth;
using JunoFramework.Server.Logic.Players;

namespace JunoFramework.Server.Tests;

/// <summary>
/// 各模块存自己的那份（PlayerModule.AddSavePart / AddTempPart）：新玩家的默认值、只写变了的、后加的模块、
/// 两个模块一起改时保存失败都回到原样、解析不了时进不来也不清数据、库里没登记的模块原样留着、名字的规矩、临时数据每次登录是新的。
/// 测试用的模块拿协议里现成的消息（DevCommandReply）当存档消息。
/// </summary>
public class PlayerSaveTests
{
    static TestHost Host() => new(modules: true);

    static void Login(TestHost host, long connection, uint requestId, string account = "tester")
    {
        host.Receive(connection, requestId, new PasswordLogin { Account = account, Password = "pw-1" });
        Assert.Equal(LoginResult.Ok, host.Last<LoginReply>(connection).Result);
    }

    [Fact]
    public void ANewPlayerGetsTheDefaultsAndEachModuleIsStoredInItsOwnRow()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        var record = host.Store.FindByAccount("tester")!;
        Assert.Equal(new[] { "daily_reward", "growth" }, record.Modules.Keys.OrderBy(k => k)); // 登录那次就存上了
        Assert.Equal(TestHost.Tables.TbGrowthGlobal.StartLevel, host.StoredGrowth("tester").Level);
        Assert.Equal(new[] { "growth", "daily_reward" }, host.Store.LastSavedModules); // 按登记的先后
    }

    [Fact]
    public void OnlyTheModulesThatChangedAreWritten()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        host.Receive(1, 2, new DevCommand { Name = "add-gold", Args = { "100" } });
        Assert.Equal(new[] { "growth" }, host.Store.LastSavedModules);
        int saves = host.Store.SaveCount;
        host.Receive(1, 3, new StartGameplay { GameplayId = TestHost.Tables.TbGameplayReward.DataList[0].Id }); // 只改临时数据
        Assert.Equal(saves + 1, host.Store.SaveCount); // 框架的字段（去重记录）照样存
        Assert.Empty(host.Store.LastSavedModules);
        host.Receive(1, 4, new BuyExpPack { PackId = "nope" }); // 被拒的请求：成长没变
        Assert.Empty(host.Store.LastSavedModules);

        host.Hello(2);
        Login(host, 2, 1); // 别处登录：登录次数变了，成长没变
        Assert.Empty(host.Store.LastSavedModules);
        Assert.Equal(2, host.Store.FindByAccount("tester")!.LoginCount);
    }

    [Fact]
    public void AModuleAddedLaterStartsFromItsDefaultAndIsKeptAcrossRestarts()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1); // 老玩家：还没有这个模块
        host.Restart();
        var extra = host.Modules!.Players.AddSavePart("test_extra", () => new DevCommandReply { Message = "default" });
        var players = host.Modules.Players;
        host.Logic.HandleDev("set-extra", (context, args) =>
        {
            extra.Of(players.Of(context.Session)!).Message = args[0];
            return new DevCommandReply { Ok = true };
        });
        host.Hello(2);
        Login(host, 2, 1);
        Assert.Equal("default", extra.Of(host.OnlineState("tester")).Message);
        Assert.Contains("test_extra", host.Store.FindByAccount("tester")!.Modules.Keys); // 第一次保存时存上
        host.Receive(2, 2, new DevCommand { Name = "set-extra", Args = { "changed" } });
        Assert.Equal(new[] { "test_extra" }, host.Store.LastSavedModules);

        host.Restart();
        var again = host.Modules.Players.AddSavePart("test_extra", () => new DevCommandReply { Message = "default" });
        host.Hello(3);
        Login(host, 3, 1);
        Assert.Equal("changed", again.Of(host.OnlineState("tester")).Message);
        Assert.Equal(TestHost.Tables.TbGrowthGlobal.StartLevel, host.StoredGrowth("tester").Level); // 成长那份没受影响
    }

    [Fact]
    public void WhenSavingTwoChangedModulesFailsBothGoBackAndTheRequestIsNotRemembered()
    {
        var host = Host();
        var extra = host.Modules!.Players.AddSavePart("test_extra", () => new DevCommandReply { Message = "before" });
        var players = host.Modules.Players;
        var growth = host.Modules.Growth;
        host.Logic.HandleDev("touch-both", (context, args) =>
        {
            var state = players.Of(context.Session)!;
            growth.SaveOf(state).Gold += 7;
            extra.Of(state).Message = "after";
            return new DevCommandReply { Ok = true };
        });
        host.Hello(1);
        Login(host, 1, 1);

        host.Store.FailNextSave = true;
        host.Receive(1, 2, new DevCommand { Name = "touch-both" });
        Assert.Equal(RequestErrorCode.ServerError, host.Last<RequestError>(1).Code);
        var state = host.OnlineState("tester");
        Assert.Equal(0, growth.SaveOf(state).Gold); // 内存里两个都回到原样
        Assert.Equal("before", extra.Of(state).Message);
        Assert.Equal(0, host.StoredGrowth("tester").Gold); // 存储里也没变

        host.Receive(1, 2, new DevCommand { Name = "touch-both" }); // 没记进去重：重发照常处理
        Assert.True(host.Last<DevCommandReply>(1).Ok);
        Assert.Equal(new[] { "growth", "test_extra" }, host.Store.LastSavedModules); // 签到没变：不写
        Assert.Equal(7, host.StoredGrowth("tester").Gold);
        Assert.Equal("after", DevCommandReply.Parser.ParseFrom(host.Store.FindByAccount("tester")!.Modules["test_extra"]).Message);
    }

    [Fact]
    public void ASaveThatCannotBeReadKeepsThePlayerOutWithoutTouchingAnything()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        var record = host.Store.FindByAccount("tester")!;
        record.Modules["growth"] = new byte[] { 0xFF, 0xFF, 0xFF }; // 坏了的存档
        host.Store.Save(record, new[] { "growth" });
        int logins = record.LoginCount;

        host.Hello(2);
        host.Receive(2, 1, new PasswordLogin { Account = "tester", Password = "pw-1" });
        Assert.Equal(RequestErrorCode.ServerError, host.Last<RequestError>(2).Code);
        Assert.Empty(host.To(1).Select(m => m.body).OfType<Kicked>()); // 别处登录着的旧会话没被踢
        Assert.False(host.Closed.ContainsKey(1));
        var after = host.Store.FindByAccount("tester")!;
        Assert.Equal(logins, after.LoginCount); // 登录次数没加
        Assert.Equal(new byte[] { 0xFF, 0xFF, 0xFF }, after.Modules["growth"]); // 数据不动
        Assert.Contains(host.Logs, l => l.StartsWith("ERROR [Store]") && l.Contains("'growth'"));

        // 服务器重启后凭令牌恢复会话：马上回"过期"（不让客户端等到超时）
        string token = host.LatestToken(1);
        host.Restart();
        host.Connect(3);
        host.Receive(3, 0, new Resume { SessionToken = token, ProtocolVersion = ProtocolFiles.Version });
        Assert.Equal(ResumeResult.Expired, host.Last<ResumeReply>(3).Result);
        Assert.Contains(host.Logs, l => l.StartsWith("ERROR [Net] cannot restore session"));
    }

    [Fact]
    public void SavedDataOfAModuleNobodyAddsIsKeptAsItIs()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        var record = host.Store.FindByAccount("tester")!;
        record.Modules["removed_module"] = new byte[] { 1, 2, 3 };
        host.Store.Save(record, new[] { "removed_module" });

        host.Hello(2);
        Login(host, 2, 1);
        host.Receive(2, 2, new DevCommand { Name = "add-gold", Args = { "5" } });
        Assert.Equal(new byte[] { 1, 2, 3 }, host.Store.FindByAccount("tester")!.Modules["removed_module"]);
        host.Hello(3);
        Login(host, 3, 1);
        Assert.Single(host.Logs, l => l.StartsWith("INFO [Store]") && l.Contains("'removed_module'")); // 只报一次
    }

    [Fact]
    public void SavePartNamesFollowTheRules()
    {
        var players = Host().Modules!.Players;
        Assert.Throws<ArgumentException>(() => players.AddSavePart("Growth2", () => new DevCommandReply()));
        Assert.Throws<ArgumentException>(() => players.AddSavePart("2nd", () => new DevCommandReply()));
        Assert.Throws<ArgumentException>(() => players.AddSavePart("with-dash", () => new DevCommandReply()));
        Assert.Throws<ArgumentException>(() => players.AddSavePart("", () => new DevCommandReply()));
        Assert.Throws<InvalidOperationException>(() => players.AddSavePart("growth", () => new DevCommandReply())); // 成长模块已经用了这个名字
        players.AddSavePart("ok_name_2", () => new DevCommandReply());

        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        Assert.Throws<InvalidOperationException>(() => host.Modules!.Players.AddSavePart("too_late", () => new DevCommandReply())); // 已经有玩家进来了
    }

    [Fact]
    public void TempPartsStartFreshOnEachLogin()
    {
        var host = Host();
        host.Hello(1);
        Login(host, 1, 1);
        host.Receive(1, 2, new StartGameplay { GameplayId = TestHost.Tables.TbGameplayReward.DataList[0].Id });
        Assert.Single(host.Modules!.Growth.OpenMatchesOf(host.OnlineState("tester")));
        host.Hello(2);
        Login(host, 2, 1);
        Assert.Empty(host.Modules.Growth.OpenMatchesOf(host.OnlineState("tester")));
    }
}
