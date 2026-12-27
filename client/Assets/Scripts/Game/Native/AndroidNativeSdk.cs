#if UNITY_ANDROID || UNITY_EDITOR
// Editor 里也编译（只在安卓包上选用，NativeSdk）：换到别的平台时这一半的 C# 照样能查出编译错误。
using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using UnityEngine;

namespace JunoFramework.Game.Native
{
    /// <summary>
    /// 安卓上调 Java 的小工具：本文件里安卓的账号 SDK 和广告都经它调本项目自己的 Java SDK。
    /// 调静态方法，Java 抛异常时只打日志、返回 false（调用方把等着的请求按失败结束）。
    /// Java 的类在 Assets/Plugins/Android/JunoFrameworkSdk.androidlib/ 里，出包时由 Unity 自带的 Gradle 编进 APK。
    /// </summary>
    static class AndroidJava
    {
        public static bool CallStatic(string javaClass, string method, params object[] args)
        {
            try
            {
                using (var type = new AndroidJavaClass(javaClass)) type.CallStatic(method, args);
                return true;
            }
            catch (Exception e)
            {
                GameLog.Error($"[Native] {javaClass}.{method} failed: {e.Message}");
                return false;
            }
        }

        /// <summary>发一个要等原生回消息的请求：先在桥上登记（拿到编号），再调 Java（第一个参数是编号）。</summary>
        public static UniTask<NativeMessage> Request(string javaClass, string method, string kind, float timeoutSeconds, CancellationToken ct, params object[] args)
        {
            var (id, result) = NativeBridge.Begin(kind, timeoutSeconds, ct);
            var all = new object[args.Length + 1];
            all[0] = id;
            Array.Copy(args, 0, all, 1, args.Length);
            if (!CallStatic(javaClass, method, all)) NativeBridge.FailRequest(id, $"{javaClass}.{method} threw");
            return result;
        }
    }

    /// <summary>安卓的账号 SDK：本项目自己的 Java SDK（com.junoframework.sdk.JunoFrameworkSdk，自带登录 / 注册界面和退出框）。</summary>
    public sealed class AndroidNativeLogin : INativeLogin
    {
        const string JavaClass = "com.junoframework.sdk.JunoFrameworkSdk";

        public AndroidNativeLogin()
        {
            NativeBridge.Subscribe(NativeProtocol.LoginLoggedOut, message => LoggedOut?.Invoke(message.error));
            NativeBridge.Subscribe(NativeProtocol.LoginSwitched, OnSwitched);
        }

        public bool IsAvailable => true;
        public string Name => "JunoFramework SDK (Android)";
        public string Channel => NativeProtocol.Channel;
        public bool HasExitUi => true;

        public event Action<string> LoggedOut;
        public event Action<NativeLoginResult> AccountSwitched;

        void OnSwitched(NativeMessage message)
        {
            var result = NativeProtocol.ToLoginResult(message);
            if (result.Status == NativeLoginStatus.Success) AccountSwitched?.Invoke(result);
            else GameLog.Warn($"[Native] {Name}: account switch notice without a usable login ({result}); ignored.");
        }

        /// <summary>只走网络的调用（初始化、自动登录、登出）等多久：SystemSettings 的 SDK 时限（≤ 0 = 不限）。弹界面的不限时。</summary>
        static float Timeout => SystemSettings.Current.SdkTimeoutSeconds;

        public async UniTask<string> InitAsync(CancellationToken ct)
        {
            var reply = await AndroidJava.Request(JavaClass, "init", NativeProtocol.LoginInit, Timeout, ct, NativeSdkConfig.Current().ToJson());
            if (reply.result == NativeProtocol.Success) return null;
            GameLog.Error($"[Native] {Name}: init failed: {reply}");
            return reply.ToString();
        }

        public async UniTask<NativeLoginResult> LoginAsync(CancellationToken ct) =>
            NativeProtocol.ToLoginResult(await AndroidJava.Request(JavaClass, "login", NativeProtocol.LoginLogin, 0f, ct));

        public async UniTask<NativeLoginResult> RegisterAsync(CancellationToken ct) =>
            NativeProtocol.ToLoginResult(await AndroidJava.Request(JavaClass, "register", NativeProtocol.LoginRegister, 0f, ct));

        public async UniTask<NativeLoginResult> AutoLoginAsync(CancellationToken ct) =>
            NativeProtocol.ToLoginResult(await AndroidJava.Request(JavaClass, "autoLogin", NativeProtocol.LoginAuto, Timeout, ct));

        public async UniTask<bool> LogoutAsync(CancellationToken ct) =>
            (await AndroidJava.Request(JavaClass, "logout", NativeProtocol.LoginLogout, Timeout, ct)).result == NativeProtocol.Success;

        public async UniTask<NativeExitChoice> ShowExitAsync(bool canSwitchAccount, CancellationToken ct) =>
            NativeProtocol.ToExitChoice(await AndroidJava.Request(JavaClass, "exit", NativeProtocol.LoginExit, 0f, ct, canSwitchAccount));

        public async UniTask<string> ReportRoleAsync(NativeRoleReport report, CancellationToken ct) =>
            NativeProtocol.ToError(await AndroidJava.Request(JavaClass, "reportRole", NativeProtocol.LoginReportRole, Timeout, ct,
                JsonUtility.ToJson(report ?? throw new ArgumentNullException(nameof(report)))));

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        public void DevSetTestOutcome(string action, string outcome, string account = null, string password = null) =>
            AndroidJava.CallStatic(JavaClass, "setTestOutcome", action ?? "", outcome ?? "", account ?? "", password ?? "");

        public async UniTask<string> DevFloatActionAsync(string action, CancellationToken ct) =>
            (await AndroidJava.Request(JavaClass, "devFloat", NativeProtocol.LoginDevFloat, Timeout, ct, action ?? "")).result;
#endif
    }

    /// <summary>安卓的广告 SDK：现在是桩（com.junoframework.sdk.JunoFrameworkAds，一律回 not_available），接真广告 SDK 时换掉 Java 那边。</summary>
    public sealed class AndroidNativeAds : INativeAds
    {
        const string JavaClass = "com.junoframework.sdk.JunoFrameworkAds";

        public bool IsAvailable => true;
        public string Name => "JunoFramework ads stub (Android)";

        public async UniTask<string> InitAsync(CancellationToken ct)
        {
            var reply = await AndroidJava.Request(JavaClass, "init", NativeProtocol.AdsInit, SystemSettings.Current.SdkTimeoutSeconds, ct);
            if (reply.result == NativeProtocol.Success) return null;
            GameLog.Error($"[Native] {Name}: init failed: {reply}");
            return reply.ToString();
        }

        public async UniTask<NativeAdResult> ShowRewardedAsync(string placement, CancellationToken ct) =>
            NativeProtocol.ToAdResult(await AndroidJava.Request(JavaClass, "showRewarded", NativeProtocol.AdsRewarded, 0f, ct, placement ?? ""));

        public async UniTask<NativeAdResult> ShowInterstitialAsync(string placement, CancellationToken ct) =>
            NativeProtocol.ToAdResult(await AndroidJava.Request(JavaClass, "showInterstitial", NativeProtocol.AdsInterstitial, 0f, ct, placement ?? ""));
    }
}
#endif
