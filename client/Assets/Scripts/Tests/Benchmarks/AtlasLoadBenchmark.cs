using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using Cysharp.Threading.Tasks;
using JunoFramework.Game;
using JunoFramework.Dev;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.UI;
using JunoFramework.Generated;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.Profiling;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.ResourceManagement.ResourceLocations;
using UnityEngine.ResourceManagement.ResourceProviders;
using UnityEngine.U2D;
using Debug = UnityEngine.Debug;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 测量工具：量公共图集从本地缓存加载要多久，用来比较图集压缩格式改前改后。
    /// 触发：
    /// 命令行参数 -runAtlasLoadBenchmark（安卓：am start ... -e unity "-runAtlasLoadBenchmark"）、WebGL 网址参数 ?runAtlasLoadBenchmark。
    /// 开发者面板上没有按钮（删的：默认的目标测不了，要测得先改代码里的 key 再出包，那时用启动参数）。
    /// 做法：切到测试场景 Test/PreloadFlowTest（那里没有东西用 Common 包），反复"加载图集 → 释放 → 等 Common 包卸载"：
    /// - 同步（WebGL 以外）：用 WaitForCompletion 分两段计时——打开 Common 包；从打开的包里读出图集（反序列化、Crunch 解压、传给 GPU，
    ///   压缩格式主要影响这一段）；
    /// - 异步（所有平台）：Services.Assets.LoadAsync，量从发起到拿到图集的时间、跨了几帧、期间最长的帧间隔，和期间主线程最忙的一帧
    ///   （这一帧从开头到渲染完的时间，不含等垂直同步；和空闲时比）。异步的完成要等帧，时间按帧取整；WebGL 没有同步加载，看最忙的一帧。
    /// 每种各 Iterations 次，报中位数 / 平均 / 最小 / 最大，第一次单独列出。每次都核对 Common 包是这次新打开的（已加载的包数 +1），否则这次不算。
    /// 同时报图集贴图在运行时的格式、尺寸和内存。结果打 [AtlasLoadBenchmark] 日志（一条 SUMMARY，再每行一条 "[AtlasLoadBenchmark] | ..."），
    /// 开发者模式下弹对话框；测完回到原来的场景。Editor 里要用 Use Existing Build（Use Asset Database 没有包，测不了）。只在 Editor 和开发包里有。
    /// **第 8 项起公共图集测不了了**：登录界面出来后主字体常驻（UiFonts.HoldMainFont），Common 包不再卸载，工具直接说明原因、不测（以后主字体不常驻了直接能用）；
    /// 第 7 项补充的数据在 docs/modules/ui-system.md。这时要比压缩格式：临时把 AtlasKey 换成不常驻的分组图集（比如 UI/Atlas/SceneMain，所有图集用同一套格式）。
    /// </summary>
    public sealed class AtlasLoadBenchmark : MonoBehaviour
    {
        /// <summary>结果对话框的标题。</summary>
        public const string Title = "Atlas Load Benchmark";
        public const string RunArgument = "-runAtlasLoadBenchmark";

        const int Iterations = 30;
        const int IdleFrames = 60;
        const float SettleSeconds = 1f;
        const float UnloadTimeoutSeconds = 3f;
        const string BenchmarkSceneKey = AssetKeys.Test_PreloadFlowTest;
        // 图集的 key 不生成常量（图集由整理工具自动新建、删除，代码不按 key 加载图集），这里是唯一按 key 加载图集的地方。
        const string CommonAtlasKey = "UI/Atlas/Common";
        const string AtlasKey = CommonAtlasKey;
        static readonly string[] OkButton = { "OK" };
        static bool _running;

        // 每帧的间隔，异步加载期间取最长的一帧。
        bool _sampling;
        float _lastFrameTime;
        float _longestFrame;

        // 每帧主线程的忙碌时间：从这一帧最开头（Initialization）到渲染完（LastPostLateUpdate），不含等垂直同步的时间。
        // 帧间隔被垂直同步卡在 16.7 ms 时看不出多干了多少活，这个看得出（WebGL 是单线程，Crunch 解压、传贴图都在这里面）。
        static readonly Stopwatch Clock = Stopwatch.StartNew();
        double _busiestFrame;
        double _lastBusy;

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            _running = false;
            if (SmokeTestRunner.HasArgument(RunArgument)) Run();
        }

        public static void Run()
        {
            if (_running) return;
            _running = true;
            var go = new GameObject("AtlasLoadBenchmark");
            DontDestroyOnLoad(go);
            go.AddComponent<AtlasLoadBenchmark>();
        }

        void Update()
        {
            float now = Time.realtimeSinceStartup;
            if (_sampling) _longestFrame = Mathf.Max(_longestFrame, now - _lastFrameTime);
            _lastFrameTime = now;
        }

        async void Start()
        {
            var summary = new StringBuilder();
            var ct = destroyCancellationToken;
            string returnTo = null;
            try
            {
                await UniTask.WaitUntil(() => Services.IsReady && !Services.Scenes.IsLoading && Services.Scenes.CurrentEntry != null, cancellationToken: ct);
                summary.AppendLine($"Platform {Application.platform}, {SystemInfo.deviceModel}, {PerfHud.ReportTag}, {SystemInfo.graphicsDeviceType}; {Iterations} loads per mode");
                // 第 8 项起登录界面出来后主字体常驻（UiFonts.HoldMainFont），Common 包不再卸载，公共图集测不了从缓存冷加载。
                if (AtlasKey == CommonAtlasKey && UiFonts.IsMainFontHeld)
                    throw new InvalidOperationException("the Common bundle stays loaded since the login screen (UiFonts keeps the main font resident, game layer item 8): cold loads cannot be measured any more");

                if (Services.Scenes.CurrentSceneKey != BenchmarkSceneKey)
                {
                    returnTo = Services.Scenes.CurrentSceneKey;
                    await Services.Scenes.LoadAsync(BenchmarkSceneKey);
                }
                // 中文补充字体在后台加载时（登录场景开始的）先等它完：中途多出一个包会打乱"新打开了几个包"的核对
                if (UiFonts.IsCjkLoading)
                {
                    try { await UiFonts.EnsureCjkAsync(ct); }
                    catch (Exception e) when (!(e is OperationCanceledException)) { summary.AppendLine($"(CJK font failed to load: {e.Message})"); }
                }
                await WaitSeconds(SettleSeconds, ct); // 离开的场景释放的包是异步卸载的，等它们卸完
                SampleBusyFramesAsync(ct).Forget();
                int baseline = LoadedBundleCount();
                var (idleFrame, idleBusy) = await MeasureIdleFramesAsync(ct);
                summary.AppendLine($"idle frame: interval {idleFrame * 1000f:F1} ms, main thread busy {idleBusy:F2} ms (medians); " +
                                   $"{baseline} AssetBundles loaded before the first load");

                string texture = null;
#if !UNITY_WEBGL || UNITY_EDITOR
                // 图集所在的包（图集只依赖它自己的分组包）：先单独打开包，再从打开的包里读图集，两段分开计时。
                var locations = Addressables.LoadResourceLocationsAsync(AtlasKey, typeof(SpriteAtlas));
                // Use Asset Database 模式下没有包，依赖是空的：这时每次都不算，最后报"没有 AssetBundle"
                var bundleLocations = new List<IResourceLocation>(locations.WaitForCompletion()[0].Dependencies ?? new List<IResourceLocation>());
                Addressables.Release(locations);
                var open = new List<double>();
                var read = new List<double>();
                var total = new List<double>();
                int syncInvalid = 0;
                for (int i = 0; i < Iterations; i++)
                {
                    await WaitForUnloadAsync(baseline, ct);
                    int before = LoadedBundleCount();
                    var sw = Stopwatch.StartNew();
                    var bundles = new List<AsyncOperationHandle<IAssetBundleResource>>();
                    foreach (var location in bundleLocations)
                    {
                        var bundle = Addressables.ResourceManager.ProvideResource<IAssetBundleResource>(location);
                        bundle.WaitForCompletion();
                        bundles.Add(bundle);
                    }
                    double openMs = sw.Elapsed.TotalMilliseconds;
                    var handle = Addressables.LoadAssetAsync<SpriteAtlas>(AtlasKey);
                    var atlas = handle.WaitForCompletion();
                    double totalMs = sw.Elapsed.TotalMilliseconds;
                    bool fresh = LoadedBundleCount() == before + 1;
                    if (texture == null) texture = DescribeTexture(atlas);
                    Addressables.Release(handle);
                    foreach (var bundle in bundles) Addressables.Release(bundle);
                    if (fresh)
                    {
                        open.Add(openMs);
                        read.Add(totalMs - openMs);
                        total.Add(totalMs);
                    }
                    else syncInvalid++;
                    await UniTask.NextFrame(ct);
                }
                summary.AppendLine($"sync open bundle: {Describe(open)}{Invalid(syncInvalid)}");
                summary.AppendLine($"sync read atlas from the open bundle: {Describe(read)}");
                summary.AppendLine($"sync total (WaitForCompletion): {Describe(total)}");
#endif

                var asyncMs = new List<double>();
                var asyncFrames = new List<double>();
                var asyncLongest = new List<double>();
                var asyncBusiest = new List<double>();
                int asyncInvalid = 0;
                for (int i = 0; i < Iterations; i++)
                {
                    await WaitForUnloadAsync(baseline, ct);
                    await UniTask.NextFrame(ct);
                    int before = LoadedBundleCount();
                    _longestFrame = 0f;
                    _busiestFrame = 0;
                    _sampling = true;
                    int startFrame = Time.frameCount;
                    var sw = Stopwatch.StartNew();
                    var handle = await Services.Assets.LoadAsync<SpriteAtlas>(AtlasKey, ct);
                    double ms = sw.Elapsed.TotalMilliseconds;
                    int frames = Time.frameCount - startFrame;
                    bool fresh = LoadedBundleCount() == before + 1;
                    if (texture == null) texture = DescribeTexture(handle.Asset);
                    // 完成那一帧里剩下的事（渲染时传贴图等）算在这一帧里：等到下一帧结束，这一帧的间隔和忙碌时间都量到了
                    await UniTask.NextFrame(ct);
                    await UniTask.Yield(PlayerLoopTiming.LastPostLateUpdate, ct);
                    _sampling = false;
                    handle.Dispose();
                    if (fresh)
                    {
                        asyncMs.Add(ms);
                        asyncFrames.Add(frames);
                        asyncLongest.Add(_longestFrame * 1000.0);
                        asyncBusiest.Add(_busiestFrame);
                    }
                    else asyncInvalid++;
                }
                summary.AppendLine($"async (Services.Assets.LoadAsync): {Describe(asyncMs)}; frames {Describe(asyncFrames, "F0", "")}{Invalid(asyncInvalid)}");
                summary.AppendLine($"async longest frame interval: {Describe(asyncLongest)}");
                summary.AppendLine($"async busiest frame (main thread busy): {Describe(asyncBusiest)}");
                summary.AppendLine($"atlas texture at runtime: {texture ?? "not loaded"}");
                if (asyncMs.Count == 0)
                    throw new InvalidOperationException("the atlas bundle was never newly opened: it is held by something else, or there are no AssetBundles (Use Asset Database mode)");
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                summary.AppendLine($"FAILED: {e.Message}");
                Debug.LogError($"[AtlasLoadBenchmark] failed: {e}");
            }
            finally
            {
                _sampling = false;
                _running = false;
            }

            // 回原来的场景（测失败了也回）
            if (returnTo != null)
            {
                try { await Services.Scenes.LoadAsync(returnTo); }
                catch (Exception e) { summary.AppendLine($"(could not return to {returnTo}: {e.Message})"); }
            }

            string text = summary.ToString();
            Debug.Log($"[AtlasLoadBenchmark] SUMMARY\n{text}");
            foreach (var line in text.Split('\n'))
                if (line.Trim().Length > 0) Debug.Log($"[AtlasLoadBenchmark] | {line.TrimEnd()}");
            await DevOverlay.ShowDialogAsync(Title, text, OkButton, 0);
            Destroy(gameObject);
        }

        static int LoadedBundleCount()
        {
            int count = 0;
            foreach (var _ in AssetBundle.GetAllLoadedAssetBundles()) count++;
            return count;
        }

        /// <summary>释放后 Addressables 异步卸载 Common 包；等已加载的包数回到基线，最多 UnloadTimeoutSeconds 秒。</summary>
        static async UniTask WaitForUnloadAsync(int baseline, System.Threading.CancellationToken ct)
        {
            float deadline = Time.realtimeSinceStartup + UnloadTimeoutSeconds;
            while (LoadedBundleCount() > baseline && Time.realtimeSinceStartup < deadline) await UniTask.NextFrame(ct);
        }

        static async UniTask WaitSeconds(float seconds, System.Threading.CancellationToken ct)
        {
            float end = Time.realtimeSinceStartup + seconds;
            while (Time.realtimeSinceStartup < end) await UniTask.NextFrame(ct);
        }

        /// <summary>空闲时帧间隔（秒）和主线程忙碌时间（毫秒）的中位数。</summary>
        async UniTask<(float interval, double busy)> MeasureIdleFramesAsync(System.Threading.CancellationToken ct)
        {
            var intervals = new List<double>();
            var busy = new List<double>();
            float last = Time.realtimeSinceStartup;
            for (int i = 0; i < IdleFrames; i++)
            {
                await UniTask.NextFrame(ct);
                float now = Time.realtimeSinceStartup;
                intervals.Add(now - last);
                busy.Add(_lastBusy);
                last = now;
            }
            intervals.Sort();
            busy.Sort();
            return ((float)intervals[intervals.Count / 2], busy[busy.Count / 2]);
        }

        /// <summary>一直运行到测量结束：每帧记下主线程从 Initialization 到 LastPostLateUpdate 的时间。</summary>
        async UniTaskVoid SampleBusyFramesAsync(System.Threading.CancellationToken ct)
        {
            try
            {
                while (true)
                {
                    await UniTask.Yield(PlayerLoopTiming.Initialization, ct);
                    double start = Clock.Elapsed.TotalMilliseconds;
                    await UniTask.Yield(PlayerLoopTiming.LastPostLateUpdate, ct);
                    _lastBusy = Clock.Elapsed.TotalMilliseconds - start;
                    if (_sampling) _busiestFrame = Math.Max(_busiestFrame, _lastBusy);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        /// <summary>图集这一页贴图在运行时的尺寸、格式和内存（GetSprites 返回的是副本，用完销毁）。</summary>
        static string DescribeTexture(SpriteAtlas atlas)
        {
            if (atlas == null || atlas.spriteCount == 0) return "empty atlas";
            var sprites = new Sprite[atlas.spriteCount];
            atlas.GetSprites(sprites);
            var tex = sprites[0].texture;
            string text = tex == null ? "no texture" : $"{tex.width}x{tex.height} {tex.format}, {Profiler.GetRuntimeMemorySizeLong(tex) / 1024.0:F0} KB";
            foreach (var s in sprites) Destroy(s);
            return text;
        }

        static string Describe(List<double> values, string format = "F2", string unit = " ms")
        {
            if (values.Count == 0) return "no valid samples";
            var sorted = new List<double>(values);
            sorted.Sort();
            double sum = 0;
            foreach (var v in values) sum += v;
            return $"median {sorted[sorted.Count / 2].ToString(format)}{unit}, mean {(sum / values.Count).ToString(format)}{unit}, min {sorted[0].ToString(format)}{unit}, " +
                   $"max {sorted[sorted.Count - 1].ToString(format)}{unit}, first {values[0].ToString(format)}{unit} (n={values.Count})";
        }

        static string Invalid(int count) => count == 0 ? "" : $"; {count} not counted (the atlas bundle was not newly opened)";
    }
}
