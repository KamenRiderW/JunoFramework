using System.Threading;
using Cysharp.Threading.Tasks;

namespace JunoFramework.Game.Login
{
    /// <summary>
    /// "没有登录 SDK"：正式包里没有原生 SDK 的平台用它，登录界面就不显示 SDK 的按钮。
    /// 实现 ILoginSdk（S-B4，和广告的 NoAdService 对称）：正式包里没有原生 SDK 的平台用它
    /// （Editor 和开发包里同样的平台用假的 FakeLoginSdk，测试要用）。不能用（IsAvailable 为 false，登录界面不显示 SDK 的按钮）；
    /// 登录、注册回失败，自动登录回"没有存着的凭证"，登出、上报什么都不做，没有退出框。
    /// </summary>
    public sealed class NoLoginSdk : ILoginSdk
    {
        const string NoSdk = "there is no login SDK on this platform";

        public string Name => "No SDK";
        public bool IsAvailable => false;
        public bool ReplacesGameLogin => false;
        public bool HasExitUi => false;

        public UniTask<SdkLoginResult> LoginAsync(CancellationToken ct) => UniTask.FromResult(SdkLoginResult.Failed(NoSdk));
        public UniTask<SdkLoginResult> RegisterAsync(CancellationToken ct) => UniTask.FromResult(SdkLoginResult.Failed(NoSdk));
        public UniTask<SdkLoginResult> AutoLoginAsync(CancellationToken ct) => UniTask.FromResult(SdkLoginResult.NoStoredCredential());
        public UniTask LogoutAsync(CancellationToken ct) => UniTask.CompletedTask;
        public UniTask<SdkExitChoice> ShowExitAsync(bool canSwitchAccount, CancellationToken ct) => UniTask.FromResult(SdkExitChoice.Cancel);
        public UniTask<bool> ReportRoleAsync(SdkRoleEvent roleEvent, SdkRoleInfo role, CancellationToken ct) => UniTask.FromResult(false);
    }
}
