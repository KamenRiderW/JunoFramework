using Google.Protobuf;
using JunoFramework.Protocol;
using JunoFramework.Protocol.Login;
using JunoFramework.Protocol.Net;
using JunoFramework.Server.Logic;
using JunoFramework.Server.Logic.Login.Sdk;

namespace JunoFramework.Server.Tests;

/// <summary>
/// 等外部结果再回复（RequestContext.ReplyAfter）：结果排回逻辑线程、同一个会话的请求按顺序排着、重发不处理两次、
/// 等的时候断线 / 会话没了、时限、异常、开发指令 next-external；登录模块：SDK 验证等外部结果、出错和超时回 REJECTED、同一个账号以最后开始的登录为准、
/// 验证后保存失败撤销登录、等的时候服务器重启。
/// 业务核心的测试借 PasswordLogin（要等的）、SdkLogin（当场回的）当请求类型，回复用 DevCommandReply。
/// </summary>
public class ExternalWaitTests
{
    /// <summary>只有业务核心（不装模块）：PasswordLogin 等 External 的结果，SdkLogin 当场回。记下各自被处理的顺序。</summary>
    sealed class CoreFixture
    {
        public readonly TestHost Host;
        public TaskCompletionSource<string> External = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<string> Handled = new();
        public CancellationToken LastToken;
        public ExternalResult<string>? LastResult;
        public Func<CancellationToken, Task<string>>? Start;
        public Func<RequestContext, ExternalResult<string>, IMessage>? Then;

        public CoreFixture(Action<LogicOptions>? configure = null)
        {
            Host = new TestHost(configure);
            Host.Logic.Handle<PasswordLogin>((context, request) =>
            {
                Handled.Add("wait:" + request.Account);
                return context.ReplyAfter(Start ?? (ct =>
                {
                    LastToken = ct;
                    return External.Task;
                }), Then ?? ((done, result) =>
                {
                    LastResult = result;
                    Handled.Add("then:" + request.Account);
                    return new DevCommandReply { Ok = result.Succeeded, Message = result.Succeeded ? result.Value : result.FailureReason };
                }));
            });
            Host.Logic.Handle<SdkLogin>((context, request) =>
            {
                Handled.Add("sync:" + request.UserId);
                return new DevCommandReply { Ok = true, Message = "sync:" + request.UserId };
            });
        }

        public void Wait(long connection, uint requestId, string name) => Host.ReceiveOnly(connection, requestId, new PasswordLogin { Account = name });

        public void Sync(long connection, uint requestId, string name) => Host.ReceiveOnly(connection, requestId, new SdkLogin { UserId = name });

        public List<(uint requestId, string message)> Replies(long connection) =>
            Host.To(connection).Where(m => m.body is DevCommandReply).Select(m => (m.requestId, ((DevCommandReply)m.body).Message)).ToList();
    }

    static Resume ResumeWith(string token) => new() { SessionToken = token, ProtocolVersion = ProtocolFiles.Version };

    // ---- 业务核心 ----

    [Fact]
    public void LaterRequestsOfTheSessionQueueBehindTheWaitingOneAndRunInOrder()
    {
        var f = new CoreFixture();
        f.Host.Hello(1);
        f.Host.Hello(2);
        f.Wait(1, 1, "a");
        f.Sync(1, 2, "b");
        f.Sync(1, 3, "c");
        Assert.Empty(f.Replies(1));
        Assert.Equal(new[] { "wait:a" }, f.Handled);
        Assert.Equal(1, f.Host.Logic.WaitingCount);

        f.Sync(2, 1, "other"); // 别的会话不受影响
        Assert.Equal("sync:other", f.Replies(2).Single().message);

        f.External.SetResult("done");
        f.Host.Settle();
        Assert.Equal(new[] { (1u, "done"), (2u, "sync:b"), (3u, "sync:c") }, f.Replies(1));
        Assert.Equal(new[] { "wait:a", "sync:other", "then:a", "sync:b", "sync:c" }, f.Handled);
        Assert.Equal(0, f.Host.Logic.WaitingCount);
        Assert.Contains(f.Host.Logs, l => l.Contains("queued behind request 1"));
    }

