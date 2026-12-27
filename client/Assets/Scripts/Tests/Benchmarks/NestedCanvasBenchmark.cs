using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Dev;
using JunoFramework.Game;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.UI.Controls;
using JunoFramework.Generated;
using TMPro;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.UI;
using Debug = UnityEngine.Debug;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 测量工具：量滚动复用列表的 Content 上多一层嵌套画布到底有没有用。
    /// 嵌套画布指 Canvas + GraphicRaycaster；开发者面板的 "Nested Canvas Benchmark" 按钮、
    /// 命令行参数 -runNestedCanvasBenchmark（安卓：am start ... -e unity "-runNestedCanvasBenchmark"）、WebGL 网址参数 ?runNestedCanvasBenchmark 触发，约 3 分钟。
    /// - 结构对比：演示背包 Test/TestBackpack（四个列表的 Content 上都有嵌套画布，现在的默认）和对照组变体 Test/TestBackpackPlain（只拿掉了网格 Content 上的嵌套画布），
    ///   轻窗口（原样）/ 重窗口（列表外面加 300 个图片、100 段文字，两边同样的代码加）。每个窗口新开实例，量不动 / 慢滚 / 快滚三段，关掉再开下一个。
    ///   不在运行时改结构：第 12 项时运行时加、减画布的两种测法结论相反（docs/decisions/performance-and-memory.md）。
    /// - 对照：第 12 项的测法，同一个实例上运行时加上 / 拿掉画布（慢滚、快滚），看是哪种测法偏了。
    /// - 短段交替、每轮换顺序（手机按负载升降频，docs/decisions/performance-and-memory.md）；要比的两种情况在同一轮里相邻，差值按轮配对（同一轮的两段相减），给出平均值和 2 倍标准误，超过的标 *。
    /// - 演示背包最下面那行"Showing a-b"滚动时每帧在变、会让窗口画布跟着重新合批（真实界面一般没有），测量时关掉（TestBackpackPanel.ShowStats）。
    /// - 一帧拆开记（名字是 Profiler 里的标记）：整帧主线程、渲染线程（FrameTimingManager，只在开了 Frame Timing Stats 的开发包里有）；
    ///   画布更新 PostLateUpdate.PlayerUpdateCanvases，其中 UGUI 的 C# 部分（CanvasUpdateRegistry：布局、RectMask2D 裁剪、图形重建）、主线程合批 Canvas.BuildBatch、
    ///   渲染器同步 CanvasRenderer.Sync*；工作线程上的合批任务 Canvas.*Job；UGUI.Rendering.EmitWorldScreenspaceCameraGeometry；列表自己的更新；Draw Call 数；帧间隔。
    ///   C# 部分自己计时（Canvas.preWillRenderCanvases 到 willRenderCanvases 之间）：UGUI 里面的 CanvasUpdate.PreRender、ClipperRegistry.Cull 是 Profiler.BeginSample 打的，
    ///   不开 Profiler 时不记。Recorder.Get 对没有的名字也返回有效，所以"这个平台能不能读到"按测量期间有没有记到过数据判断，结果里列出来。
    /// 测量期间向 GameTime 临时申请不限帧。结果打 [NestedCanvasBenchmark] 日志（SUMMARY + 每行一条 "[NestedCanvasBenchmark] | ..."），开发者模式下弹对话框。
    /// </summary>
    public sealed class NestedCanvasBenchmark : MonoBehaviour
    {
        public const string ActionLabel = "Nested Canvas Benchmark";
        public const string RunArgument = "-runNestedCanvasBenchmark";

        const int ItemCount = 5000;
        const int Cycles = 12;
        const int ControlCycles = 8;
        const int SettleFrames = 10;
        const float SettleSeconds = 0.3f;
        const int WarmupFrames = 5;
        const int SegmentFrames = 30;
        const int ClutterImages = 300;
        const int ClutterTexts = 100;
        static readonly string[] OkButton = { "OK" };
        static readonly string[] MotionNames = { "idle", "slow", "fast" };
        static bool _running;

        // 每帧记的指标（顺序就是结果里列的顺序）。
        static class M
        {
            public const int Main = 0, Render = 1, Canvas = 2, Rebuild = 3, Batch = 4, Jobs = 5, Sync = 6, Emit = 7, List = 8, Draws = 9, Interval = 10;
        }

        const int MetricCount = 11;
        static readonly string[] MetricNames = { "main", "render", "canvas", "rebuild", "batch", "jobs", "sync", "emit", "list", "draws", "interval" };

        static readonly string[] JobMarkers = { "Canvas.GeometryJob", "Canvas.SortJob", "Canvas.PrepareBatchesJob", "Canvas.CombineInstructionsJob", "Canvas.SplitInstructionsJob" };
        static readonly string[] SyncMarkers = { "CanvasRenderer.SyncTransform", "CanvasRenderer.SyncWorldRect", "CanvasRenderer.SyncClipRect" };

        readonly FrameTiming[] _timing = new FrameTiming[1];
        readonly double[] _frame = new double[MetricCount];
        readonly int[] _seenFrames = new int[MetricCount];
        int _measuredFrames;
        Recorder _canvas, _batch, _emit, _list;
        Recorder[] _jobs, _sync;
        ProfilerRecorder _draws;
        readonly Stopwatch _rebuildWatch = new Stopwatch();
        double _rebuildMs = -1;
        float _offset;
        float _sign = 1f;

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            _running = false;
            DevOverlay.RegisterAction(DevGroups.Benchmarks, ActionLabel, "Nested canvas on list content (about 3 min).", Run);
            if (SmokeTestRunner.HasArgument(RunArgument)) Run();
        }

        public static void Run()
        {
            if (_running) return;
            _running = true;
            var go = new GameObject("NestedCanvasBenchmark");
            DontDestroyOnLoad(go);
            go.AddComponent<NestedCanvasBenchmark>();
        }

        async void Start()
        {
            var summary = new StringBuilder();
            IDisposable uncapped = null;
            TestBackpackPanel panel = null;
            try
            {
                var ct = destroyCancellationToken;
                await UniTask.WaitUntil(() => Services.IsReady && !Services.Scenes.IsLoading && Services.Scenes.CurrentEntry != null, cancellationToken: ct);
                StartRecorders();
                uncapped = GameTime.RequestFrameRate(GameTime.Unlimited, "nested canvas benchmark", ct);
                var clock = Stopwatch.StartNew();
                summary.AppendLine($"Platform {Application.platform}, {SystemInfo.deviceModel}, {PerfHud.ReportTag}, {Screen.width}x{Screen.height}, frame rate unlimited, frame timing stats {FrameTimingManager.IsFeatureEnabled()}");

                // ---- 结构对比：两份预制体，每个窗口新开实例 ----
                // 下标：weight（0 轻 / 1 重）* 6 + nested（0 原版 / 1 变体）* 3 + motion（0 不动 / 1 慢滚 / 2 快滚）
                var cases = new Sample[12];
                for (int w = 0; w < 2; w++)
                    for (int n = 0; n < 2; n++)
                        for (int m = 0; m < 3; m++)
                            cases[w * 6 + n * 3 + m] = new Sample($"{(w == 0 ? "light" : "heavy")} window, {(n == 0 ? "plain prefab " : "nested prefab")}, {MotionNames[m]}", Cycles);
                for (int cycle = 0; cycle < Cycles; cycle++)
                {
                    // 要比的两种（同样轻重、有没有嵌套画布）在同一轮里相邻，先后顺序和轻重的先后每轮轮换。
                    for (int wi = 0; wi < 2; wi++)
                    {
                        int w = cycle % 2 == 0 ? wi : 1 - wi;
                        for (int ni = 0; ni < 2; ni++)
                        {
                            int n = (cycle / 2) % 2 == 0 ? ni : 1 - ni;
                            panel = await OpenAsync(n == 1, w == 1, ct);
                            for (int mi = 0; mi < 3; mi++)
                            {
                                int m = (cycle + mi) % 3;
                                await MeasureSegmentAsync(cases[w * 6 + n * 3 + m], cycle, panel.Grid, Speed(panel.Grid, m), ct);
                            }
                            await CloseAsync(panel, ct);
                            panel = null;
                        }
                    }
                }
                summary.AppendLine($"Structure: two prefabs, a new window for every (prefab, light/heavy) in every cycle; {Cycles} cycles x {SegmentFrames} frames per segment");
                foreach (var s in cases) summary.AppendLine(s.ToString());
                for (int w = 0; w < 2; w++)
                    for (int m = 0; m < 3; m++)
                        summary.AppendLine(Difference($"Nested - plain, {(w == 0 ? "light" : "heavy")} window, {MotionNames[m]}", cases[w * 6 + 3 + m], cases[w * 6 + m]));

                // ---- 对照：第 12 项的测法（同一个实例上运行时加上 / 拿掉画布） ----
                summary.AppendLine($"Control (item 12 method): one light window per prefab, nested canvas added / removed at runtime between segments; {ControlCycles} cycles");
                foreach (bool nestedPrefab in new[] { false, true })
                {
                    string kept = nestedPrefab ? "nested prefab as is" : "plain prefab as is";
                    string changed = nestedPrefab ? "nested prefab, canvas removed at runtime" : "plain prefab, canvas added at runtime";
                    // 下标：toggled（0 原样 / 1 运行时改过）* 2 + speed（0 慢滚 / 1 快滚）
                    var control = new Sample[4];
                    for (int t = 0; t < 2; t++)
                        for (int sp = 0; sp < 2; sp++)
                            control[t * 2 + sp] = new Sample($"{(t == 0 ? kept : changed)}, {MotionNames[sp + 1]}", ControlCycles);
                    panel = await OpenAsync(nestedPrefab, false, ct);
                    var content = panel.Grid.ScrollRect.content;
                    for (int cycle = 0; cycle < ControlCycles; cycle++)
                        for (int si = 0; si < 2; si++)
                        {
                            int sp = cycle % 2 == 0 ? si : 1 - si;
                            for (int ti = 0; ti < 2; ti++)
                            {
                                int t = (cycle / 2) % 2 == 0 ? ti : 1 - ti;
                                SetNested(content, nestedPrefab != (t == 1));
                                await MeasureSegmentAsync(control[t * 2 + sp], cycle, panel.Grid, Speed(panel.Grid, sp + 1), ct);
                            }
                        }
                    SetNested(content, nestedPrefab);
                    await CloseAsync(panel, ct);
                    panel = null;
                    foreach (var s in control) summary.AppendLine(s.ToString());
                    // 都按"有画布 - 没画布"算，和结构对比的符号一致。
                    for (int sp = 0; sp < 2; sp++)
                    {
                        var with = nestedPrefab ? control[sp] : control[2 + sp];
                        var without = nestedPrefab ? control[2 + sp] : control[sp];
                        summary.AppendLine(Difference($"With canvas - without, {(nestedPrefab ? "removed at runtime" : "added at runtime")}, {MotionNames[sp + 1]}", with, without));
                    }
                }

                summary.AppendLine(Availability());
                summary.AppendLine("Columns (ms unless noted): main / render = whole-frame main / render thread CPU (FrameTimingManager); canvas = PostLateUpdate.PlayerUpdateCanvases; " +
                                   "rebuild = UGUI C# part (CanvasUpdateRegistry: layout, RectMask2D clipping, graphic rebuild); batch = Canvas.BuildBatch (main thread); jobs = Canvas.*Job (worker threads); " +
                                   "sync = CanvasRenderer.Sync*; emit = UGUI.Rendering.EmitWorldScreenspaceCameraGeometry; list = UiRecycleList.Update; draws = draw calls (count); interval = frame interval");
                summary.AppendLine($"Differences: mean of per-cycle (paired) differences, +-2 standard errors, * = beyond 2 SE. Total time {clock.Elapsed.TotalSeconds:F0} s");
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                summary.AppendLine($"FAILED: {e}");
                Debug.LogError($"[NestedCanvasBenchmark] failed: {e}");
            }
            finally
            {
                uncapped?.Dispose();
                if (panel != null && !panel.IsClosed) panel.Close();
                StopRecorders();
                _running = false;
            }

            string text = summary.ToString();
            Debug.Log($"[NestedCanvasBenchmark] SUMMARY\n{text}");
            foreach (var line in text.Split('\n'))
                if (line.Trim().Length > 0) Debug.Log($"[NestedCanvasBenchmark] | {line.TrimEnd()}");
            await DevOverlay.ShowDialogAsync(ActionLabel, text, OkButton, 0);
            Destroy(gameObject);
        }

        void StartRecorders()
        {
            _canvas = Enable("PostLateUpdate.PlayerUpdateCanvases");
            _batch = Enable("Canvas.BuildBatch");
            _emit = Enable("UGUI.Rendering.EmitWorldScreenspaceCameraGeometry");
            _list = Enable(UiRecycleList.ProfilerMarkerName);
            _jobs = Array.ConvertAll(JobMarkers, Enable);
            _sync = Array.ConvertAll(SyncMarkers, Enable);
            _draws = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Draw Calls Count");
            Canvas.preWillRenderCanvases += BeforeCanvasUpdate;
            Canvas.willRenderCanvases += AfterCanvasUpdate; // 排在 CanvasUpdateRegistry 的 PerformUpdate 后面（它启动时就订阅了）
        }

        void BeforeCanvasUpdate() => _rebuildWatch.Restart();

        void AfterCanvasUpdate()
        {
            if (!_rebuildWatch.IsRunning) return;
            _rebuildMs = _rebuildWatch.Elapsed.TotalMilliseconds;
            _rebuildWatch.Reset();
        }

        void StopRecorders()
        {
            Canvas.preWillRenderCanvases -= BeforeCanvasUpdate;
            Canvas.willRenderCanvases -= AfterCanvasUpdate;
            foreach (var r in new[] { _canvas, _batch, _emit, _list })
                if (r != null) r.enabled = false;
            foreach (var group in new[] { _jobs, _sync })
                if (group != null)
                    foreach (var r in group) r.enabled = false;
            if (_draws.Valid) _draws.Dispose();
        }

        static Recorder Enable(string marker)
        {
            var r = Recorder.Get(marker);
            r.enabled = true;
            return r;
        }

        async UniTask<TestBackpackPanel> OpenAsync(bool nested, bool heavy, CancellationToken ct)
        {
            string key = nested ? AssetKeys.Test_TestBackpack : AssetKeys.Test_TestBackpackPlain;
            var panel = await Services.Ui.OpenAsync<TestBackpackPanel>(key, ItemCount, ct);
            if (panel == null) throw new InvalidOperationException($"could not open {key}");
            bool hasCanvas = panel.Grid.ScrollRect.content.TryGetComponent<Canvas>(out _);
            if (hasCanvas != nested) throw new InvalidOperationException($"{key}: nested canvas on the grid's Content is {hasCanvas}, expected {nested}");
            panel.ShowStats = false;
            HideGridScrollbar(panel);
            if (heavy) AddClutter(panel);
            var g = panel.Grid.PlanFor(panel.Grid.ScrollRect.viewport.rect.size, panel.Grid.Count);
            _offset = g.MaxOffset * 0.1f;
            _sign = 1f;
            SetOffset(panel.Grid); // 每个窗口都从同一个位置开始
            // 等窗口静下来：打开时按钮的颜色过渡（ColorTint，0.1 秒）在播，画布每帧都重新合批。按时间等，帧率高的平台上 0.1 秒有几十帧。
            float until = Time.realtimeSinceStartup + SettleSeconds;
            for (int i = 0; i < SettleFrames || Time.realtimeSinceStartup < until; i++)
                await UniTask.NextFrame(ct);
            return panel;
        }

        /// <summary>
        /// 网格的滚动条（第 14 项给演示背包加的）摘下、隐藏：滚动时滚动条跟着动，会让列表外面的窗口画布每帧重新合批（和最下面那行字一样），
        /// 第 13 项测的时候还没有它。
        /// </summary>
        internal static void HideGridScrollbar(TestBackpackPanel panel)
        {
            if (panel.GridScrollbar == null) return;
            panel.Grid.ScrollRect.verticalScrollbar = null;
            panel.GridScrollbar.gameObject.SetActive(false);
        }

        static async UniTask CloseAsync(TestBackpackPanel panel, CancellationToken ct)
        {
            panel.Close();
            await UniTask.DelayFrame(2, cancellationToken: ct);
            GC.Collect(); // 关掉的窗口留下的垃圾不要算到下一个窗口的测量里
            await UniTask.DelayFrame(2, cancellationToken: ct);
        }

        /// <summary>"重窗口"：在窗口里、列表外面加 300 个静态图片、100 段文字（不接收点击），垫在窗口其他内容下面，模拟元素多的真实界面。</summary>
        static void AddClutter(TestBackpackPanel panel)
        {
            var window = (RectTransform)panel.transform.Find("SafeArea/Window");
            var fontSource = panel.GetComponentInChildren<TMP_Text>(true);
            var host = NewChild("BenchmarkClutter", window);
            host.SetSiblingIndex(0);
            host.anchorMin = Vector2.zero;
            host.anchorMax = Vector2.one;
            host.offsetMin = host.offsetMax = Vector2.zero;
            var icons = panel.Icons;
            for (int i = 0; i < ClutterImages; i++)
            {
                var rect = NewChild("Image", host);
                Place(rect, i % 15, i / 15, 15, ClutterImages / 15, new Vector2(32f, 32f));
                var image = rect.gameObject.AddComponent<Image>();
                image.sprite = icons[i % icons.Count];
                image.color = new Color(1f, 1f, 1f, 0.35f);
                image.raycastTarget = false;
            }
            for (int i = 0; i < ClutterTexts; i++)
            {
                var rect = NewChild("Text", host);
                Place(rect, i % 5, i / 5, 5, ClutterTexts / 5, new Vector2(120f, 28f));
                // 先不激活：TextMeshPro 的 Awake 找不到字体时会用 TMP 设置里的默认字体，包里没有它，每段文字打一条警告。设好字体再激活。
                rect.gameObject.SetActive(false);
                var text = rect.gameObject.AddComponent<TextMeshProUGUI>();
                text.font = fontSource.font;
                text.fontSharedMaterial = fontSource.fontSharedMaterial;
                text.fontSize = 18f;
                text.alignment = TextAlignmentOptions.Center;
                text.color = new Color(1f, 1f, 1f, 0.5f);
                text.raycastTarget = false;
                text.text = $"Note {i + 1}";
                rect.gameObject.SetActive(true);
            }
        }

        static RectTransform NewChild(string name, RectTransform parent)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.layer = parent.gameObject.layer;
            var rect = (RectTransform)go.transform;
            rect.SetParent(parent, false);
            return rect;
        }

        static void Place(RectTransform rect, int col, int row, int cols, int rows, Vector2 size)
        {
            rect.anchorMin = rect.anchorMax = new Vector2((col + 0.5f) / cols, 1f - (row + 0.5f) / rows);
            rect.sizeDelta = size;
            rect.anchoredPosition = Vector2.zero;
        }

        /// <summary>Content 上的嵌套画布：on 时有（Canvas + GraphicRaycaster），off 时拿掉（第 12 项的测法，只在对照里用）。</summary>
        static void SetNested(RectTransform content, bool on)
        {
            bool has = content.TryGetComponent<Canvas>(out var canvas);
            if (on && !has)
            {
                content.gameObject.AddComponent<Canvas>();
                content.gameObject.AddComponent<GraphicRaycaster>();
            }
            else if (!on && has)
            {
                if (content.TryGetComponent<GraphicRaycaster>(out var raycaster)) DestroyImmediate(raycaster);
                DestroyImmediate(canvas);
            }
        }

        /// <summary>每帧滚多少：不动 0，慢滚 1/4 行，快滚 2 行（和 RecycleListBenchmark 一样）。</summary>
        static float Speed(UiRecycleList grid, int motion)
        {
            var g = grid.PlanFor(grid.ScrollRect.viewport.rect.size, grid.Count);
            float pitch = g.CellMain + g.SpacingMain;
            return motion == 0 ? 0f : motion == 1 ? pitch * 0.25f : pitch * 2f;
        }

        async UniTask MeasureSegmentAsync(Sample sample, int cycle, UiRecycleList grid, float speed, CancellationToken ct)
        {
            float maxOffset = grid.PlanFor(grid.ScrollRect.viewport.rect.size, grid.Count).MaxOffset;
            for (int i = 0; i < WarmupFrames + SegmentFrames; i++)
            {
                Step(grid, speed, maxOffset);
                FrameTimingManager.CaptureFrameTimings();
                await UniTask.NextFrame(ct);
                if (i < WarmupFrames) continue; // 前几帧不计：换情况时的画布重建、FrameTimingManager 晚几帧才有数据
                ReadFrame();
                sample.Add(_frame);
            }
            sample.EndSegment(cycle);
        }

        /// <summary>读上一帧的各项（Recorder 给的是上一帧的数据）；读不到的记 -1。</summary>
        void ReadFrame()
        {
            bool timed = FrameTimingManager.GetLatestTimings(1, _timing) > 0;
            _frame[M.Main] = timed && _timing[0].cpuMainThreadFrameTime > 0 ? _timing[0].cpuMainThreadFrameTime : -1;
            _frame[M.Render] = timed && _timing[0].cpuRenderThreadFrameTime > 0 ? _timing[0].cpuRenderThreadFrameTime : -1;
            _frame[M.Canvas] = Ms(_canvas);
            _frame[M.Rebuild] = _rebuildMs;
            _rebuildMs = -1;
            _frame[M.Batch] = Ms(_batch);
            _frame[M.Jobs] = Ms(_jobs);
            _frame[M.Sync] = Ms(_sync);
            _frame[M.Emit] = Ms(_emit);
            _frame[M.List] = Ms(_list);
            _frame[M.Draws] = _draws.Valid && _draws.LastValue > 0 ? _draws.LastValue : -1;
            _frame[M.Interval] = Time.unscaledDeltaTime * 1000.0;
            _measuredFrames++;
            for (int k = 0; k < MetricCount; k++)
                if (_frame[k] >= 0) _seenFrames[k]++;
        }

        static double Ms(Recorder r) => r.isValid && r.sampleBlockCount > 0 ? r.elapsedNanoseconds / 1e6 : -1;

        static double Ms(Recorder[] group)
        {
            double sum = 0;
            bool any = false;
            foreach (var r in group)
            {
                if (!r.isValid || r.sampleBlockCount == 0) continue;
                sum += r.elapsedNanoseconds / 1e6;
                any = true;
            }
            return any ? sum : -1;
        }

        string Availability()
        {
            var sb = new StringBuilder("Recorded on this platform (frames with data / measured):");
            for (int k = 0; k < MetricCount; k++)
                sb.Append($" {MetricNames[k]} {(_measuredFrames > 0 ? 100.0 * _seenFrames[k] / _measuredFrames : 0):F0}%");
            return sb.ToString();
        }

        /// <summary>像玩家拖动一样滚 speed（在 10% 到 90% 之间来回滚）。不动时什么也不碰：写同样的位置也会让画布重新合批。</summary>
        void Step(UiRecycleList grid, float speed, float maxOffset)
        {
            if (speed <= 0f) return;
            _offset += speed * _sign;
            if (_offset > maxOffset * 0.9f) _sign = -1f;
            if (_offset < maxOffset * 0.1f) _sign = 1f;
            SetOffset(grid);
        }

        void SetOffset(UiRecycleList grid)
        {
            var content = grid.ScrollRect.content;
            var p = content.anchoredPosition;
            if (grid.Direction == UiRecycleList.ScrollDirection.Vertical) p.y = _offset;
            else p.x = -_offset;
            content.anchoredPosition = p;
        }

        /// <summary>一种情况：每轮一段，记每段各项的平均值（这一段里读不到的项记 NaN）。</summary>
        sealed class Sample
        {
            public readonly string Name;
            public readonly double[][] Segments; // [轮][指标]
            readonly double[] _sum = new double[MetricCount];
            readonly int[] _count = new int[MetricCount];

            public Sample(string name, int cycles)
            {
                Name = name;
                Segments = new double[cycles][];
            }

            public void Add(double[] frame)
            {
                for (int k = 0; k < MetricCount; k++)
                {
                    if (frame[k] < 0) continue;
                    _sum[k] += frame[k];
                    _count[k]++;
                }
            }

            public void EndSegment(int cycle)
            {
                var means = new double[MetricCount];
                for (int k = 0; k < MetricCount; k++)
                {
                    means[k] = _count[k] > 0 ? _sum[k] / _count[k] : double.NaN;
                    _sum[k] = 0;
                    _count[k] = 0;
                }
                Segments[cycle] = means;
            }

            public double Mean(int metric)
            {
                double sum = 0;
                int n = 0;
                foreach (var s in Segments)
                    if (s != null && !double.IsNaN(s[metric]))
                    {
                        sum += s[metric];
                        n++;
                    }
                return n > 0 ? sum / n : double.NaN;
            }

            public override string ToString()
            {
                var sb = new StringBuilder(Name).Append(':');
                for (int k = 0; k < MetricCount; k++)
                {
                    double v = Mean(k);
                    sb.Append(' ').Append(MetricNames[k]).Append(' ').Append(double.IsNaN(v) ? "n/a" : k == M.Draws ? v.ToString("F1") : v.ToString("F3"));
                }
                return sb.ToString();
            }
        }

        /// <summary>a - b：同一轮的两段相减，取平均值和 2 倍标准误（两边都有数据的轮才算）。</summary>
        static string Difference(string title, Sample a, Sample b)
        {
            var sb = new StringBuilder(title).Append(':');
            for (int k = 0; k < MetricCount; k++)
            {
                var d = new List<double>();
                for (int c = 0; c < a.Segments.Length && c < b.Segments.Length; c++)
                {
                    var x = a.Segments[c];
                    var y = b.Segments[c];
                    if (x != null && y != null && !double.IsNaN(x[k]) && !double.IsNaN(y[k])) d.Add(x[k] - y[k]);
                }
                sb.Append(' ').Append(MetricNames[k]).Append(' ');
                if (d.Count < 2)
                {
                    sb.Append("n/a");
                    continue;
                }
                double mean = 0;
                foreach (var v in d) mean += v;
                mean /= d.Count;
                double sq = 0;
                foreach (var v in d) sq += (v - mean) * (v - mean);
                double twoSe = 2.0 * Math.Sqrt(sq / (d.Count - 1) / d.Count);
                string format = k == M.Draws ? "+0.0;-0.0;0.0" : "+0.000;-0.000;0.000";
                sb.Append(mean.ToString(format)).Append("+-").Append(twoSe.ToString(k == M.Draws ? "0.0" : "0.000"));
                if (Math.Abs(mean) > twoSe) sb.Append('*');
            }
            return sb.ToString();
        }
    }
}
