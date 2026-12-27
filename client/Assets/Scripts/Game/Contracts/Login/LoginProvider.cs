using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Events;
using JunoFramework.Game.Contracts;
using UnityEngine;

namespace JunoFramework.Game.Login
{
    /// <summary>
    /// 登录服务的唯一入口：可选模块 game-login 启动时注册工厂，GameEntry 经它创建登录服务、SDK 和玩家数据。
    /// 工厂在启动时（[GameInit] Install）注册；没有模块（或模块关闭）时工厂为空，返回 <see cref="LoginCreated.None"/>
    /// （NullLoginService、没有 SDK、没有玩家数据）；每次进入 Play 在 SubsystemRegistration 重置。
    /// 工厂用契约类型（IProtocolConnection/EventBus），GameEntry 和 Game.Hot 不引用 Login 实现程序集。
    /// </summary>
    public static class LoginProvider
    {
        /// <summary>模块注册的工厂：创建登录服务、登录 SDK（没有原生 SDK 的平台也有 Fake/No）和玩家数据分发。</summary>
        public static Func<IProtocolConnection, EventBus, float, CancellationToken, UniTask<LoginCreated>> Factory { get; private set; }

        /// <summary>模块注册自己（game-login 的 [GameInit] Install 调一次）。</summary>
        public static void SetFactory(Func<IProtocolConnection, EventBus, float, CancellationToken, UniTask<LoginCreated>> factory) =>
            Factory = factory;

        /// <summary>建这次的登录服务和玩家数据分发；没有模块时是 <see cref="LoginCreated.None"/>。不抛异常（初始化失败由模块记日志后返回可用/不可用的 SDK）。</summary>
        public static UniTask<LoginCreated> CreateAsync(IProtocolConnection connection, EventBus events, float timeoutSeconds,
            CancellationToken ct) =>
            Factory != null ? Factory(connection, events, timeoutSeconds, ct) : UniTask.FromResult(LoginCreated.None);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad() => Factory = null;
    }

    /// <summary>
    /// 登录模块建出来的三样东西（<see cref="LoginProvider.CreateAsync"/> 的结果）：登录服务、登录 SDK、玩家数据分发。
    /// 没有登录模块时是 <see cref="None"/>：登录服务是 NullLoginService，SDK 和玩家数据是 null（GameServices 的 Has... 查得到没有）。
    /// </summary>
    public sealed class LoginCreated
    {
        public LoginCreated(ILoginService service, ILoginSdk sdk, IPlayerDataFeed playerData)
        {
            Service = service;
            Sdk = sdk;
            PlayerData = playerData;
        }

        public ILoginService Service { get; }

        public ILoginSdk Sdk { get; }

        public IPlayerDataFeed PlayerData { get; }

        public static readonly LoginCreated None = new LoginCreated(NullLoginService.Instance, null, null);
    }
}
