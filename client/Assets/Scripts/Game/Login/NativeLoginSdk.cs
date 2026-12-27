using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Core.Events;
using JunoFramework.Game.Native;

namespace JunoFramework.Game.Login
{
    /// <summary>
    /// 真的登录 SDK：包一层手机上的原生 SDK，安卓上是本项目自己写的 Java SDK。
    /// 原生 SDK 经 INativeLogin 调用，结果翻译成 ILoginSdk 的样子。
    /// 正式包里替代游戏自己的账号（ReplacesGameLogin）；Editor 不会用到它（没有原生 SDK），开发包里它和账号密码登录并存。
    /// SDK 自己登出时发 SdkLoggedOutEvent，SDK 里切换了账号时发 SdkAccountSwitchedEvent。原生 SDK 的初始化由 GameEntry 在创建它之前做；初始化失败时照样用它（登录会失败、界面上提示），
    /// 但不算有退出框（原生那边弹不出来），返回键走游戏自己的退出确认，免得从此退不出游戏。仅限主线程。
    /// </summary>
    public sealed class NativeLoginSdk : ILoginSdk
    {
        readonly INativeLogin _native;
        readonly bool _initialized;

        /// <param name="native">原生的账号 SDK（NativeSdk.Login）。</param>
        /// <param name="initialized">原生 SDK 初始化成功了没有。</param>
        public NativeLoginSdk(INativeLogin native, bool initialized)
        {
            _native = native;
            _initialized = initialized;
            _native.LoggedOut += reason =>
            {
                GameLog.Info($"[Login] {Name}: the SDK logged out by itself ({reason}).");
                EventBus.Global.Post(new SdkLoggedOutEvent(reason));
            };
            _native.AccountSwitched += result =>
            {
                var credential = new SdkCredential(_native.Channel, result.UserId, result.Token);
                GameLog.Info($"[Login] {Name}: the account was switched inside the SDK (now {credential}).");
                EventBus.Global.Post(new SdkAccountSwitchedEvent(credential));
            };
        }

        public string Name => _native.Name;
        public bool IsAvailable => _native.IsAvailable;
        public bool ReplacesGameLogin => !DevBuild.Enabled;
        public bool HasExitUi => _initialized && _native.HasExitUi;

        public async UniTask<SdkLoginResult> LoginAsync(CancellationToken ct) => Log("login", await _native.LoginAsync(ct));

        public async UniTask<SdkLoginResult> RegisterAsync(CancellationToken ct) => Log("register", await _native.RegisterAsync(ct));

        public async UniTask<SdkLoginResult> AutoLoginAsync(CancellationToken ct) => Log("auto login", await _native.AutoLoginAsync(ct));

        public async UniTask LogoutAsync(CancellationToken ct)
        {
            bool confirmed = await _native.LogoutAsync(ct);
            GameLog.Info($"[Login] {Name}: logout{(confirmed ? "" : " (not confirmed by the SDK; the stored credential is cleared anyway)")}.");
        }

        public async UniTask<SdkExitChoice> ShowExitAsync(bool canSwitchAccount, CancellationToken ct)
        {
            var choice = await _native.ShowExitAsync(canSwitchAccount, ct);
            GameLog.Info($"[Login] {Name}: exit dialog → {choice}.");
            switch (choice)
            {
                case NativeExitChoice.Exit: return SdkExitChoice.Exit;
                case NativeExitChoice.SwitchAccount: return canSwitchAccount ? SdkExitChoice.SwitchAccount : SdkExitChoice.Cancel;
                default: return SdkExitChoice.Cancel;
            }
        }

        public async UniTask<bool> ReportRoleAsync(SdkRoleEvent roleEvent, SdkRoleInfo role, CancellationToken ct)
        {
            if (role == null) throw new System.ArgumentNullException(nameof(role));
            var report = new NativeRoleReport
            {
                roleEvent = ToNative(roleEvent),
                roleId = role.RoleId,
                roleName = role.RoleName,
                level = role.Level,
                serverId = role.ServerId,
                serverName = role.ServerName,
            };
            string error = await _native.ReportRoleAsync(report, ct);
            if (error == null) GameLog.Info($"[Login] {Name}: reported {roleEvent} ({role}).");
            else GameLog.Warn($"[Login] {Name}: reporting {roleEvent} ({role}) failed: {error}");
            return error == null;
        }

        static string ToNative(SdkRoleEvent roleEvent)
        {
            switch (roleEvent)
            {
                case SdkRoleEvent.CreateRole: return NativeProtocol.RoleCreate;
                case SdkRoleEvent.LevelUp: return NativeProtocol.RoleLevelUp;
                default: return NativeProtocol.RoleEnterGame;
            }
        }

        SdkLoginResult Log(string what, NativeLoginResult native)
        {
            SdkLoginResult result;
            switch (native.Status)
            {
                case NativeLoginStatus.Success:
                    result = SdkLoginResult.Succeeded(new SdkCredential(_native.Channel, native.UserId, native.Token));
                    break;
                case NativeLoginStatus.Cancelled:
                    result = SdkLoginResult.CancelledByUser();
                    break;
                case NativeLoginStatus.NoCredential:
                    result = SdkLoginResult.NoStoredCredential();
                    break;
                default:
                    result = SdkLoginResult.Failed($"{native.Status}: {native.Error}");
                    break;
            }
            GameLog.Info($"[Login] {Name}: {what} → {result}.");
            return result;
        }
    }
}
