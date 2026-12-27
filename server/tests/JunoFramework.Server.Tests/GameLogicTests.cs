using Google.Protobuf;
using JunoFramework.Protocol;
using JunoFramework.Protocol.Net;
using JunoFramework.Server.Logic;

namespace JunoFramework.Server.Tests;

public class GameLogicTests
{
    // ---- 握手、版本 ----

    [Fact]
    public void HelloCreatesSessionAndToken()
    {
        var host = new TestHost();
        string token = host.Hello(1);
        Assert.False(string.IsNullOrEmpty(token));
        Assert.Equal(1, host.Logic.SessionCount);
        Assert.Equal(host.NowMs, host.Last<HelloReply>(1).ServerTimeMs);
    }

    [Fact]
    public void OlderProtocolNeedsUpdateAndIsClosed()
    {
        var host = new TestHost();
        host.Connect(1);
        host.Receive(1, 0, new Hello { ProtocolVersion = ProtocolFiles.Version - 1 });
        var reply = host.Last<HelloReply>(1);
        Assert.Equal(HelloResult.NeedUpdate, reply.Result);
        Assert.Equal(ProtocolFiles.Version, reply.ServerProtocolVersion);
        Assert.True(host.Closed.ContainsKey(1));
        Assert.Equal(0, host.Logic.SessionCount);
    }

    [Fact]
    public void NewerProtocolIsServerMaintenanceAndIsClosed()
    {
        var host = new TestHost();
        host.Connect(1);
        host.Receive(1, 0, new Hello { ProtocolVersion = ProtocolFiles.Version + 1 });
        var reply = host.Last<HelloReply>(1);
        Assert.Equal(HelloResult.ServerMaintenance, reply.Result);
        Assert.Equal(ProtocolFiles.Version, reply.ServerProtocolVersion);
        Assert.True(host.Closed.ContainsKey(1));
        Assert.Equal(0, host.Logic.SessionCount);
    }

    [Theory]
    [InlineData(-1, ResumeResult.NeedUpdate)]
    [InlineData(1, ResumeResult.ServerMaintenance)]
    public void ResumeWithAnotherProtocolIsRefused(int offset, ResumeResult expected)
    {
        var host = new TestHost();
        string token = host.Hello(1);
        host.Disconnect(1);
        host.Connect(2);
        host.Receive(2, 0, new Resume { SessionToken = token, ProtocolVersion = (uint)(ProtocolFiles.Version + offset) });
        Assert.Equal(expected, host.Last<ResumeReply>(2).Result);
        Assert.True(host.Closed.ContainsKey(2));
        Assert.False(host.Logic.Sessions.Single().IsConnected);
    }

    [Fact]
    public void RequestBeforeHelloIsKicked()
    {
        var host = new TestHost();
        host.Connect(1);
        host.Receive(1, 1, new DevCommand { Name = "echo" });
        Assert.Equal(KickReason.ProtocolError, host.Last<Kicked>(1).Reason);
        Assert.True(host.Closed.ContainsKey(1));
    }

    [Fact]
    public void BadDataIsKicked()
    {
        var host = new TestHost();
        host.Connect(1);
        host.Logic.OnMessage(1, new byte[] { 0xE7, 0x07, 0x00 }); // 不认识的编号 999
        Assert.Equal(KickReason.ProtocolError, host.Last<Kicked>(1).Reason);
    }

    [Fact]
    public void RequestIdZeroForBusinessIsKicked()
    {
        var host = new TestHost();
        host.Hello(1);
        host.Receive(1, 0, new DevCommand { Name = "echo" });
        Assert.Equal(KickReason.ProtocolError, host.Last<Kicked>(1).Reason);
        Assert.Equal(0, host.Logic.SessionCount);
    }

    [Fact]
    public void HeartbeatIsAnsweredEvenBeforeHello()
    {
        var host = new TestHost();
        host.Connect(1);
        host.Receive(1, 0, new Heartbeat { ClientTimeMs = 42, Payload = ByteString.CopyFromUtf8("x") });
        var reply = host.Last<HeartbeatReply>(1);
        Assert.Equal(42, reply.ClientTimeMs);
        Assert.Equal(host.NowMs, reply.ServerTimeMs);
        Assert.Equal("x", reply.Payload.ToStringUtf8());
    }

    // ---- 请求、去重 ----