    [Fact]
    public void ResultIsPostedBackEvenWhenTheTaskIsAlreadyComplete()
    {
        var f = new CoreFixture { Start = _ => Task.FromResult("at once") };
        f.Host.Hello(1);
        f.Wait(1, 1, "a");
        Assert.Empty(f.Replies(1)); // 当场完成的也排回去，不在 ReceiveOnly 里回
        Assert.Equal(1, f.Host.RunPosted());
        Assert.Equal("at once", f.Replies(1).Single().message);
    }

    [Fact]
    public void ResentWaitingAndQueuedRequestsAreNotHandledTwice()
    {
        var f = new CoreFixture();
        string token = f.Host.Hello(1);
        f.Wait(1, 1, "a");
        f.Sync(1, 2, "b");
        f.Host.Disconnect(1);
        f.Host.Connect(2);
        f.Host.ReceiveOnly(2, 0, ResumeWith(token));
        Assert.Equal(ResumeResult.Ok, f.Host.Last<ResumeReply>(2).Result);
        f.Wait(2, 1, "a"); // 客户端恢复后按原编号重发
        f.Sync(2, 2, "b");
        Assert.Contains(f.Host.Logs, l => l.Contains("request 1 (PasswordLogin) is already waiting or queued"));
        Assert.Empty(f.Replies(2));

        f.External.SetResult("done");
        f.Host.Settle();
        Assert.Equal(new[] { (1u, "done"), (2u, "sync:b") }, f.Replies(2)); // 发到会话当时的连接，各一次
        Assert.Empty(f.Replies(1));
        Assert.Equal(new[] { "wait:a", "then:a", "sync:b" }, f.Handled);
    }

    [Fact]
    public void DisconnectedWhileWaitingKeepsTheReplyForTheResend()
    {
        var f = new CoreFixture();
        string token = f.Host.Hello(1);
        f.Wait(1, 1, "a");
        f.Host.Disconnect(1);
        f.External.SetResult("done");
        f.Host.Settle();
        Assert.Empty(f.Replies(1));
        Assert.Contains(f.Host.Logs, l => l.Contains("kept for when the client resends it"));

        f.Host.Connect(2);
        f.Host.Receive(2, 0, ResumeWith(token));
        f.Wait(2, 1, "a");
        Assert.Equal("done", f.Replies(2).Single().message); // 去重的缓存
        Assert.Single(f.Handled, h => h == "then:a");
    }

    [Fact]
    public void ResultIsDroppedWhenTheSessionIsGone()
    {
        var f = new CoreFixture();
        f.Host.Hello(1);
        f.Wait(1, 1, "a");
        f.Sync(1, 2, "b");
        var session = f.Host.Logic.Sessions.Single();
        f.Host.Logic.Kick(session, KickReason.ByDeveloper, "test");
        Assert.True(f.LastToken.IsCancellationRequested); // 外部调用被取消
        Assert.Equal(0, f.Host.Logic.WaitingCount);
        Assert.Equal(1, f.Host.Logic.RunningExternalCalls); // 结果还没排回来

        f.External.SetResult("too late");
        f.Host.Settle();
        Assert.Equal(0, f.Host.Logic.RunningExternalCalls);
        Assert.Equal(new[] { "wait:a" }, f.Handled); // 第二段、排着的都没跑
        Assert.Empty(f.Replies(1));
        Assert.Contains(f.Host.Logs, l => l.Contains("will be dropped"));
    }

    [Fact]
    public void NoResultInTimeIsATimeout()
    {
        var f = new CoreFixture(o => o.ExternalWaitSeconds = 5);
        f.Host.Hello(1);
        f.Wait(1, 1, "a");
        f.Host.Advance(4999);
        Assert.Empty(f.Replies(1));
        f.Host.Advance(1);
        Assert.True(f.LastResult!.Value.TimedOut);
        Assert.True(f.LastToken.IsCancellationRequested);
        Assert.Equal("no result in time", f.Replies(1).Single().message);
        Assert.Contains(f.Host.Logs, l => l.StartsWith("WARN") && l.Contains("no external result within 5 s"));

        f.External.SetResult("late"); // 超时以后才来的结果丢掉
        f.Host.Settle();
        Assert.Single(f.Replies(1));
    }

