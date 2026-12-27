using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using UnityEngine;
using UnityEngine.Scripting;

namespace JunoFramework.Game.Native
{
    /// <summary>
    /// 原生（安卓 Java、iOS Objective-C）回给 Unity 的一条消息。原生那边用 JSON 发：
    /// {"kind":"login.login","id":3,"result":"success","userId":"10001","token":"…","error":""}。没有的字段是默认值。
    /// token 是给游戏服务器的凭证，不进日志（ToString 不带它，读不了的消息打日志前也去掉）。
    /// id 是 C# 发请求时给的编号（0 = 原生主动发的通知，按 kind 分发）；result 是结果（各能力自己定义，比如 success / cancelled / failed）。
    /// </summary>
    [Serializable]
    [Preserve]
    public sealed class NativeMessage
    {
        public string kind;
        public int id;
        public string result;
        public string userId;
        public string token;
        public string error;

        /// <summary>桥自己生成的失败（超时、原生调用不成功），不是原生发来的。</summary>
        public static NativeMessage Failed(string kind, int id, string error) => new NativeMessage { kind = kind, id = id, result = "failed", error = error };

        public override string ToString() => $"{kind}#{id} {result}{(string.IsNullOrEmpty(error) ? "" : $" ({error})")}";
    }

    /// <summary>
    /// Unity 和原生之间的桥：C# 发请求，原生做完回一条消息，按编号配对到等着的请求上。
    /// 随包代码；见 docs/platforms.md。原生调用是"C# 发请求、原生异步回一条消息"，
    /// 原生用 UnitySendMessage("[NativeBridge]", "OnNativeMessage", json) 回到这里，回调天然在主线程（Unity 在后台时原生发的消息排着，回前台再送）。
    /// - 发请求：Begin(kind, 时限) 拿到编号和等结果的 UniTask，把编号传给原生；原生回的消息按编号配对。时限是真实时间，0 = 不限（弹界面让玩家操作的）；
    ///   到时限没回、ct 取消都会结束等待（超时给一条 result = failed、error = timeout 的消息；取消抛 OperationCanceledException），之后原生再回的那条丢掉。
    ///   回的消息 kind 和请求的对不上（原生那边的胶水写错了）：打警告，这个请求按失败结束。
    /// - 原生主动发的通知（id = 0）：按 kind 交给 Subscribe 登记的处理函数（比如 SDK 自己登出了）。
    /// - 常驻物体 [NativeBridge] 第一次用到时才建（Ensure）；没有原生 SDK 的平台（Editor、Windows、WebGL）不会用到它。
    /// 能力（登录、广告……）各自一个接口（INativeLogin、INativeAds），实现在本文件夹里，热更代码只通过 NativeSdk 拿接口用，不直接调原生。仅限主线程。
    /// </summary>
    public sealed class NativeBridge : MonoBehaviour
    {
        public const string ObjectName = "[NativeBridge]";
        public const string MessageMethod = nameof(OnNativeMessage);
        public const string TimeoutError = "timeout";
        public const string KindMismatchError = "kind mismatch";

        sealed class Pending
        {
            public string Kind;
            public UniTaskCompletionSource<NativeMessage> Source;
            public CancellationTokenRegistration Registration;
        }

        static NativeBridge _instance;
        static int _lastId;
        static readonly Dictionary<int, Pending> PendingRequests = new Dictionary<int, Pending>();
        static readonly Dictionary<string, Action<NativeMessage>> Handlers = new Dictionary<string, Action<NativeMessage>>(StringComparer.Ordinal);

        /// <summary>还在等原生回的请求数（测试用）。</summary>
        public static int PendingCount => PendingRequests.Count;

        /// <summary>到现在收到过几条原生的消息（含配不上、丢掉的；测试用）。</summary>
        public static int ReceivedCount { get; private set; }

        /// <summary>建常驻物体 [NativeBridge]（已经有了就直接返回），原生的 UnitySendMessage 按名字找它。</summary>
        public static NativeBridge Ensure()
        {
            if (_instance != null) return _instance;
            var go = new GameObject(ObjectName);
            DontDestroyOnLoad(go);
            _instance = go.AddComponent<NativeBridge>();
            return _instance;
        }

        /// <summary>
        /// 开始一个请求：返回编号（传给原生）和等结果的任务。timeoutSeconds ≤ 0 时不限时。先 Begin 再调原生：原生同步回消息也配得上。
        /// ct 已经取消时直接抛 OperationCanceledException（调用方就不会再去调原生，比如弹一个没人等结果的界面）。
        /// </summary>
        public static (int id, UniTask<NativeMessage> result) Begin(string kind, float timeoutSeconds, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Ensure();
            int id = ++_lastId;
            if (_lastId == int.MaxValue) _lastId = 0;
            var pending = new Pending { Kind = kind, Source = new UniTaskCompletionSource<NativeMessage>() };
            PendingRequests[id] = pending;
            if (ct.CanBeCanceled)
                pending.Registration = ct.Register(() =>
                {
                    if (Take(id) is { } taken) taken.Source.TrySetCanceled(ct);
                });
            if (timeoutSeconds > 0f) TimeoutAsync(id, kind, timeoutSeconds).Forget();
            return (id, pending.Source.Task);
        }

