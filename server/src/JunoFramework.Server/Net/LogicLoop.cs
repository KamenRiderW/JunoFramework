using System.Collections.Concurrent;
using System.Diagnostics;
using JunoFramework.Server.Hosting;
using JunoFramework.Server.Logic;

namespace JunoFramework.Server.Net;

/// <summary>
/// 逻辑线程：所有业务都在这一个线程上按顺序跑（GameLogic 只在这里调用），收发在别的线程。别的线程用 Post 把事情排进来；
/// 每 100 毫秒调一次 GameLogic.Tick。业务抛出的异常只记日志，不让线程停下。
/// 也是业务核心的 ILogicScheduler（构造时设到 GameLogic.Scheduler 上）：等外部结果的请求，结果从别的线程排回这里。
/// 找卡顿：一件事做了 GameServer:SlowWarnMs 毫秒以上时打 [Logic] 警告——还没做完时定时器那边先打一条"还在做"，
/// 做完再打一条带总时长和业务核心最后在做什么（GameLogic.DescribeActivity）。这期间所有会话的消息都在排队。≤ 0 时不查。
/// </summary>
public sealed class LogicLoop : IDisposable, ILogicScheduler
{
    const int TickMs = 100;

    readonly BlockingCollection<Action<GameLogic>> _queue = new();
    readonly GameLogic _logic;
    readonly ILogger _logger;
    readonly int _slowWarnMs;
    readonly Thread _thread;
    readonly Timer _timer;

    // 正在做的那件事从什么时候开始（Stopwatch 的时间戳；0 = 空闲）。逻辑线程写，定时器读
    long _busySince;

    // 已经打过"还在做"的那件事的开始时间（一件事只打一次；定时器的回调可能重叠，用 Interlocked）
    long _reportedSince;

    public LogicLoop(GameLogic logic, ILogger<LogicLoop> logger, GameServerOptions options)
    {
        _logic = logic;
        _logger = logger;
        _slowWarnMs = options.SlowWarnMs;
        logic.Scheduler = this;
        _thread = new Thread(Run) { Name = "GameLogic", IsBackground = true };
        _thread.Start();
        _timer = new Timer(_ => OnTimer(), null, TickMs, TickMs);
    }

    /// <summary>排一件事到逻辑线程（任何线程都能调）。关服务器以后（Dispose）排进来的丢掉。</summary>
    public void Post(Action<GameLogic> work)
    {
        try
        {
            _queue.TryAdd(work);
        }
        catch (InvalidOperationException)
        {
            // 已经 CompleteAdding（关服务器时和定时器、断线的收尾抢）：丢掉。不接住的话，定时器回调里的异常会让进程直接退出
        }
    }

    void ILogicScheduler.Post(Action work) => Post(_ => work());

    /// <summary>排一件事并等它做完（关服务器前踢人用）。</summary>
    public Task InvokeAsync(Action<GameLogic> work)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(logic =>
        {
            try
            {
                work(logic);
                done.SetResult();
            }
            catch (Exception e)
            {
                done.SetException(e);
            }
        });
        return done.Task;
    }

    void Run()
    {
        foreach (var work in _queue.GetConsumingEnumerable())
        {
            long start = Stopwatch.GetTimestamp();
            Volatile.Write(ref _busySince, start);
            _logic.ClearActivity();
            try
            {
                work(_logic);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "[Logic] unhandled exception");
            }
            Volatile.Write(ref _busySince, 0);
            if (_slowWarnMs <= 0) continue;
            double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (ms >= _slowWarnMs)
                _logger.LogWarning("[Logic] one task kept the logic thread busy for {Ms} ms ({Activity}); the messages of every session waited meanwhile",
                    Math.Round(ms), _logic.DescribeActivity());
        }
    }

    void OnTimer()
    {
        Post(l => l.Tick());
        if (_slowWarnMs <= 0) return;
        long since = Volatile.Read(ref _busySince);
        if (since == 0 || Stopwatch.GetElapsedTime(since).TotalMilliseconds < _slowWarnMs) return;
        if (Interlocked.Exchange(ref _reportedSince, since) == since) return;
        _logger.LogWarning("[Logic] the logic thread has been busy on one task for over {Ms} ms and is still on it (reported again when it finishes)", _slowWarnMs);
    }

    public void Dispose()
    {
        _timer.Dispose();
        _queue.CompleteAdding();
        _thread.Join(TimeSpan.FromSeconds(2));
    }
}
