using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using JunoFramework.Core.Diagnostics;
using UnityEngine;

namespace JunoFramework.Game
{
    /// <summary>
    /// 时间和帧率的统一入口：暂停、改速度向它申请，帧率只经它设，被绕过改掉的每帧改回。
    /// **业务代码不直接写 Time 上的参数、Application.targetFrameRate、QualitySettings.vSyncCount**，
    /// 都通过这里：出包前的代码检查会拦下直接写的地方（CodeRules），运行时每帧核对，被绕过入口改掉的值打 [Time] 错误日志并改回。
    /// - **timeScale**：申请暂停 / 改速度（Pause、RequestTimeScale），**必须绑定生命周期**（destroyCancellationToken、AssetScope.Token 等），
    ///   生命周期结束时自动撤销，也可以 Dispose 提前撤销。同时有多个申请时取最小（有一个暂停就是暂停），全部撤销后回到 1。
    /// - fixedDeltaTime、maximumDeltaTime、maximumParticleDeltaTime、captureDeltaTime：保持项目设置的值（启动时记下），现在不提供修改接口，
    ///   需要时在这里加申请接口。
    /// - **帧率**：SetTargetFrameRate（30 / 60 / 120 等；默认值在 SystemSettings，现在 60，所有平台统一；Bootstrap 应用配置时同步），临时申请 RequestFrameRate（例如性能测量要不限帧，最近的申请生效）。
    ///   实际帧率不超过屏幕刷新率。各平台的做法见 PlanFrameRate：手机设 targetFrameRate；桌面和 WebGL 在目标不低于刷新率时开垂直同步不限帧、
    ///   刷新率是目标的整数倍时用垂直同步隔帧、其他情况关垂直同步设 targetFrameRate；WebGL 的刷新率在启动后按浏览器的节奏量出来。
    /// 在第一个场景加载之前就生效（BeforeSceneLoad），不依赖 Bootstrap。开发者面板 Status 组的 "Game Time" 按钮显示 Describe()。仅限主线程
    /// （生命周期在别的线程结束时，撤销会等到主线程下一次核对时生效）。
    /// </summary>
    public static class GameTime
    {
        /// <summary>默认帧率（SystemSettings 里的；没应用配置时是它的默认值）。</summary>
        public static int DefaultFrameRate => SystemSettings.Current.DefaultFrameRate;

        /// <summary>不限帧（只给性能测量这类临时申请用）：手机上按屏幕最高刷新率，桌面和 WebGL 关垂直同步、不限帧。</summary>
        public const int Unlimited = int.MaxValue;

        /// <summary>手机上"不限帧"时设的 targetFrameRate（实际受屏幕刷新率限制）。</summary>
        public const int MobileUnlimitedFrameRate = 1000;

        static readonly float[] CommonRefreshRates = { 50f, 60f, 72f, 75f, 90f, 100f, 120f, 144f, 165f, 240f };

        sealed class Request : IDisposable
        {
            public readonly List<Request> Owner;
            public readonly string Reason;
            public readonly double Value;
            public readonly float Since;
            public CancellationTokenRegistration Registration;
            public bool Released;

            public Request(List<Request> owner, string reason, double value)
            {
                Owner = owner;
                Reason = reason;
                Value = value;
                Since = Time.realtimeSinceStartup;
            }

            public void Dispose() => Release(this);
        }

        static readonly List<Request> ScaleRequests = new List<Request>();
        static readonly List<Request> FrameRateRequests = new List<Request>();
        static int _mainThread;
        static volatile bool _pendingApply; // 别的线程上撤销申请时写，主线程 Watch 时读
        static bool _initialized;

        static float _fixedDeltaTime, _maximumDeltaTime, _maximumParticleDeltaTime, _captureDeltaTime;

        // ---- timeScale ----

        /// <summary>当前应有的 timeScale（所有申请里取最小；没有申请时为 1）。</summary>
        public static float Scale { get; private set; } = 1f;

