using System;
using System.Threading;
using Cysharp.Threading.Tasks;

namespace JunoFramework.Game.Async
{
    /// <summary>
    /// 等一段时间（真实时间，不受 timeScale 影响）。数值不可用（≤ 0、NaN、∞、大到 TimeSpan 装不下）时只等一帧：
    /// 配置里的坏值不能变成"永远不往下走"，也不能让 TimeSpan.FromSeconds 抛异常。
    /// 这是运行时兜底；出包前由 SystemSettingsCheck 拦坏值。
    /// </summary>
    public static class Delay
    {
        /// <summary>TimeSpan.FromSeconds 能接受的秒数上限（超过会抛 OverflowException；留一点余量）。</summary>
        static readonly double MaxSeconds = TimeSpan.MaxValue.TotalSeconds * 0.9;

        /// <summary>这个秒数能不能拿来等：有限、大于 0，且不超过 TimeSpan 能表示的范围。</summary>
        public static bool IsUsable(float seconds) => !float.IsNaN(seconds) && !float.IsInfinity(seconds) && seconds > 0f && seconds <= MaxSeconds;

        /// <summary>等 seconds 秒；不可用（含大到 TimeSpan 装不下）时等一帧（时钟和正数时一样：真实时间、Update 阶段）。</summary>
        public static UniTask DelayOrNextFrame(float seconds, CancellationToken ct = default)
        {
            if (!IsUsable(seconds)) return UniTask.NextFrame(ct);
            return UniTask.Delay(TimeSpan.FromSeconds(seconds), DelayType.Realtime, PlayerLoopTiming.Update, ct);
        }
    }
}
