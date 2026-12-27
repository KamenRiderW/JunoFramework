using System.Collections.Concurrent;
using Google.Protobuf;
using JunoFramework.Protocol;
using JunoFramework.Protocol.Net;
using JunoFramework.Server.Logic;
using JunoFramework.Server.Logic.Growth;
using JunoFramework.Server.Logic.Login.Sdk;
using JunoFramework.Server.Logic.Players;

namespace JunoFramework.Server.Tests;

/// <summary>
/// 测试用的宿主：记下发给每个连接的消息（拆好包）和关掉的连接；时钟手动拨。
/// 也是业务核心的 ILogicScheduler：外部调用的结果排进一个队列，RunPosted / Settle 在测试的线程上（当作逻辑线程）执行。
/// Receive 收完消息后 Settle（等发起了的外部调用都有结果、处理完）；要自己决定外部结果什么时候回来的测试用 ReceiveOnly。
/// </summary>
sealed class TestHost : IConnectionSink, IClock, ILogicLog, ILogicScheduler
{
    public long NowMs { get; set; } = 1_800_000_000_000;
    public readonly Dictionary<long, List<(uint requestId, IMessage body)>> Sent = new();
    public readonly Dictionary<long, string> Closed = new();
    readonly List<string> _logs = new();
    readonly object _logsLock = new();
    readonly ConcurrentQueue<Action> _posted = new();
    readonly SemaphoreSlim _postedSignal = new(0);

    /// <summary>打过的日志（"INFO …"、"WARN …"、"ERROR …"）的副本。SDK 账号服务在别的线程上也会打日志，所以加锁。</summary>
    public IReadOnlyList<string> Logs
    {
        get
        {
            lock (_logsLock) return _logs.ToList();
        }
    }

    public GameLogic Logic { get; private set; }
    public LogicOptions Options { get; }
    public ServerModules? Modules { get; private set; }
    public MemoryPlayerStore Store { get; } = new();
    public MemorySdkAccountStore SdkStore { get; } = new();
    public SdkAccounts Sdk { get; }

    static JunoFramework.Server.Tables.ConfigTables? _tables;
    public static JunoFramework.Server.Tables.ConfigTables Tables => _tables ??= ServerModules.LoadTables(Path.Combine(AppContext.BaseDirectory, "Tables"));

    public const int SdkTokenDays = 30;
    public const int SdkTicketSeconds = 300;

    /// <param name="modules">装上业务模块（玩家、登录、成长；内存里的存储、服务器的表格；SDK 账号服务，令牌 30 天、票据 300 秒）。</param>
    public TestHost(Action<LogicOptions>? configure = null, bool modules = false)
    {
        Options = new LogicOptions { TokenKey = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray(), DevMode = true };
        configure?.Invoke(Options);
        Logic = new GameLogic(Options, this, this, this) { Scheduler = this };
        Sdk = new SdkAccounts(SdkStore, this, this, SdkTokenDays, SdkTicketSeconds, passwordIterations: 1000);
        if (modules) Modules = new ServerModules(Logic, Store, () => Tables, this, passwordIterations: 1000, sdk: Sdk);
    }

    /// <summary>模拟服务器重启：新的业务核心和模块，存储、时钟、密钥不变；所有连接都断了。</summary>
    public void Restart()
    {
        Sent.Clear();
        Closed.Clear();
        Logic = new GameLogic(Options, this, this, this) { Scheduler = this };
        Modules = new ServerModules(Logic, Store, () => Tables, this, passwordIterations: 1000, sdk: Sdk);
    }

    public void Send(long connectionId, byte[] message)
    {
        Assert.True(Envelope.TryDecode(ProtocolFiles.Registry, message, out _, out uint requestId, out IMessage body, out string error), error);
        if (!Sent.TryGetValue(connectionId, out var list)) Sent[connectionId] = list = new();
        list.Add((requestId, body));
    }

    public void Close(long connectionId, string reason) => Closed[connectionId] = reason;

