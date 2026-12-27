using System;
using System.Collections.Generic;
using System.Text;
using Cysharp.Threading.Tasks;
using JunoFramework.Game;
using JunoFramework.Dev;
using JunoFramework.Game.HotUpdate;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 测量工具：把帧率依次设成 30、60、120，量实际帧率和帧间隔稳不稳。
    /// 依次把 GameTime 的帧率设成 30、60、120，每档先等 WarmupSeconds 秒，再测 MeasureSeconds 秒的
    /// 实际帧率、帧间隔的中位数和波动（标准差、偏离中位数超过 25% 的帧所占比例），最后还原设置。触发：开发者面板 "Frame Rate Benchmark"、
    /// 命令行参数 -runFrameRateBenchmark（安卓：am start ... -e unity "-runFrameRateBenchmark"）、WebGL 网址参数 ?runFrameRateBenchmark。
    /// 结果打 [FrameRateBenchmark] 日志（一条 SUMMARY，再每行一条 "[FrameRateBenchmark] | ..."），开发者模式下弹对话框。只在 Editor 和开发包里有。
    /// 在哪个场景跑都行；窗口要在前台（WebGL 页面在后台时浏览器会停住）。
    /// </summary>
    public sealed class FrameRateBenchmark : MonoBehaviour
    {
        public const string ActionLabel = "Frame Rate Benchmark";
        public const string RunArgument = "-runFrameRateBenchmark";

        const float WarmupSeconds = 1.5f;
        const float MeasureSeconds = 4f;
        static readonly int[] Rates = { 30, 60, 120 };
        static readonly string[] OkButton = { "OK" };
        static bool _running;

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            _running = false;
            DevOverlay.RegisterAction(DevGroups.Benchmarks, ActionLabel, "Actual frame rate at 30 / 60 / 120.", Run);
            if (SmokeTestRunner.HasArgument(RunArgument)) Run();
        }

        public static void Run()
        {
            if (_running) return;
            _running = true;
            var go = new GameObject("FrameRateBenchmark");
            DontDestroyOnLoad(go);
            go.AddComponent<FrameRateBenchmark>();
        }

        async void Start()
        {
            var summary = new StringBuilder();
            int setting = GameTime.TargetFrameRate;
            try
            {
                // 启动时加载的那几秒不测；WebGL 要等刷新率量出来。
                await UniTask.WaitUntil(() => Services.IsReady && !Services.Scenes.IsLoading && Services.Scenes.CurrentEntry != null,
                    cancellationToken: destroyCancellationToken);
                float deadline = Time.realtimeSinceStartup + 10f;
                await UniTask.WaitUntil(() => GameTime.DisplayRefreshRate > 0f || Time.realtimeSinceStartup > deadline, cancellationToken: destroyCancellationToken);

                summary.AppendLine($"Platform {Application.platform}, {SystemInfo.deviceModel}, {PerfHud.ReportTag}, {SystemInfo.graphicsDeviceType}, {Screen.width}x{Screen.height}, " +
                                   $"display {GameTime.DisplayRefreshRate:F0} Hz{(GameTime.IsNativeMobile ? " (highest supported)" : "")}; " +
                                   $"warmup {WarmupSeconds} s, measure {MeasureSeconds} s per rate");
                foreach (int fps in Rates)
                {
                    GameTime.SetTargetFrameRate(fps);
                    var plan = GameTime.PlanFrameRate(fps, GameTime.DisplayRefreshRate, GameTime.IsNativeMobile);
                    await Wait(WarmupSeconds);
                    var intervals = await MeasureAsync(MeasureSeconds);
                    summary.AppendLine($"target {fps}: {plan}, expected <= {GameTime.EffectiveFrameRate} fps; {Describe(intervals)}");
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                summary.AppendLine($"FAILED: {e}");
                Debug.LogError($"[FrameRateBenchmark] failed: {e}");
            }
            finally
            {
                GameTime.SetTargetFrameRate(setting);
                _running = false;
            }

            string text = summary.ToString();
            Debug.Log($"[FrameRateBenchmark] SUMMARY\n{text}");
            foreach (var line in text.Split('\n'))
                if (line.Trim().Length > 0) Debug.Log($"[FrameRateBenchmark] | {line.TrimEnd()}");
            await DevOverlay.ShowDialogAsync(ActionLabel, text, OkButton, 0);
            Destroy(gameObject);
        }

        async UniTask Wait(float seconds)
        {
            float end = Time.realtimeSinceStartup + seconds;
            while (Time.realtimeSinceStartup < end) await UniTask.NextFrame(destroyCancellationToken);
        }

        async UniTask<List<float>> MeasureAsync(float seconds)
        {
            var intervals = new List<float>();
            float end = Time.realtimeSinceStartup + seconds;
            float last = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup < end)
            {
                await UniTask.NextFrame(destroyCancellationToken);
                float now = Time.realtimeSinceStartup;
                intervals.Add(now - last);
                last = now;
            }
            return intervals;
        }

        static string Describe(List<float> intervals)
        {
            if (intervals.Count == 0) return "no frames";
            float total = 0f;
            foreach (var t in intervals) total += t;
            float mean = total / intervals.Count;
            var sorted = new List<float>(intervals);
            sorted.Sort();
            float median = sorted[sorted.Count / 2];
            double sq = 0;
            int off = 0;
            foreach (var t in intervals)
            {
                sq += (t - mean) * (t - mean);
                if (Mathf.Abs(t - median) > 0.25f * median) off++;
            }
            float std = (float)Math.Sqrt(sq / intervals.Count);
            return $"measured {intervals.Count / total:F1} fps, interval median {median * 1000f:F2} ms, std {std * 1000f:F2} ms, " +
                   $"{100f * off / intervals.Count:F1}% frames off the median by >25%";
        }
    }
}
