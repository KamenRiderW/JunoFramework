using System;
using System.Collections.Generic;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Game.Ads;
using JunoFramework.Game.Contracts;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Login;

namespace JunoFramework.Game.Hot
{
    /// <summary>
    /// 一次发布给 <see cref="GameServices"/> 的服务集合（3a：可选服务与能力契约）。
    /// 每一项都可以为 null：发布者可以只发布这次运行有的能力（子集），取用的一方先用 Has... / TryGet... 判断，不要直接取。
    /// 在线启动的 GameEntry 发布全部五项；离线入口不发布（3a-3a 才接）。
    /// </summary>
    public struct GameServiceSet
    {
        /// <summary>登录服务（通过游戏服务器登录）。</summary>
        public ILoginService Login;

        /// <summary>登录 SDK；null 表示这次运行没有登录 SDK 能力（没有原生 SDK 的平台也会发布 FakeLoginSdk / NoLoginSdk，不是 null）。</summary>
        public ILoginSdk LoginSdk;

        /// <summary>广告服务；null 表示这次运行没有广告能力。</summary>
        public IAdService Ads;

        /// <summary>和游戏服务器的连接；null 表示这次运行不联网。</summary>
        public IProtocolConnection Net;

        /// <summary>登录服务交出来的玩家数据按模块分发（契约 IPlayerDataFeed，实现在 Login 模块）；null 表示这次运行没有玩家数据。</summary>
        public IPlayerDataFeed PlayerData;
    }

    /// <summary>
    /// 框架的业务服务的持有点：登录、登录 SDK、广告、连接、玩家数据，游戏层的服务经 WhenReady 登记。
    /// 它在热更代码里（起，原来在 Services 上；登录 SDK、广告是加的），连接指和游戏服务器的连接。
    /// 由热更入口 GameEntry 在进第一个场景之前创建并发布，只负责"持有 + 能力查询"。框架部分（资源、场景、界面）在随包的 Services 里。
    /// 3a 起发布的是能力集合（GameServiceSet），可以只发布其中几项：IsPublished/IsReady 只说"发布过"，某一项在不在用 Has.../TryGet... 查；
    /// 直接取（Login/LoginSdk/...）在"没发布"和"发布了但没有这一项"时抛不同的消息。
    /// 游戏自己的服务（成长等）不在这里：它们在游戏层（JunoFramework.Gameplay.Service 的 GameplayServices），
    /// 用 WhenReady 登记，这里发布时把它们建出来——框架不知道有哪些游戏层的服务。仅限主线程。
    /// </summary>
    public static class GameServices
    {
        static ILoginService _login;
        static ILoginSdk _loginSdk;
        static IAdService _ads;
        static IProtocolConnection _net;
        static IPlayerDataFeed _playerData;
        static bool _published;
        static readonly List<Action> ReadyCallbacks = new List<Action>();

        /// <summary>Publish 已经发生过。不代表五项都在：用 HasLogin 等查这一次运行提供了哪些能力。</summary>
        public static bool IsPublished => _published;

        /// <summary>和 <see cref="IsPublished"/> 同义（兼容旧调用；3a 起不再等于"连接已经建好"）。</summary>
        public static bool IsReady => _published;

        /// <summary>这次运行提供了登录服务。</summary>
        public static bool HasLogin => IsPublished && _login != null;

        /// <summary>这次运行提供了登录 SDK（没有原生 SDK 的平台也有 FakeLoginSdk / NoLoginSdk；只有发布时才不带它）。</summary>
        public static bool HasLoginSdk => IsPublished && _loginSdk != null;

        /// <summary>这次运行提供了广告服务。</summary>
        public static bool HasAds => IsPublished && _ads != null;

        /// <summary>这次运行提供了和游戏服务器的连接（联网）。</summary>
        public static bool HasNet => IsPublished && _net != null;

        /// <summary>这次运行提供了玩家数据的分发。</summary>
        public static bool HasPlayerData => IsPublished && _playerData != null;

        /// <summary>登录服务（NetLoginService，通过游戏服务器登录），结果以事件回到 EventBus.Global。没发布或没提供时抛异常；先判断 HasLogin。</summary>
        public static ILoginService Login => Get(_login, "登录服务（Login）");

        /// <summary>登录 SDK：有原生 SDK 的平台（安卓）是 NativeLoginSdk；其余在 Editor 和开发包里是 FakeLoginSdk，正式包里是 NoLoginSdk。没发布或没提供时抛异常；先判断 HasLoginSdk。</summary>
        public static ILoginSdk LoginSdk => Get(_loginSdk, "登录 SDK（LoginSdk）");

        /// <summary>广告服务（只预留了接口）：GameEntry 经 Contracts 的 AdsProvider 创建；有原生 SDK 的平台是 NativeAdService，其余是 NoAdService。没发布或没提供时抛异常；先判断 HasAds。</summary>
        public static IAdService Ads => Get(_ads, "广告服务（Ads）");

        /// <summary>和游戏服务器的连接：发请求时自动连接、断线自动重连。业务服务（登录、游戏层的服务）通过它收发。没发布或没提供时抛异常；先判断 HasNet。</summary>
        public static IProtocolConnection Net => Get(_net, "和游戏服务器的连接（Net）");