    [Fact]
    public void RequestsAreHandledOnceAndResentRepliesAreTheSame()
    {
        var host = new TestHost();
        host.Hello(1);
        host.Receive(1, 1, new DevCommand { Name = "echo", Args = { "a" } });
        host.Receive(1, 2, new DevCommand { Name = "echo", Args = { "b" } });
        host.Receive(1, 1, new DevCommand { Name = "echo", Args = { "changed" } }); // 重发：回原来的结果
        var replies = host.To(1).Where(m => m.body is DevCommandReply).ToList();
        Assert.Equal(new uint[] { 1, 2, 1 }, replies.Select(r => r.requestId));
        Assert.Equal(new[] { "a", "b", "a" }, replies.Select(r => ((DevCommandReply)r.body).Message));
    }

    [Fact]
    public void HandlerIsCalledOnceForResentRequest()
    {
        var host = new TestHost();
        int calls = 0;
        host.Logic.Handle<DevCommandReply>((context, request) => // 随便借一个带编号的消息当"业务请求"
        {
            calls++;
            return new DevCommandReply { Ok = true, Message = $"call {calls}" };
        });
        host.Hello(1);
        host.Receive(1, 7, new DevCommandReply());
        host.Receive(1, 7, new DevCommandReply());
        Assert.Equal(1, calls);
        Assert.All(host.To(1).Where(m => m.requestId == 7), m => Assert.Equal("call 1", ((DevCommandReply)m.body).Message));
        Assert.Equal(7u, host.Logic.Sessions.Single().LastRequestId);
    }

    [Fact]
    public void UnknownRequestAndHandlerExceptionGiveRequestError()
    {
        var host = new TestHost();
        host.Logic.Handle<DevCommandReply>((context, request) => throw new InvalidOperationException("boom"));
        host.Hello(1);
        host.Receive(1, 1, new HeartbeatReply()); // 没人处理
        Assert.Equal(RequestErrorCode.UnknownRequest, host.Last<RequestError>(1).Code);
        host.Receive(1, 2, new DevCommandReply());
        var error = host.Last<RequestError>(1);
        Assert.Equal(RequestErrorCode.ServerError, error.Code);
        Assert.Equal("boom", error.Message);
        Assert.Contains(host.Logs, l => l.StartsWith("ERROR") && l.Contains("boom"));
    }

    [Fact]
    public void OldRepliesAreForgottenBeyondCacheSize()
    {
        var host = new TestHost(o => o.ReplyCacheSize = 2);
        host.Hello(1);
        for (uint i = 1; i <= 3; i++) host.Receive(1, i, new DevCommand { Name = "echo", Args = { i.ToString() } });
        int before = host.To(1).Count;
        host.Receive(1, 1, new DevCommand { Name = "echo" }); // 太旧，缓存里没有了：忽略
        Assert.Equal(before, host.To(1).Count);
        Assert.Contains(host.Logs, l => l.StartsWith("WARN") && l.Contains("no longer kept"));
        host.Receive(1, 3, new DevCommand { Name = "echo" });
        Assert.Equal("3", ((DevCommandReply)host.To(1).Last().body).Message);
    }

    // ---- 断线、恢复 ----

    [Fact]
    public void ResumeOnNewConnectionKeepsSession()
    {
        var host = new TestHost();
        string token = host.Hello(1);
        host.Receive(1, 1, new DevCommand { Name = "echo", Args = { "before" } });
        host.Disconnect(1);
        host.NowMs += 3_000;
        host.Connect(2);
        host.Receive(2, 0, new Resume { SessionToken = token, ProtocolVersion = ProtocolFiles.Version });
        var reply = host.Last<ResumeReply>(2);
        Assert.Equal(ResumeResult.Ok, reply.Result);
        Assert.Equal(1u, reply.LastRequestId);
        Assert.NotEqual(token, reply.SessionToken); // 有效期从现在重新算
        host.Receive(2, 1, new DevCommand { Name = "echo", Args = { "resent" } }); // 断线前处理过：回原来的结果
        Assert.Equal("before", host.Last<DevCommandReply>(2).Message);
        Assert.Equal(1, host.Logic.SessionCount);
    }

    [Fact]
    public void ResumeWhileOldConnectionStillOpenClosesTheOld()
    {
        var host = new TestHost();
        string token = host.Hello(1);
        host.Connect(2);
        host.Receive(2, 0, new Resume { SessionToken = token, ProtocolVersion = ProtocolFiles.Version });
        Assert.Equal(ResumeResult.Ok, host.Last<ResumeReply>(2).Result);
        Assert.Equal("session resumed on another connection", host.Closed[1]);
        host.Disconnect(1); // 旧连接断开不影响已经接到新连接上的会话
        Assert.True(host.Logic.Sessions.Single().IsConnected);
    }