    [Fact]
    public void ExternalFailuresReachTheSecondStep()
    {
        var f = new CoreFixture();
        f.Host.Hello(1);
        f.Wait(1, 1, "a");
        f.External.SetException(new IOException("channel down"));
        f.Host.Settle();
        Assert.IsType<IOException>(f.LastResult!.Value.Error);
        Assert.Equal("IOException: channel down", f.Replies(1).Single().message);

        var throwing = new CoreFixture { Start = _ => throw new InvalidOperationException("cannot start") };
        throwing.Host.Hello(1);
        throwing.Wait(1, 1, "a");
        throwing.Host.Settle();
        Assert.Equal("InvalidOperationException: cannot start", throwing.Replies(1).Single().message);
    }

    [Fact]
    public void SecondStepExceptionIsAServerError()
    {
        var f = new CoreFixture { Then = (_, _) => throw new InvalidOperationException("boom") };
        f.Host.Hello(1);
        f.Wait(1, 1, "a");
        f.External.SetResult("x");
        f.Host.Settle();
        Assert.Equal(RequestErrorCode.ServerError, f.Host.Last<RequestError>(1).Code);
    }

    [Fact]
    public void TooManyQueuedRequestsAreAProtocolError()
    {
        // 最多排 ReplyCacheSize − 1 个：在等的和排着的回复都要放得进去重的缓存
        var f = new CoreFixture(o => o.ReplyCacheSize = 3);
        f.Host.Hello(1);
        f.Wait(1, 1, "a");
        f.Sync(1, 2, "b");
        f.Sync(1, 3, "c");
        Assert.Empty(f.Host.Closed);
        f.Sync(1, 4, "d");
        Assert.Equal(KickReason.ProtocolError, f.Host.Last<Kicked>(1).Reason);
        Assert.Contains(f.Host.Logs, l => l.Contains("more than 2 requests queued behind request 1"));
        Assert.Equal(0, f.Host.Logic.SessionCount);
    }

    [Fact]
    public void AWaitingRequestAndAFullQueueAllGetTheirRepliesAfterAReconnect()
    {
        // 排满的时候断线：一起处理完，回复都还在去重的缓存里，客户端恢复会话后重发全都拿得到
        var f = new CoreFixture(o => o.ReplyCacheSize = 3);
        string token = f.Host.Hello(1);
        f.Wait(1, 1, "a");
        f.Sync(1, 2, "b");
        f.Sync(1, 3, "c");
        f.Host.Disconnect(1);
        f.External.SetResult("done");
        f.Host.Settle();
        Assert.Equal(new[] { "wait:a", "then:a", "sync:b", "sync:c" }, f.Handled);

        f.Host.Connect(2);
        f.Host.Receive(2, 0, ResumeWith(token));
        f.Wait(2, 1, "a");
        f.Sync(2, 2, "b");
        f.Sync(2, 3, "c");
        Assert.Equal(new[] { (1u, "done"), (2u, "sync:b"), (3u, "sync:c") }, f.Replies(2));
        Assert.Equal(4, f.Handled.Count); // 没有再处理一次
    }

    [Fact]
    public void TheLogicNotesWhatItIsDoingForSlowTaskWarnings()
    {
        // 宿主发现逻辑线程上一件事太久时打出来
        var f = new CoreFixture();
        string? during = null;
        f.Then = (done, result) =>
        {
            during = done.Logic.DescribeActivity();
            return new DevCommandReply { Ok = true, Message = "x" };
        };
        f.Host.Hello(1);
        var session = f.Host.Logic.Sessions.Single();
        f.Wait(1, 7, "a");
        Assert.Equal($"a request: request 7 (PasswordLogin) of session {session}", f.Host.Logic.DescribeActivity());
        f.External.SetResult("done");
        f.Host.Settle();
        Assert.Equal($"the second stage of a request: request 7 (PasswordLogin) of session {session}", during);

        f.Host.Logic.ClearActivity();
        Assert.Equal("not in the game logic", f.Host.Logic.DescribeActivity());
        f.Host.Logic.Tick();
        Assert.Equal("the tick", f.Host.Logic.DescribeActivity());
    }

    [Fact]
    public void WithoutASchedulerTheRequestFails()
    {
        var f = new CoreFixture();
        f.Host.Logic.Scheduler = null;
        f.Host.Hello(1);
        f.Wait(1, 1, "a");
        Assert.Equal(RequestErrorCode.ServerError, f.Host.Last<RequestError>(1).Code);
        Assert.Contains("Scheduler", f.Host.Last<RequestError>(1).Message);
    }

