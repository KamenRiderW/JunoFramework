#if UNITY_IOS || UNITY_EDITOR
// Editor 里也编译（只在 iOS 包上选用，NativeSdk）：本机装不了 iOS 模块，这样至少 C# 这一半能查出编译错误。
// 原生那边是存根 Assets/Plugins/iOS/JunoFrameworkSdk.mm（本机编不了，没验证过）。
using System;
using System.Runtime.InteropServices;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using UnityEngine;

namespace JunoFramework.Game.Native
{
    /// <summary>
    /// iOS 上的账号 SDK：现在是存根、不可用，和它放在一起的广告也是存根。
    /// 和安卓同一套约定（NativeProtocol），原生函数在 JunoFrameworkSdk.mm 里，回调同样走 UnitySendMessage 到 NativeBridge。
    /// 现在 .mm 的 JunoFrameworkSdk_IsAvailable 回 0，所以 IsAvailable 为 false，iOS 上用游戏自己的账号登录；接真 SDK 时实现那些函数、让它回 1。
    /// iOS 的应用不能自己退出，所以没有退出框。
    /// </summary>
    public sealed class IosNativeLogin : INativeLogin
    {
        [DllImport("__Internal")] static extern int JunoFrameworkSdk_IsAvailable();
        [DllImport("__Internal")] static extern void JunoFrameworkSdk_Init(int id, string configJson);
        [DllImport("__Internal")] static extern void JunoFrameworkSdk_Login(int id);
        [DllImport("__Internal")] static extern void JunoFrameworkSdk_Register(int id);
        [DllImport("__Internal")] static extern void JunoFrameworkSdk_AutoLogin(int id);
        [DllImport("__Internal")] static extern void JunoFrameworkSdk_Logout(int id);
        [DllImport("__Internal")] static extern void JunoFrameworkSdk_SetTestOutcome(string action, string outcome, string account, string password);
        [DllImport("__Internal")] static extern void JunoFrameworkSdk_ReportRole(int id, string reportJson);

        bool? _available;

        public IosNativeLogin()
        {
            NativeBridge.Subscribe(NativeProtocol.LoginLoggedOut, message => LoggedOut?.Invoke(message.error));
            NativeBridge.Subscribe(NativeProtocol.LoginSwitched, message =>
            {
                var result = NativeProtocol.ToLoginResult(message);
                if (result.Status == NativeLoginStatus.Success) AccountSwitched?.Invoke(result);
                else GameLog.Warn($"[Native] {Name}: account switch notice without a usable login ({result}); ignored.");
            });
        }

        public bool IsAvailable => _available ??= SafeIsAvailable();
        public string Name => "JunoFramework SDK (iOS)";
        public string Channel => NativeProtocol.Channel;
        public bool HasExitUi => false;

        public event Action<string> LoggedOut;
        public event Action<NativeLoginResult> AccountSwitched;

        /// <summary>只走网络的调用（初始化、自动登录、登出）等多久：SystemSettings 的 SDK 时限（≤ 0 = 不限）。弹界面的不限时。</summary>
        static float Timeout => SystemSettings.Current.SdkTimeoutSeconds;

        public async UniTask<string> InitAsync(CancellationToken ct)
        {
            string json = NativeSdkConfig.Current().ToJson();
            var reply = await Request(NativeProtocol.LoginInit, Timeout, ct, id => JunoFrameworkSdk_Init(id, json));
            if (reply.result == NativeProtocol.Success) return null;
            GameLog.Error($"[Native] {Name}: init failed: {reply}");
            return reply.ToString();
        }

        public async UniTask<NativeLoginResult> LoginAsync(CancellationToken ct) =>
            NativeProtocol.ToLoginResult(await Request(NativeProtocol.LoginLogin, 0f, ct, JunoFrameworkSdk_Login));

        public async UniTask<NativeLoginResult> RegisterAsync(CancellationToken ct) =>
            NativeProtocol.ToLoginResult(await Request(NativeProtocol.LoginRegister, 0f, ct, JunoFrameworkSdk_Register));

        public async UniTask<NativeLoginResult> AutoLoginAsync(CancellationToken ct) =>
            NativeProtocol.ToLoginResult(await Request(NativeProtocol.LoginAuto, Timeout, ct, JunoFrameworkSdk_AutoLogin));

        public async UniTask<bool> LogoutAsync(CancellationToken ct) =>
            (await Request(NativeProtocol.LoginLogout, Timeout, ct, JunoFrameworkSdk_Logout)).result == NativeProtocol.Success;

        public UniTask<NativeExitChoice> ShowExitAsync(bool canSwitchAccount, CancellationToken ct) => UniTask.FromResult(NativeExitChoice.Cancel);

        public async UniTask<string> ReportRoleAsync(NativeRoleReport report, CancellationToken ct)
        {
            string json = JsonUtility.ToJson(report ?? throw new ArgumentNullException(nameof(report)));
            return NativeProtocol.ToError(await Request(NativeProtocol.LoginReportRole, Timeout, ct, id => JunoFrameworkSdk_ReportRole(id, json)));
        }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        public void DevSetTestOutcome(string action, string outcome, string account = null, string password = null) =>
            Guard(() => JunoFrameworkSdk_SetTestOutcome(action ?? "", outcome ?? "", account ?? "", password ?? ""), "SetTestOutcome");

        /// <summary>iOS 的存根没有悬浮窗。</summary>
        public UniTask<string> DevFloatActionAsync(string action, CancellationToken ct) => UniTask.FromResult(NativeProtocol.NotAvailable);
#endif

        static UniTask<NativeMessage> Request(string kind, float timeoutSeconds, CancellationToken ct, Action<int> call)
        {
            var (id, result) = NativeBridge.Begin(kind, timeoutSeconds, ct);
            if (!Guard(() => call(id), kind)) NativeBridge.FailRequest(id, $"{kind} threw");
            return result;
        }

        static bool SafeIsAvailable()
        {
            try
            {
                return JunoFrameworkSdk_IsAvailable() != 0;
            }
            catch (Exception e)
            {
                GameLog.Error($"[Native] JunoFrameworkSdk_IsAvailable failed: {e.Message}");
                return false;
            }
        }

        static bool Guard(Action call, string what)
        {
            try
            {
                call();
                return true;
            }
            catch (Exception e)
            {
                GameLog.Error($"[Native] iOS {what} failed: {e.Message}");
                return false;
            }
        }
    }

    /// <summary>iOS 的广告 SDK（存根）：一律回 NotAvailable，接真广告 SDK 时照安卓那边的样子加原生函数。</summary>
    public sealed class IosNativeAds : INativeAds
    {
        public bool IsAvailable => false;
        public string Name => "No native ads (iOS stub)";
        public UniTask<string> InitAsync(CancellationToken ct) => UniTask.FromResult("no native ads (iOS stub)");
        public UniTask<NativeAdResult> ShowRewardedAsync(string placement, CancellationToken ct) => UniTask.FromResult(NativeAdResult.NotAvailable);
        public UniTask<NativeAdResult> ShowInterstitialAsync(string placement, CancellationToken ct) => UniTask.FromResult(NativeAdResult.NotAvailable);
    }
}
#endif