    [Theory]
    [InlineData("tampered")]
    [InlineData("expired")]
    [InlineData("other key")]
    [InlineData("garbage")]
    public void BadTokensAreRefused(string kind)
    {
        var host = new TestHost();
        string token = host.Hello(1);
        host.Disconnect(1);
        string sent = token;
        switch (kind)
        {
            case "tampered":
                sent = token[..10] + (token[10] == 'A' ? 'B' : 'A') + token[11..];
                break;
            case "expired":
                host.NowMs += 25 * 3600_000L;
                break;
            case "other key":
                sent = new SessionTokens(Enumerable.Repeat((byte)7, 32).ToArray(), 24).Create(host.Logic.Sessions.Single().Id, 0, host.NowMs);
                break;
            case "garbage":
                sent = "not a token";
                break;
        }
        host.Connect(2);
        host.Receive(2, 0, new Resume { SessionToken = sent, ProtocolVersion = ProtocolFiles.Version });
        Assert.Equal(ResumeResult.Expired, host.Last<ResumeReply>(2).Result);
    }

    [Fact]
    public void SessionIsDroppedAfterKeepTimeAndResumeExpires()
    {
        var host = new TestHost(o => o.SessionKeepSeconds = 60);
        string token = host.Hello(1);
        host.Disconnect(1);
        host.NowMs += 59_000;
        host.Logic.Tick();
        Assert.Equal(1, host.Logic.SessionCount);
        host.NowMs += 2_000;
        host.Logic.Tick();
        Assert.Equal(0, host.Logic.SessionCount);
        host.Connect(2);
        host.Receive(2, 0, new Resume { SessionToken = token, ProtocolVersion = ProtocolFiles.Version });
        Assert.Equal(ResumeResult.Expired, host.Last<ResumeReply>(2).Result);
    }

    [Fact]
    public void SilentConnectionIsClosedByTick()
    {
        var host = new TestHost(o => o.HeartbeatTimeoutSeconds = 30);
        host.Hello(1);
        host.NowMs += 20_000;
        host.Receive(1, 0, new Heartbeat());
        host.NowMs += 29_000;
        host.Logic.Tick();
        Assert.False(host.Closed.ContainsKey(1));
        host.NowMs += 2_000;
        host.Logic.Tick();
        Assert.Equal("heartbeat timeout", host.Closed[1]);
    }