    public void Info(string message) => AddLog("INFO " + message);
    public void Warn(string message) => AddLog("WARN " + message);
    public void Error(string message) => AddLog("ERROR " + message);

    void AddLog(string line)
    {
        lock (_logsLock) _logs.Add(line);
    }

    public void Connect(long id) => Logic.OnConnected(id, $"test#{id}");

    /// <summary>收到一条消息，再 Settle（发起了的外部调用都有了结果、处理完）。</summary>
    public void Receive(long id, uint requestId, IMessage body)
    {
        ReceiveOnly(id, requestId, body);
        Settle();
    }

    /// <summary>只收消息：外部调用的结果排着，测试自己 RunPosted / Settle。</summary>
    public void ReceiveOnly(long id, uint requestId, IMessage body) => Logic.OnMessage(id, Envelope.Encode(ProtocolFiles.Registry, requestId, body));

    public void Post(Action work)
    {
        _posted.Enqueue(work);
        _postedSignal.Release();
    }

    /// <summary>执行已经排回来的（不等）。返回执行了几件。</summary>
    public int RunPosted()
    {
        int count = 0;
        while (_posted.TryDequeue(out var work))
        {
            work();
            count++;
        }
        return count;
    }

    /// <summary>执行排回来的，直到发起了的外部调用的结果都处理过（线程池上的验证要一点时间）；最多等 timeoutMs。</summary>
    public void Settle(int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            RunPosted();
            if (Logic.RunningExternalCalls == 0) return;
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) return;
            _postedSignal.Wait(left);
        }
    }

    /// <summary>拨时钟再 Tick（等外部结果的时限、开发指令 slow 靠 Tick）。</summary>
    public void Advance(long ms)
    {
        NowMs += ms;
        Logic.Tick();
    }

    /// <summary>宿主收到关闭后会调 OnDisconnected：测试里手动模拟。</summary>
    public void Disconnect(long id, string reason = "test") => Logic.OnDisconnected(id, reason);

    public List<(uint requestId, IMessage body)> To(long id) => Sent.TryGetValue(id, out var list) ? list : new();

    public T Last<T>(long id) where T : class, IMessage => To(id).Select(m => m.body).OfType<T>().LastOrDefault()
                                                            ?? throw new Xunit.Sdk.XunitException($"connection {id} got no {typeof(T).Name}; got: {string.Join(", ", To(id).Select(m => m.body.Descriptor.Name))}");

    /// <summary>这个连接上最近推送的令牌（登录后服务器推的 SessionToken；没有时是握手给的）。</summary>
    public string LatestToken(long id) =>
        To(id).Select(m => m.body switch { SessionToken t => t.SessionToken_, HelloReply h => h.SessionToken, ResumeReply r => r.SessionToken, _ => null })
            .LastOrDefault(t => t != null) ?? throw new Xunit.Sdk.XunitException($"connection {id} got no token");

    /// <summary>存储里这个账号的成长存档（还没存过时是空的 GrowthSave）。</summary>
    public GrowthSave StoredGrowth(string account)
    {
        var record = Store.FindByAccount(account) ?? throw new Xunit.Sdk.XunitException($"no account '{account}' in the store");
        return record.Modules.TryGetValue("growth", out var data) ? GrowthSave.Parser.ParseFrom(data) : new GrowthSave();
    }

    /// <summary>在线的这个账号的玩家（不在线时测试失败）。</summary>
    public PlayerState OnlineState(string account) =>
        Modules!.Players.Online(Store.FindByAccount(account)!.Id) ?? throw new Xunit.Sdk.XunitException($"account '{account}' is not online");

    /// <summary>连上并握手，返回令牌。</summary>
    public string Hello(long id, uint version = ProtocolFiles.Version)
    {
        Connect(id);
        Receive(id, 0, new Hello { ProtocolVersion = version, ClientVersion = "test", Platform = "test" });
        var reply = Last<HelloReply>(id);
        Assert.Equal(HelloResult.Ok, reply.Result);
        return reply.SessionToken;
    }
}
