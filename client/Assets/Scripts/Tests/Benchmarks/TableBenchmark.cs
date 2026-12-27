using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using Cysharp.Threading.Tasks;
using JunoFramework.Dev;
using JunoFramework.Game;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Tables;
using JunoFramework.Generated;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 测量工具：量把表格数据建成整套表要多久、留在内存里占多少。
    /// 等表格读好以后，把每张表的数据再读进内存，用 GameTables.Build 建整套表（先热身一次，再测 Runs 次，取中位数和最小值），
    /// 记下每张表的大小、行数，建一套表留在内存里的托管内存（留 8 套、完整回收前后之差除以 8）。启动时读表的实际用时在 "[Table] Loaded …" 那条日志里。
    /// 触发：开发者面板 "Table Benchmark"、命令行参数 -runTableBenchmark（安卓：am start ... -e unity "-runTableBenchmark"）、WebGL 网址参数 ?runTableBenchmark。
    /// 结果打 [TableBenchmark] 日志（一条 SUMMARY，再每行一条 "[TableBenchmark] | ..."），测完弹对话框。只在 Editor 和开发包里有。
    /// 量大表的做法（第 16 项量 1 万行用的）：临时加一张合成的表、转换、出包测，测完删掉再转换（docs/modules/testing-and-dev-tools.md）。
    /// </summary>
    public sealed class TableBenchmark : MonoBehaviour
    {
        public const string ActionLabel = "Table Benchmark";
        public const string RunArgument = "-runTableBenchmark";

        const int Runs = 5;
        static readonly string[] OkButton = { "OK" };
        static bool _running;

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            _running = false;
            DevOverlay.RegisterAction(DevGroups.Benchmarks, ActionLabel, "Table parse time and memory.", Run);
            if (SmokeTestRunner.HasArgument(RunArgument)) Run();
        }

        public static void Run()
        {
            if (_running) return;
            _running = true;
            var go = new GameObject("TableBenchmark");
            DontDestroyOnLoad(go);
            go.AddComponent<TableBenchmark>();
        }

        async void Start()
        {
            var summary = new StringBuilder();
            try
            {
                await UniTask.WaitUntil(() => GameTables.IsLoaded && Services.IsReady && !Services.Scenes.IsLoading, cancellationToken: destroyCancellationToken);
                var bytes = new Dictionary<string, byte[]>();
                using (var scope = Services.Assets.CreateScope("TableBenchmark"))
                    foreach (var schema in GameTables.Schemas)
                        bytes[schema.File] = (await scope.LoadAsync<TextAsset>(schema.Key, destroyCancellationToken)).bytes;

                summary.AppendLine($"Platform {Application.platform}, {SystemInfo.deviceModel}, {PerfHud.ReportTag}, {(IsIl2Cpp ? "IL2CPP" : "Mono")}; " +
                                   $"{GameTables.Schemas.Count} table(s), {bytes.Values.Sum(b => b.Length)} bytes");
                var errors = new List<string>();
                var warmup = GameTables.Build(file => bytes[file], errors);
                foreach (var schema in GameTables.Schemas)
                    summary.AppendLine($"{schema.FullName}: {schema.CountRows(warmup)} row(s), {bytes[schema.File].Length} bytes");
                if (errors.Count > 0) summary.AppendLine("Errors: " + string.Join("; ", errors));
                warmup = null; // async 方法里的局部变量是状态机的字段：不清掉会一直留着，算进下面量的内存

                var times = new List<double>();
                for (int i = 0; i < Runs; i++)
                {
                    var watch = Stopwatch.StartNew();
                    GameTables.Build(file => bytes[file], null);
                    watch.Stop();
                    times.Add(watch.Elapsed.TotalMilliseconds);
                    await UniTask.Yield(destroyCancellationToken);
                }
                times.Sort();
                summary.AppendLine($"build all tables: median {times[times.Count / 2]:F2} ms, min {times[0]:F2} ms, max {times[times.Count - 1]:F2} ms ({Runs} runs after a warm-up)");

                // 托管内存：一套表的小对象太少时 Mono 的已用大小量不准（Editor 里实测 1 万个字符串只多了 0–132 KB，10 万个才对得上），
                // 所以留 KeepSets 套表在内存里，前后都完整回收几次，差值除以套数。
                long before = Settle();
                var kept = new List<ConfigTables>();
                for (int i = 0; i < KeepSets; i++) kept.Add(GameTables.Build(file => bytes[file], null));
                long after = Settle();
                summary.AppendLine($"managed memory kept by one set of tables: {(after - before) / (double)KeepSets / 1024.0:F0} KB " +
                                   $"(Profiler.GetMonoUsedSizeLong, {KeepSets} sets kept, after full collections)");
                GC.KeepAlive(kept);
                GC.KeepAlive(bytes);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                summary.AppendLine($"FAILED: {e}");
                Debug.LogError($"[TableBenchmark] failed: {e}");
            }
            finally
            {
                _running = false;
            }

            string text = summary.ToString().TrimEnd();
            Debug.Log("[TableBenchmark] SUMMARY\n" + text);
            foreach (string line in text.Split('\n')) Debug.Log("[TableBenchmark] | " + line.TrimEnd());
            await DevOverlay.ShowDialogAsync(ActionLabel, text, OkButton, 0);
            if (this != null) Destroy(gameObject);
        }

        const int KeepSets = 8;

        static long Settle()
        {
            for (int i = 0; i < 4; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            return UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong();
        }

        static bool IsIl2Cpp =>
#if ENABLE_IL2CPP
            true;
#else
            false;
#endif
    }
}
