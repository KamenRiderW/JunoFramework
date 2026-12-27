#if JUNOFRAMEWORK_OFFLINE || UNITY_EDITOR || DEVELOPMENT_BUILD
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Game.Native;
using JunoFramework.Game.Tables;
using UnityEngine;

namespace JunoFramework.Game.Hot
{
    /// <summary>
    /// 离线包的自检探针：确认这次运行什么都没建、表读出来了（3a-3a，plan §9.5）。
    /// 离线包应该“什么都不建”——不发布 GameServices、不建连接、不用原生 SDK、不建游戏层服务（M29/M30）。
    /// 这个文件在离线构建、Editor 和开发包里编译（联网正式包里没有）：离线入口和 -offlineSelfCheck 用它；
    /// 开发包的 OfflineSmokeTest 用同一套检查做正向对照（联网包必须全红，证明探针能发现违规）。
    /// 用法：本地测试包（BuildLocalRelease）的 -offlineSelfCheck 在 OfflineGameEntry.StartAsync 读表之后调；开发包的专项测试见 3a-3c。
    /// 只读状态，不改任何东西；全部通过返回 true，有问题打 [Offline] 错误日志并返回 false。
    /// 正式包的普通日志在编译时去掉，所以 -offlineSelfCheck 的结果只看退出码（0 成功、1 失败）。
    /// 游戏层服务（GameplayServices）在另一个程序集，热更代码引用不到它，用反射查 IsReady（找不到类型时跳过这一项）。
    /// </summary>
    public static class OfflineDiagnostics
    {
        const string Tag = "[Offline]";
        const string PublishedLog = "[Boot] Game services published";

        /// <summary>跑一遍离线自检：没有发布服务、没有连接/登录 SDK/广告/玩家数据、原生 SDK 没初始化、游戏层服务没建、表读出来了。返回是否全部通过。</summary>
        public static bool Run()
        {
            var problems = CollectProblems(out bool gameplayProbeSkipped);

            if (problems.Count == 0)
            {
                string version = GameTables.DataVersion.Length > 0 ? GameTables.DataVersion : "no data version";
                GameLog.Info($"{Tag} Self check OK: no GameServices / connection / login SDK / ads / player data; " +
                             $"GameplayServices not created; tables loaded ({version}).");
                if (gameplayProbeSkipped) GameLog.Info($"{Tag} GameplayServices type not found; that probe was skipped.");
                return true;
            }

            GameLog.Error($"{Tag} Self check found {problems.Count} problem(s):\n- {string.Join("\n- ", problems)}");
            return false;
        }

        /// <summary>
        /// 收集所有问题（自检和开发包的 OfflineSmokeTest 共用）；空列表表示全部通过。
        /// 问题文字是探针的契约：OfflineSmokeTest 在联网包上逐条核对它们都出现。
        /// </summary>
        public static List<string> CollectProblems() => CollectProblems(out _);

        static List<string> CollectProblems(out bool gameplayProbeSkipped)
        {
            var problems = new List<string>();
            if (GameServices.IsPublished) problems.Add("GameServices.IsPublished is true");

            var set = GameServices.CurrentSet;
            if (set.Login != null) problems.Add("the login service was created");
            if (set.LoginSdk != null) problems.Add("the login SDK was created");
            if (set.Ads != null) problems.Add("the ad service was created");
            if (set.Net != null) problems.Add("the game connection was created");
            if (set.PlayerData != null) problems.Add("the player data feed was created");

            if (NativeSdk.LoginInitialized) problems.Add("NativeSdk.Login was initialized");
            if (NativeSdk.AdsInitialized) problems.Add("NativeSdk.Ads was initialized");

            if (GameObject.Find("[GameConnection]") != null) problems.Add("the [GameConnection] object exists");
            if (ConnectionRunnerExists()) problems.Add("a GameConnectionRunner exists");

            bool? gameplayReady = GameplayServicesReady();
            gameplayProbeSkipped = gameplayReady == null;
            if (gameplayReady == true) problems.Add("GameplayServices.IsReady is true");

            // [Boot] Game services published 只在联网入口（GameEntry）发布服务后打；离线包不该出现。
            // 读的是本次运行的 Player.log（Application.consoleLogPath），不依赖静态标记，正式包里也能查。
            LogProbe published = PublishedLogSeen(out string logError);
            if (published == LogProbe.Seen) problems.Add($"the '{PublishedLog}' log line was seen");
            else if (published == LogProbe.Unreadable)
                problems.Add($"could not read the player log to check for '{PublishedLog}': {logError}");

            if (!GameTables.IsLoaded) problems.Add("GameTables is not loaded");
            if (GameTables.LastErrors.Count > 0)
                problems.Add($"{GameTables.LastErrors.Count} table problem(s): {string.Join(" | ", GameTables.LastErrors)}");

            return problems;
        }

        enum LogProbe
        {
            NotSeen,
            Seen,
            Unreadable,
        }

        /// <summary>本次运行的日志里有没有 [Boot] Game services published。日志被别的进程占着时用共享读打开。</summary>
        static LogProbe PublishedLogSeen(out string error)
        {
            error = null;
            try
            {
                string path = Application.consoleLogPath;
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                {
                    error = string.IsNullOrEmpty(path) ? "Application.consoleLogPath is empty" : $"{path} does not exist";
                    return LogProbe.Unreadable;
                }
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd().IndexOf(PublishedLog, StringComparison.Ordinal) >= 0 ? LogProbe.Seen : LogProbe.NotSeen;
            }
            catch (Exception e)
            {
                error = e.Message;
                return LogProbe.Unreadable;
            }
        }

        /// <summary>
        /// 连接运行器（可选模块 game-net 的程序集）在不在场景里：Game.Hot 不引用 Net 程序集，用反射查；
        /// 模块关掉、类型不在这个构建里时跳过（返回 false）。
        /// </summary>
        static bool ConnectionRunnerExists()
        {
            try
            {
                var type = Type.GetType("JunoFramework.Game.Net.GameConnectionRunner, JunoFramework.Game.Net");
                return type != null && UnityEngine.Object.FindObjectOfType(type) != null;
            }
            catch (Exception e)
            {
                GameLog.Warn($"{Tag} Could not look for GameConnectionRunner: {e.Message}");
                return false;
            }
        }

        /// <summary>游戏层服务的 IsReady（另一个程序集，用反射）；类型不在这个构建里时返回 null。</summary>
        static bool? GameplayServicesReady()
        {
            try
            {
                var type = Type.GetType("JunoFramework.Gameplay.Service.GameplayServices, JunoFramework.Gameplay.Service");
                var property = type?.GetProperty("IsReady", BindingFlags.Public | BindingFlags.Static);
                return property != null ? (bool)property.GetValue(null) : (bool?)null;
            }
            catch (Exception e)
            {
                GameLog.Warn($"{Tag} Could not read GameplayServices.IsReady: {e.Message}");
                return null;
            }
        }
    }
}
#endif
