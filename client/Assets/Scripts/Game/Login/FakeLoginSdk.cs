#if UNITY_EDITOR || DEVELOPMENT_BUILD
using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Core.Events;

namespace JunoFramework.Game.Login
{
    /// <summary>下一次 FakeLoginSdk.LoginAsync / RegisterAsync 的结果。</summary>
    public enum FakeSdkOutcome
    {
        Success,
        Cancelled,
        Failed,
    }

    /// <summary>
    /// 假的登录 SDK：没有界面，等一会儿就给出假凭证，让没有原生 SDK 的平台在 Editor 和开发包里也能测 SDK 登录。
    /// 实现 ILoginSdk：延迟 Latency 秒后给出凭证（渠道 "fake"、用户 UserId、"fake-" 开头的令牌）。
    /// 开发模式的游戏服务器才接受它发的令牌，所以**整个只在 Editor 和开发包里有**（S-B4）：
    /// 没有原生 SDK 的平台在这两种环境里用它，正式包里用 NoLoginSdk。
    /// 默认：不替代游戏自己的账号、注册 = 登录、自动登录回"没有凭证"、登出什么都不做、没有退出框。
    /// 测试口子：NextOutcome（下一次登录 / 注册取消、出错），DevReplacesGameLogin、DevHasStoredCredential、
    /// DevExitChoice、DevRaiseLoggedOut、DevRaiseAccountSwitched模拟真 SDK 的几种情况——在没有原生 SDK 的环境里也能把
    /// SDK 模式的登录界面流程整个测到。上报的角色信息记在 RoleReports 里（只打日志，测试读）。仅限主线程。
    /// </summary>
    public sealed class FakeLoginSdk : ILoginSdk
    {
        public const string Channel = "fake";
        public const string DefaultUserId = "guest";
        const string TokenPrefix = "fake-";

        public string Name => "Fake SDK";

        public bool IsAvailable => true;

        public bool ReplacesGameLogin => DevReplacesGameLogin;

        public bool HasExitUi => DevExitChoice.HasValue;

        /// <summary>模拟 SDK 登录要多久（秒，真实时间）。</summary>
        public float Latency { get; set; } = 0.5f;

        /// <summary>SDK 里的用户 ID（同一个 ID 每次登录进同一个角色）。测试可以改，用完改回来。</summary>
        public string UserId { get; set; } = DefaultUserId;

        // ---- 给测试读的（只读、不改行为） ----

        public int LoginCount { get; private set; }
        public int RegisterCount { get; private set; }
        public int AutoLoginCount { get; private set; }
        public int LogoutCount { get; private set; }
        public int ExitShownCount { get; private set; }

        /// <summary>最近一次弹退出框时有没有"切换账号"。</summary>
        public bool LastExitCanSwitchAccount { get; private set; }

        /// <summary>上报过的角色信息（按顺序；测试读，可以清空）。</summary>
        public List<(SdkRoleEvent roleEvent, SdkRoleInfo role)> RoleReports { get; } = new List<(SdkRoleEvent, SdkRoleInfo)>();

        /// <summary>下一次登录 / 注册的结果（用过一次就回到 Success；测试用）。</summary>
        public FakeSdkOutcome NextOutcome { get; set; }

        /// <summary>测试用：当作替代游戏自己账号的 SDK（正式包的真 SDK 那样）。</summary>
        public bool DevReplacesGameLogin { get; set; }

        /// <summary>测试用：SDK 里存着凭证，自动登录直接成功（登出后变回 false）。</summary>
        public bool DevHasStoredCredential { get; set; }

        /// <summary>测试用：有值时 SDK 有退出框，弹出来就"选"这一项。</summary>
        public SdkExitChoice? DevExitChoice { get; set; }

        /// <summary>测试用：模拟 SDK 自己登出了（发 SdkLoggedOutEvent，下一帧分发）。</summary>
        public void DevRaiseLoggedOut()
        {
            DevHasStoredCredential = false;
            EventBus.Global.Post(new SdkLoggedOutEvent("simulated logout inside the SDK"));
        }

