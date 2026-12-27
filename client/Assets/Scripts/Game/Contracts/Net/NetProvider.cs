using System;
using JunoFramework.Core.Events;
using JunoFramework.Game.Contracts;
using UnityEngine;

namespace JunoFramework.Game.Net
{
    /// <summary>
    /// 和游戏服务器连接的唯一入口：可选模块 game-net 在启动时（[GameInit] Install）注册工厂，热更入口 GameEntry 经它创建连接。
    /// 没有模块（或模块关闭）时工厂为空，返回 null（这次运行不联网；GameServices.HasNet 为 false）；
    /// 每次进入 Play 在 SubsystemRegistration 重置。工厂在 Net 实现程序集里，Game.Hot/Gameplay 不引用它。
    /// </summary>
    public static class NetProvider
    {
        /// <summary>模块注册的工厂：按系统设置建 GameConnection，并装上每帧推进它的常驻运行器。</summary>
        public static Func<EventBus, IProtocolConnection> Factory { get; private set; }

        /// <summary>模块注册自己（game-net 的 [GameInit] Install 调一次）。</summary>
        public static void SetFactory(Func<EventBus, IProtocolConnection> factory) => Factory = factory;

        /// <summary>建这次的连接；没有模块时返回 null（不抛异常）。</summary>
        public static IProtocolConnection Create(EventBus events) => Factory?.Invoke(events);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad() => Factory = null;
    }
}
