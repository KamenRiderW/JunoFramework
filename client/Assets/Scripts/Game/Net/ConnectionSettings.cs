using System;
using System.Collections.Generic;
using JunoFramework.Core.Diagnostics;

namespace JunoFramework.Game.Net
{
    /// <summary>
    /// 和游戏服务器连接的设置：服务器地址、心跳、各种时限和重连的间隔。
    /// GameConnection 用它，时间都是真实时间的秒。游戏里从 SystemSettings 的"网络"一组取（FromSystemSettings），测试里自己建（时限短一点）。
    /// 数值在出包前由 SystemSettingsCheck 检查；运行时 FromSystemSettings / GameConnection 再兜一道：
    /// 时限、间隔必须是有限的正数（否则会让连接立即断、永远不超时或者 TimeSpan 抛异常），重连间隔去掉不可用的项、空了用默认。
    /// </summary>
    public sealed class ConnectionSettings
    {
        /// <summary>服务器地址（ws:// 或 wss://）。</summary>
        public string ServerUrl;

        /// <summary>开连接 + 握手最多等多久，超过算这次没连上。</summary>
        public float ConnectTimeoutSeconds = 10f;

        /// <summary>连着时多久发一次心跳。</summary>
        public float HeartbeatIntervalSeconds = 10f;

        /// <summary>这么久没收到服务器的任何消息，算断线（服务器那边是 30 秒）。</summary>
        public float HeartbeatTimeoutSeconds = 20f;

        /// <summary>一个请求发出去这么久还没回，算断线（重连后用同一个编号重发）。</summary>
        public float RequestTimeoutSeconds = 10f;

        /// <summary>断线后第一次马上重连；之后每次失败按这些间隔再试（用完后一直用最后一个）。</summary>
        public IReadOnlyList<float> ReconnectDelays = new[] { 1f, 2f, 4f, 8f };

        /// <summary>从断线开始这么久还没连上，就放弃（ConnectionEndedEvent GaveUp，界面让玩家选重试或回登录界面）。</summary>
        public float GiveUpSeconds = 30f;

        /// <summary>回到前台时马上发一次心跳，这么久没回就当断线。</summary>
        public float ResumeCheckSeconds = 3f;

        static readonly float[] DefaultReconnectDelays = { 1f, 2f, 4f, 8f };

        public static ConnectionSettings FromSystemSettings(SystemSettings settings)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            return Sanitized(new ConnectionSettings
            {
                ServerUrl = ResolveServerUrl(settings),
                ConnectTimeoutSeconds = settings.ConnectTimeoutSeconds,
                HeartbeatIntervalSeconds = settings.HeartbeatIntervalSeconds,
                HeartbeatTimeoutSeconds = settings.HeartbeatTimeoutSeconds,
                RequestTimeoutSeconds = settings.RequestTimeoutSeconds,
                ReconnectDelays = settings.ReconnectDelays,
                GiveUpSeconds = settings.ReconnectGiveUpSeconds,
                ResumeCheckSeconds = settings.ResumeCheckSeconds,
            }, message => GameLog.Error($"[Net] SystemSettings has an unusable connection value: {message}"));
        }

        /// <summary>
        /// 运行时第二道门：时限 / 间隔必须是有限的正数，不满足的换成默认值；重连间隔去掉不满足的项，一项都不剩（或为 null）时用默认的 1、2、4、8 秒。
        /// 重连间隔为 null 报一条；空数组是合法的“没有自定义间隔”，直接用默认、不报。
        /// problem 不为 null 时逐条报出来（GameConnection 用自己的日志出口，FromSystemSettings 用 GameLog）；测试里传 null 只看结果。
        /// 服务器地址原样保留（GameConnection 另外检查它不为空）。
        /// </summary>
        public static ConnectionSettings Sanitized(ConnectionSettings settings, Action<string> problem = null)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            var defaults = new ConnectionSettings();
            return new ConnectionSettings
            {
                ServerUrl = settings.ServerUrl,
                ConnectTimeoutSeconds = Positive(settings.ConnectTimeoutSeconds, defaults.ConnectTimeoutSeconds, nameof(ConnectTimeoutSeconds), problem),
                HeartbeatIntervalSeconds = Positive(settings.HeartbeatIntervalSeconds, defaults.HeartbeatIntervalSeconds, nameof(HeartbeatIntervalSeconds), problem),
                HeartbeatTimeoutSeconds = Positive(settings.HeartbeatTimeoutSeconds, defaults.HeartbeatTimeoutSeconds, nameof(HeartbeatTimeoutSeconds), problem),
                RequestTimeoutSeconds = Positive(settings.RequestTimeoutSeconds, defaults.RequestTimeoutSeconds, nameof(RequestTimeoutSeconds), problem),
                ReconnectDelays = SanitizeDelays(settings.ReconnectDelays, problem),
                GiveUpSeconds = Positive(settings.GiveUpSeconds, defaults.GiveUpSeconds, nameof(GiveUpSeconds), problem),
                ResumeCheckSeconds = Positive(settings.ResumeCheckSeconds, defaults.ResumeCheckSeconds, nameof(ResumeCheckSeconds), problem),
            };
        }

        static float Positive(float value, float fallback, string name, Action<string> problem)
        {
            if (!float.IsNaN(value) && !float.IsInfinity(value) && value > 0f) return value;
            problem?.Invoke($"{name} {value} is not a finite positive number; using {fallback}");
            return fallback;
        }

        static IReadOnlyList<float> SanitizeDelays(IReadOnlyList<float> delays, Action<string> problem)
        {
            if (delays == null)
            {
                problem?.Invoke("ReconnectDelays is null; using the defaults");
                return DefaultReconnectDelays;
            }
            var valid = new List<float>(delays.Count);
            for (int i = 0; i < delays.Count; i++)
            {
                float value = delays[i];
                if (!float.IsNaN(value) && !float.IsInfinity(value) && value > 0f) valid.Add(value);
                else problem?.Invoke($"ReconnectDelays[{i}] {value} is not a finite positive number; dropped");
            }
            if (valid.Count > 0) return valid;
            if (delays.Count > 0) problem?.Invoke("ReconnectDelays has no usable delays; using the defaults");
            return DefaultReconnectDelays;
        }

        /// <summary>命令行参数（-gameServer=ws://...）、WebGL 网址参数（?gameServer=ws://...）的名字。只在 Editor 和开发包里认。</summary>
        public const string ServerArgument = "gameServer";

        /// <summary>
        /// 服务器地址：SystemSettings 里的；Editor 和开发包里可以用命令行参数 -gameServer=&lt;地址&gt; 或 WebGL 网址参数 ?gameServer=&lt;地址&gt; 换掉（连别的机器）。
        /// </summary>
        public static string ResolveServerUrl(SystemSettings settings)
        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            string overridden = DevArguments.Value(ServerArgument);
            if (!string.IsNullOrEmpty(overridden)) return overridden;
#endif
            return settings.ServerUrl;
        }
    }
}
