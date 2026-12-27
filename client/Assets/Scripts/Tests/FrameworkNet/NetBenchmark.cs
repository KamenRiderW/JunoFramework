using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading.Tasks;
using Cysharp.Threading.Tasks;
using Google.Protobuf;
using JunoFramework.Core.Events;
using JunoFramework.Dev;
using JunoFramework.Game;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Net;
using JunoFramework.Protocol;
using JunoFramework.Protocol.Net;
using Unity.Profiling;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 测量工具：量网络消息打包、拆包和一来一回各分配多少托管内存，要开着游戏服务器。
    /// 连本机的游戏服务器（要开着，开发模式），自己建一条连接，不碰 GameServices.Net：
    /// 0. 正面对照：一帧里在主线程、线程池上各分配 100 KB，看计数读到多少（收发大多在线程池上，计数不算别的线程的话下面的数就漏了）；
    /// 1. 打包、拆包（Envelope）：几种典型的消息各做 OpsPerFrame 次，量每次分配多少字节；
    /// 2. 一来一回：发 echo 开发指令、等回复，一共 RoundTrips 次，量客户端每一来一回分配多少字节（含建请求对象、打包、发送、收、拆包、分发给处理函数），
    ///    和一来一回的用时（每帧取一次消息，所以至少一帧）。
    /// 分配量用 Unity 的 "GC Allocated In Frame" 计数（ProfilerRecorder；这个运行时里 GC.GetAllocatedBytesForCurrentThread 一直是 0），
    /// 减去没有网络消息的空帧的平均值。开发包、Editor 里能用；正式包里没有这个工具。
    /// 触发：开发者面板 "Net Benchmark"、命令行参数 -runNetBenchmark（安卓：am start ... -e unity "-runNetBenchmark"）、WebGL 网址参数 ?runNetBenchmark。
    /// 结果打 [NetBenchmark] 日志（一条 SUMMARY，再每行一条 "[NetBenchmark] | ..."），测完弹对话框。
    /// </summary>
    public sealed class NetBenchmark : MonoBehaviour
    {
        public const string ActionLabel = "Net Benchmark";
        public const string RunArgument = "-runNetBenchmark";

        const int OpsPerFrame = 1000;
        const int CodecFrames = 5;
        const int BaselineFrames = 60;
        const int RoundTrips = 300;
        const int ProbeArrays = 100;
        const int ProbeArrayBytes = 1000;
        static readonly string[] OkButton = { "OK" };
        static bool _running;

        GameConnection _connection;
        ProfilerRecorder _alloc;

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            _running = false;
            // 走 Contracts 的动作注册表，不引用 JunoFramework.Dev：本程序集是可选的测试程序集（3b-B）。
            DevActionRegistry.RegisterAction(DevGroups.Benchmarks, ActionLabel, "Message allocations and round trips (needs the dev server).", Run);
            if (SmokeTestRunner.HasArgument(RunArgument)) Run();
        }

        public static void Run()
        {
            if (_running) return;
            _running = true;
            var go = new GameObject("NetBenchmark");
            DontDestroyOnLoad(go);
            go.AddComponent<NetBenchmark>();
        }

        void Update() => _connection?.Tick();

        async void Start()
        {
            var summary = new StringBuilder();
            _alloc = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame", 600);
            try
            {
#if UNITY_EDITOR
                Application.runInBackground = true;
#endif
                await UniTask.WaitUntil(() => Services.IsReady && !Services.Scenes.IsLoading && !string.IsNullOrEmpty(Services.Scenes.CurrentSceneKey),
                    cancellationToken: destroyCancellationToken);
                // 不写 perf HUD 状态：它只在 JunoFramework.Dev 里，本程序集不引用那个程序集（3b-B）。
                summary.AppendLine($"Platform {Application.platform}, {SystemInfo.deviceModel}, {(IsIl2Cpp ? "IL2CPP" : "Mono")}; " +
                                   $"counter {(_alloc.Valid ? "GC Allocated In Frame" : "NOT AVAILABLE")}");

                double baseline = await FrameAverage(BaselineFrames);
                summary.AppendLine($"empty frame: {baseline:F0} B on average ({BaselineFrames} frames)");

                // ---- 0. 计数算不算别的线程上的分配（正面对照：收发大多在线程池上）----
                double onMain = await AllocProbe(false, baseline);
#if UNITY_WEBGL && !UNITY_EDITOR
                summary.AppendLine($"counter check: {ProbeArrays * ProbeArrayBytes / 1024.0:F1} KB on the main thread reads {onMain / 1024:F1} KB (WebGL has no thread pool)");
#else
                double onPool = await AllocProbe(true, baseline);
                summary.AppendLine($"counter check: {ProbeArrays * ProbeArrayBytes / 1024.0:F1} KB on the main thread reads {onMain / 1024:F1} KB, on a thread-pool thread {onPool / 1024:F1} KB " +
                                   (onPool > ProbeArrays * ProbeArrayBytes / 2.0 ? "(thread-pool allocations are counted)" : "(THREAD-POOL ALLOCATIONS ARE NOT COUNTED: the round trips below miss the socket threads)"));
#endif

                // ---- 1. 打包、拆包 ----
                var registry = ProtocolFiles.Registry;
                // 只用框架协议的消息：Growth/DailyReward 等游戏协议会被按 docs/modules/modularity-and-build.md 的「模块与产品」删掉，框架测试不能依赖它们。
                var samples = new (string name, IMessage message)[]
                {
                    ("DevCommand echo", new DevCommand { Name = "echo", Args = { "benchmark" } }),
                };
                foreach (var (name, message) in samples)
                {
                    byte[] bytes = Envelope.Encode(registry, 1, message);
                    double encode = await PerOp(() => Envelope.Encode(registry, 1, message), baseline);
                    double decode = await PerOp(() => Envelope.TryDecode(registry, bytes, out _, out _, out _, out _), baseline);
                    summary.AppendLine($"{name} ({bytes.Length} bytes): encode {encode:F0} B, decode {decode:F0} B per message");
                }

                // ---- 2. 一来一回 ----
                await RoundTripsAsync(baseline, summary);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                summary.AppendLine($"FAILED: {e}");
                Debug.LogError($"[NetBenchmark] failed: {e}");
            }
            finally
            {
                _running = false;
                _alloc.Dispose();
                if (_connection != null)
                {
                    _connection.Close();
                    _connection.Dispose();
                    _connection = null;
                }
            }

            string text = summary.ToString().TrimEnd();
            Debug.Log("[NetBenchmark] SUMMARY\n" + text);
            foreach (string line in text.Split('\n')) Debug.Log("[NetBenchmark] | " + line.TrimEnd());
            // 面板对话框经 Contracts 装好的接口弹；没有装（例如只跑命令行）就不弹，日志里已经有结果。
            var dialog = DevActionRegistry.Dialog;
            if (dialog != null) await dialog.ShowPanelDialogAsync(ActionLabel, text, OkButton);
            if (this != null) Destroy(gameObject);
        }

        /// <summary>自己建一条连接，发 echo 开发指令、等回复，RoundTrips 次，记每一来一回客户端分配多少字节（减去空帧）和用时。</summary>
        async UniTask RoundTripsAsync(double baseline, StringBuilder summary)
        {
            var settings = ConnectionSettings.FromSystemSettings(SystemSettings.Current);
            _connection = new GameConnection(settings, new EventBus("NetBenchmark"), log: (type, text) => Debug.Log($"[NetBenchmark] (connection log, {type}) {text}"));
            int replies = 0;
            try
            {
                using (_connection.On<DevCommandReply>((reply, id) => replies++))
                {
                    _connection.Send(new DevCommand { Name = "echo", Args = { "warm-up" } });
                    float deadline = Time.realtimeSinceStartup + 15f;
                    while (replies < 1 && Time.realtimeSinceStartup < deadline) await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                    if (replies < 1) throw new InvalidOperationException($"no echo from the game server within 15 s ({_connection.Url}, {_connection.LastError})");

                    for (int i = 0; i < 20; i++) // 热身：第一次发某种消息时的一次性分配（缓存、JIT）不算
                    {
                        int before = replies;
                        _connection.Send(new DevCommand { Name = "echo", Args = { "warm-up" } });
                        deadline = Time.realtimeSinceStartup + ReplyTimeoutSeconds;
                        while (replies == before)
                        {
                            if (Time.realtimeSinceStartup > deadline) throw NoReply();
                            await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                        }
                    }

                    await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                    var frames = new List<long>();
                    var times = new List<double>();
                    for (int i = 0; i < RoundTrips; i++)
                    {
                        int before = replies;
                        var watch = Stopwatch.StartNew();
                        _connection.Send(new DevCommand { Name = "echo", Args = { "benchmark" } });
                        deadline = Time.realtimeSinceStartup + ReplyTimeoutSeconds;
                        while (replies == before)
                        {
                            if (Time.realtimeSinceStartup > deadline) throw NoReply();
                            await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                            frames.Add(LastFrame());
                        }
                        times.Add(watch.Elapsed.TotalMilliseconds);
                    }
                    await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                    frames.Add(LastFrame());
                    double total = 0;
                    foreach (long f in frames) total += f;
                    double perTrip = (total - baseline * frames.Count) / RoundTrips;
                    times.Sort();
                    summary.AppendLine($"echo round trip: {perTrip:F0} B allocated per round trip on the client " +
                                       $"({RoundTrips} round trips over {frames.Count} frames, empty-frame average subtracted); " +
                                       $"time median {times[times.Count / 2]:F1} ms, min {times[0]:F1} ms, max {times[times.Count - 1]:F1} ms");
                }
            }
            finally
            {
                _connection.Close();
                _connection.Dispose();
                _connection = null;
            }
        }

        /// <summary>正面对照：这一帧在主线程（或线程池上，主线程等它做完）分配 ProbeArrays 个 ProbeArrayBytes 字节的数组，计数读到多少（减去空帧）。</summary>
        async UniTask<double> AllocProbe(bool onThreadPool, double baseline)
        {
            await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
            GC.KeepAlive(onThreadPool ? Task.Run(AllocateProbe).Result : AllocateProbe());
            await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
            return LastFrame() - baseline;
        }

        static object[] AllocateProbe()
        {
            var keep = new object[ProbeArrays];
            for (int i = 0; i < ProbeArrays; i++) keep[i] = new byte[ProbeArrayBytes];
            return keep;
        }

        // 第一次之后每一来一回最多等多久（服务器中途停了、连接放弃重连时不要一直等）。
        const float ReplyTimeoutSeconds = 10f;

        Exception NoReply() => new InvalidOperationException($"no echo from the game server within {ReplyTimeoutSeconds} s ({_connection.State}, {_connection.LastError})");

        /// <summary>上一帧分配的字节数（计数用不了时是 0）。</summary>
        long LastFrame() => _alloc.Valid ? _alloc.LastValue : 0;

        /// <summary>接下来 frames 帧（不做别的事）平均每帧分配多少字节。</summary>
        async UniTask<double> FrameAverage(int frames)
        {
            await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
            long total = 0;
            for (int i = 0; i < frames; i++)
            {
                await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                total += LastFrame();
            }
            return total / (double)frames;
        }

        /// <summary>一帧里做 OpsPerFrame 次，连做 CodecFrames 帧（之前先热身一帧），每次平均分配多少字节（减去空帧）。</summary>
        async UniTask<double> PerOp(Action op, double baseline)
        {
            for (int i = 0; i < OpsPerFrame; i++) op(); // 热身
            await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
            double total = 0;
            for (int f = 0; f < CodecFrames; f++)
            {
                for (int i = 0; i < OpsPerFrame; i++) op();
                await UniTask.Yield(PlayerLoopTiming.Update, destroyCancellationToken);
                total += LastFrame() - baseline;
            }
            return total / (CodecFrames * (double)OpsPerFrame);
        }

        static bool IsIl2Cpp =>
#if ENABLE_IL2CPP
            true;
#else
            false;
#endif
    }
}