    [Fact]
    public void ATickWithNothingToDoAllocatesNothing()
    {
        var host = new TestHost(modules: true); // 签到登记了换天
        host.Hello(1);
        host.Hello(2);
        host.Disconnect(2); // 断线、会话还留着
        for (int i = 0; i < 3; i++) host.Logic.Tick(); // 先跑几次（JIT、懒建的集合）
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++) host.Logic.Tick();
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before); // 每 100 毫秒一次
    }

    // ---- 踢人、开发指令 ----

    [Fact]
    public void KickedSessionCannotResume()
    {
        var host = new TestHost();
        string token = host.Hello(1);
        host.Logic.Kick(host.Logic.Sessions.Single(), KickReason.LoggedInElsewhere, "test");
        Assert.Equal(KickReason.LoggedInElsewhere, host.Last<Kicked>(1).Reason);
        Assert.True(host.Closed.ContainsKey(1));
        host.Disconnect(1);
        host.Connect(2);
        host.Receive(2, 0, new Resume { SessionToken = token, ProtocolVersion = ProtocolFiles.Version });
        Assert.Equal(ResumeResult.Expired, host.Last<ResumeReply>(2).Result);
    }

    [Fact]
    public void EndedSessionsAreForgottenAfterTheTokenLifetime()
    {
        var host = new TestHost();
        host.Hello(1);
        host.Logic.Kick(host.Logic.Sessions.Single(), KickReason.ByDeveloper, "test");
        host.Logic.Tick();
        Assert.Equal(1, host.Logic.EndedSessionCount);
        host.NowMs += host.Options.TokenLifetimeHours * 3600_000L + 1;
        host.Logic.Tick();
        Assert.Equal(0, host.Logic.EndedSessionCount); // 令牌都过期了，不用再记
    }

    [Fact]
    public void KickAllKicksEveryConnection()
    {
        var host = new TestHost();
        host.Hello(1);
        host.Hello(2);
        host.Logic.KickAll(KickReason.ServerMaintenance, "stopping");
        Assert.Equal(KickReason.ServerMaintenance, host.Last<Kicked>(1).Reason);
        Assert.Equal(KickReason.ServerMaintenance, host.Last<Kicked>(2).Reason);
        Assert.Equal(0, host.Logic.SessionCount);
    }

    [Fact]
    public void DevCommandsAreRefusedOutsideDevMode()
    {
        var host = new TestHost(o => o.DevMode = false);
        host.Hello(1);
        host.Receive(1, 1, new DevCommand { Name = "kick" });
        var reply = host.Last<DevCommandReply>(1);
        Assert.False(reply.Ok);
        Assert.False(host.Closed.ContainsKey(1));
    }

    [Fact]
    public void DevKickRepliesFirstThenKicks()
    {
        var host = new TestHost();
        host.Hello(1);
        host.Receive(1, 1, new DevCommand { Name = "kick" });
        var messages = host.To(1).Select(m => m.body).ToList();
        int reply = messages.FindIndex(m => m is DevCommandReply);
        int kicked = messages.FindIndex(m => m is Kicked);
        Assert.True(reply >= 0 && kicked > reply);
        Assert.Equal(KickReason.ByDeveloper, ((Kicked)messages[kicked]).Reason);
    }

    [Fact]
    public void DevDropKeepsSessionForResume()
    {
        var host = new TestHost();
        string token = host.Hello(1);
        host.Receive(1, 1, new DevCommand { Name = "drop" });
        Assert.True(host.Closed.ContainsKey(1));
        Assert.DoesNotContain(host.To(1), m => m.body is Kicked);
        host.Disconnect(1);
        host.Connect(2);
        host.Receive(2, 0, new Resume { SessionToken = token, ProtocolVersion = ProtocolFiles.Version });
        Assert.Equal(ResumeResult.Ok, host.Last<ResumeReply>(2).Result);
    }

    [Fact]
    public void DevExpireMakesResumeFail()
    {
        var host = new TestHost();
        string token = host.Hello(1);
        host.Receive(1, 1, new DevCommand { Name = "expire" });
        host.Disconnect(1);
        host.Connect(2);
        host.Receive(2, 0, new Resume { SessionToken = token, ProtocolVersion = ProtocolFiles.Version });
        Assert.Equal(ResumeResult.Expired, host.Last<ResumeReply>(2).Result);
    }

    [Fact]
    public void DevStallIgnoresEverythingUntilItEnds()
    {
        var host = new TestHost();
        host.Hello(1);
        host.Receive(1, 1, new DevCommand { Name = "stall", Args = { "5" } });
        Assert.True(host.Last<DevCommandReply>(1).Ok);
        int before = host.To(1).Count;
        host.Receive(1, 0, new Heartbeat());
        host.Receive(1, 2, new DevCommand { Name = "echo", Args = { "x" } });
        Assert.Equal(before, host.To(1).Count);
        host.NowMs += 5_001;
        host.Receive(1, 2, new DevCommand { Name = "echo", Args = { "x" } }); // 卡住时没处理，之后重发照常处理
        Assert.Equal("x", host.Last<DevCommandReply>(1).Message);
    }

    [Fact]
    public void DevStallOnlyAffectsTheCallersSession()
    {
        var host = new TestHost();
        string token = host.Hello(1);
        host.Hello(2);
        host.Receive(1, 1, new DevCommand { Name = "stall", Args = { "5" } });
        host.Receive(2, 1, new DevCommand { Name = "echo", Args = { "other" } });
        Assert.Equal("other", host.Last<DevCommandReply>(2).Message); // 别的会话照常

        host.Disconnect(1);
        host.Connect(3);
        int before = host.To(3).Count;
        host.Receive(3, 0, new Resume { SessionToken = token, ProtocolVersion = ProtocolFiles.Version });
        Assert.Equal(before, host.To(3).Count); // 卡住的会话重连也不回
        host.NowMs += 5_001;
        host.Receive(3, 0, new Resume { SessionToken = token, ProtocolVersion = ProtocolFiles.Version });
        Assert.Equal(ResumeResult.Ok, host.Last<ResumeReply>(3).Result);
    }

    [Fact]
    public void OneHandlerPerRequestType()
    {
        var host = new TestHost();
        host.Logic.Handle<DevCommandReply>((c, r) => new DevCommandReply());
        Assert.Throws<InvalidOperationException>(() => host.Logic.Handle<DevCommandReply>((c, r) => new DevCommandReply()));
    }
}