        /// <summary>
        /// 登录服务交出来的玩家数据按模块分发：游戏层的服务建的时候按自己那份的类型登记（Subscribe&lt;T&gt），登录、同步时收到解析好的。界面、玩法用不到它。
        /// 没发布或没提供时抛异常；先判断 HasPlayerData。
        /// </summary>
        public static IPlayerDataFeed PlayerData => Get(_playerData, "玩家数据分发（PlayerData）");

        /// <summary>这次运行提供了登录服务时返回 true，并给出它；没发布或没提供时返回 false，<paramref name="login"/> 为 null。不抛异常。</summary>
        public static bool TryGetLogin(out ILoginService login) => TryGet(_login, out login);

        /// <summary>这次运行提供了登录 SDK 时返回 true，并给出它；没发布或没提供时返回 false，<paramref name="loginSdk"/> 为 null。不抛异常。</summary>
        public static bool TryGetLoginSdk(out ILoginSdk loginSdk) => TryGet(_loginSdk, out loginSdk);

        /// <summary>这次运行提供了广告服务时返回 true，并给出它；没发布或没提供时返回 false，<paramref name="ads"/> 为 null。不抛异常。</summary>
        public static bool TryGetAds(out IAdService ads) => TryGet(_ads, out ads);

        /// <summary>这次运行提供了连接时返回 true，并给出它；没发布或没提供时返回 false，<paramref name="net"/> 为 null。不抛异常。</summary>
        public static bool TryGetNet(out IProtocolConnection net) => TryGet(_net, out net);

        /// <summary>这次运行提供了玩家数据分发时返回 true，并给出它；没发布或没提供时返回 false，<paramref name="playerData"/> 为 null。不抛异常。</summary>
        public static bool TryGetPlayerData(out IPlayerDataFeed playerData) => TryGet(_playerData, out playerData);

        /// <summary>
        /// 发布之后调 callback（游戏层的服务在这里建：要用连接）。已经发布了就马上调。按登记的顺序调，抛异常只打 [Boot] 错误日志。
        /// 游戏层在 [GameInit] 的 Install 阶段登记（那时还没发布）。仅限主线程。
        /// </summary>
        public static void WhenReady(Action callback)
        {
            if (callback == null) throw new ArgumentNullException(nameof(callback));
            if (IsPublished) Run(callback);
            else ReadyCallbacks.Add(callback);
        }

        /// <summary>
        /// 发布这一次运行的服务集合（可以只填其中几项，没填的是这个运行没有的能力）。只能发布一次；
        /// 先标记为已发布，再按快照、登记顺序运行 WhenReady 的回调（回调里可以取用这次发布的服务）。
        /// </summary>
        internal static void Publish(GameServiceSet services)
        {
            if (_published) throw new InvalidOperationException("GameServices 已经发布过，不能重复发布。");
            _login = services.Login;
            _loginSdk = services.LoginSdk;
            _ads = services.Ads;
            _net = services.Net;
            _playerData = services.PlayerData;
            _published = true;
            var callbacks = ReadyCallbacks.ToArray();
            ReadyCallbacks.Clear();
            foreach (var callback in callbacks) Run(callback);
        }

        static void Run(Action callback)
        {
            try
            {
                callback();
            }
            catch (Exception e)
            {
                GameLog.Error($"[Boot] A GameServices.WhenReady callback threw ({callback.Method.DeclaringType?.Name}.{callback.Method.Name}): {e}");
            }
        }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        /// <summary>
        /// 测试、开发者按钮用：换掉登录 SDK（比如安卓开发包上换回假的），返回原来的。用的地方每次都从 GameServices.LoginSdk 取，换了马上生效。
        /// 这次运行没有登录 SDK 能力时抛异常（先判断 HasLoginSdk）。
        /// </summary>
        public static ILoginSdk DevReplaceLoginSdk(ILoginSdk sdk)
        {
            if (sdk == null) throw new ArgumentNullException(nameof(sdk));
            var previous = Get(_loginSdk, "登录 SDK（LoginSdk）");
            _loginSdk = sdk;
            return previous;
        }
#endif

        /// <summary>测试用：当前发布的服务集合（没提供的项是 null）；还没发布时每一项都是 null。不要用它绕过 Has... 判断。</summary>
        internal static GameServiceSet CurrentSet => new GameServiceSet
        {
            Login = _login,
            LoginSdk = _loginSdk,
            Ads = _ads,
            Net = _net,
            PlayerData = _playerData,
        };

        static T Get<T>(T value, string capability) where T : class
        {
            if (!IsPublished)
                throw new InvalidOperationException("GameServices 未发布：请从 Boot 场景启动，并等热更入口（GameEntry）调用 Publish。");
            if (value == null)
                throw new InvalidOperationException($"GameServices 已经发布，但能力未提供：{capability}。这次运行只发布了服务子集，调用方应先用 Has... 或 TryGet... 判断。");
            return value;
        }

        static bool TryGet<T>(T value, out T result) where T : class
        {
            result = IsPublished ? value : null;
            return result != null;
        }

        [GameInit(GameInitStage.Reset)]
        internal static void ResetOnLoad()
        {
            _login = null;
            _loginSdk = null;
            _ads = null;
            _net = null;
            _playerData = null;
            _published = false;
            ReadyCallbacks.Clear();
        }
    }
}
