using System;
using System.Collections.Generic;
using System.Text;
using Cysharp.Threading.Tasks;
using JunoFramework.Game;
using JunoFramework.Dev;
using JunoFramework.Game.Hot;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Quality;
using JunoFramework.Game.UI;
using JunoFramework.Generated;
using UnityEngine;
using System.Reflection;
using UnityEngine.Profiling;
using UnityEngine.Rendering.Universal;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 测量工具：量界面走单独的界面相机多花多少，和 Loading 时场景主相机几种做法的开销。
    /// 第 5 项补充加了公平对比和 Loading 期间的场景相机。开发者面板的 "UI Camera Benchmark" 按钮
    /// 或命令行参数 -runUiCameraBenchmark 触发（安卓：am start ... -e unity "-runUiCameraBenchmark"）。在通用主场景开着一个窗口，测两组：
    /// - 界面：UI camera（现在的做法，界面走 UI 相机，UI 相机叠加在主相机上）/ Overlay canvases（同样的界面改回不走相机的
    ///   Screen Space - Overlay 画布、UI 相机拿掉，和第 5 项之前一样，公平对比的基准）/ No UI（UI 相机拿掉、界面不画；第 5 项时只和它比，
    ///   差值里包含界面本身的绘制，是上限）；
    /// - Loading 显示中的场景主相机：muted（开着但什么都不画，第 5 项补充的做法，Camera.main 能用）/ muted, no HDR/MSAA（再关掉 HDR、MSAA，
    ///   看能不能更省）/ off（关掉，第 5 项原来的做法）。
    /// - 界面相机的结构：临时切到横屏模式（原生手机上会转屏），3D 主相机固定按 1.0 画，separate（单独的基础相机、直接画到屏幕，
    ///   横屏结构）/ overlay（叠在主相机上，竖屏结构）——比的是多一台基础相机的开销；平台上界面相机不能直接画到屏幕时跳过这一组。
    /// 界面那一组按现在的结构开关界面相机（叠加：放进 / 拿出主相机的栈；单独画：开 / 关界面相机）。
    /// 手机 GPU 会按负载升降频，按固定顺序各测一长段时，前一种情况的负载会影响下一种的频率（第一次在安卓上这样测，结果自相矛盾）。
    /// 所以每组里几种情况**短段交替**：每段 WarmupFrames 帧不计 + SegmentFrames 帧计入，Cycles 轮，每轮换一个起点；报告平均值和各段之间的波动。
    /// 指标：整帧的主线程 / 渲染线程 CPU 和 GPU 耗时（FrameTimingManager，要 Player Settings 的 Frame Timing Stats，出包工具只在开发包里打开；
    /// Overlay 画布不走 URP 相机，只有整帧的 GPU 耗时能公平比较）；URP 整帧渲染的 CPU 耗时（Inl_UniversalRenderTotal）；帧间隔。
    /// 测量期间向 GameTime 临时申请不限帧（第 5 项补充 3 起，默认 60 帧，屏幕更快时会被它盖住）。另外统计远程版 Loading 表现用到的资源在内存里的大小
    /// （贴图、网格、材质，开发包里 Profiler.GetRuntimeMemorySizeLong 才有值）。
    /// 结果打 [UiCameraBenchmark] 日志（一条 SUMMARY，再每行一条 "[UiCameraBenchmark] | ..."，安卓 logcat 截断长日志时看这些），
    /// 开发者模式下弹对话框。只在 Editor 和开发包里有。
    /// </summary>
    public sealed class UiCameraBenchmark : MonoBehaviour
    {
        public const string ActionLabel = "UI Camera Benchmark";
        public const string RunArgument = "-runUiCameraBenchmark";

        const int WarmupFrames = 5;
        const int SegmentFrames = 20;
        const int Cycles = 20;
        static readonly string[] OkButton = { "OK" };
        static bool _running;

        readonly FrameTiming[] _timing = new FrameTiming[1];
        Recorder _total;

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            _running = false;
            DevOverlay.RegisterAction(DevGroups.Benchmarks, ActionLabel, "UI camera and loading camera setups.", Run);
            if (SmokeTestRunner.HasArgument(RunArgument)) Run();
        }

        public static void Run()
        {
            if (_running) return;
            _running = true;
            var go = new GameObject("UiCameraBenchmark");
            DontDestroyOnLoad(go);
            go.AddComponent<UiCameraBenchmark>();
        }

        async void Start()
        {
            var summary = new StringBuilder();
            UiManager ui = null;
            LoadingScreen screen = null;
            Camera baseCamera = null;
            UniversalAdditionalCameraData baseData = null;
            var overlay = new List<Canvas>();
            IDisposable uncapped = null;
            bool? hdr = null, msaa = null;
            try
            {
                await UniTask.WaitUntil(() => Services.IsReady && !Services.Scenes.IsLoading && Services.Scenes.CurrentEntry != null,
                    cancellationToken: destroyCancellationToken);
                if (Services.Scenes.CurrentSceneKey != AssetKeys.Scene_Main && !await GameFlow.ReturnToMainAsync())
                    throw new InvalidOperationException("could not return to the main scene");
                ui = Services.Ui;
                screen = LoadingScreen.Instance;
                baseCamera = ui.AttachedCamera;
                if (baseCamera == null) throw new InvalidOperationException("the UI camera is not attached to a scene camera");
                // 先读当前的 HDR/MSAA 再判 URP 数据：早失败时没读到过，finally 不改这两个设置（测量工具不能改坏画质设置）。
                hdr = baseCamera.allowHDR;
                msaa = baseCamera.allowMSAA;
                if (!baseCamera.TryGetComponent(out baseData)) throw new InvalidOperationException("the UI camera is not attached to a scene camera");
                await ui.OpenAsync(AssetKeys.UI_PlaceholderPanel, "Benchmark");

                // URP 的 ProfilingScope 不带命令缓冲时记在 "Inl_" 开头的标记上。
                _total = Recorder.Get("Inl_UniversalRenderTotal");
                _total.enabled = true;
                uncapped = GameTime.RequestFrameRate(GameTime.Unlimited, "UI camera benchmark", destroyCancellationToken);

                summary.AppendLine($"Platform {Application.platform}, {SystemInfo.deviceModel}, {PerfHud.ReportTag}, {SystemInfo.graphicsDeviceType}, {Screen.width}x{Screen.height}, " +
                                   $"{Screen.currentResolution.refreshRateRatio.value:F0} Hz, frame rate unlimited (setting {GameTime.TargetFrameRate}); " +
                                   $"{Cycles} cycles x ({WarmupFrames} + {SegmentFrames}) frames per case, interleaved");
                summary.AppendLine($"URP recorder valid {_total.isValid}; frame timing stats {FrameTimingManager.IsFeatureEnabled()}; scene camera HDR {hdr}, MSAA {msaa}");

                // 界面：UI 相机 / Overlay 画布 / 不画界面
                bool separate = ui.UsesSeparateCamera;
                var uiCases = new[] { new Sample($"UI camera ({(separate ? "separate" : "overlay")})"), new Sample("Overlay canvases"), new Sample("No UI") };
                await MeasureInterleavedAsync(uiCases, i =>
                {
                    BackToCamera(ui, overlay);
                    SetUiCamera(ui, baseData, i == 0, separate);
                    if (i == 1) ToOverlay(ui, overlay);
                });
                BackToCamera(ui, overlay);
                SetUiCamera(ui, baseData, true, ui.UsesSeparateCamera);

                // Loading 显示中的场景主相机：静音 / 静音且关 HDR、MSAA / 关掉
                var loadingCases = new[] { new Sample("Loading, scene camera muted"), new Sample("Loading, muted, no HDR/MSAA"), new Sample("Loading, scene camera off") };
                screen.Begin();
                await MeasureInterleavedAsync(loadingCases, i =>
                {
                    baseCamera.enabled = i != 2;
                    baseCamera.allowHDR = i == 1 ? false : hdr.Value;
                    baseCamera.allowMSAA = i == 1 ? false : msaa.Value;
                });
                baseCamera.enabled = true;
                baseCamera.allowHDR = hdr.Value;
                baseCamera.allowMSAA = msaa.Value;
                await screen.EndAsync(destroyCancellationToken);

                // 界面相机的结构：横屏模式下单独画 / 叠加（3D 固定按 1.0 画）
                var structureCases = new[] { new Sample("Landscape, UI camera separate"), new Sample("Landscape, UI camera overlay") };
                string structureNote = await MeasureStructureAsync(ui, structureCases);

                foreach (var s in uiCases) summary.AppendLine(s.ToString());
                foreach (var s in loadingCases) summary.AppendLine(s.ToString());
                if (structureNote == null) foreach (var s in structureCases) summary.AppendLine(s.ToString());
                summary.AppendLine(Difference("UI camera vs Overlay canvases (the fair cost of the UI camera)", uiCases[0], uiCases[1]));
                summary.AppendLine(Difference("UI camera vs No UI (upper bound: includes drawing the UI itself)", uiCases[0], uiCases[2]));
                summary.AppendLine(Difference("Overlay canvases vs No UI (drawing the UI without a UI camera)", uiCases[1], uiCases[2]));
                summary.AppendLine(Difference("Loading: muted vs off (cost of keeping Camera.main usable)", loadingCases[0], loadingCases[2]));
                summary.AppendLine(Difference("Loading: muted, no HDR/MSAA vs off", loadingCases[1], loadingCases[2]));
                summary.AppendLine(structureNote ?? Difference("Landscape: separate vs overlay UI camera (cost of the extra base camera)", structureCases[0], structureCases[1]));
                summary.AppendLine(LoadingViewMemory());
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                summary.AppendLine($"FAILED: {e}");
                Debug.LogError($"[UiCameraBenchmark] failed: {e}");
            }
            finally
            {
                if (ui != null) BackToCamera(ui, overlay);
                if (ui != null && baseData != null) SetUiCamera(ui, baseData, true, ui.UsesSeparateCamera);
                if (baseCamera != null && hdr.HasValue && msaa.HasValue)
                {
                    baseCamera.enabled = true;
                    baseCamera.allowHDR = hdr.Value;
                    baseCamera.allowMSAA = msaa.Value;
                }
                if (screen != null && screen.IsVisible) screen.Hide();
                if (ui != null) ui.CloseSceneUi(); // 测量开的窗口（测失败了也关）
                if (_total != null) _total.enabled = false; // 不关的话之后一直在记
                uncapped?.Dispose();
                _running = false;
            }

            string text = summary.ToString();
            Debug.Log($"[UiCameraBenchmark] SUMMARY\n{text}");
            // 安卓的 logcat 会截断很长的一条日志，每行再单独打一条（adb logcat -s Unity | grep "UiCameraBenchmark\] |"）。
            foreach (var line in text.Split('\n'))
                if (line.Trim().Length > 0) Debug.Log($"[UiCameraBenchmark] | {line.TrimEnd()}");
            await DevOverlay.ShowDialogAsync("UI Camera Benchmark", text, OkButton, 0);
            Destroy(gameObject);
        }

        /// <summary>
        /// 开关界面相机（on），结构按 separate：单独画时是基础相机、不进栈，关 = 关掉界面相机；叠加时是叠加相机，关 = 拿出主相机的栈。
        /// 测完用 UiManager 现在的结构（UsesSeparateCamera）再调一次还原。
        /// </summary>
        static void SetUiCamera(UiManager ui, UniversalAdditionalCameraData baseData, bool on, bool separate)
        {
            var uiCamera = ui.Camera;
            var uiData = uiCamera.GetComponent<UniversalAdditionalCameraData>();
            baseData.cameraStack.Remove(uiCamera);
            uiData.renderType = separate ? CameraRenderType.Base : CameraRenderType.Overlay;
            uiCamera.enabled = !separate || on;
            if (!separate && on) baseData.cameraStack.Add(uiCamera);
        }

        /// <summary>界面相机两种结构的对比：临时切到横屏模式、3D 固定按 1.0 画，交替测；测不了时返回原因（不测）。</summary>
        async UniTask<string> MeasureStructureAsync(UiManager ui, Sample[] cases)
        {
            var modeField = typeof(SystemSettings).GetField("_screenMode", BindingFlags.Instance | BindingFlags.NonPublic);
            if (modeField == null) return "Landscape structure: skipped (SystemSettings has no _screenMode field)";
            var modeBefore = SystemSettings.Current.ScreenMode;
            var scaleBefore = GameQuality.DevRenderScale;
            try
            {
                modeField.SetValue(SystemSettings.Current, ScreenMode.Landscape);
                await UniTask.WaitUntil(() => GameScreen.Mode == ScreenMode.Landscape && (!GameTime.IsNativeMobile || Screen.width > Screen.height),
                    cancellationToken: destroyCancellationToken).Timeout(TimeSpan.FromSeconds(8));
                for (int i = 0; i < 10; i++) await UniTask.NextFrame(destroyCancellationToken);
                if (!ui.UsesSeparateCamera) return $"Landscape structure: skipped (the UI camera cannot draw straight to the screen: {UiManager.SeparateCameraBlocker})";
                var baseCamera = ui.AttachedCamera;
                if (baseCamera == null || !baseCamera.TryGetComponent<UniversalAdditionalCameraData>(out var baseData)) return "Landscape structure: skipped (no scene camera)";
                GameQuality.DevSetRenderScale(1f);
                await MeasureInterleavedAsync(cases, i => SetUiCamera(ui, baseData, true, i == 0));
                SetUiCamera(ui, baseData, true, ui.UsesSeparateCamera);
                return null;
            }
            catch (TimeoutException)
            {
                return "Landscape structure: skipped (the screen did not turn to landscape)";
            }
            finally
            {
                GameQuality.DevSetRenderScale(scaleBefore);
                modeField.SetValue(SystemSettings.Current, modeBefore);
                await UniTask.WaitUntil(() => GameScreen.Mode == modeBefore, cancellationToken: destroyCancellationToken);
                for (int i = 0; i < 10; i++) await UniTask.NextFrame(destroyCancellationToken);
            }
        }

        /// <summary>走 UI 相机的根画布（主界面、窗口层等）都改成 Overlay，排序不变。</summary>
        static void ToOverlay(UiManager ui, List<Canvas> changed)
        {
            foreach (var canvas in FindObjectsOfType<Canvas>(true))
            {
                if (!canvas.isRootCanvas || canvas.renderMode != RenderMode.ScreenSpaceCamera || canvas.worldCamera != ui.Camera) continue;
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                changed.Add(canvas);
            }
        }

        static void BackToCamera(UiManager ui, List<Canvas> changed)
        {
            foreach (var canvas in changed)
            {
                if (canvas == null) continue;
                canvas.renderMode = RenderMode.ScreenSpaceCamera;
                canvas.worldCamera = ui.Camera;
            }
            changed.Clear();
        }

        /// <summary>几种情况短段交替测：每轮按 (轮号 + k) 的顺序，第 i 种情况先 apply(i)，再测一段。</summary>
        async UniTask MeasureInterleavedAsync(Sample[] cases, Action<int> apply)
        {
            for (int cycle = 0; cycle < Cycles; cycle++)
            {
                for (int k = 0; k < cases.Length; k++)
                {
                    int i = (cycle + k) % cases.Length;
                    apply(i);
                    await MeasureSegmentAsync(cases[i]);
                }
            }
        }

        async UniTask MeasureSegmentAsync(Sample sample)
        {
            // 前几帧不计：画布重建、FrameTimingManager 的数据晚几帧才到。
            for (int i = 0; i < WarmupFrames; i++)
            {
                FrameTimingManager.CaptureFrameTimings();
                await UniTask.NextFrame(destroyCancellationToken);
            }
            sample.BeginSegment();
            for (int i = 0; i < SegmentFrames; i++)
            {
                FrameTimingManager.CaptureFrameTimings();
                await UniTask.NextFrame(destroyCancellationToken);
                bool timed = FrameTimingManager.GetLatestTimings(1, _timing) > 0;
                sample.Add(_total, timed ? _timing[0] : default, timed); // Recorder 给的是上一帧的数据
            }
            sample.EndSegment();
        }

        sealed class Sample
        {
            readonly string _name;
            readonly List<double> _segmentGpu = new List<double>();
            int _frames, _timedFrames, _segmentFrames;
            double _renderCpu, _interval, _frameCpuMain, _frameCpuRender, _frameGpu, _segmentGpuSum;

            public Sample(string name) => _name = name;

            static double Avg(double sum, int n) => n > 0 ? sum / n : -1;

            public double RenderCpu => Avg(_renderCpu, _frames);
            public double Interval => Avg(_interval, _frames);
            public double FrameCpuMain => Avg(_frameCpuMain, _timedFrames);
            public double FrameCpuRender => Avg(_frameCpuRender, _timedFrames);
            public double FrameGpu => Avg(_frameGpu, _timedFrames);

            /// <summary>各段 GPU 平均值的标准差（段与段之间的波动）。</summary>
            public double GpuSpread
            {
                get
                {
                    if (_segmentGpu.Count < 2) return -1;
                    double mean = 0, sq = 0;
                    foreach (var v in _segmentGpu) mean += v;
                    mean /= _segmentGpu.Count;
                    foreach (var v in _segmentGpu) sq += (v - mean) * (v - mean);
                    return Math.Sqrt(sq / (_segmentGpu.Count - 1));
                }
            }

            public int Segments => _segmentGpu.Count;

            public void BeginSegment()
            {
                _segmentGpuSum = 0;
                _segmentFrames = 0;
            }

            public void EndSegment()
            {
                if (_segmentFrames > 0) _segmentGpu.Add(_segmentGpuSum / _segmentFrames);
            }

            public void Add(Recorder total, FrameTiming timing, bool timed)
            {
                _frames++;
                _renderCpu += total.elapsedNanoseconds / 1e6;
                _interval += Time.unscaledDeltaTime * 1000.0;
                if (timed && timing.gpuFrameTime > 0)
                {
                    _timedFrames++;
                    _frameCpuMain += timing.cpuMainThreadFrameTime;
                    _frameCpuRender += timing.cpuRenderThreadFrameTime;
                    _frameGpu += timing.gpuFrameTime;
                    _segmentGpuSum += timing.gpuFrameTime;
                    _segmentFrames++;
                }
            }

            static string Ms(double v) => v >= 0 ? $"{v:F3}" : "n/a";

            public override string ToString() =>
                $"{_name}: frame GPU {Ms(FrameGpu)} ms (spread across {Segments} segments {Ms(GpuSpread)}), CPU main {Ms(FrameCpuMain)} / render thread {Ms(FrameCpuRender)} ms, " +
                $"URP render CPU {RenderCpu:F3} ms, interval {Interval:F2} ms";
        }

        static string Difference(string title, Sample a, Sample b)
        {
            static string D(double x, double y) => x >= 0 && y >= 0 ? $"{x - y:+0.000;-0.000}" : "n/a";
            // 平均值差的标准误：两边各段波动 / sqrt(段数)，粗略判断差值是不是噪声。
            string se = a.GpuSpread >= 0 && b.GpuSpread >= 0
                ? $"{Math.Sqrt(a.GpuSpread * a.GpuSpread / a.Segments + b.GpuSpread * b.GpuSpread / b.Segments):F3}"
                : "n/a";
            return $"{title}: frame GPU {D(a.FrameGpu, b.FrameGpu)} ms (± {se}), CPU main {D(a.FrameCpuMain, b.FrameCpuMain)} ms, " +
                   $"render thread {D(a.FrameCpuRender, b.FrameCpuRender)} ms, URP render CPU {D(a.RenderCpu, b.RenderCpu)} ms, interval {D(a.Interval, b.Interval)} ms";
        }

        static string LoadingViewMemory()
        {
            var screen = LoadingScreen.Instance;
            var view = screen != null && screen.IsRemoteViewInUse ? screen.CurrentView : null;
            if (view == null) return "Remote loading view: not in use";
            var objects = new HashSet<UnityEngine.Object>();
            foreach (var renderer in view.GetComponentsInChildren<Renderer>(true))
            {
                foreach (var material in renderer.sharedMaterials)
                {
                    if (material == null || !objects.Add(material)) continue;
                    foreach (int id in material.GetTexturePropertyNameIDs())
                    {
                        var texture = material.GetTexture(id);
                        if (texture != null) objects.Add(texture);
                    }
                }
                if (renderer is MeshRenderer && renderer.TryGetComponent<MeshFilter>(out var filter) && filter.sharedMesh != null) objects.Add(filter.sharedMesh);
            }
            long bytes = 0;
            foreach (var o in objects) bytes += Profiler.GetRuntimeMemorySizeLong(o);
            return $"Remote loading view: {objects.Count} assets (materials, textures, meshes), {bytes / 1024.0:F1} KB in memory";
        }
    }
}