        /// <summary>测试用：模拟在 SDK 里切换到了用户 userId（发 SdkAccountSwitchedEvent，带一张新的假凭证；之后 UserId 就是它）。</summary>
        public void DevRaiseAccountSwitched(string userId)
        {
            if (string.IsNullOrEmpty(userId)) throw new ArgumentException("no user id", nameof(userId));
            UserId = userId;
            DevHasStoredCredential = true;
            var credential = NewCredential();
            GameLog.Info($"[Login] {Name}: switched to '{userId}' inside the SDK (simulated).");
            EventBus.Global.Post(new SdkAccountSwitchedEvent(credential));
        }

        public UniTask<SdkLoginResult> LoginAsync(CancellationToken ct)
        {
            LoginCount++;
            return SignInAsync("login", ct);
        }

        public UniTask<SdkLoginResult> RegisterAsync(CancellationToken ct)
        {
            RegisterCount++;
            return SignInAsync("register", ct);
        }

        public async UniTask<SdkLoginResult> AutoLoginAsync(CancellationToken ct)
        {
            AutoLoginCount++;
            bool stored = DevHasStoredCredential;
            GameLog.Info($"[Login] {Name}: auto login (simulated, {(stored ? $"stored user '{UserId}'" : "nothing stored")}).");
            await UniTask.Delay(TimeSpan.FromSeconds(Latency), DelayType.Realtime, cancellationToken: ct);
            var result = stored ? SdkLoginResult.Succeeded(NewCredential()) : SdkLoginResult.NoStoredCredential();
            GameLog.Info($"[Login] {Name}: {result}.");
            return result;
        }

        public UniTask LogoutAsync(CancellationToken ct)
        {
            LogoutCount++;
            DevHasStoredCredential = false;
            GameLog.Info($"[Login] {Name}: logout (simulated).");
            return UniTask.CompletedTask;
        }

        public UniTask<SdkExitChoice> ShowExitAsync(bool canSwitchAccount, CancellationToken ct)
        {
            if (!HasExitUi) return UniTask.FromResult(SdkExitChoice.Cancel);
            ExitShownCount++;
            LastExitCanSwitchAccount = canSwitchAccount;
            var choice = DevExitChoice ?? SdkExitChoice.Cancel;
            if (choice == SdkExitChoice.SwitchAccount && !canSwitchAccount) choice = SdkExitChoice.Cancel; // 没有这个按钮
            GameLog.Info($"[Login] {Name}: exit dialog (simulated{(canSwitchAccount ? ", with switch account" : "")}) → {choice}.");
            return UniTask.FromResult(choice);
        }

        public UniTask<bool> ReportRoleAsync(SdkRoleEvent roleEvent, SdkRoleInfo role, CancellationToken ct)
        {
            if (role == null) throw new ArgumentNullException(nameof(role));
            RoleReports.Add((roleEvent, role));
            GameLog.Info($"[Login] {Name}: reported {roleEvent} ({role}) (simulated).");
            return UniTask.FromResult(true);
        }

        async UniTask<SdkLoginResult> SignInAsync(string what, CancellationToken ct)
        {
            var outcome = NextOutcome;
            NextOutcome = FakeSdkOutcome.Success;
            GameLog.Info($"[Login] {Name}: {what} started (simulated, user '{UserId}'{(outcome != FakeSdkOutcome.Success ? $", will be {outcome}" : "")}).");
            await UniTask.Delay(TimeSpan.FromSeconds(Latency), DelayType.Realtime, cancellationToken: ct);
            SdkLoginResult result;
            switch (outcome)
            {
                case FakeSdkOutcome.Cancelled:
                    result = SdkLoginResult.CancelledByUser();
                    break;
                case FakeSdkOutcome.Failed:
                    result = SdkLoginResult.Failed("simulated SDK error");
                    break;
                default:
                    result = SdkLoginResult.Succeeded(NewCredential());
                    DevHasStoredCredential = true; // 真 SDK 登录成功后会存着凭证
                    break;
            }
            GameLog.Info($"[Login] {Name}: {result}.");
            return result;
        }

        SdkCredential NewCredential() => new SdkCredential(Channel, UserId, TokenPrefix + Guid.NewGuid().ToString("N"));
    }
}
#endif
