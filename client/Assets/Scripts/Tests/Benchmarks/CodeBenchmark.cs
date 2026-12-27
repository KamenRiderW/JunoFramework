using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Dev;
using JunoFramework.Game;
using JunoFramework.Game.HotUpdate;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 测量工具：量热更代码比随包代码慢多少，同一段代码两边各跑几遍取中位数。
    /// 两边的代码是随包的 JunoFramework.Dev.CodeBenchmarkAot、热更的 CodeTestGenerics。
    /// IL2CPP 平台上热更代码是 HybridCLR 解释执行的；Editor、Windows（Mono）上两边都是即时编译，应该一样快。开发包、Editor 里能用。
    /// 触发：开发者面板 "Code Benchmark"、命令行参数 -runCodeBenchmark（安卓：am start ... -e unity "-runCodeBenchmark"）、WebGL 网址参数 ?runCodeBenchmark。
    /// 结果打 [CodeBenchmark] 日志（一条 SUMMARY，再每行一条 "[CodeBenchmark] | ..."），测完弹对话框。
    /// </summary>
    public sealed class CodeBenchmark : MonoBehaviour
    {
        public const string ActionLabel = "Code Benchmark";
        public const string RunArgument = "-runCodeBenchmark";

        const int ArithmeticN = 2_000_000;
        const int ObjectsN = 200_000;
        const int Runs = 5;
        static readonly string[] OkButton = { "OK" };
        static bool _running;

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            _running = false;
            DevOverlay.RegisterAction(DevGroups.Benchmarks, ActionLabel, "The same code built in vs hot-updated.", Run);
            if (SmokeTestRunner.HasArgument(RunArgument)) Run();
        }

        public static void Run()
        {
            if (_running) return;
            _running = true;
            var go = new GameObject("CodeBenchmark");
            DontDestroyOnLoad(go);
            go.AddComponent<CodeBenchmark>();
        }

        async void Start()
        {
            var summary = new StringBuilder();
            var ct = destroyCancellationToken;
            try
            {
#if UNITY_EDITOR
                Application.runInBackground = true;
#endif
                await UniTask.WaitUntil(() => Services.IsReady && !Services.Scenes.IsLoading && !string.IsNullOrEmpty(Services.Scenes.CurrentSceneKey), cancellationToken: ct);
                summary.AppendLine($"Platform {Application.platform}, {SystemInfo.deviceModel}, {PerfHud.ReportTag}, {(IsIl2Cpp ? "IL2CPP" : "Mono")}; code: {CodeLoader.Source}");
                summary.AppendLine(await Compare("arithmetic", CodeBenchmarkAot.Arithmetic, CodeTestGenerics.Arithmetic, ArithmeticN, ct));
                summary.AppendLine(await Compare("objects", CodeBenchmarkAot.Objects, CodeTestGenerics.Objects, ObjectsN, ct));
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                summary.AppendLine($"FAILED: {e}");
                Debug.LogError($"[CodeBenchmark] failed: {e}");
            }
            finally
            {
                _running = false;
            }

            string text = summary.ToString().TrimEnd();
            Debug.Log("[CodeBenchmark] SUMMARY\n" + text);
            foreach (string line in text.Split('\n')) Debug.Log("[CodeBenchmark] | " + line.TrimEnd());
            await DevOverlay.ShowDialogAsync(ActionLabel, text, OkButton, 0);
            if (this != null) Destroy(gameObject);
        }

        static async UniTask<string> Compare(string name, Func<int, long> aot, Func<int, long> hot, int n, CancellationToken ct)
        {
            var (aotMs, aotResult) = await Median(aot, n, ct);
            var (hotMs, hotResult) = await Median(hot, n, ct);
            string same = aotResult == hotResult ? "same result" : $"RESULTS DIFFER ({aotResult} vs {hotResult})";
            return $"{name} (n = {n}): built in {aotMs:F2} ms, hot {hotMs:F2} ms, hot / built in = {hotMs / Math.Max(aotMs, 0.001):F1}x; {same} " +
                   $"(median of {Runs} runs after a warm-up)";
        }

        /// <summary>热身一次后跑 Runs 次取中位数；每次之间让一帧（解释执行可能一次就要几百毫秒，别把主线程连着卡住）。</summary>
        static async UniTask<(double Ms, long Result)> Median(Func<int, long> work, int n, CancellationToken ct)
        {
            long result = work(n);
            var times = new List<double>();
            for (int i = 0; i < Runs; i++)
            {
                await UniTask.Yield(PlayerLoopTiming.Update, ct);
                var watch = Stopwatch.StartNew();
                result = work(n);
                times.Add(watch.Elapsed.TotalMilliseconds);
            }
            times.Sort();
            return (times[times.Count / 2], result);
        }

        static bool IsIl2Cpp =>
#if ENABLE_IL2CPP
            true;
#else
            false;
#endif
    }
}
