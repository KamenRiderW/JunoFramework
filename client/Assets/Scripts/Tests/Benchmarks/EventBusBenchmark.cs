using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Events;
using JunoFramework.Dev;
using JunoFramework.Game;
using JunoFramework.Game.HotUpdate;
using Unity.Profiling;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 测量工具：量 EventBus.Post 预热后每次分配多少托管内存。
    /// 性能基线（裁决输入）。用局部的 EventBus，不碰 EventBus.Global；事件用 struct，避免事件对象本身的分配。
    /// 先订阅一个空处理函数、预热 OpsPerFrame 次并等队列排空，再按两种到达方式量：
    /// 批量（每帧 OpsPerFrame 次，Pump 每个批次只调度一次）和稀疏（每帧 1 次、等排空，每次 Post 都带一个新的 Pump）。
    /// 同时量 Publish（稳态，应接近 0）和 Post(e, beforeDispatch)（不打算改的路径）作对照；
    /// 用 Unity 的 "GC Allocated In Frame" 计数（ProfilerRecorder，NetBenchmark 同款），减去空帧平均值。
    /// 另做正面对照：主线程分配 ProbeArrays × ProbeArrayBytes 字节；非 WebGL 上再做线程池对照和线程池 Post。
    /// 跨线程 per-thread 模式：独立 worker 线程只调 Post，先用 GC.GetAllocatedBytesForCurrentThread 量 100 KB 正面对照；
    /// Editor Mono 上 per-thread API 实测读 0，这时写 NOT AVAILABLE（不把 0 当有数），再试 GC.GetTotalMemory(false) 批量回退；
    /// 回退也要先过 100 KB 正面对照（Editor 的堆 API 很不稳：有时只读约 20 KB，有时读 80–130 KB；不到 80% 门槛就判不可用）。
    /// **有效性门槛**：per-call 中位数 <= 0，或噪声（max-min / 2SE）>= 中位数时，写 `NOT AVAILABLE — 跨线程未验证`
    /// （附原始批次字节和 100 KB 对照），不打印 per-call 数。负例自检：`-eventBusBenchmarkPerThreadSelfCheck`
    /// 或运行前设 `RunPerThreadSelfCheck = true`，会打零/负/噪声/正常四行分类自检。
    /// GC.GetTotalMemory(true) 只作存活堆参考，不作分配回退。Android IL2CPP 后续再试。
    /// 开发包、Editor 里能用；正式包里没有这个工具。
    /// 触发：开发者面板 "EventBus Benchmark"、命令行参数 -runEventBusBenchmark（安卓：am start ... -e unity "-runEventBusBenchmark"）、WebGL 网址参数 ?runEventBusBenchmark。
    /// -quitAfterEventBusBenchmark：命令行跑完退出（Windows 自动化用）。
    /// 结果打 [EventBusBenchmark] 日志（一条 SUMMARY，再每行一条 "[EventBusBenchmark] | ..."）。
    /// </summary>
    public sealed class EventBusBenchmark : MonoBehaviour
    {
        public const string ActionLabel = "EventBus Benchmark";
        public const string RunArgument = "-runEventBusBenchmark";
        public const string QuitArgument = "-quitAfterEventBusBenchmark";
        public const string PerThreadSelfCheckArgument = "-eventBusBenchmarkPerThreadSelfCheck";

        /// <summary>测试钩子（只在 dev/Editor 测试程序集）：运行前设为 true，跨线程分类的自检会进 SUMMARY；不改变正式启动路径。</summary>
        public static bool RunPerThreadSelfCheck;

        const int OpsPerFrame = 1000;
        const int Frames = 20;
        const int SparseFrames = 60;
        const int BaselineFrames = 60;
        const int ThreadPoolFrames = 5;
        const int PerThreadBatches = 5;
        const int ProbeArrays = 100;
        const int ProbeArrayBytes = 1000;
        static readonly string[] OkButton = { "OK" };
        static readonly Action BeforeDispatch = () => { };
        static bool _running;

        readonly struct Ping
        {
            public Ping(int value) => Value = value;
            public int Value { get; }
        }

        readonly struct FrameStats
        {
            public FrameStats(double avg, long min, long max, long median) { Avg = avg; Min = min; Max = max; Median = median; }
            public double Avg { get; }
            public long Min { get; }
            public long Max { get; }
            public long Median { get; }
        }

        readonly struct Measure
        {
            public Measure(double perCall, List<double> frames) { PerCall = perCall; Frames = frames; }
            public double PerCall { get; }
            public List<double> Frames { get; }
        }

        ProfilerRecorder _alloc;

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            _running = false;
            DevOverlay.RegisterAction(DevGroups.Benchmarks, ActionLabel, "EventBus.Post allocations after warm-up (batch, sparse, thread-pool).", Run);
            if (SmokeTestRunner.HasArgument(RunArgument)) Run();
        }

        public static void Run()
        {
            if (_running) return;
            _running = true;
            var go = new GameObject("EventBusBenchmark");
            DontDestroyOnLoad(go);
            go.AddComponent<EventBusBenchmark>();
        }

        async void Start()
        {
            var summary = new StringBuilder();
            _alloc = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame", 600);
            bool ok = false;
            bool selfCheckRan = false, selfCheckOk = true;
            try
            {
#if UNITY_EDITOR
                Application.runInBackground = true;
#endif
                await UniTask.WaitUntil(() => Services.IsReady && !Services.Scenes.IsLoading && !string.IsNullOrEmpty(Services.Scenes.CurrentSceneKey),
                    cancellationToken: destroyCancellationToken);

                summary.AppendLine($"Platform {Application.platform}, {SystemInfo.deviceModel}, {PerfHud.ReportTag}, {(IsIl2Cpp ? "IL2CPP" : "Mono")}; " +
                                   $"counter {(_alloc.Valid ? "GC Allocated In Frame" : "NOT AVAILABLE")}");
                summary.AppendLine("Scope: EventBus internal enqueue allocation (closure+delegate+Pump); not the caller's event object or handler work.");
                if (!_alloc.Valid)
                {
                    summary.AppendLine("FAILED: the GC allocation counter is not available on this platform.");
                }
                else
                {
                    var baselineStats = await MeasureBaseline(BaselineFrames);
                    double baseline = baselineStats.Median;
                    summary.AppendLine($"empty frame: median {baselineStats.Median} B, avg {baselineStats.Avg:F0} B, min {baselineStats.Min} B, max {baselineStats.Max} B ({BaselineFrames} frames)");

                    double probe = await AllocProbe(baseline);
                    double expected = ProbeArrays * (double)ProbeArrayBytes;
                    bool counterOk = probe >= expected * 0.8 && probe <= expected * 1.3;
                    summary.AppendLine($"counter check: {expected / 1024:F0} KB payload (+headers) on the main thread reads {probe / 1024:F1} KB " +
                                       (counterOk ? "(counter works)" : "(COUNTER CHECK FAILED)"));

#if !UNITY_WEBGL || UNITY_EDITOR
                    if (RunPerThreadSelfCheck || SmokeTestRunner.HasArgument(PerThreadSelfCheckArgument))
                    {
                        selfCheckRan = true;
                        string selfCheck;
                        selfCheckOk = PerThreadClassifierSelfCheck(out selfCheck);
                        summary.AppendLine(selfCheck);
                    }

                    double poolProbe = await ThreadPoolProbe(baseline);
                    bool poolCounted = poolProbe >= expected * 0.5;
                    summary.AppendLine($"thread-pool check: {expected / 1024:F0} KB reads {poolProbe / 1024:F1} KB " +
                                       (poolCounted ? "(thread-pool allocations are counted)" : "(THREAD-POOL ALLOCATIONS ARE NOT COUNTED)"));
#endif

                    var bus = new EventBus("EventBusBenchmark");
                    bus.Subscribe<Ping>(_ => { });

                    // 预热：建 channel、让队列长到 OpsPerFrame，并排空。
                    PostMany(bus, OpsPerFrame);
                    await DrainAsync(bus);

                    int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
                    Measure post = await MeasurePost(bus, baseline);
                    Measure publish = await MeasurePublish(bus, baseline);
                    Measure postBefore = await MeasurePostBefore(bus, baseline);
                    Measure sparse = await MeasureSparse(bus, baseline);
#if !UNITY_WEBGL || UNITY_EDITOR
                    Measure poolPost = await MeasureThreadPoolPost(bus, baseline);
                    string perThread = await MeasurePerThreadPostAsync(bus);
#else
                    const string perThread = "Cross-thread per-thread Post: N/A (WebGL has no threads).";
#endif

                    summary.AppendLine($"Post batch ({Frames} frames x {OpsPerFrame}): {post.PerCall:F1} B per call, {post.PerCall * 1000:F0} B per 1000; frames: {Bytes(post.Frames)}");
                    summary.AppendLine($"Publish steady ({Frames} frames x {OpsPerFrame}): {publish.PerCall:F1} B per call, {publish.PerCall * 1000:F0} B per 1000; frames: {Bytes(publish.Frames)}");
                    summary.AppendLine($"Post(e, beforeDispatch) batch: {postBefore.PerCall:F1} B per call, {postBefore.PerCall * 1000:F0} B per 1000; frames: {Bytes(postBefore.Frames)}");
                    summary.AppendLine($"Post sparse (1 per frame, {SparseFrames} frames): {sparse.PerCall:F1} B per call, {sparse.PerCall * 1000:F0} B per 1000 (includes a new Pump); frames: {Bytes(sparse.Frames)}");
#if !UNITY_WEBGL || UNITY_EDITOR
                    summary.AppendLine($"Post from the thread pool ({ThreadPoolFrames} frames x {OpsPerFrame}, experimental average): {poolPost.PerCall:F1} B per call, {poolPost.PerCall * 1000:F0} B per 1000; frames: {Bytes(poolPost.Frames)}");
#endif
                    summary.AppendLine(perThread);
                    summary.AppendLine($"GC during measurement: gen0 {GC.CollectionCount(0) - gc0}, gen1 {GC.CollectionCount(1) - gc1}, gen2 {GC.CollectionCount(2) - gc2}");
                    summary.AppendLine("Per-call only; convert to B/s with the assumed arrival rate. Mono numbers are reference; IL2CPP is the decision platform.");

                    bool asserts = post.PerCall > 0 && postBefore.PerCall > post.PerCall &&
                                   publish.PerCall < Math.Max(5, post.PerCall * 0.1) && sparse.PerCall > 0;
                    summary.AppendLine($"assertions: Post>0 {post.PerCall > 0}; PostBefore>Post {postBefore.PerCall > post.PerCall}; " +
                                       $"Publish<5% {publish.PerCall < Math.Max(5, post.PerCall * 0.1)}; Sparse>0 {sparse.PerCall > 0}; " +
                                       $"per-thread self-check {(selfCheckRan ? (selfCheckOk ? "pass" : "FAIL") : "not run")}");
                    ok = counterOk && asserts && selfCheckOk;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                summary.AppendLine($"FAILED: {e}");
                Debug.LogError($"[EventBusBenchmark] failed: {e}");
            }
            finally
            {
                _running = false;
                if (_alloc.Valid) _alloc.Dispose();
            }

            string text = summary.ToString().TrimEnd();
            Debug.Log("[EventBusBenchmark] SUMMARY\n" + text);
            foreach (string line in text.Split('\n')) Debug.Log("[EventBusBenchmark] | " + line.TrimEnd());

            bool automated = SmokeTestRunner.HasArgument(RunArgument) || SmokeTestRunner.HasArgument(QuitArgument);
            if (!automated) await DevOverlay.ShowDialogAsync(ActionLabel, text, OkButton, 0);
            if (SmokeTestRunner.HasArgument(QuitArgument)) Application.Quit(ok ? 0 : 1);
            if (this != null) Destroy(gameObject);
        }

        static string Bytes(List<double> frames) => string.Join(", ", frames.Select(x => x.ToString("F0")));

        static double Median(List<double> values)
        {
            var sorted = values.OrderBy(x => x).ToList();
            return sorted[sorted.Count / 2];
        }

        static void PostMany(EventBus bus, int count)
        {
            for (int i = 0; i < count; i++) bus.Post(new Ping(i));
        }

        async UniTask DrainAsync(EventBus bus)
        {
            for (int i = 0; i < 10 && bus.PendingPostCount > 0; i++)
                await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
        }

        async UniTask<Measure> MeasurePost(EventBus bus, double baseline)
        {
            var frames = new List<double>(Frames);
            for (int f = 0; f < Frames; f++)
            {
                await DrainAsync(bus);
                PostMany(bus, OpsPerFrame);
                await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                frames.Add(LastFrame() - baseline);
                await DrainAsync(bus);
            }
            return new Measure(Median(frames) / OpsPerFrame, frames);
        }

        async UniTask<Measure> MeasurePublish(EventBus bus, double baseline)
        {
            var frames = new List<double>(Frames);
            for (int f = 0; f < Frames; f++)
            {
                for (int i = 0; i < OpsPerFrame; i++) bus.Publish(new Ping(i));
                await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                frames.Add(LastFrame() - baseline);
            }
            return new Measure(Median(frames) / OpsPerFrame, frames);
        }

        async UniTask<Measure> MeasurePostBefore(EventBus bus, double baseline)
        {
            var frames = new List<double>(Frames);
            for (int f = 0; f < Frames; f++)
            {
                await DrainAsync(bus);
                for (int i = 0; i < OpsPerFrame; i++) bus.Post(new Ping(i), BeforeDispatch);
                await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                frames.Add(LastFrame() - baseline);
                await DrainAsync(bus);
            }
            return new Measure(Median(frames) / OpsPerFrame, frames);
        }

        async UniTask<Measure> MeasureSparse(EventBus bus, double baseline)
        {
            var frames = new List<double>(SparseFrames);
            for (int f = 0; f < SparseFrames; f++)
            {
                await DrainAsync(bus); // 每帧都从空队列开始，确保每次 Post 都调度一个新的 Pump
                bus.Post(new Ping(f));
                await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                frames.Add(LastFrame() - baseline);
            }
            return new Measure(Median(frames), frames);
        }

#if !UNITY_WEBGL || UNITY_EDITOR
        async UniTask<Measure> MeasureThreadPoolPost(EventBus bus, double baseline)
        {
            var frames = new List<double>(ThreadPoolFrames);
            for (int f = 0; f < ThreadPoolFrames; f++)
            {
                await DrainAsync(bus);
                await Task.Run(() => PostMany(bus, OpsPerFrame));
                await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                frames.Add(LastFrame() - baseline);
                await DrainAsync(bus);
            }
            return new Measure(frames.Average() / OpsPerFrame, frames); // experimental: first frame dominates; counter behavior on later tasks is unclear
        }

        async UniTask<double> ThreadPoolProbe(double baseline)
        {
            await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
            GC.KeepAlive(await Task.Run(AllocateProbe));
            await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
            return LastFrame() - baseline;
        }

        sealed class CrossThreadState
        {
            public long PerThreadProbe;
            public long HeapProbe;
            public int Mode; // 0 = neither counter works, 1 = per-thread API, 2 = GC.GetTotalMemory(false) fallback
            public Exception Error;
            public readonly double[] Batches = new double[PerThreadBatches];
        }

        /// <summary>
        /// 跨线程 per-thread 模式：独立 worker 线程只调 Post，用 GC.GetAllocatedBytesForCurrentThread 量自己线程的分配。
        /// 先做 100 KB 正面对照；读 0 时按约定退到 GC.GetTotalMemory(false)（批量、安静窗口、5 批中位数、同样有正面对照）；
        /// 两者都读 0 写 NOT AVAILABLE，不把 0 当测量值。GC.GetTotalMemory(true) 不作分配回退。
        /// </summary>
        async UniTask<string> MeasurePerThreadPostAsync(EventBus bus)
        {
            var state = new CrossThreadState();
            using var start = new AutoResetEvent(false);
            using var done = new AutoResetEvent(false);
            using var stop = new AutoResetEvent(false);
            var worker = new Thread(() => PerThreadWorker(bus, state, start, done, stop))
                { IsBackground = true, Name = "EventBusBenchmarkPerThread" };
            worker.Start();
            try
            {
                if (!done.WaitOne(TimeSpan.FromSeconds(5)))
                    return "Cross-thread per-thread Post: NOT AVAILABLE — the worker thread did not start within 5 s.";
                if (state.Error != null)
                    return $"Cross-thread per-thread Post: NOT AVAILABLE — the worker thread failed: {state.Error.Message}";
                if (state.Mode == 0)
                    return $"Cross-thread per-thread Post: NOT AVAILABLE — a 100 KB positive control on the worker thread read {state.PerThreadProbe} B with " +
                           $"GC.GetAllocatedBytesForCurrentThread and {state.HeapProbe} B with GC.GetTotalMemory(false) (below the 80 KB threshold; " +
                           "the heap API is coarse and noisy even when it moves); not treated as a measurement; Android IL2CPP is tried later.";

                for (int b = 0; b < PerThreadBatches; b++)
                {
                    start.Set();
                    if (!done.WaitOne(TimeSpan.FromSeconds(30)))
                        return "Cross-thread per-thread Post: NOT AVAILABLE — the worker thread timed out.";
                    if (state.Error != null)
                        return $"Cross-thread per-thread Post: NOT AVAILABLE — the worker thread failed: {state.Error.Message}";
                    await DrainAsync(bus);
                }

                double[] rawBatches = state.Batches;
                string counter = state.Mode == 1
                    ? "GC.GetAllocatedBytesForCurrentThread"
                    : $"fallback GC.GetTotalMemory(false), batch median (GC.GetAllocatedBytesForCurrentThread NOT AVAILABLE: 100 KB control read {state.PerThreadProbe} B)";
                long probe = state.Mode == 1 ? state.PerThreadProbe : state.HeapProbe;
                string batchesText = $"batches (raw B per batch): {BatchBytes(rawBatches)}";
                string probeText = $"100 KB positive control reads {probe / 1024.0:F1} KB";
                bool valid = TryPerCall(rawBatches, state.Mode == 1, out double perCall, out string reason);
                if (!valid)
                    return $"Cross-thread Post per-thread ({PerThreadBatches} batches x {OpsPerFrame}, worker thread; {counter}): " +
                           $"NOT AVAILABLE — 跨线程未验证; {reason}; {batchesText}; {probeText}; not treated as a measurement; Android IL2CPP is tried later.";
                return $"Cross-thread Post per-thread ({PerThreadBatches} batches x {OpsPerFrame}, worker thread; {counter}): " +
                       $"{perCall:F1} B per call, {perCall * 1000:F0} B per 1000; {batchesText}; {probeText}";
            }
            finally
            {
                stop.Set();
                worker.Join(TimeSpan.FromSeconds(5));
            }
        }

        static string BatchBytes(double[] raw) => string.Join(", ", raw.Select(x => x.ToString("F0")));

        /// <summary>
        /// 批次有效性：per-call 中位数必须 > 0；噪声（max-min 或 2SE，取两者中任一大者）必须小于中位数。
        /// 否则不输出 per-call 数，改判 `NOT AVAILABLE — 跨线程未验证`（M1 负例保护）。
        /// </summary>
        static bool TryPerCall(double[] rawBatches, bool perThreadApi, out double perCall, out string reason)
        {
            perCall = 0;
            reason = null;
            if (rawBatches == null || rawBatches.Length == 0)
            {
                reason = "no batches";
                return false;
            }
            var perCallBatches = rawBatches.Select(x => x / OpsPerFrame).ToList();
            double median = Median(perCallBatches);
            if (median <= 0)
            {
                reason = $"median <= 0 ({median:F1} B per call; 0/negative is not a measurement)";
                return false;
            }
            double mean = perCallBatches.Average();
            double variance = perCallBatches.Count > 1
                ? perCallBatches.Sum(x => (x - mean) * (x - mean)) / (perCallBatches.Count - 1)
                : 0;
            double twoSe = 2 * Math.Sqrt(variance / perCallBatches.Count);
            double range = perCallBatches.Max() - perCallBatches.Min();
            if (range >= median || twoSe >= median)
            {
                reason = $"noise >= signal ({(perThreadApi ? "per-thread API" : "heap fallback")}: median {median:F1} B, range {range:F1} B, 2SE {twoSe:F1} B per call)";
                return false;
            }
            perCall = median;
            return true;
        }

        readonly struct SelfCheckCase
        {
            public SelfCheckCase(string name, double[] batches, bool expectedValid, bool perThreadApi)
            {
                Name = name;
                Batches = batches;
                ExpectedValid = expectedValid;
                PerThreadApi = perThreadApi;
            }

            public string Name { get; }
            public double[] Batches { get; }
            public bool ExpectedValid { get; }
            public bool PerThreadApi { get; }
        }

        /// <summary>负例自检：零、负值、噪声都走 NOT AVAILABLE；干净批次仍出 per-call 数。用同一个 TryPerCall。</summary>
        static bool PerThreadClassifierSelfCheck(out string text)
        {
            var cases = new[]
            {
                new SelfCheckCase("zero (per-thread API)", new double[] { 0, 0, 0, 0, 0 }, false, true),
                new SelfCheckCase("negative (per-thread API)", new double[] { -160000, -160000, -160000, -160000, -160000 }, false, true),
                new SelfCheckCase("noisy (heap fallback)", new double[] { 160000, 160000, 160000, 640000, 0 }, false, false),
                new SelfCheckCase("clean (heap fallback)", new double[] { 160000, 157000, 160000, 163000, 160000 }, true, false),
            };
            var sb = new StringBuilder("per-thread classifier self-check: ");
            bool ok = true;
            foreach (var c in cases)
            {
                bool valid = TryPerCall(c.Batches, c.PerThreadApi, out double perCall, out string reason);
                bool pass = valid == c.ExpectedValid;
                ok &= pass;
                sb.Append($"{c.Name} (raw B {BatchBytes(c.Batches)}) -> " +
                          $"{(valid ? $"{perCall:F1} B per call" : $"NOT AVAILABLE ({reason})")} [{(pass ? "ok" : "FAIL")}]; ");
            }
            sb.Append(ok ? "PASS" : "FAIL");
            text = sb.ToString();
            return ok;
        }

        static void PerThreadWorker(EventBus bus, CrossThreadState state, AutoResetEvent start, AutoResetEvent done, AutoResetEvent stop)
        {
            try
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                var keep = AllocateProbe();
                long after = GC.GetAllocatedBytesForCurrentThread();
                state.PerThreadProbe = after - before;
                GC.KeepAlive(keep);
                keep = null;

                if (state.PerThreadProbe >= ProbeArrays * (long)ProbeArrayBytes * 0.8)
                {
                    state.Mode = 1;
                    done.Set();
                    for (int b = 0; b < PerThreadBatches; b++)
                    {
                        if (!start.WaitOne(TimeSpan.FromSeconds(30))) return;
                        long b0 = GC.GetAllocatedBytesForCurrentThread();
                        PostMany(bus, OpsPerFrame);
                        long b1 = GC.GetAllocatedBytesForCurrentThread();
                        state.Batches[b] = b1 - b0;
                        done.Set();
                    }
                    stop.WaitOne(TimeSpan.FromSeconds(30));
                    return;
                }

                // 回退：只用 GC.GetTotalMemory(false)，在安静的 worker 上批量量，5 批取中位数。
                long h0 = GC.GetTotalMemory(false);
                var heapKeep = AllocateProbe();
                long h1 = GC.GetTotalMemory(false);
                state.HeapProbe = h1 - h0;
                GC.KeepAlive(heapKeep);
                heapKeep = null;
                if (state.HeapProbe >= ProbeArrays * (long)ProbeArrayBytes * 0.8) state.Mode = 2;
                done.Set();
                if (state.Mode == 2)
                {
                    for (int b = 0; b < PerThreadBatches; b++)
                    {
                        if (!start.WaitOne(TimeSpan.FromSeconds(30))) return;
                        long b0 = GC.GetTotalMemory(false);
                        PostMany(bus, OpsPerFrame);
                        long b1 = GC.GetTotalMemory(false);
                        state.Batches[b] = b1 - b0;
                        done.Set();
                    }
                }
                stop.WaitOne(TimeSpan.FromSeconds(30));
            }
            catch (Exception e)
            {
                state.Error = e;
                try { done.Set(); } catch (ObjectDisposedException) { }
            }
        }
#endif

        async UniTask<double> AllocProbe(double baseline)
        {
            await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
            GC.KeepAlive(AllocateProbe());
            await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
            return LastFrame() - baseline;
        }

        static object[] AllocateProbe()
        {
            var keep = new object[ProbeArrays];
            for (int i = 0; i < ProbeArrays; i++) keep[i] = new byte[ProbeArrayBytes];
            return keep;
        }

        long LastFrame() => _alloc.Valid ? _alloc.LastValue : 0;

        async UniTask<FrameStats> MeasureBaseline(int frames)
        {
            await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
            var values = new List<long>(frames);
            for (int i = 0; i < frames; i++)
            {
                await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                values.Add(LastFrame());
            }
            values.Sort();
            long total = values.Sum();
            return new FrameStats(total / (double)frames, values[0], values[values.Count - 1], values[values.Count / 2]);
        }

        static bool IsIl2Cpp =>
#if ENABLE_IL2CPP
            true;
#else
            false;
#endif
    }
}