    [Fact]
    public void DevNextExternalSimulatesSlowFailingAndHangingCalls()
    {
        var f = new CoreFixture(o => o.ExternalWaitSeconds = 5) { Start = _ => Task.FromResult("real") };
        f.Host.Hello(1);
        uint id = 0;
        string Dev(params string[] args)
        {
            f.Host.Receive(1, ++id, new DevCommand { Name = "next-external", Args = { args } });
            var reply = f.Host.Last<DevCommandReply>(1);
            return (reply.Ok ? "ok: " : "no: ") + reply.Message;
        }

        Assert.StartsWith("ok", Dev("slow", "2000"));
        f.Wait(1, ++id, "slow");
        f.Host.Settle();
        Assert.Equal(1, f.Host.Logic.WaitingCount); // 结果到了，压着
        f.Host.Advance(1999);
        Assert.Equal(1, f.Host.Logic.WaitingCount);
        f.Host.Advance(1);
        Assert.Equal("real", f.Host.Last<DevCommandReply>(1).Message);

        Assert.StartsWith("ok", Dev("fail"));
        f.Wait(1, ++id, "fail");
        f.Host.Settle();
        Assert.Contains("simulated external failure", f.Host.Last<DevCommandReply>(1).Message);

        Assert.StartsWith("ok", Dev("hang"));
        f.Wait(1, ++id, "hang");
        f.Host.Settle();
        Assert.Equal(1, f.Host.Logic.WaitingCount);
        f.Host.Advance(5000);
        Assert.Equal("no result in time", f.Host.Last<DevCommandReply>(1).Message);

        Assert.StartsWith("ok", Dev("hang"));
        Assert.StartsWith("ok", Dev("off"));
        f.Wait(1, ++id, "normal");
        f.Host.Settle();
        Assert.Equal("real", f.Host.Last<DevCommandReply>(1).Message);

        Assert.StartsWith("no: usage", Dev("slow"));
        Assert.StartsWith("no: usage", Dev("slow", "0"));
        Assert.StartsWith("no: usage", Dev("sideways"));
    }

    // ---- 登录模块 ----

    /// <summary>测试用的渠道验证器：每次验证给一个 TaskCompletionSource，测试决定什么时候、给什么结果。</summary>
    sealed class ManualVerifier(string channel) : ISdkTokenVerifier
    {
        public readonly List<TaskCompletionSource<SdkVerifyResult>> Calls = new();

        public string Channel => channel;

        public Task<SdkVerifyResult> VerifyAsync(string userId, string token, CancellationToken ct)
        {
            var call = new TaskCompletionSource<SdkVerifyResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            Calls.Add(call);
            return call.Task;
        }
    }

    static (TestHost host, ManualVerifier verifier) LoginHost(Action<LogicOptions>? configure = null)
    {
        var host = new TestHost(o =>
        {
            o.DevMode = false;
            configure?.Invoke(o);
        });
        var verifier = new ManualVerifier("acme");
        _ = new ServerModules(host.Logic, host.Store, () => TestHost.Tables, host, passwordIterations: 1000, sdkVerifiers: new ISdkTokenVerifier[] { verifier });
        return (host, verifier);
    }

    static SdkLogin Acme(string userId = "u1") => new() { Channel = "acme", UserId = userId, Token = "t" };

    [Fact]
    public void SdkLoginRepliesWhenTheVerifierAnswers()
    {
        var (host, verifier) = LoginHost();
        host.Hello(1);
        host.ReceiveOnly(1, 1, Acme());
        Assert.Single(verifier.Calls);
        Assert.DoesNotContain(host.To(1), m => m.body is LoginReply);

        verifier.Calls[0].SetResult(SdkVerifyResult.Accept());
        host.Settle();
        var reply = host.Last<LoginReply>(1);
        Assert.Equal(LoginResult.Ok, reply.Result);
        Assert.Equal("acme:u1", reply.Player.Account);
        Assert.Equal("Player-u1", reply.Player.Name);

        host.Hello(2);
        host.ReceiveOnly(2, 1, Acme("u2"));
        verifier.Calls[1].SetResult(SdkVerifyResult.Reject("acme says no"));
        host.Settle();
        Assert.Equal(LoginResult.InvalidSdkToken, host.Last<LoginReply>(2).Result);
        Assert.Contains("acme says no", host.Last<LoginReply>(2).Message);
    }