        /// <summary>当前的 timeScale 申请数。</summary>
        public static int TimeScaleRequestCount => ScaleRequests.Count;

        /// <summary>
        /// 申请 timeScale = scale（≥ 0）。lifetime 必须能取消（绑定生命周期），结束时自动撤销；已经结束的 lifetime 不生效。
        /// 返回的凭证 Dispose 即撤销（重复 Dispose 没影响）。reason 显示在开发者面板上，写清楚是谁、为什么。
        /// </summary>
        public static IDisposable RequestTimeScale(float scale, string reason, CancellationToken lifetime)
        {
            if (scale < 0f || float.IsNaN(scale)) throw new ArgumentOutOfRangeException(nameof(scale), "timeScale must be >= 0.");
            if (scale > 100f) throw new ArgumentOutOfRangeException(nameof(scale), "timeScale must be <= 100 (Unity clamps it there; a bigger value would be reported as changed outside GameTime every frame).");
            return Add(ScaleRequests, scale, reason, lifetime);
        }

        /// <summary>申请暂停（timeScale = 0），规则同 RequestTimeScale。</summary>
        public static IDisposable Pause(string reason, CancellationToken lifetime) => RequestTimeScale(0f, reason, lifetime);

        // ---- 帧率 ----

        /// <summary>帧率设置（玩家选项用；默认 60）。有临时申请时生效的是 RequestedFrameRate。</summary>
        public static int TargetFrameRate { get; private set; } = DefaultFrameRate;

        /// <summary>现在要求的帧率：最近一次还没撤销的临时申请，没有时是 TargetFrameRate。Unlimited 表示不限帧。</summary>
        public static int RequestedFrameRate =>
            FrameRateRequests.Count > 0 ? (int)FrameRateRequests[FrameRateRequests.Count - 1].Value : TargetFrameRate;

        /// <summary>屏幕刷新率（Hz）：桌面读当前显示模式；手机取支持的最高值；WebGL 启动后量出来，量出来之前是 0。</summary>
        public static float DisplayRefreshRate { get; private set; }

        /// <summary>估计的实际帧率上限：不超过屏幕刷新率（刷新率未知时就是要求的值）。</summary>
        public static int EffectiveFrameRate
        {
            get
            {
                int fps = RequestedFrameRate;
                if (DisplayRefreshRate <= 0f) return fps;
                int refresh = Mathf.RoundToInt(DisplayRefreshRate);
                return fps == Unlimited ? refresh : Math.Min(fps, refresh);
            }
        }

        /// <summary>实际设下去的 Application.targetFrameRate 和 QualitySettings.vSyncCount。</summary>
        public static int AppliedTargetFrameRate { get; private set; } = -1;

        public static int AppliedVSyncCount { get; private set; }

        /// <summary>最近一秒的实测帧率（开发者面板、测帧率的工具用）。</summary>
        public static float MeasuredFrameRate { get; internal set; }

        /// <summary>设置帧率（fps > 0，例如 30 / 60 / 120）。以后玩家选项调这里（选择由设置界面存进 PlayerPrefs）。</summary>
        public static void SetTargetFrameRate(int fps)
        {
            if (fps <= 0) throw new ArgumentOutOfRangeException(nameof(fps), "Frame rate must be > 0 (use Unlimited for no cap).");
            TargetFrameRate = fps;
            ApplyFrameRate();
        }

        /// <summary>临时申请帧率（例如性能测量要 Unlimited），规则同 RequestTimeScale：最近的申请生效，撤销后回到设置。</summary>
        public static IDisposable RequestFrameRate(int fps, string reason, CancellationToken lifetime)
        {
            if (fps <= 0) throw new ArgumentOutOfRangeException(nameof(fps), "Frame rate must be > 0 (use Unlimited for no cap).");
            return Add(FrameRateRequests, fps, reason, lifetime);
        }

