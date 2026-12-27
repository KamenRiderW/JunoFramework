using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Core.Events;
using JunoFramework.Game.Contracts;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Native;

namespace JunoFramework.Game.Login
{
    /// <summary>
    /// 登录模块的入口：启动时把工厂注册到 Contracts 的 LoginProvider，GameEntry 经它创建登录服务、SDK 和玩家数据。
    /// 工厂在 [GameInit] Install 时注册。原生 SDK（NativeSdk）的初始化也在这里：
    /// 有原生 SDK 的平台（安卓）先初始化，再用它做登录 SDK；没有原生 SDK 的平台登录 SDK 用 Editor 和开发包里的假 SDK、
    /// 正式包里的"没有 SDK"（NoLoginSdk）。
    /// 模块是热更程序集，所以用 [GameInit]（不用 [RuntimeInitializeOnLoadMethod]）。
    /// 以后要先弹隐私政策同意框（国内安卓渠道要求同意后才初始化 SDK），就加在初始化前面。
    /// </summary>
    internal static class LoginServiceFactory
    {
        [GameInit(GameInitStage.Install)]
        static void Install() => LoginProvider.SetFactory(CreateAsync);

        static async UniTask<LoginCreated> CreateAsync(IProtocolConnection connection, EventBus events, float timeoutSeconds,
            CancellationToken ct)
        {
            var playerData = new PlayerDataFeed(reportMismatches: true); // 游戏的全局那份：服务器带了没人收、登记了没带都打错误
            var loginSdk = await CreateLoginSdkAsync(ct);
            return new LoginCreated(
                new NetLoginService(connection, events, timeoutSeconds, playerData),
                loginSdk,
                playerData);
        }

        /// <summary>
        /// 原生的账号 SDK 能用就初始化它、用 NativeLoginSdk；不能用时 Editor 和开发包里用 FakeLoginSdk（测试要用），正式包里用 NoLoginSdk。
        /// 初始化失败（本地配置类的问题）打错误日志、开发者模式弹详情，照样用它：之后的登录会失败、界面上提示，不卡在启动上；
        /// 返回键走游戏自己的退出确认（NativeLoginSdk）。
        /// </summary>
        static async UniTask<ILoginSdk> CreateLoginSdkAsync(CancellationToken ct)
        {
            var native = NativeSdk.Login;
            if (!native.IsAvailable)
            {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                return new FakeLoginSdk();
#else
                return new NoLoginSdk();
#endif
            }
            string error = await native.InitAsync(ct);
            if (error != null)
                await ReportInitFailureAsync("[Login]", native.Name, error, "SDK logins will fail; the back key uses the game's own quit dialog.", ct);
            return new NativeLoginSdk(native, error == null);
        }

        /// <summary>原生 SDK 初始化失败：打错误日志；开发者模式弹详情（普通模式照常往下走）。</summary>
        static async UniTask ReportInitFailureAsync(string tag, string name, string error, string consequence, CancellationToken ct)
        {
            GameLog.Error($"{tag} {name} failed to initialize ({error}); {consequence}");
            await DevHooks.AskAsync($"{name} failed to initialize", $"{error}\n\n{consequence}", DevHooks.CloseButtons, 0, ct);
        }
    }
}
