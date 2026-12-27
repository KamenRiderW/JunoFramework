using System;
using System.Threading;
using Cysharp.Threading.Tasks;

namespace JunoFramework.Game.Native
{
    /// <summary>
    /// 没有原生 SDK 的平台上的空账号 SDK：调什么都马上回不可用，同文件的广告也一样。
    /// 这些平台是 Editor、Windows、WebGL；IsAvailable 为 false。
    /// </summary>
    public sealed class NullNativeLogin : INativeLogin
    {
        public bool IsAvailable => false;
        public string Name => "No native SDK";
        public string Channel => NativeProtocol.Channel;
        public bool HasExitUi => false;

        public event Action<string> LoggedOut
        {
            add { }
            remove { }
        }

        public event Action<NativeLoginResult> AccountSwitched
        {
            add { }
            remove { }
        }

        public UniTask<string> InitAsync(CancellationToken ct) => UniTask.FromResult("no native SDK on this platform");
        public UniTask<NativeLoginResult> LoginAsync(CancellationToken ct) => NotAvailable();
        public UniTask<NativeLoginResult> RegisterAsync(CancellationToken ct) => NotAvailable();
        public UniTask<NativeLoginResult> AutoLoginAsync(CancellationToken ct) => NotAvailable();
        public UniTask<bool> LogoutAsync(CancellationToken ct) => UniTask.FromResult(false);
        public UniTask<NativeExitChoice> ShowExitAsync(bool canSwitchAccount, CancellationToken ct) => UniTask.FromResult(NativeExitChoice.Cancel);
        public UniTask<string> ReportRoleAsync(NativeRoleReport report, CancellationToken ct) => UniTask.FromResult("no native SDK on this platform");

        static UniTask<NativeLoginResult> NotAvailable() => UniTask.FromResult(NativeLoginResult.Of(NativeLoginStatus.NotAvailable, "no native SDK on this platform"));

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        public void DevSetTestOutcome(string action, string outcome, string account = null, string password = null)
        {
        }

        public UniTask<string> DevFloatActionAsync(string action, CancellationToken ct) => UniTask.FromResult(NativeProtocol.NotAvailable);
#endif
    }

    /// <summary>没有原生广告 SDK 的平台（Editor、Windows、WebGL）：一律回 NotAvailable。</summary>
    public sealed class NullNativeAds : INativeAds
    {
        public bool IsAvailable => false;
        public string Name => "No native ads";
        public UniTask<string> InitAsync(CancellationToken ct) => UniTask.FromResult("no native ads on this platform");
        public UniTask<NativeAdResult> ShowRewardedAsync(string placement, CancellationToken ct) => UniTask.FromResult(NativeAdResult.NotAvailable);
        public UniTask<NativeAdResult> ShowInterstitialAsync(string placement, CancellationToken ct) => UniTask.FromResult(NativeAdResult.NotAvailable);
    }
}