        /// <summary>一个平台上实现某个帧率要设的值。</summary>
        public readonly struct FramePlan
        {
            public FramePlan(int targetFrameRate, int vSyncCount)
            {
                TargetFrameRate = targetFrameRate;
                VSyncCount = vSyncCount;
            }

            public int TargetFrameRate { get; }
            public int VSyncCount { get; }

            public override string ToString() => $"targetFrameRate {TargetFrameRate}, vSyncCount {VSyncCount}";
        }

        /// <summary>
        /// 帧率策略（纯函数，测试也用它核对）：
        /// - 手机（原生安卓 / iOS）：垂直同步由系统强制，设 targetFrameRate = fps（不限帧时 MobileUnlimitedFrameRate），vSyncCount = 0。
        /// - 桌面、WebGL、Editor：不限帧 → 关垂直同步、不限帧；刷新率未知 → 开垂直同步（跟刷新率）；目标不低于刷新率 → 开垂直同步、不限帧；
        ///   刷新率是目标的 2–4 倍整数倍 → vSyncCount = 倍数（隔帧输出，最平滑）；其他 → 关垂直同步、targetFrameRate = fps。
        /// </summary>
        public static FramePlan PlanFrameRate(int fps, float refreshRate, bool nativeMobile)
        {
            if (nativeMobile) return new FramePlan(fps == Unlimited ? MobileUnlimitedFrameRate : fps, 0);
            if (fps == Unlimited) return new FramePlan(-1, 0);
            if (refreshRate <= 0f) return new FramePlan(-1, 1);
            if (fps >= refreshRate - 1f) return new FramePlan(-1, 1);
            double ratio = refreshRate / fps;
            int n = (int)Math.Round(ratio);
            if (n >= 2 && n <= 4 && Math.Abs(ratio - n) < 0.02 * n) return new FramePlan(-1, n);
            return new FramePlan(fps, 0);
        }

        /// <summary>当前平台是不是原生手机（WebGL 在手机浏览器里也不算）。</summary>
        public static bool IsNativeMobile =>
#if (UNITY_ANDROID || UNITY_IOS) && !UNITY_EDITOR
            true;
#else
            false;
#endif

        /// <summary>开发者面板显示的说明：timeScale 和它的申请、帧率设置和实际值。</summary>
        public static string Describe()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Time scale: {Scale} ({ScaleRequests.Count} request(s))");
            float now = Time.realtimeSinceStartup;
            foreach (var r in ScaleRequests) sb.AppendLine($"  - {r.Value} : {r.Reason} ({now - r.Since:F1} s ago)");
            string requested = RequestedFrameRate == Unlimited ? "unlimited" : RequestedFrameRate.ToString();
            sb.AppendLine($"Frame rate: setting {TargetFrameRate}, requested {requested}, display {(DisplayRefreshRate > 0f ? $"{DisplayRefreshRate:F0} Hz" : "measuring")}, " +
                          $"expected <= {EffectiveFrameRate}, measured {MeasuredFrameRate:F1} fps");
            sb.AppendLine($"  applied: targetFrameRate {AppliedTargetFrameRate}, vSyncCount {AppliedVSyncCount}{(IsNativeMobile ? " (mobile)" : "")}");
            foreach (var r in FrameRateRequests) sb.AppendLine($"  - request {(r.Value == Unlimited ? "unlimited" : r.Value.ToString())} : {r.Reason} ({now - r.Since:F1} s ago)");
            return sb.ToString().TrimEnd();
        }

        // ---- 内部 ----

        static IDisposable Add(List<Request> list, double value, string reason, CancellationToken lifetime)
        {
            if (!lifetime.CanBeCanceled)
                throw new ArgumentException("GameTime requests must be bound to a lifetime (destroyCancellationToken, AssetScope.Token, ...).", nameof(lifetime));
            var request = new Request(list, string.IsNullOrEmpty(reason) ? "(no reason)" : reason, value);
            if (lifetime.IsCancellationRequested)
            {
                request.Released = true;
                return request;
            }
            list.Add(request);
            request.Registration = lifetime.Register(() => Release(request));
            Apply();
            return request;
        }

