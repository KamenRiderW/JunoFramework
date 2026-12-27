using System;
using System.Reflection;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Game;
using Unity.Profiling;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 GameTime 组：测时间流速的申请和撤销、绕过统一入口改的被改回、帧率设置真的生效。
    /// 测的是：timeScale 的申请取最小、撤销、生命周期结束自动撤销、没绑生命周期被拒绝；
    /// 绕过入口直接写被发现并改回；帧率策略（纯函数的各种情况）、设置真的套用到了 Unity、临时申请和撤销、默认 60；
    /// 刷新率的轮询不分配、原生手机上支持的模式列表只在回来以后重新读。
    /// 不切场景，在哪个场景跑都行（Run Smoke Tests 在最后自动跑）；结束时帧率设置还原。
    /// 结果看 Console 里的 [GameTimeSmokeTest] 日志。预期的额外日志：2 条 [Time] 错误（测试故意绕过入口写 timeScale 和 targetFrameRate）。
    /// 所有平台都是 10 项 PASS。
    /// </summary>
    public class GameTimeSmokeTest : MonoBehaviour
    {
        const string Tag = "[GameTimeSmokeTest]";

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            int setting = GameTime.TargetFrameRate;
            try
            {
                DefaultFrameRate(setting);
                ScaleRequestsCombine();
                LifetimeReleases();
                RejectsRequestWithoutLifetime();
                await DirectWritesAreRestored();
                FrameRatePlan();
                FrameRateSettingApplied();
                FrameRateRequest();
                RefreshRatePolling();
                Debug.Log("[GameTimeSmokeTest] DONE");
            }
            catch (Exception e)
            {
                Debug.LogError($"[GameTimeSmokeTest] FAIL: unexpected exception {e}");
            }
            finally
            {
                GameTime.SetTargetFrameRate(setting);
                Destroy(gameObject);
            }
        }

        static void DefaultFrameRate(int setting)
        {
            Debug.Log("[GameTimeSmokeTest] -- DefaultFrameRate");
            Check(setting == GameTime.DefaultFrameRate && GameTime.DefaultFrameRate == 60 && GameTime.RequestedFrameRate == 60,
                $"the frame rate setting defaults to 60 on every platform ({GameTime.Describe().Split('\n')[1].Trim()})");
        }

        static void ScaleRequestsCombine()
        {
            Debug.Log("[GameTimeSmokeTest] -- ScaleRequestsCombine");
            int before = GameTime.TimeScaleRequestCount;
            using var cts = new CancellationTokenSource();
            var slow = GameTime.RequestTimeScale(0.5f, "test: slow motion", cts.Token);
            bool half = GameTime.Scale == 0.5f && Time.timeScale == 0.5f;
            var pause = GameTime.Pause("test: pause", cts.Token);
            bool paused = Time.timeScale == 0f && GameTime.TimeScaleRequestCount == before + 2;
            pause.Dispose();
            pause.Dispose(); // 重复 Dispose 没影响
            bool backToHalf = Time.timeScale == 0.5f;
            slow.Dispose();
            Check(before == 0 && half && paused && backToHalf && Time.timeScale == 1f && GameTime.TimeScaleRequestCount == 0,
                "time scale requests combine to the smallest (a pause wins); disposing restores; with none left it is 1");
        }

        static void LifetimeReleases()
        {
            Debug.Log("[GameTimeSmokeTest] -- LifetimeReleases");
            using var cts = new CancellationTokenSource();
            GameTime.Pause("test: bound to a lifetime", cts.Token);
            bool paused = Time.timeScale == 0f;
            cts.Cancel();
            bool released = Time.timeScale == 1f && GameTime.TimeScaleRequestCount == 0;

            using var ended = new CancellationTokenSource();
            ended.Cancel();
            GameTime.Pause("test: lifetime already ended", ended.Token);
            Check(paused && released && Time.timeScale == 1f && GameTime.TimeScaleRequestCount == 0,
                "a request is released when its lifetime ends; one whose lifetime already ended does nothing");
        }

        static void RejectsRequestWithoutLifetime()
        {
            Debug.Log("[GameTimeSmokeTest] -- RejectsRequestWithoutLifetime");
            bool rejected = false;
            try
            {
                GameTime.Pause("test: no lifetime", CancellationToken.None);
            }
            catch (ArgumentException)
            {
                rejected = true;
            }
            Check(rejected && Time.timeScale == 1f && GameTime.TimeScaleRequestCount == 0, "a request without a lifetime is rejected (ArgumentException)");
        }

        /// <summary>模拟业务代码绕过入口直接写（用反射写：代码检查只拦直接赋值，这里是故意的违规）。预期 2 条 [Time] 错误。</summary>
        static async UniTask DirectWritesAreRestored()
        {
            Debug.Log("[GameTimeSmokeTest] -- DirectWritesAreRestored (expect 2 [Time] errors)");
            SetStatic(typeof(Time), "timeScale", 0.25f);
            await UniTask.NextFrame();
            await UniTask.NextFrame();
            bool scaleRestored = Time.timeScale == 1f;
            SetStatic(typeof(Application), "targetFrameRate", 7);
            await UniTask.NextFrame();
            await UniTask.NextFrame();
            bool frameRateRestored = Application.targetFrameRate == GameTime.AppliedTargetFrameRate;
            Check(scaleRestored && frameRateRestored,
                "direct writes to Time.timeScale / Application.targetFrameRate are detected and restored (logged as [Time] errors)");
        }

        static void FrameRatePlan()
        {
            Debug.Log("[GameTimeSmokeTest] -- FrameRatePlan");
            bool ok =
                Is(GameTime.PlanFrameRate(60, 120f, true), 60, 0) &&                           // 手机：直接设 targetFrameRate
                Is(GameTime.PlanFrameRate(GameTime.Unlimited, 60f, true), GameTime.MobileUnlimitedFrameRate, 0) &&
                Is(GameTime.PlanFrameRate(60, 120f, false), -1, 2) &&                          // 桌面：刷新率是整数倍 → 垂直同步隔帧
                Is(GameTime.PlanFrameRate(30, 120f, false), -1, 4) &&
                Is(GameTime.PlanFrameRate(30, 60f, false), -1, 2) &&
                Is(GameTime.PlanFrameRate(60, 59.94f, false), -1, 1) &&                        // 不低于刷新率 → 跟刷新率
                Is(GameTime.PlanFrameRate(120, 60f, false), -1, 1) &&
                Is(GameTime.PlanFrameRate(60, 144f, false), 60, 0) &&                          // 不是整数倍 → 关垂直同步、限帧
                Is(GameTime.PlanFrameRate(30, 144f, false), 30, 0) &&                          // 4.8 倍：不是整数倍
                Is(GameTime.PlanFrameRate(60, 0f, false), -1, 1) &&                            // 刷新率未知（WebGL 还没量出来）
                Is(GameTime.PlanFrameRate(GameTime.Unlimited, 120f, false), -1, 0);            // 不限帧
            Check(ok, "the frame rate plan: mobile sets targetFrameRate; desktop / WebGL use vsync, vsync divisors, or a capped targetFrameRate");
        }

        static void FrameRateSettingApplied()
        {
            Debug.Log("[GameTimeSmokeTest] -- FrameRateSettingApplied");
            bool all = true;
            var details = new System.Text.StringBuilder();
            foreach (int fps in new[] { 30, 120, 60 })
            {
                GameTime.SetTargetFrameRate(fps);
                var plan = GameTime.PlanFrameRate(fps, GameTime.DisplayRefreshRate, GameTime.IsNativeMobile);
                bool ok = GameTime.TargetFrameRate == fps && Application.targetFrameRate == plan.TargetFrameRate && QualitySettings.vSyncCount == plan.VSyncCount
                          && GameTime.AppliedTargetFrameRate == plan.TargetFrameRate && GameTime.AppliedVSyncCount == plan.VSyncCount;
                all &= ok;
                details.Append($"{fps}: {plan}; ");
            }
            Check(all, $"the setting is applied to Unity by the plan for this platform (display {GameTime.DisplayRefreshRate:F0} Hz; {details.ToString().TrimEnd(' ', ';')})");
        }

        static void FrameRateRequest()
        {
            Debug.Log("[GameTimeSmokeTest] -- FrameRateRequest");
            GameTime.SetTargetFrameRate(60);
            using var cts = new CancellationTokenSource();
            GameTime.RequestFrameRate(GameTime.Unlimited, "test: unlimited", cts.Token);
            var unlimited = GameTime.PlanFrameRate(GameTime.Unlimited, GameTime.DisplayRefreshRate, GameTime.IsNativeMobile);
            bool overridden = GameTime.RequestedFrameRate == GameTime.Unlimited && GameTime.TargetFrameRate == 60
                              && Application.targetFrameRate == unlimited.TargetFrameRate && QualitySettings.vSyncCount == unlimited.VSyncCount;
            cts.Cancel();
            var normal = GameTime.PlanFrameRate(60, GameTime.DisplayRefreshRate, GameTime.IsNativeMobile);
            bool back = GameTime.RequestedFrameRate == 60 && Application.targetFrameRate == normal.TargetFrameRate && QualitySettings.vSyncCount == normal.VSyncCount;
            Check(overridden && back, "a temporary frame rate request overrides the setting and is released with its lifetime");
        }

        static bool Is(GameTime.FramePlan plan, int target, int vsync) => plan.TargetFrameRate == target && plan.VSyncCount == vsync;

        /// <summary>
        /// 刷新率的轮询（运行器每 2 秒一次）不分配；原生手机上支持的模式列表（Screen.resolutions，每次新建数组）存起来，
        /// 当作从后台回来以后只重新读一次，桌面、WebGL 不读。2 项。
        /// </summary>
        static void RefreshRatePolling()
        {
            Debug.Log($"[GameTimeSmokeTest] -- RefreshRatePolling (native mobile {GameTime.IsNativeMobile})");
            const int Polls = 1000;
            GameTime.DevQueryRefreshRate(); // 先跑热（手机上第一次读列表）
            using var recorder = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            long allocated = -1;
            for (int attempt = 0; attempt < 3 && allocated != 0; attempt++) // 别的线程恰好分配时最多试三遍
            {
                long before = recorder.CurrentValue;
                for (int i = 0; i < Polls; i++) GameTime.DevQueryRefreshRate();
                allocated = recorder.CurrentValue - before;
            }
            Check(recorder.Valid && allocated == 0, $"{Polls} refresh-rate polls allocate no managed memory ({allocated} bytes)");
            int readsBefore = GameTime.DevListedRefreshReads;
            GameTime.DevForgetListedRefreshRates();
            for (int i = 0; i < Polls; i++) GameTime.DevQueryRefreshRate();
            int reads = GameTime.DevListedRefreshReads - readsBefore;
            Check(GameTime.IsNativeMobile ? reads == 1 : GameTime.DevListedRefreshReads == 0,
                GameTime.IsNativeMobile ? $"native mobile: after coming back the supported modes are read once, not on every poll ({reads} reads for {Polls} polls)"
                    : $"desktop / WebGL: the supported modes are never read ({GameTime.DevListedRefreshReads} reads)");
        }

        static void SetStatic(Type type, string property, object value) =>
            type.GetProperty(property, BindingFlags.Public | BindingFlags.Static).SetValue(null, value);

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);
    }
}
