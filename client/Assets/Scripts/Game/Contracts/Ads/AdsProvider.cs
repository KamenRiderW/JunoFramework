using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace JunoFramework.Game.Ads
{
    /// <summary>
    /// 广告服务的唯一入口：可选模块 game-ads 在启动时（[GameInit] Install）注册工厂，游戏入口经它创建服务。
    /// 没有模块（或模块关闭）时工厂为空，返回 Contracts 里的 <see cref="NoAdService"/>；
    /// 每次进入 Play 在 SubsystemRegistration 重置。
    /// </summary>
    public static class AdsProvider
    {
        /// <summary>模块注册的工厂：有原生 SDK 时先初始化再包成服务，否则返回 <see cref="NoAdService"/>。</summary>
        public static Func<CancellationToken, UniTask<IAdService>> Factory { get; private set; }

        /// <summary>模块注册自己（game-ads 的 [GameInit] Install 调一次）。</summary>
        public static void SetFactory(Func<CancellationToken, UniTask<IAdService>> factory) => Factory = factory;

        /// <summary>建这次的广告服务；没有模块时是 <see cref="NoAdService"/>。不抛异常（初始化失败由模块记日志后返回可用/不可用的服务）。</summary>
        public static UniTask<IAdService> CreateAsync(CancellationToken ct) =>
            Factory != null ? Factory(ct) : UniTask.FromResult<IAdService>(NoAdService.Instance);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad() => Factory = null;
    }
}