        static void Release(Request request)
        {
            if (request.Released) return;
            request.Released = true;
            request.Registration.Dispose();
            if (Thread.CurrentThread.ManagedThreadId == _mainThread)
            {
                request.Owner.Remove(request);
                Apply();
            }
            else
            {
                // 别的线程上结束的生命周期：列表只在主线程上动，这里只做标记，Watch 时 Apply 把已撤销的清掉再套用。
                _pendingApply = true;
            }
        }

        static readonly Predicate<Request> IsReleased = request => request.Released; // 缓存的委托，免得每次 Apply 新建一个

        static void Apply()
        {
            ScaleRequests.RemoveAll(IsReleased);
            FrameRateRequests.RemoveAll(IsReleased);
            // 取所有申请里最小的（有一个暂停就是暂停；只有加速的申请时才会大于 1），没有申请时为 1。
            float scale = 1f;
            if (ScaleRequests.Count > 0)
            {
                scale = (float)ScaleRequests[0].Value;
                foreach (var r in ScaleRequests) scale = Math.Min(scale, (float)r.Value);
            }
            Scale = scale;
            Time.timeScale = scale;
            ApplyFrameRate();
        }

        static void ApplyFrameRate()
        {
            var plan = PlanFrameRate(RequestedFrameRate, DisplayRefreshRate, IsNativeMobile);
            AppliedTargetFrameRate = plan.TargetFrameRate;
            AppliedVSyncCount = plan.VSyncCount;
            QualitySettings.vSyncCount = plan.VSyncCount;
            Application.targetFrameRate = plan.TargetFrameRate;
        }

        /// <summary>
        /// Quality 等级换了以后（GameQuality 调）：每个等级自带垂直同步，换等级会盖掉这里设的值，马上按现在的策略重新设。
        /// </summary>
        internal static void ReapplyAfterQualityChange() => ApplyFrameRate();

        /// <summary>每帧核对（运行器调用）：被绕过入口改掉的值打 [Time] 错误并改回；别的线程上撤销的申请在这里生效。</summary>
        internal static void Watch()
        {
            if (_pendingApply)
            {
                _pendingApply = false;
                Apply();
            }
            if (Time.timeScale != Scale) Restore("Time.timeScale", Scale, Time.timeScale, () => Time.timeScale = Scale);
            if (Time.fixedDeltaTime != _fixedDeltaTime) Restore("Time.fixedDeltaTime", _fixedDeltaTime, Time.fixedDeltaTime, () => Time.fixedDeltaTime = _fixedDeltaTime);
            if (Time.maximumDeltaTime != _maximumDeltaTime) Restore("Time.maximumDeltaTime", _maximumDeltaTime, Time.maximumDeltaTime, () => Time.maximumDeltaTime = _maximumDeltaTime);
            if (Time.maximumParticleDeltaTime != _maximumParticleDeltaTime)
                Restore("Time.maximumParticleDeltaTime", _maximumParticleDeltaTime, Time.maximumParticleDeltaTime, () => Time.maximumParticleDeltaTime = _maximumParticleDeltaTime);
            if (Time.captureDeltaTime != _captureDeltaTime) Restore("Time.captureDeltaTime", _captureDeltaTime, Time.captureDeltaTime, () => Time.captureDeltaTime = _captureDeltaTime);
            if (Application.targetFrameRate != AppliedTargetFrameRate)
                Restore("Application.targetFrameRate", AppliedTargetFrameRate, Application.targetFrameRate, () => Application.targetFrameRate = AppliedTargetFrameRate);
            if (QualitySettings.vSyncCount != AppliedVSyncCount)
                Restore("QualitySettings.vSyncCount", AppliedVSyncCount, QualitySettings.vSyncCount, () => QualitySettings.vSyncCount = AppliedVSyncCount);
        }

        static void Restore(string what, object expected, object found, Action restore)
        {
            GameLog.Error($"[Time] {what} was changed outside GameTime ({found}, expected {expected}); restored. Use GameTime instead of writing it directly.");
            restore();
        }

