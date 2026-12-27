using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using Cysharp.Threading.Tasks;
using JunoFramework.Dev;
using JunoFramework.Game;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.UI.Controls;
using JunoFramework.Generated;
using UnityEngine;
using UnityEngine.Profiling;
using Debug = UnityEngine.Debug;
using Direction = JunoFramework.Game.UI.Controls.UiRecycleList.ScrollDirection;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 测量工具：用演示背包量滚动复用列表打开、滚动时的开销和托管内存。
    /// 用的是演示背包（5000 项）的竖向网格。开发者面板的 "Recycle List Benchmark" 按钮、
    /// 命令行参数 -runRecycleListBenchmark（安卓：am start ... -e unity "-runRecycleListBenchmark"）、WebGL 网址参数 ?runRecycleListBenchmark 触发。
    /// - 打开：网格 Setup + SetCount 的耗时（建看得到的那几十个格子并绑定）和内存，对比一次建好 5000 个格子（实例化、绑定、下一帧画布重建）。
    /// - 滚动：几种情况短段交替（手机按负载升降频，见 docs/decisions/performance-and-memory.md）：不动 / 慢滚（每帧 1/4 行）/ 快滚（每帧 2 行）。
    ///   指标：列表自己的更新（性能标记 UiRecycleList.Update）、画布更新（PostLateUpdate.PlayerUpdateCanvases）、整帧主线程 CPU（FrameTimingManager，
    ///  只在开了 Frame Timing Stats 的开发包里有）、帧间隔。Content 上的嵌套画布有没有用另外测：NestedCanvasBenchmark。
    /// - 托管内存：快滚 300 帧前后 GC.GetTotalMemory 的差（先分配 64 KB 确认计数器会涨，docs/decisions/performance-and-memory.md）。
    /// - 视口的裁剪：静止时 UiRecycleListClip 跳过 / 每帧都做完整的裁剪（和 RectMask2D 一样），交替测、同一轮配对相减（画布更新、整帧主线程，给 2 倍标准误）。
    /// 测量期间向 GameTime 临时申请不限帧。结果打 [RecycleListBenchmark] 日志（SUMMARY + 每行一条 "[RecycleListBenchmark] | ..."），开发者模式下弹对话框。
    /// </summary>
    public sealed class RecycleListBenchmark : MonoBehaviour
    {
        public const string ActionLabel = "Recycle List Benchmark";
        public const string RunArgument = "-runRecycleListBenchmark";

        const int ItemCount = 5000;
        const int WarmupFrames = 5;
        const int SegmentFrames = 30;
        const int Cycles = 10;
        static readonly string[] OkButton = { "OK" };
        static bool _running;

        readonly FrameTiming[] _timing = new FrameTiming[1];
        Recorder _update;
        Recorder _canvas;
        TestBackpackPanel _panel;
        float _offset;
        float _sign = 1f;

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            _running = false;
            DevOverlay.RegisterAction(DevGroups.Benchmarks, ActionLabel, "Recycle list in the demo backpack.", Run);
            if (SmokeTestRunner.HasArgument(RunArgument)) Run();
        }

        public static void Run()
        {
            if (_running) return;
            _running = true;
            var go = new GameObject("RecycleListBenchmark");
            DontDestroyOnLoad(go);
            go.AddComponent<RecycleListBenchmark>();
        }

        async void Start()
        {
            var summary = new StringBuilder();
            IDisposable uncapped = null;
            try
            {
                var ct = destroyCancellationToken;
                await UniTask.WaitUntil(() => Services.IsReady && !Services.Scenes.IsLoading && Services.Scenes.CurrentEntry != null, cancellationToken: ct);
                _panel = await Services.Ui.OpenAsync<TestBackpackPanel>(AssetKeys.Test_TestBackpack, ItemCount, ct);
                NestedCanvasBenchmark.HideGridScrollbar(_panel); // 和第 12 项量的时候一样没有滚动条
                await UniTask.DelayFrame(10, cancellationToken: ct);
                var grid = _panel.Grid;
                _update = Recorder.Get(UiRecycleList.ProfilerMarkerName);
                _canvas = Recorder.Get("PostLateUpdate.PlayerUpdateCanvases");
                _update.enabled = _canvas.enabled = true;
                uncapped = GameTime.RequestFrameRate(GameTime.Unlimited, "recycle list benchmark", ct);

                summary.AppendLine($"Platform {Application.platform}, {SystemInfo.deviceModel}, {PerfHud.ReportTag}, {Screen.width}x{Screen.height}, frame rate unlimited; " +
                                   $"grid {grid.Lanes} per row, {grid.CreatedCount} cells for {grid.Count} items");
                summary.AppendLine($"Recorders valid: {UiRecycleList.ProfilerMarkerName} {_update.isValid}, PlayerUpdateCanvases {_canvas.isValid}; frame timing stats {FrameTimingManager.IsFeatureEnabled()}");

                // ---- 打开 ----
                var setupMs = new List<double>();
                long setupManaged = 0;
                for (int i = 0; i < 5; i++)
                {
                    long before = GC.GetTotalMemory(false);
                    var sw = Stopwatch.StartNew();
                    _panel.ResetupGrid();
                    setupMs.Add(sw.Elapsed.TotalMilliseconds);
                    setupManaged = Math.Max(setupManaged, GC.GetTotalMemory(false) - before);
                    await UniTask.DelayFrame(3, cancellationToken: ct);
                }
                setupMs.Sort();
                summary.AppendLine($"Open (grid Setup + SetCount, {grid.CreatedCount} cells): median {setupMs[2]:F2} ms (min {setupMs[0]:F2}, max {setupMs[4]:F2}), managed +{setupManaged / 1024.0:F0} KB");
                summary.AppendLine(await AllAtOnceAsync(grid, ct));

                // ---- 滚动 ----
                var cases = new[] { new Sample("Idle"), new Sample("Slow scroll (1/4 row per frame)"), new Sample("Fast scroll (2 rows per frame)") };
                var g = grid.PlanFor(grid.ScrollRect.viewport.rect.size, grid.Count);
                float pitch = g.CellMain + g.SpacingMain;
                float[] speeds = { 0f, pitch * 0.25f, pitch * 2f };
                summary.AppendLine($"Content has a nested canvas in the prefab: {grid.ScrollRect.content.TryGetComponent<Canvas>(out _)}");
                _offset = g.MaxOffset * 0.1f;
                for (int cycle = 0; cycle < Cycles; cycle++)
                {
                    for (int k = 0; k < cases.Length; k++)
                    {
                        int i = (cycle + k) % cases.Length;
                        await MeasureSegmentAsync(cases[i], grid, speeds[i], g.MaxOffset, ct);
                    }
                }
                foreach (var s in cases) summary.AppendLine(s.ToString());
                summary.AppendLine(Difference("Fast scroll vs Idle", cases[2], cases[0]));
                summary.AppendLine(Difference("Slow scroll vs Idle", cases[1], cases[0]));
                summary.AppendLine($"Cells after scrolling: {grid.CreatedCount}");

                // ---- 视口的裁剪：静止时 UiRecycleListClip 跳过 / 每帧都做完整的（和 RectMask2D 一样），交替测、配对相减 ----
                var clip = grid.ScrollRect.viewport.GetComponent<UiRecycleListClip>();
                if (clip != null)
                {
                    var skipping = new Sample("Idle, UiRecycleListClip");
                    var everyFrame = new Sample("Idle, full clipping every frame (like RectMask2D)");
                    for (int cycle = 0; cycle < Cycles; cycle++)
                    {
                        for (int k = 0; k < 2; k++)
                        {
                            bool full = (k == 0) == (cycle % 2 == 1);
                            UiRecycleListClip.DevAlwaysFullPass = full;
                            await MeasureSegmentAsync(full ? everyFrame : skipping, grid, 0f, g.MaxOffset, ct);
                        }
                    }
                    UiRecycleListClip.DevAlwaysFullPass = false;
                    summary.AppendLine($"Viewport clipping: {clip.GetType().Name}, can skip {clip.IsOptimized}");
                    summary.AppendLine(skipping.ToString());
                    summary.AppendLine(everyFrame.ToString());
                    summary.AppendLine(Paired("Full clipping every frame vs UiRecycleListClip", everyFrame, skipping));
                }
                else summary.AppendLine("Viewport clipping: a plain RectMask2D (no UiRecycleListClip), not compared");

                // ---- 托管内存 ----
                summary.AppendLine(await ManagedAllocationAsync(grid, speeds[2], g.MaxOffset, ct));
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                summary.AppendLine($"FAILED: {e}");
                Debug.LogError($"[RecycleListBenchmark] failed: {e}");
            }
            finally
            {
                uncapped?.Dispose();
                UiRecycleListClip.DevAlwaysFullPass = false;
                if (_panel != null && !_panel.IsClosed) _panel.Close();
                if (_update != null) _update.enabled = false; // 不关的话之后一直在记，算进别的测量
                if (_canvas != null) _canvas.enabled = false;
                _running = false;
            }

            string text = summary.ToString();
            Debug.Log($"[RecycleListBenchmark] SUMMARY\n{text}");
            foreach (var line in text.Split('\n'))
                if (line.Trim().Length > 0) Debug.Log($"[RecycleListBenchmark] | {line.TrimEnd()}");
            await DevOverlay.ShowDialogAsync("Recycle List Benchmark", text, OkButton, 0);
            Destroy(gameObject);
        }

        /// <summary>对比：不复用，一次建好全部 5000 个格子（实例化、绑定），再看下一帧（画布重建）。</summary>
        async UniTask<string> AllAtOnceAsync(UiRecycleList grid, System.Threading.CancellationToken ct)
        {
            var host = new GameObject("AllAtOnce", typeof(RectTransform));
            var hostRect = (RectTransform)host.transform;
            hostRect.SetParent(grid.ScrollRect.viewport, false);
            hostRect.anchorMin = hostRect.anchorMax = hostRect.pivot = new Vector2(0f, 1f);
            var g = grid.PlanFor(grid.ScrollRect.viewport.rect.size, ItemCount);
            try
            {
                GC.Collect();
                long managed = GC.GetTotalMemory(false), native = Profiler.GetTotalAllocatedMemoryLong();
                var sw = Stopwatch.StartNew();
                for (int i = 0; i < ItemCount; i++)
                {
                    var cell = Instantiate(grid.Template, hostRect, false);
                    cell.gameObject.SetActive(true);
                    UiRecycleList.Place(cell, g, i);
                    _panel.Bind(cell.GetComponent<TestBackpackSlot>(), i);
                }
                double create = sw.Elapsed.TotalMilliseconds;
                long managedDelta = GC.GetTotalMemory(false) - managed, nativeDelta = Profiler.GetTotalAllocatedMemoryLong() - native;
                float frameStart = Time.realtimeSinceStartup;
                await UniTask.NextFrame(ct);
                // Recorder 给的是上一帧的数据：建格子的这一帧（画布重建在它的 PostLateUpdate 里），要在下一帧读
                double canvas = _canvas.elapsedNanoseconds / 1e6;
                await UniTask.NextFrame(ct);
                double nextFrame = (Time.realtimeSinceStartup - frameStart) * 1000.0;
                return $"All {ItemCount} cells at once (no reuse): create + bind {create:F1} ms, then {nextFrame:F1} ms until the frame after (canvas update {canvas:F1} ms); " +
                       $"managed +{managedDelta / 1024.0 / 1024.0:F1} MB, native +{nativeDelta / 1024.0 / 1024.0:F1} MB";
            }
            finally
            {
                Destroy(host);
                await UniTask.DelayFrame(3, cancellationToken: ct);
            }
        }

        async UniTask MeasureSegmentAsync(Sample sample, UiRecycleList grid, float speed, float maxOffset, System.Threading.CancellationToken ct)
        {
            for (int i = 0; i < WarmupFrames + SegmentFrames; i++)
            {
                Step(grid, speed, maxOffset);
                FrameTimingManager.CaptureFrameTimings();
                await UniTask.NextFrame(ct);
                if (i < WarmupFrames) continue; // 前几帧不计：换情况时的画布重建、FrameTimingManager 晚几帧才有数据
                bool timed = FrameTimingManager.GetLatestTimings(1, _timing) > 0;
                sample.Add(_update, _canvas, timed ? _timing[0] : default, timed); // Recorder 给的是上一帧的数据
            }
            sample.EndSegment();
        }

        /// <summary>像玩家拖动一样滚 speed（在 10% 到 90% 之间来回滚，不会一下跳很远）。</summary>
        void Step(UiRecycleList grid, float speed, float maxOffset)
        {
            if (speed <= 0f) return;
            _offset += speed * _sign;
            if (_offset > maxOffset * 0.9f) _sign = -1f;
            if (_offset < maxOffset * 0.1f) _sign = 1f;
            var content = grid.ScrollRect.content;
            var p = content.anchoredPosition;
            if (grid.Direction == Direction.Vertical) p.y = _offset;
            else p.x = -_offset;
            content.anchoredPosition = p;
        }

        async UniTask<string> ManagedAllocationAsync(UiRecycleList grid, float speed, float maxOffset, System.Threading.CancellationToken ct)
        {
            for (int i = 0; i < 30; i++)
            {
                Step(grid, speed, maxOffset);
                await UniTask.NextFrame(ct);
            }
            long probeBefore = GC.GetTotalMemory(false);
            var probe = new byte[64 * 1024];
            bool counterWorks = GC.GetTotalMemory(false) - probeBefore >= probe.Length;
            long before = GC.GetTotalMemory(false);
            const int Frames = 300;
            for (int i = 0; i < Frames; i++)
            {
                Step(grid, speed, maxOffset);
                await UniTask.NextFrame(ct);
            }
            long delta = GC.GetTotalMemory(false) - before;

            // 只量列表自己（含 bind 回调）：同一帧里连续跳 300 次、每次两行，中间没有别的代码在跑。
            // 先跑一轮预热（文字、画布登记表的缓冲区第一次变大是一次性的），再量第二轮。
            var g = grid.PlanFor(grid.ScrollRect.viewport.rect.size, grid.Count);
            int start = g.Lanes * 200;
            before = GC.GetTotalMemory(false);
            for (int i = 0; i < Frames; i++) grid.ScrollTo(start + i * 2 * g.Lanes);
            long warmDelta = GC.GetTotalMemory(false) - before;
            int binds = _panel.BindCalls;
            before = GC.GetTotalMemory(false);
            for (int i = 0; i < Frames; i++) grid.ScrollTo(start + i * 2 * g.Lanes + 1);
            long listDelta = GC.GetTotalMemory(false) - before;
            int bound = _panel.BindCalls - binds;
            GC.KeepAlive(probe);
            return $"Managed memory while fast scrolling {Frames} frames: {delta / 1024.0:+0.0;-0.0} KB (whole app, includes everything else running); " +
                   $"list only ({Frames} jumps of 2 rows in one frame, {bound} binds): {listDelta / 1024.0:+0.0;-0.0} KB (first round {warmDelta / 1024.0:+0.0;-0.0} KB, one-time buffer growth); " +
                   $"counter {(counterWorks ? "works (64 KB probe seen)" : "did NOT see the 64 KB probe - not usable here")}";
        }

        sealed class Sample
        {
            readonly string _name;
            readonly List<double> _segmentCpu = new List<double>();
            readonly List<double> _segmentCanvas = new List<double>();
            int _frames, _timedFrames, _segmentFrames, _segmentCanvasFrames;
            double _update, _updateMax, _canvas, _interval, _cpuMain, _segmentCpuSum, _segmentCanvasSum;

            /// <summary>每一段的平均（画布更新、整帧主线程），配对相减用。</summary>
            public IReadOnlyList<double> SegmentCanvas => _segmentCanvas;
            public IReadOnlyList<double> SegmentCpu => _segmentCpu;

            public Sample(string name) => _name = name;

            static double Avg(double sum, int n) => n > 0 ? sum / n : -1;

            public double Update => Avg(_update, _frames);
            public double Canvas => Avg(_canvas, _frames);
            public double Interval => Avg(_interval, _frames);
            public double CpuMain => Avg(_cpuMain, _timedFrames);

            public double CpuSpread
            {
                get
                {
                    if (_segmentCpu.Count < 2) return -1;
                    double mean = 0, sq = 0;
                    foreach (var v in _segmentCpu) mean += v;
                    mean /= _segmentCpu.Count;
                    foreach (var v in _segmentCpu) sq += (v - mean) * (v - mean);
                    return Math.Sqrt(sq / (_segmentCpu.Count - 1));
                }
            }

            public void EndSegment()
            {
                if (_segmentFrames > 0) _segmentCpu.Add(_segmentCpuSum / _segmentFrames);
                if (_segmentCanvasFrames > 0) _segmentCanvas.Add(_segmentCanvasSum / _segmentCanvasFrames);
                _segmentCpuSum = _segmentCanvasSum = 0;
                _segmentFrames = _segmentCanvasFrames = 0;
            }

            public void Add(Recorder update, Recorder canvas, FrameTiming timing, bool timed)
            {
                _frames++;
                double u = update.elapsedNanoseconds / 1e6;
                _update += u;
                _updateMax = Math.Max(_updateMax, u);
                double c = canvas.elapsedNanoseconds / 1e6;
                _canvas += c;
                _segmentCanvasSum += c;
                _segmentCanvasFrames++;
                _interval += Time.unscaledDeltaTime * 1000.0;
                if (timed && timing.cpuMainThreadFrameTime > 0)
                {
                    _timedFrames++;
                    _cpuMain += timing.cpuMainThreadFrameTime;
                    _segmentCpuSum += timing.cpuMainThreadFrameTime;
                    _segmentFrames++;
                }
            }

            static string Ms(double v) => v >= 0 ? $"{v:F3}" : "n/a";

            public override string ToString() =>
                $"{_name}: list update {Ms(Update)} ms (max {_updateMax:F3}), canvas update {Ms(Canvas)} ms, frame CPU main {Ms(CpuMain)} ms " +
                $"(spread {Ms(CpuSpread)}), interval {Interval:F2} ms";
        }

        /// <summary>两种情况交替测的配对差：同一轮里 a 减 b，给平均和 2 倍标准误（差得比它小的不算数）。</summary>
        static string Paired(string title, Sample a, Sample b)
        {
            static string P(IReadOnlyList<double> x, IReadOnlyList<double> y)
            {
                int n = Math.Min(x.Count, y.Count);
                if (n < 2) return "n/a";
                double mean = 0, sq = 0;
                for (int i = 0; i < n; i++) mean += x[i] - y[i];
                mean /= n;
                for (int i = 0; i < n; i++) sq += (x[i] - y[i] - mean) * (x[i] - y[i] - mean);
                double se2 = 2 * Math.Sqrt(sq / (n - 1) / n);
                return $"{mean:+0.000;-0.000} ± {se2:F3} ms (2SE, {n} pairs)";
            }
            return $"{title}: canvas update {P(a.SegmentCanvas, b.SegmentCanvas)}, frame CPU main {P(a.SegmentCpu, b.SegmentCpu)}";
        }

        static string Difference(string title, Sample a, Sample b)
        {
            static string D(double x, double y) => x >= 0 && y >= 0 ? $"{x - y:+0.000;-0.000}" : "n/a";
            return $"{title}: list update {D(a.Update, b.Update)} ms, canvas update {D(a.Canvas, b.Canvas)} ms, frame CPU main {D(a.CpuMain, b.CpuMain)} ms, interval {D(a.Interval, b.Interval)} ms";
        }
    }
}