    [Fact]
    public void VerifierFailureAndTimeoutAreRejected()
    {
        var (host, verifier) = LoginHost(o => o.ExternalWaitSeconds = 5);
        host.Hello(1);
        host.ReceiveOnly(1, 1, Acme());
        verifier.Calls[0].SetException(new HttpRequestException("acme is down"));
        host.Settle();
        var failed = host.Last<LoginReply>(1);
        Assert.Equal(LoginResult.Rejected, failed.Result);
        Assert.Contains("unavailable", failed.Message);
        Assert.Contains("acme is down", failed.Message);

        host.Hello(2);
        host.ReceiveOnly(2, 1, Acme());
        host.Advance(5000);
        var timedOut = host.Last<LoginReply>(2);
        Assert.Equal(LoginResult.Rejected, timedOut.Result);
        Assert.Contains("no result in time", timedOut.Message);
        Assert.Contains(host.Logs, l => l.StartsWith("WARN [Login] SDK verification of acme:u1 is unavailable"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheLatestLoginOfAnAccountWins(bool olderAnswersFirst)
    {
        var (host, verifier) = LoginHost();
        host.Hello(1);
        host.Hello(2);
        host.ReceiveOnly(1, 1, Acme());
        host.ReceiveOnly(2, 1, Acme()); // 同一个账号，后开始
        var (older, newer) = (verifier.Calls[0], verifier.Calls[1]);
        if (olderAnswersFirst) older.SetResult(SdkVerifyResult.Accept());
        newer.SetResult(SdkVerifyResult.Accept());
        if (!olderAnswersFirst) older.SetResult(SdkVerifyResult.Accept());
        host.Settle();

        Assert.Equal(LoginResult.Rejected, host.Last<LoginReply>(1).Result);
        Assert.Contains("replaced by a newer login", host.Last<LoginReply>(1).Message);
        Assert.Equal(LoginResult.Ok, host.Last<LoginReply>(2).Result);
        Assert.DoesNotContain(host.To(2), m => m.body is Kicked); // 过时的结果不会把新登录踢掉
        Assert.Single(host.Logic.Sessions, s => s.PlayerId != 0);
    }

    [Fact]
    public void SaveFailureAfterVerificationUndoesTheLogin()
    {
        var (host, verifier) = LoginHost();
        host.Hello(1);
        host.ReceiveOnly(1, 1, Acme());
        host.Store.FailNextSave = true;
        verifier.Calls[0].SetResult(SdkVerifyResult.Accept());
        host.Settle();
        Assert.Equal(RequestErrorCode.ServerError, host.Last<RequestError>(1).Code);
        Assert.Equal(0, host.Logic.Sessions.Single().PlayerId);

        host.ReceiveOnly(1, 2, Acme()); // 再登录（新凭证）照常
        verifier.Calls[1].SetResult(SdkVerifyResult.Accept());
        host.Settle();
        Assert.Equal(LoginResult.Ok, host.Last<LoginReply>(1).Result);
    }

    [Fact]
    public void ServerRestartWhileWaitingEndsThatLogin()
    {
        var host = new TestHost(modules: true);
        string token = host.Hello(1);
        var user = host.Sdk.Register("sdk_user", "pw-1");
        host.ReceiveOnly(1, 1, new SdkLogin { Channel = SdkAccounts.ChannelName, UserId = user.UserId, Token = user.Ticket });
        host.Restart(); // 在等的请求没了；会话还没登录，令牌不带玩家号
        host.Settle();
        host.Connect(2);
        host.Receive(2, 0, ResumeWith(token));
        Assert.Equal(ResumeResult.Expired, host.Last<ResumeReply>(2).Result);
    }

    [Fact]
    public void FakeSdkGoesThroughTheSameWait()
    {
        var host = new TestHost(modules: true);
        host.Hello(1);
        host.ReceiveOnly(1, 1, new SdkLogin { Channel = "fake", UserId = "u1", Token = "fake-1" });
        Assert.DoesNotContain(host.To(1), m => m.body is LoginReply);
        Assert.Contains(host.Logs, l => l.Contains("waits for an external result"));
        host.Settle();
        Assert.Equal(LoginResult.Ok, host.Last<LoginReply>(1).Result);
    }
}
