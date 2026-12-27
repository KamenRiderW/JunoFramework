#if UNITY_EDITOR || DEVELOPMENT_BUILD
// Editor 里所有模块都在（没有产品构建的模块宏）；game-login 关闭的 Player 产品（例如 offline-windows development）
// 不编译这个文件：它在登录模块自己的程序集里。C-lite：动作登记在 Contracts 的 DevActionRegistry 上，
// 对话框由 Dev 安装的 IDevActionDialog 提供（不引用 JunoFramework.Dev 程序集）。
using JunoFramework.Core.Diagnostics;
using JunoFramework.Dev;
using JunoFramework.Game.Hot;
using JunoFramework.Game.HotUpdate;

namespace JunoFramework.Game.Login
{
    /// <summary>
    /// 开发者面板 Login &amp; SDK 组里登录的按钮：模拟登录失败、SDK 验证变慢，换用假的登录 SDK，让假 SDK 切换账号。
    /// 模拟登录失败的按钮：让游戏服务器不回下一次登录（客户端等到登录超时）/ 拒绝下一次登录。
    /// 发给游戏服务器的开发指令（ignore-next-login、reject-next-login，开发模式的服务器才认）。没连着时会先连上。
    /// "Login: Use fake SDK"（起是轮换行，点了不关面板、写着现在用的是哪个）：登录 SDK 在真的（安卓的原生 SDK）
    /// 和假的之间来回换，下次进登录场景时界面跟着变。没有原生 SDK 的平台也登记（平台统一策略），点了什么都不改。
    /// "Login: Slow SDK verify"（服务器的 next-external slow 3000：下一次 SDK 验证 3 秒后才有结果）、
    /// "Login: Fake SDK switch account"（假 SDK 模拟在 SDK 里切换账号，在 guest 和 guest2 之间换）。
    /// </summary>
    public static class LoginDevActions
    {
        public const string TimeoutAction = "Login: Timeout";
        public const string RejectAction = "Login: Reject";
        public const string FakeSdkAction = "Login: Use fake SDK";
        public const string SlowVerifyAction = "Login: Slow SDK verify";
        public const string FakeSwitchAction = "Login: Fake SDK switch account";
        const string SecondFakeUser = "guest2";
        const string NotAvailable = "not available on this platform";

        static ILoginSdk _swapped;

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            var group = DevGroups.LoginAndSdk;
            DevActionRegistry.RegisterAction(group, TimeoutAction, "The server won't answer the next login.", () => Run("ignore-next-login"));
            DevActionRegistry.RegisterAction(group, RejectAction, "The server rejects the next login.", () => Run("reject-next-login"));
            DevActionRegistry.RegisterSetting(group, FakeSdkAction, "Real or fake login SDK (from the next login screen).", SdkState, ToggleFakeSdk);
            DevActionRegistry.RegisterAction(group, SlowVerifyAction, "The server's next SDK check takes 3 s.", () => Run("next-external", "slow", "3000"));
            DevActionRegistry.RegisterAction(group, FakeSwitchAction, $"Fake SDK switches account: {FakeLoginSdk.DefaultUserId} / {SecondFakeUser}.", FakeSwitch);
        }

        /// <summary>现在用的登录 SDK（换过的话写着换之前的）；没有原生 SDK 的平台上换不了。</summary>
        static string SdkState()
        {
            if (!GameServices.HasLoginSdk) return "no login SDK in this run";
            var sdk = GameServices.LoginSdk;
            if (_swapped == null && sdk is FakeLoginSdk) return $"{sdk.Name}; {NotAvailable} (no native SDK)";
            return _swapped != null ? $"{sdk.Name} (was {_swapped.Name})" : sdk.Name;
        }

        static void FakeSwitch()
        {
            if (!GameServices.HasLoginSdk || !(GameServices.LoginSdk is FakeLoginSdk fake))
            {
                GameLog.Info("[Login] Fake SDK switch: the login SDK is not the fake one (use 'Login: Use fake SDK' first).");
                return;
            }
            fake.DevRaiseAccountSwitched(fake.UserId == SecondFakeUser ? FakeLoginSdk.DefaultUserId : SecondFakeUser);
        }

        static void ToggleFakeSdk()
        {
            if (!GameServices.HasLoginSdk)
            {
                GameLog.Info("[Login] Cannot swap the login SDK: this run has no login SDK.");
                return;
            }
            var next = _swapped ?? (GameServices.LoginSdk is FakeLoginSdk ? null : new FakeLoginSdk());
            if (next == null)
            {
                GameLog.Info("[Login] The login SDK is already the fake one (no native SDK on this platform).");
                return;
            }
            _swapped = GameServices.DevReplaceLoginSdk(next);
            GameLog.Info($"[Login] Login SDK is now {next.Name} (was {_swapped.Name}); the login screen changes the next time it opens.");
        }

        [GameInit(GameInitStage.Reset)]
        static void ResetOnLoad() => _swapped = null;

        static void Run(string command, params string[] args)
        {
            if (!GameServices.HasNet)
            {
                GameLog.Info($"[Login] Cannot run '{command}': this run has no connection.");
                return;
            }
            GameServices.Net.DevServerCommand(command, (ok, message) => GameLog.Info($"[Login] Dev command '{command}': {(ok ? "ok" : "failed")} — {message}"), args);
        }
    }
}
#endif