        /// <summary>刷新率变了（桌面换了显示器、WebGL 量出来了）：记下并重新套用帧率策略。</summary>
        internal static void SetDisplayRefreshRate(float hz)
        {
            if (Mathf.Abs(hz - DisplayRefreshRate) < 0.5f) return;
            DisplayRefreshRate = hz;
            ApplyFrameRate();
        }

        /// <summary>把量出来的刷新率对齐到常见的值。</summary>
        internal static float SnapRefreshRate(float hz)
        {
            float best = CommonRefreshRates[0];
            foreach (var r in CommonRefreshRates)
                if (Mathf.Abs(r - hz) < Mathf.Abs(best - hz)) best = r;
            return best;
        }

        /// <summary>
        /// 桌面、手机从系统读刷新率；WebGL 读不到，返回 0，由运行器量。原生手机上取支持的模式里最高的刷新率：Screen.resolutions 每次新建数组，
        /// 所以存起来，只在当前的显示模式（宽、高、刷新率）变了、或者 ForgetListedRefreshRates 以后（从后台回来、重新拿到焦点）才重新读。
        /// </summary>
        internal static float QueryRefreshRate()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            return 0f;
#else
            var current = Screen.currentResolution;
            float hz = (float)current.refreshRateRatio.value;
            if (IsNativeMobile)
            {
                if (!_listedValid || !SameMode(current, _listedFor))
                {
                    _listedMax = 0f;
                    foreach (var resolution in Screen.resolutions)
                        _listedMax = Mathf.Max(_listedMax, (float)resolution.refreshRateRatio.value);
                    _listedFor = current;
                    _listedValid = true;
                    ListedRefreshReads++;
                }
                hz = Mathf.Max(hz, _listedMax);
            }
            return hz > 0f ? hz : 60f;
#endif
        }

        static Resolution _listedFor;
        static float _listedMax;
        static bool _listedValid;

        static int ListedRefreshReads { get; set; }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        /// <summary>测试用：查一次刷新率（和运行器每 2 秒的轮询同一段代码）。</summary>
        public static float DevQueryRefreshRate() => QueryRefreshRate();

        /// <summary>测试用：原生手机上读了几次支持的模式列表（平时的轮询不该读）。</summary>
        public static int DevListedRefreshReads => ListedRefreshReads;

        /// <summary>测试用：当作从后台回来，下一次重新读列表。</summary>
        public static void DevForgetListedRefreshRates() => ForgetListedRefreshRates();
#endif

        /// <summary>下一次查刷新率时重新读支持的模式列表（从后台回来、重新拿到焦点时，GameTimeRunner 调）。</summary>
        internal static void ForgetListedRefreshRates() => _listedValid = false;

        static bool SameMode(Resolution a, Resolution b) =>
            a.width == b.width && a.height == b.height && a.refreshRateRatio.numerator == b.refreshRateRatio.numerator && a.refreshRateRatio.denominator == b.refreshRateRatio.denominator;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad()
        {
            ScaleRequests.Clear();
            FrameRateRequests.Clear();
            Scale = 1f;
            TargetFrameRate = DefaultFrameRate;
            DisplayRefreshRate = 0f;
            MeasuredFrameRate = 0f;
            _pendingApply = false;
            _initialized = false;
            _listedValid = false;
            _listedMax = 0f;
            ListedRefreshReads = 0;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Initialize()
        {
            if (_initialized) return;
            _initialized = true;
            _mainThread = Thread.CurrentThread.ManagedThreadId;
            _fixedDeltaTime = Time.fixedDeltaTime;
            _maximumDeltaTime = Time.maximumDeltaTime;
            _maximumParticleDeltaTime = Time.maximumParticleDeltaTime;
            _captureDeltaTime = Time.captureDeltaTime;
            DisplayRefreshRate = QueryRefreshRate();
            Apply();

            var go = new GameObject("[GameTime]");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.AddComponent<GameTimeRunner>();
        }
    }
}
