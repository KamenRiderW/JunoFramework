#if !JUNOFRAMEWORK_OFFLINE
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Core.Events;
using JunoFramework.Game.Ads;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Login;
using JunoFramework.Game.Net;
using JunoFramework.Game.Tables;

namespace JunoFramework.Game.Hot
{
    /// <summary>
    /// 热更代码的入口：热更代码加载好以后，由它建连接、登录、SDK、广告这些框架服务，放进持有点 GameServices。
    /// CodeLoader 加载完热更代码、调完 [GameInit] 以后调 StartAsync，之后 Bootstrap 进第一个场景。
    /// 经 NetProvider 建和游戏服务器的连接（登录时才连；game-net 关闭时是 null），经 LoginProvider 创建登录服务、
    /// 登录 SDK、玩家数据分发（game-login 模块的工厂），再经 AdsProvider 创建广告服务，发布 GameServices
    /// （发布时游戏层的服务随后建好，GameServices.WhenReady）；把表格挂到场景切换上
    /// （第一次进场景的下载阶段带上 Config 分组、进场景前读出所有表，读完把文本表交给 GameText）。原来这些在 Bootstrap 里。
    /// 可选模块（game-net/game-login/game-ads）关闭时对应的 Provider 返回 Contracts 里的 Null 默认（null/NullLoginService/NoAdService），
    /// GameEntry 和 Game.Hot 不引用它们实现程序集。
    /// </summary>
    public sealed class GameEntry : IGameEntry
    {
        public async UniTask StartAsync(CancellationToken ct)
        {
            if (GameServices.IsPublished) return;
            var settings = SystemSettings.Current;
            var connection = NetProvider.Create(EventBus.Global);
            var login = await LoginProvider.CreateAsync(connection, EventBus.Global, settings.LoginTimeoutSeconds, ct);
            var ads = await AdsProvider.CreateAsync(ct);
            // 读表钩子先挂、独立于服务发布：发布失败或以后离线入口少发布几项时，表格照样跟着第一次进场景读。
            Services.Scenes.AddGlobalContent("tables", () => GameTables.PendingKeys, GameTables.EnsureLoadedAsync);
            GameServices.Publish(new GameServiceSet
            {
                Login = login.Service,
                LoginSdk = login.Sdk,
                Ads = ads,
                Net = connection,
                PlayerData = login.PlayerData, // 游戏层的服务（GameplayServices）登记在 WhenReady 上，这时建出来、向它登记自己那份
            });
            GameLog.Info($"[Boot] Game services published (login: {login.Service?.GetType().Name ?? "none"}, " +
                         $"login SDK: {login.Sdk?.Name ?? "none"}, ads: {ads.Name}).");
        }
    }
}
#endif