        /// <summary>原生调用本身就失败了（比如 Java 抛了异常）：用一条失败的消息结束这个请求。</summary>
        public static void FailRequest(int id, string error)
        {
            if (Take(id) is { } pending) pending.Source.TrySetResult(NativeMessage.Failed(pending.Kind, id, error));
        }

        /// <summary>登记原生主动发的某种通知（id = 0）的处理函数（一种 kind 一个，后登记的替换前面的）。</summary>
        public static void Subscribe(string kind, Action<NativeMessage> handler) => Handlers[kind] = handler;

        /// <summary>原生经 UnitySendMessage 调进来（名字是约定，原生按名字反射调用；加 Preserve 免得被代码裁剪掉）。</summary>
        [Preserve]
        public void OnNativeMessage(string json) => Dispatch(json);

        static void Dispatch(string json)
        {
            ReceivedCount++;
            NativeMessage message;
            try
            {
                message = JsonUtility.FromJson<NativeMessage>(json);
            }
            catch (Exception e)
            {
                GameLog.Error($"[Native] Unreadable message from native code ({e.Message}): {WithoutToken(json)}");
                return;
            }
            if (message == null)
            {
                GameLog.Error($"[Native] Empty message from native code: {WithoutToken(json)}");
                return;
            }
            if (message.id != 0)
            {
                if (!(Take(message.id) is { } pending))
                    GameLog.Info($"[Native] Dropped a late reply {message} (timed out or cancelled).");
                else if (!string.Equals(message.kind, pending.Kind, StringComparison.Ordinal))
                {
                    GameLog.Warn($"[Native] Reply #{message.id} has the kind '{message.kind}' but the request was '{pending.Kind}'; the request fails.");
                    pending.Source.TrySetResult(NativeMessage.Failed(pending.Kind, message.id, $"{KindMismatchError}: '{message.kind}'"));
                }
                else pending.Source.TrySetResult(message);
                return;
            }
            if (!string.IsNullOrEmpty(message.kind) && Handlers.TryGetValue(message.kind, out var handler))
            {
                try
                {
                    handler(message);
                }
                catch (Exception e)
                {
                    GameLog.Exception(e);
                }
            }
            else
            {
                GameLog.Warn($"[Native] No handler for the notification {message}.");
            }
        }

        // "token":"…"，读不了的消息可能在值的中间断掉（没有收尾的引号）
        static readonly Regex TokenField = new Regex(@"""token""\s*:\s*""[^""]*""?", RegexOptions.CultureInvariant);

        /// <summary>打日志用：去掉消息里的凭证（"token" 字段的值）。</summary>
        public static string WithoutToken(string json) => string.IsNullOrEmpty(json) ? json : TokenField.Replace(json, @"""token"":""(hidden)""");

        static Pending Take(int id)
        {
            if (!PendingRequests.TryGetValue(id, out var pending)) return null;
            PendingRequests.Remove(id);
            pending.Registration.Dispose();
            return pending;
        }

        static async UniTaskVoid TimeoutAsync(int id, string kind, float seconds)
        {
            await UniTask.Delay(TimeSpan.FromSeconds(seconds), DelayType.Realtime);
            if (Take(id) is not { } pending) return;
            GameLog.Warn($"[Native] {kind}#{id}: no reply from native code in {seconds:0.#} s.");
            pending.Source.TrySetResult(NativeMessage.Failed(kind, id, TimeoutError));
        }

        void OnDestroy()
        {
            if (_instance == this) _instance = null;
        }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        /// <summary>测试用：当作原生发来了这条消息（在没有原生 SDK 的平台上测配对、超时、通知）。</summary>
        public static void DevInject(string json) => Dispatch(json);

        /// <summary>测试用：下一个请求的编号（Begin 之前就要知道编号时用）。</summary>
        public static int DevNextId => _lastId + 1;
#endif

        // 每次进入 Play 前清掉（也兼容关闭 Domain Reload 时静态数据跨 Play 保留）。编号不归零：上一次 Play 留下的超时计时器
        // 这时可能还没到点，编号接着往上数，它到点时就配不上这次 Play 的请求。
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad()
        {
            _instance = null;
            PendingRequests.Clear();
            Handlers.Clear();
            ReceivedCount = 0;
        }
    }
}
