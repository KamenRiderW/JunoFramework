using System;
using System.Collections.Generic;
using System.Text;
using Cysharp.Threading.Tasks;
using JunoFramework.Dev;
using JunoFramework.Game;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Quality;
using JunoFramework.Generated;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering.Universal;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 测量工具：量高档画质开着 SSAO 环境光遮蔽时多花多少，用来定要不要开。
    /// 高档第一版开着 SSAO，在测试机上量了开、关的差距以后用户定先关掉；有正式美术后在真场景里再量。
    /// 包里要量全，出包时得有一档的渲染器开着 SSAO：都关着时 URP 出包会裁掉应用 SSAO 的着色器变体，SSAO 和深度法线两段照样跑、量得到，
    /// 只是画面上没效果（结果里会写一条 NOTE）。开发者面板 "SSAO Benchmark"、
    /// 命令行参数 -runSsaoBenchmark（安卓：am start ... -e unity "-runSsaoBenchmark"）、WebGL 网址参数 ?runSsaoBenchmark。
    /// 进试验场景，临时切到高档、不限帧，四种情况短段交替（每轮换起点，和 UiCameraBenchmark 一样）：
    /// - SSAO 关 / 开（GameQuality.DevSetSsao），场景主相机一台：平常的一帧。帧间隔被屏幕刷新率封顶时两种一样，只说明都画得完。
    /// - 压满 GPU：再临时加几台和主相机一样的相机（同样画整个场景、阴影、SSAO，排在主相机前面画，最后主相机盖上），
    ///   让 GPU 成为瓶颈。测试机上整帧 GPU 读数不可信（docs/decisions/performance-and-memory.md），所以看帧间隔：GPU 是瓶颈时平均帧间隔 ≈ GPU 耗时
    ///   （单帧被屏幕按整数个刷新间隔取整，平均值还是 GPU 的吞吐），(开 − 关) / 相机数 ≈ 平常一帧里 SSAO 的 GPU 耗时。
    ///   两种都要是 GPU 瓶颈才算得出来：SSAO 关着时帧间隔还贴着一个刷新间隔就说明没压满（测试机被系统限在 60 Hz，16.7 ms 里画得完 12 台），
    ///   所以先校准：从 ExtraCamerasStart 台开始，SSAO 关着量一小段，帧间隔不到平常的 CalibrateFactor 倍就按比例加相机（最多 MaxExtraCameras 台）。
    ///   渲染线程、主线程 CPU 要明显小于帧间隔，才说明瓶颈在 GPU（主线程的时间里含等渲染线程、等上屏，只能粗看）。
    /// 指标：帧间隔（平均、段与段之间的标准误、按平常的帧间隔分的分布）、整帧主线程 / 渲染线程 CPU（FrameTimingManager，开发包才开）、
    /// URP 整帧渲染的 CPU（Inl_UniversalRenderTotal），GPU 读数只作参考。
    /// 测完还原档位、SSAO、帧率，回原来的场景。结果打 [SsaoBenchmark] 日志（一条 SUMMARY，再每行一条 "[SsaoBenchmark] | ..."），
    /// 测完弹对话框。只在 Editor 和开发包里有。
    /// </summary>
    public sealed class SsaoBenchmark : MonoBehaviour
    {
        public const string ActionLabel = "SSAO Benchmark";
        public const string RunArgument = "-runSsaoBenchmark";

        const string SceneKey = AssetKeys.Test_Sandbox;
        const int HighTier = 2;
        const int ExtraCamerasStart = 11;
        const int MaxExtraCameras = 47;
        const float CalibrateFactor = 1.6f; // SSAO 关着、压满 GPU 时的帧间隔至少是平常的这么多倍才算压满
        const int CalibrateFrames = 40;
        const int WarmupFrames = 10; // 切换后几帧不计：相机数、SSAO 开关一变，管线要重新分配贴图
        const int SegmentFrames = 30;
        const int Cycles = 12;
        static readonly string[] OkButton = { "OK" };
        static bool _running;

        // URP 14 的 SSAO 效果、深度法线预渲染的计时标记（带命令缓冲，GPU 耗时记在上面；SSAO 那段含模糊）
        const string SsaoMarker = "SSAO";
        const string PrepassMarker = "DepthNormalPrepass";

        readonly FrameTiming[] _timing = new FrameTiming[1];
        readonly List<Camera> _extra = new List<Camera>();
        Recorder _total, _ssao, _prepass;
        int _extraOn;

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            _running = false;
            DevOverlay.RegisterAction(DevGroups.Benchmarks, ActionLabel, "SSAO on vs off in Sandbox.", Run);
            if (SmokeTestRunner.HasArgument(RunArgument)) Run();
        }

        public static void Run()
        {
            if (_running) return;
            _running = true;
            var go = new GameObject(nameof(SsaoBenchmark));
            DontDestroyOnLoad(go);
            go.AddComponent<SsaoBenchmark>();
        }

        async void Start()
        {
            var summary = new StringBuilder();
            var ct = destroyCancellationToken;
            string returnTo = null;
            int tierBefore = GameQuality.Tier;
            var sourceBefore = GameQuality.Source;
            bool? ssaoBefore = GameQuality.DevSsao;
            IDisposable uncapped = null;
            try
            {
                Application.runInBackground = true;
                await UniTask.WaitUntil(() => Services.IsReady && !Services.Scenes.IsLoading && Services.Scenes.CurrentEntry != null, cancellationToken: ct);
                if (Services.Scenes.CurrentSceneKey != SceneKey)
                {
                    returnTo = Services.Scenes.CurrentSceneKey;
                    await Services.Scenes.LoadAsync(SceneKey);
                }
                if (!(Services.Scenes.CurrentEntry is SandboxEntry))
                    throw new InvalidOperationException($"the sandbox scene '{SceneKey}' did not load (current scene: {Services.Scenes.CurrentSceneKey})");
                var main = GameQuality.SceneCamera;
                if (main == null || !main.TryGetComponent<UniversalAdditionalCameraData>(out var mainData)) throw new InvalidOperationException("no scene camera");

                GameQuality.DevSetTier(HighTier);
                uncapped = GameTime.RequestFrameRate(GameTime.Unlimited, "SSAO benchmark", ct);
                _total = Recorder.Get("Inl_UniversalRenderTotal");
                _total.enabled = true;
                _ssao = Recorder.Get(SsaoMarker);
                _prepass = Recorder.Get(PrepassMarker);
                _ssao.enabled = _prepass.enabled = true;
                for (int i = 0; i < 30; i++) await UniTask.NextFrame(ct);
                float refresh = GameTime.DisplayRefreshRate > 0f ? GameTime.DisplayRefreshRate : (float)Screen.currentResolution.refreshRateRatio.value;
                CreateExtraCameras(main, mainData);

                // 校准：SSAO 关着时要压满 GPU 的相机数
                GameQuality.DevSetSsao(false);
                SetExtraCameras(0);
                double normal = await QuickIntervalAsync(ct);
                int extra = ExtraCamerasStart;
                var calibration = new StringBuilder();
                while (true)
                {
                    SetExtraCameras(extra);
                    double loaded = await QuickIntervalAsync(ct);
                    calibration.Append($"{extra + 1} cameras {loaded:F1} ms; ");
                    if (loaded >= normal * CalibrateFactor || extra >= MaxExtraCameras) break;
                    extra = Math.Min(MaxExtraCameras, (int)Math.Ceiling((extra + 1) * CalibrateFactor * 1.15 * normal / loaded) - 1);
                }
                int cameras = extra + 1;

                summary.AppendLine($"Platform {Application.platform}, {SystemInfo.deviceModel}, {PerfHud.ReportTag}, {SystemInfo.graphicsDeviceType}, {Screen.width}x{Screen.height}, " +
                                   $"display {refresh:F0} Hz (measured frame interval {normal:F2} ms), frame rate unlimited (setting {GameTime.TargetFrameRate}); " +
                                   $"tier {GameQuality.TierName}, render scale {GameQuality.RenderScaleFor(main):F2} ({main.pixelWidth}x{main.pixelHeight}); " +
                                   $"{Cycles} cycles x ({WarmupFrames} + {SegmentFrames}) frames per case, interleaved");
                summary.AppendLine($"URP recorder valid {_total.isValid}; frame timing stats {FrameTimingManager.IsFeatureEnabled()}; GPU recorder {SystemInfo.supportsGpuRecorder}, " +
                                   $"'{SsaoMarker}' {_ssao.isValid}, '{PrepassMarker}' {_prepass.isValid}");
                summary.AppendLine($"GPU-bound cases: {cameras} cameras drawing the same scene (shadows and SSAO); calibration with SSAO off: {calibration.ToString().TrimEnd(' ', ';')}" +
                                   (extra >= MaxExtraCameras ? " (hit the camera limit)" : ""));
                if (!GameQuality.DevSsaoInPackage)
                    summary.AppendLine("NOTE: no tier had SSAO enabled when this package was built, so URP has probably stripped the shader variants that apply it: " +
                                       "the numbers cover the SSAO and depth-normals passes but not applying the result in the lit shaders (small). Enable SSAO on a tier before building.");

                var cases = new[]
                {
                    new Sample("SSAO off"), new Sample("SSAO on"),
                    new Sample($"GPU-bound x{cameras}, SSAO off"), new Sample($"GPU-bound x{cameras}, SSAO on"),
                };
                for (int cycle = 0; cycle < Cycles; cycle++)
                {
                    for (int k = 0; k < cases.Length; k++)
                    {
                        int i = (cycle + k) % cases.Length;
                        GameQuality.DevSetSsao(i % 2 == 1);
                        SetExtraCameras(i >= 2 ? extra : 0);
                        await MeasureSegmentAsync(cases[i], ct);
                    }
                }

                foreach (var s in cases) summary.AppendLine(s.ToString(normal));
                summary.AppendLine(Difference("SSAO on vs off, one camera (capped by the display when both fit)", cases[1], cases[0], 1));
                summary.AppendLine(Difference($"SSAO on vs off, GPU-bound, per camera (difference / {cameras})", cases[3], cases[2], cameras));
                summary.AppendLine(BottleneckNote(cases[2], normal));
                summary.AppendLine(BottleneckNote(cases[3], normal));
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                summary.AppendLine($"FAILED: {e}");
                Debug.LogError($"[SsaoBenchmark] failed: {e}");
            }
            finally
            {
                foreach (var c in _extra)
                    if (c != null) Destroy(c.gameObject);
                _extra.Clear();
                GameQuality.DevSetSsao(ssaoBefore);
                if (sourceBefore == QualitySource.Player) GameQuality.SetTier(tierBefore);
                else if (sourceBefore == QualitySource.Default) GameQuality.UseDefaultTier();
                else GameQuality.DevSetTier(tierBefore);
                if (_total != null) _total.enabled = false; // 不关的话之后一直在记
                if (_ssao != null) _ssao.enabled = false;
                if (_prepass != null) _prepass.enabled = false;
                uncapped?.Dispose();
                _running = false;
            }

            if (returnTo != null)
            {
                try
                {
                    await Services.Scenes.LoadAsync(returnTo);
                }
                catch (Exception e)
                {
                    summary.AppendLine($"(could not return to '{returnTo}': {e.Message})");
                }
            }

            string text = summary.ToString().TrimEnd();
            Debug.Log($"[SsaoBenchmark] SUMMARY\n{text}");
            // 安卓的 logcat 会截断很长的一条日志，每行再单独打一条。
            foreach (var line in text.Split('\n'))
                if (line.Trim().Length > 0) Debug.Log($"[SsaoBenchmark] | {line.TrimEnd()}");
            await DevOverlay.ShowDialogAsync(ActionLabel, text, OkButton, 0);
            if (this != null) Destroy(gameObject);
        }

        /// <summary>和场景主相机一样的相机（位置、朝向、相机设置、URP 的阴影 / 后处理 / 抗锯齿），排在主相机前面画；开始时关着。</summary>
        void CreateExtraCameras(Camera main, UniversalAdditionalCameraData mainData)
        {
            for (int i = 0; i < MaxExtraCameras; i++)
            {
                var go = new GameObject($"SsaoBenchmarkCamera{i}");
                go.transform.SetPositionAndRotation(main.transform.position, main.transform.rotation);
                var camera = go.AddComponent<Camera>();
                camera.CopyFrom(main);
                camera.depth = main.depth - 1 - i;
                camera.enabled = false;
                var data = camera.GetUniversalAdditionalCameraData();
                data.renderType = CameraRenderType.Base;
                data.renderShadows = mainData.renderShadows;
                data.renderPostProcessing = mainData.renderPostProcessing;
                data.antialiasing = mainData.antialiasing;
                data.requiresDepthOption = mainData.requiresDepthOption;
                data.requiresColorOption = mainData.requiresColorOption;
                _extra.Add(camera);
            }
        }

        /// <summary>前 count 台加的相机开着，其余关着。</summary>
        void SetExtraCameras(int count)
        {
            for (int i = 0; i < _extra.Count; i++) _extra[i].enabled = i < count;
            _extraOn = count;
        }

        /// <summary>校准用：先等几帧，再量一小段的平均帧间隔（毫秒）。</summary>
        async UniTask<double> QuickIntervalAsync(System.Threading.CancellationToken ct)
        {
            for (int i = 0; i < WarmupFrames; i++) await UniTask.NextFrame(ct);
            double sum = 0;
            for (int i = 0; i < CalibrateFrames; i++)
            {
                await UniTask.NextFrame(ct);
                sum += Time.unscaledDeltaTime * 1000.0;
            }
            return sum / CalibrateFrames;
        }

        async UniTask MeasureSegmentAsync(Sample sample, System.Threading.CancellationToken ct)
        {
            for (int i = 0; i < WarmupFrames; i++)
            {
                FrameTimingManager.CaptureFrameTimings();
                await UniTask.NextFrame(ct);
            }
            sample.BeginSegment();
            for (int i = 0; i < SegmentFrames; i++)
            {
                FrameTimingManager.CaptureFrameTimings();
                await UniTask.NextFrame(ct);
                bool timed = FrameTimingManager.GetLatestTimings(1, _timing) > 0;
                // Recorder 给的是上一帧的数据；GPU 的那两个标记是这一帧所有相机加起来的
                sample.Add(Time.unscaledDeltaTime * 1000.0, _total.elapsedNanoseconds / 1e6, timed ? _timing[0] : default, timed,
                    _ssao.gpuElapsedNanoseconds / 1e6, _prepass.gpuElapsedNanoseconds / 1e6, _extraOn + 1);
            }
            sample.EndSegment();
        }

        sealed class Sample
        {
            readonly string _name;
            readonly List<double> _segmentIntervals = new List<double>();
            readonly List<double> _intervals = new List<double>();
            int _frames, _timedFrames, _segmentFrames;
            double _interval, _renderCpu, _cpuMain, _cpuRender, _gpu, _segmentSum, _ssaoGpu, _prepassGpu;

            public Sample(string name) => _name = name;

            static double Avg(double sum, int n) => n > 0 ? sum / n : -1;

            public string Name => _name;
            public double Interval => Avg(_interval, _frames);
            public double RenderCpu => Avg(_renderCpu, _frames);
            public double CpuMain => Avg(_cpuMain, _timedFrames);
            public double CpuRender => Avg(_cpuRender, _timedFrames);
            public double Gpu => Avg(_gpu, _timedFrames);

            /// <summary>各段平均帧间隔的标准差。</summary>
            public double Spread
            {
                get
                {
                    if (_segmentIntervals.Count < 2) return -1;
                    double mean = 0, sq = 0;
                    foreach (var v in _segmentIntervals) mean += v;
                    mean /= _segmentIntervals.Count;
                    foreach (var v in _segmentIntervals) sq += (v - mean) * (v - mean);
                    return Math.Sqrt(sq / (_segmentIntervals.Count - 1));
                }
            }

            public int Segments => _segmentIntervals.Count;

            public void BeginSegment()
            {
                _segmentSum = 0;
                _segmentFrames = 0;
            }

            public void EndSegment()
            {
                if (_segmentFrames > 0) _segmentIntervals.Add(_segmentSum / _segmentFrames);
            }

            /// <summary>SSAO、深度法线预渲染两个标记每台相机平均的 GPU 耗时（毫秒）。</summary>
            public double SsaoGpu => Avg(_ssaoGpu, _frames);
            public double PrepassGpu => Avg(_prepassGpu, _frames);

            public void Add(double intervalMs, double renderCpuMs, FrameTiming timing, bool timed, double ssaoGpuMs, double prepassGpuMs, int cameras)
            {
                _frames++;
                _interval += intervalMs;
                _renderCpu += renderCpuMs;
                _segmentSum += intervalMs;
                _segmentFrames++;
                _intervals.Add(intervalMs);
                _ssaoGpu += ssaoGpuMs / cameras;
                _prepassGpu += prepassGpuMs / cameras;
                if (timed && timing.cpuMainThreadFrameTime > 0)
                {
                    _timedFrames++;
                    _cpuMain += timing.cpuMainThreadFrameTime;
                    _cpuRender += timing.cpuRenderThreadFrameTime;
                    _gpu += timing.gpuFrameTime;
                }
            }

            static string Ms(double v) => v >= 0 ? $"{v:F3}" : "n/a";

            /// <summary>帧间隔按平常的帧间隔（slot）分：约 1 / 2 / 3 / 更多个。</summary>
            string Buckets(double slot)
            {
                if (_frames == 0 || slot <= 0) return "n/a";
                var counts = new int[4];
                foreach (var v in _intervals)
                {
                    double n = v / slot;
                    counts[n <= 1.25 ? 0 : n <= 2.25 ? 1 : n <= 3.25 ? 2 : 3]++;
                }
                string P(int n) => $"{100.0 * n / _intervals.Count:F0}%";
                return $"x1 {P(counts[0])}, x2 {P(counts[1])}, x3 {P(counts[2])}, more {P(counts[3])}";
            }

            public string ToString(double slot) =>
                $"{_name}: interval {Interval:F3} ms (spread across {Segments} segments {Ms(Spread)}; frames by normal interval {Buckets(slot)}), " +
                $"CPU main {Ms(CpuMain)} / render thread {Ms(CpuRender)} ms, URP render CPU {RenderCpu:F3} ms; GPU per camera: SSAO marker {SsaoGpu:F3} ms, " +
                $"depth-normals prepass {PrepassGpu:F3} ms; frame GPU {Ms(Gpu)} ms (not trusted on the test device)";
        }

        static string Difference(string title, Sample on, Sample off, int divide)
        {
            static string D(double x, double y, int n) => x >= 0 && y >= 0 ? $"{(x - y) / n:+0.000;-0.000}" : "n/a";
            // 平均值差的标准误：两边各段波动 / sqrt(段数)。
            string se = on.Spread >= 0 && off.Spread >= 0
                ? $"{Math.Sqrt(on.Spread * on.Spread / on.Segments + off.Spread * off.Spread / off.Segments) / divide:F3}"
                : "n/a";
            return $"{title}: interval {D(on.Interval, off.Interval, divide)} ms (± {se}), CPU main {D(on.CpuMain, off.CpuMain, divide)} ms, " +
                   $"render thread {D(on.CpuRender, off.CpuRender, divide)} ms, URP render CPU {D(on.RenderCpu, off.RenderCpu, divide)} ms";
        }

        /// <summary>GPU 是不是瓶颈：帧间隔明显超过平常的（不是贴着屏幕的刷新），并且主线程、渲染线程的 CPU 都明显小于帧间隔（这里取 80%）。</summary>
        static string BottleneckNote(Sample s, double normal)
        {
            if (s.CpuMain < 0 || s.CpuRender < 0) return $"{s.Name}: bottleneck unknown (no frame timing stats)";
            double cpu = Math.Max(s.CpuMain, s.CpuRender);
            bool aboveDisplay = s.Interval >= normal * 1.25;
            bool gpuBound = aboveDisplay && cpu < s.Interval * 0.8;
            string why = !aboveDisplay ? "still at the display's pace" : $"max CPU thread {cpu:F3} ms vs interval {s.Interval:F3} ms";
            return $"{s.Name}: {(gpuBound ? "GPU-bound" : "NOT clearly GPU-bound")} ({why})";
        }
    }
}
