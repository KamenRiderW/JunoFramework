using System;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;

namespace JunoFramework.Server.Logic
{
    /// <summary>
    /// 外部调用的结果（RequestContext.ReplyAfter 的第二段拿到的）：正常完成（Value）、抛了异常（Error）、
    /// 到时限还没结果（TimedOut，LogicOptions.ExternalWaitSeconds）三种之一。
    /// </summary>
    public readonly struct ExternalResult<T>
    {
        ExternalResult(T value, Exception error, bool timedOut)
        {
            Value = value;
            Error = error;
            TimedOut = timedOut;
        }

        /// <summary>外部调用正常完成了（Value 有效）。</summary>
        public bool Succeeded => !TimedOut && Error == null;

        public T Value { get; }

        /// <summary>外部调用抛的异常（取消了是 OperationCanceledException）；超时、成功时为 null。</summary>
        public Exception Error { get; }

        /// <summary>到时限还没结果（外部调用已经被取消）。</summary>
        public bool TimedOut { get; }

        /// <summary>给日志、开发者看的失败原因（成功时为 null）。</summary>
        public string FailureReason => TimedOut ? "no result in time" : Error != null ? $"{Error.GetType().Name}: {Error.Message}" : null;

        internal static ExternalResult<T> Ok(T value) => new ExternalResult<T>(value, null, false);

        internal static ExternalResult<T> Failed(Exception error) => new ExternalResult<T>(default, error ?? throw new ArgumentNullException(nameof(error)), false);

        internal static ExternalResult<T> Timeout() => new ExternalResult<T>(default, null, true);
    }

    /// <summary>开发指令 next-external 对一个会话下一次外部调用的安排（测客户端）。</summary>
    internal enum ExternalDevMode
    {
        None,

        /// <summary>结果晚一点交给第二段（从开始等算起 SlowMs 毫秒）。</summary>
        Slow,

        /// <summary>当成外部调用抛了异常（渠道服务器出错）。</summary>
        Fail,

        /// <summary>不管外部调用的结果，一直等到时限。</summary>
        Hang,
    }

    /// <summary>一个在等外部结果的请求（每个会话最多一个；业务核心内部用）。</summary>
    internal abstract class PendingExternal
    {
        readonly CancellationTokenSource _cancellation = new CancellationTokenSource();

        public uint RequestId;
        public string Name;
        public long StartedMs;
        public long DeadlineMs;
        public ExternalDevMode Dev;
        public int DevSlowMs;

        /// <summary>外部调用的结果已经排回逻辑线程、处理过了（不管用没用上）。</summary>
        public bool Reported;

        /// <summary>结果到了，按开发指令 slow 压着，到时间再交给第二段。</summary>
        public bool Held;

        /// <summary>已经交给第二段，或者被丢掉（会话没了）。</summary>
        public bool Finished;

        public CancellationToken Cancellation => _cancellation.Token;

        public void Cancel()
        {
            try
            {
                _cancellation.Cancel();
            }
            catch (AggregateException)
            {
                // 外部调用登记的取消回调抛了异常：不影响业务核心
            }
        }

        /// <summary>发起外部调用（逻辑线程上调；只发起，不等）。</summary>
        public abstract Task Start();

        /// <summary>第二段：把结果交给业务模块，拿回复（逻辑线程上调）。forcedError 是开发指令 fail 换上的异常。</summary>
        public abstract IMessage Then(RequestContext context, bool timedOut, Exception forcedError);
    }

    internal sealed class PendingExternal<T> : PendingExternal
    {
        readonly Func<CancellationToken, Task<T>> _start;
        readonly Func<RequestContext, ExternalResult<T>, IMessage> _then;
        Task<T> _task;

        public PendingExternal(Func<CancellationToken, Task<T>> start, Func<RequestContext, ExternalResult<T>, IMessage> then)
        {
            _start = start;
            _then = then;
        }

        public override Task Start()
        {
            try
            {
                _task = _start(Cancellation) ?? throw new InvalidOperationException("the external call returned no task");
            }
            catch (Exception e)
            {
                _task = Task.FromException<T>(e); // 发起时就抛了：和外部调用失败走同一条路
            }
            return _task;
        }

        public override IMessage Then(RequestContext context, bool timedOut, Exception forcedError)
        {
            ExternalResult<T> result;
            if (timedOut) result = ExternalResult<T>.Timeout();
            else if (forcedError != null) result = ExternalResult<T>.Failed(forcedError);
            else if (_task.IsCanceled) result = ExternalResult<T>.Failed(new OperationCanceledException("the external call was cancelled"));
            else if (_task.IsFaulted) result = ExternalResult<T>.Failed(Unwrap(_task.Exception));
            else result = ExternalResult<T>.Ok(_task.Result);
            return _then(context, result);
        }

        static Exception Unwrap(AggregateException e) => e.InnerExceptions.Count == 1 ? e.InnerExceptions[0] : e;
    }
}
