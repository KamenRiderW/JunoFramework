using System;
using JunoFramework.Core.Diagnostics;

namespace JunoFramework.Core.Assets
{
    /// <summary>
    /// 资源句柄：一次加载拿到的凭证，Dispose 时这份资源的引用数减一。
    /// 重复 Dispose 安全，只算一次。
    /// </summary>
    public sealed class AssetHandle<T> : IDisposable where T : UnityEngine.Object
    {
        readonly Action _release;
        T _asset;

        internal AssetHandle(T asset, Action release)
        {
            _asset = asset;
            _release = release;
        }

        /// <summary>已释放后返回 null。</summary>
        public T Asset => _asset;

        public bool IsReleased { get; private set; }

        /// <summary>释放这份资源：引用数减一。重复调用没有影响。</summary>
        /// <remarks>
        /// 分配敏感路径（[AllocCritical]，2026-11-03 标）：每个 AssetScope.Dispose（切场景、关界面、战斗作用域结束）会把它名下的句柄逐个 Dispose，一次可能释放很多份；这是资源释放的唯一配对点。
        /// 调用点与证据见 docs/decisions/performance-and-memory.md 的“分配敏感路径”表；没有逐方法基线（生命周期路径，不是每帧；还没加释放路径的“不分配”检查）。
        /// 规则只保证这个方法体里没有装箱和 lambda/匿名方法，不保证零分配（_release 回调里的 Addressables 释放自己的分配另算）。
        /// 复查条件：资源释放路径（AssetScope、Addressables 引用计数）改动时，或切场景/开关界面出现帧尖峰、句柄泄漏时，先量。
        /// </remarks>
        [AllocCritical]
        public void Dispose()
        {
            if (IsReleased) return;
            IsReleased = true;
            _asset = null;
            _release?.Invoke();
        }
    }
}
