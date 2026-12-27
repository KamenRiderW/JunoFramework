using System;
using System.Threading;
using Cysharp.Threading.Tasks;

namespace JunoFramework.Game
{
    /// <summary>
    /// 启动检查的限时：按真实时间到点就取消，检查更新和强更检查共用，不受暂停、卡顿影响。
    /// 它是到时间自动取消的令牌（按真实时间，不受 timeScale、卡顿影响；WebGL 上也能用）：启动时 catalog 的检查（RemoteContent）和
    /// 版本要求的检查（AppUpdate）共用这一份。UniTask 的 CancelAfterSlim 计时器在 PlayerLoop 里跑，要先停掉它再释放
    /// CancellationTokenSource，否则它到时间去取消一个已经释放的 source，会抛 ObjectDisposedException（docs/architecture.md）。
    /// </summary>
    public sealed class RealtimeBudget : IDisposable
    {
        readonly CancellationTokenSource _source;
        readonly IDisposable _timer;

        public RealtimeBudget(CancellationToken ct, float seconds)
        {
            Seconds = seconds;
            _source = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _timer = _source.CancelAfterSlim(TimeSpan.FromSeconds(seconds), DelayType.Realtime);
        }

        public float Seconds { get; }

        public CancellationToken Token => _source.Token;

        public bool IsCancellationRequested => _source.IsCancellationRequested;

        public void Dispose()
        {
            _timer.Dispose();
            _source.Dispose();
        }
    }
}
