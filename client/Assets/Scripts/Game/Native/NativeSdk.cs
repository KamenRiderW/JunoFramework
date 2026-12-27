using System;
using JunoFramework.Core.Diagnostics;
using UnityEngine;

namespace JunoFramework.Game.Native
{
    /// <summary>
    /// 按平台选原生 SDK 的实现：安卓用本项目自己的 Java SDK，iOS 是存根，其余平台是不可用的空实现。
    /// 其余平台指 Editor、Windows、WebGL。
    /// 热更代码只通过这里拿接口用，不直接调原生（代码规矩第 10 条）。
    /// </summary>
    public static class NativeSdk
    {
        static INativeLogin _login;
        static INativeAds _ads;

        /// <summary>账号 SDK。</summary>
        public static INativeLogin Login => _login ??=
#if UNITY_ANDROID && !UNITY_EDITOR
            new AndroidNativeLogin();
#elif UNITY_IOS && !UNITY_EDITOR
            new IosNativeLogin();
#else
            new NullNativeLogin();
#endif

        /// <summary>广告 SDK。</summary>
        public static INativeAds Ads => _ads ??=
#if UNITY_ANDROID && !UNITY_EDITOR
            new AndroidNativeAds();
#elif UNITY_IOS && !UNITY_EDITOR
            new IosNativeAds();
#else
            new NullNativeAds();
#endif

        /// <summary>
        /// 账号 SDK 的单例是不是已经建过（离线自检探针用）：读 <see cref="Login"/> 会建它，所以探针不能读 Login。
        /// </summary>
        public static bool LoginInitialized => _login != null;

        /// <summary>广告 SDK 的单例是不是已经建过（离线自检探针用，同上）。</summary>
        public static bool AdsInitialized => _ads != null;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad()
        {
            _login = null;
            _ads = null;
        }
    }

    /// <summary>
    /// 原生 SDK 初始化时给的配置（JSON 传过去）：SDK 服务器地址、是不是开发包（开发包才认测试钩子）、只走网络的调用的时限（毫秒，≤ 0 = 不限）。
    /// 地址、时限在 SystemSettings；Editor 和开发包里地址可以用命令行参数 -sdkServer=&lt;地址&gt; 换掉（和 -gameServer 一样，DevArguments）。
    /// 原生回消息找的桥物体名是约定（NativeBridge.ObjectName），不在配置里传。
    /// </summary>
    [Serializable]
    public sealed class NativeSdkConfig
    {
        /// <summary>命令行参数的名字（-sdkServer=http://...）。只在 Editor 和开发包里认。</summary>
        public const string ServerArgument = "sdkServer";

        public string serverUrl;
        public bool dev;
        public int timeoutMs;

        public static NativeSdkConfig Current()
        {
            var settings = SystemSettings.Current;
            return new NativeSdkConfig
            {
                serverUrl = ResolveServerUrl(settings),
                dev = DevBuild.Enabled,
                timeoutMs = Mathf.RoundToInt(settings.SdkTimeoutSeconds * 1000f),
            };
        }

        public string ToJson() => JsonUtility.ToJson(this);

        static string ResolveServerUrl(SystemSettings settings)
        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            string overridden = DevArguments.Value(ServerArgument);
            if (!string.IsNullOrEmpty(overridden)) return overridden;
#endif
            return settings.SdkServerUrl;
        }
    }
}
