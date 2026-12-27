#if JUNOFRAMEWORK_OFFLINE
using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Tables;
using UnityEngine;

namespace JunoFramework.Game.Hot
{
    /// <summary>
    /// 离线包的入口：只在 JUNOFRAMEWORK_OFFLINE 构建里编译，替代联网的 GameEntry。
    /// CodeLoader 仍然只找到这一个实现（3a-3a，plan §9.5）。
    /// 离线没有服务器、没有登录、没有广告、没有热更：这里不建连接/登录 SDK/广告/PlayerDataFeed，也不发布 GameServices（发布由联网入口负责）。
    /// 启动时直接把表读出来（联网入口是挂到第一次进场景、下载阶段一起读），再跑 OfflineDiagnostics 自检；
    /// 命令行带 -offlineSelfCheck（本地测试包/正式包）时按自检结果退出，成功 0、失败 1，给构建流水线用。
    /// 随包代码的 SceneFlow 要置 MainAvailable = false：离线没有通用主场景，玩法场景的返回走自己的重载（TargetPracticeEntry）。
    /// </summary>
    public sealed class OfflineGameEntry : IGameEntry
    {
        const string Tag = "[Boot]";
        const string SelfCheckArgument = "-offlineSelfCheck";

        public async UniTask StartAsync(CancellationToken ct)
        {
            // 先关掉通用主场景：这之后任何地方调 SceneFlow.ReturnToMainAsync 都不会去加载 Scene/Main。
            SceneFlow.MainAvailable = false;

            if (!HasSelfCheckArgument())
            {
                await LoadAndCheckAsync(ct);
                return;
            }

            // 自检模式：读表/探针抛异常也要记失败并退出 1，不能落回 Bootstrap.Fail 只停在失败界面。
            int exitCode = 1;
            try
            {
                exitCode = await LoadAndCheckAsync(ct) ? 0 : 1;
            }
            catch (Exception e)
            {
                GameLog.Error($"{Tag} -offlineSelfCheck failed: {e}");
            }
            GameLog.Info($"{Tag} -offlineSelfCheck: quitting with exit code {exitCode}.");
            Application.Quit(exitCode);
        }

        /// <summary>读表 + 离线探针；返回探针是否全部通过。自检路径的异常由调用方兜底。</summary>
        static async UniTask<bool> LoadAndCheckAsync(CancellationToken ct)
        {
            await GameTables.EnsureLoadedAsync(Services.Assets, ct);
            bool ok = OfflineDiagnostics.Run();
            GameLog.Info($"{Tag} Offline entry: GameServices not published (tables loaded: {GameTables.IsLoaded}; self check: {(ok ? "OK" : "FAILED")}).");
            return ok;
        }

        /// <summary>命令行里有没有 -offlineSelfCheck（正式包没有 DevArguments，直接读进程参数）。</summary>
        static bool HasSelfCheckArgument()
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
                if (string.Equals(args[i], SelfCheckArgument, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
    }
}
#endif
