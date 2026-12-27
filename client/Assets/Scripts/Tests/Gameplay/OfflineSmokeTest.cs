using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using JunoFramework.Game;
using JunoFramework.Game.Hot;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Tables;
using JunoFramework.Generated;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 离线 L1 探针的在包入口（3a-3c）：命令行带 -offlineSmokeTest 时，等启动完成后跑 OfflineDiagnostics。
    /// 离线包要求一个问题都没有；联网包（正向对照）要求每个探针都变红，逐条证明探针能发现违规。
    /// 为什么不做成冒烟组：这组只在带参数时跑，不登记进 TestSuiteRegistry，不改变冒烟测试的组数和计数（A11 基线）；
    /// 它也只读启动后的状态，不切场景、不建服务。
    /// 结果看 [OfflineSmokeTest] 日志，退出码 0 = 符合预期、1 = 不符合/超时。
    /// </summary>
    public static class OfflineSmokeTest
    {
        const string Tag = "[OfflineSmokeTest]";
        const string Argument = "-offlineSmokeTest";
        const int TimeoutSeconds = 120;
        const int StartupPollMilliseconds = 200;
        const int LogFlushMilliseconds = 1000;

        /// <summary>
        /// 联网包发布 GameServices 后，这些探针必须全部变红；文字和 OfflineDiagnostics 里的一致。
        /// 少了任何一条都说明那个探针发现不了违规（探针自身失效）。
        /// </summary>
        static readonly string[] ExpectedOnlineProblems =
        {
            "GameServices.IsPublished is true",
            "the login service was created",
            "the login SDK was created",
            "the ad service was created",
            "the game connection was created",
            "the player data feed was created",
            "NativeSdk.Login was initialized",
            "NativeSdk.Ads was initialized",
            "the [GameConnection] object exists",
            "a GameConnectionRunner exists",
            "GameplayServices.IsReady is true",
            "the '[Boot] Game services published' log line was seen",
        };

        /// <summary>在线正向对照必须恰好这么多条、且不重复；增删探针时同步改这里。</summary>
        const int ExpectedOnlineProbeCount = 12;

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            if (!HasArgument(Argument)) return;
            RunAsync().Forget();
        }

        static async UniTaskVoid RunAsync()
        {
            int exitCode = 1;
            try
            {
                exitCode = await CheckAsync();
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: unexpected exception {e}");
            }
            Debug.Log($"{Tag} quitting with exit code {exitCode}.");
            Application.Quit(exitCode);
        }

        static async UniTask<int> CheckAsync()
        {
            bool offline = IsOfflineBuild();
            Debug.Log($"{Tag} Build: {(offline ? "offline" : "online")}; waiting for startup (tables loaded and, online, GameServices published)...");

            float deadline = Time.realtimeSinceStartup + TimeoutSeconds;
            while (Time.realtimeSinceStartup < deadline)
            {
                bool ready = GameTables.IsLoaded && (offline || GameServices.IsPublished);
                if (ready) break;
                await UniTask.Delay(StartupPollMilliseconds);
            }

            if (!GameTables.IsLoaded || (!offline && !GameServices.IsPublished))
            {
                Debug.LogError($"{Tag} FAIL: timed out after {TimeoutSeconds}s waiting for startup " +
                               $"(tables loaded: {GameTables.IsLoaded}, GameServices published: {GameServices.IsPublished}).");
                return 1;
            }

            // 给 Unity 把日志写到 Player.log 一点时间：[Boot] Game services published 这一项是从日志读的。
            await UniTask.Delay(LogFlushMilliseconds);

            var problems = OfflineDiagnostics.CollectProblems();
            if (offline)
            {
                string firstScene = Bootstrap.EnteredFirstSceneKey;
                if (firstScene != AssetKeys.Scene_TargetPractice)
                    problems.Add($"the first scene is '{firstScene}', expected '{AssetKeys.Scene_TargetPractice}'");
            }
            foreach (string problem in problems) Debug.Log($"{Tag} probe problem: {problem}");

            if (offline)
            {
                if (problems.Count == 0)
                {
                    Debug.Log($"{Tag} RESULT offline/GREEN: 0 problems (no GameServices / connection / login SDK / ads / player data / " +
                              $"GameplayServices; no published log; tables loaded).");
                    return 0;
                }
                Debug.LogError($"{Tag} RESULT offline/RED: {problems.Count} problem(s), expected 0.");
                return 1;
            }

            int uniqueExpected = new HashSet<string>(ExpectedOnlineProblems).Count;
            if (ExpectedOnlineProblems.Length != ExpectedOnlineProbeCount || uniqueExpected != ExpectedOnlineProbeCount)
            {
                Debug.LogError($"{Tag} FAIL: expected {ExpectedOnlineProbeCount} unique online probes, " +
                               $"got {ExpectedOnlineProblems.Length} entries / {uniqueExpected} unique.");
                return 1;
            }

            var missing = new List<string>();
            foreach (string expected in ExpectedOnlineProblems)
                if (!problems.Contains(expected)) missing.Add(expected);
            var unexpected = new List<string>();
            foreach (string problem in problems)
                if (Array.IndexOf(ExpectedOnlineProblems, problem) < 0) unexpected.Add(problem);

            if (missing.Count == 0 && unexpected.Count == 0 && problems.Count == ExpectedOnlineProbeCount)
            {
                Debug.Log($"{Tag} RESULT online/RED: {problems.Count}/{ExpectedOnlineProblems.Length} probes red, as expected " +
                          $"(positive control; no table problems).");
                return 0;
            }

            Debug.LogError($"{Tag} RESULT online/UNEXPECTED: {problems.Count} problem(s), {ExpectedOnlineProblems.Length} expected; " +
                           $"missing: {(missing.Count == 0 ? "none" : string.Join(" | ", missing))}; " +
                           $"unexpected: {(unexpected.Count == 0 ? "none" : string.Join(" | ", unexpected))}.");
            return 1;
        }

        static bool IsOfflineBuild()
        {
#if JUNOFRAMEWORK_OFFLINE
            return true;
#else
            return false;
#endif
        }

        static bool HasArgument(string name)
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
    }
}
