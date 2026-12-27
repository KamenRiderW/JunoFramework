using System;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using UnityEngine;

namespace JunoFramework.Game
{
    /// <summary>
    /// 通用场景路由（3a-2 从 GameFlow 拆出来的随包部分）：决定去哪个场景，登录 → 主场景 → 玩法场景，玩法场景结束时回主场景。
    /// 顺序：Boot → 登录场景（Bootstrap 的第一个场景）→ 登录成功后进通用主场景；从主场景进玩法场景，玩法场景结束时回主场景。
    /// 框架规定的场景流程（从游戏层挪进框架），没有游戏内容。可以读 Services，不碰登录 SDK / PlayerSession / GameServices。
    /// 登录生命周期（退出登录、回登录场景、回登录失败的兜底）在热更的 LoginFlow；退出确认在 QuitFlow；GameFlow 是兼容门面。
    /// 仅限主线程。
    /// 切换失败（场景 key 写错、场景内容坏了等）：打 [GameFlow] 错误日志（标签沿用旧名，冒烟预期和文档按它计数），
    /// 开发者模式另外弹详情，返回 false，人留在原场景。下载失败不算切换失败：它在下载阶段由 RemoteContent 提示玩家重试。
    /// </summary>
    public static class SceneFlow
    {
        // 两个场景是框架约定、新项目提供的（FrameworkKeys）；不用生成的 AssetKeys：拷走框架后它按新项目的资源重新生成。
        public const string MainSceneKey = FrameworkKeys.Scene_Main;
        public const string LoginSceneKey = FrameworkKeys.Scene_Login;

        static Func<string, UniTask<bool>> _sceneLoader;

        /// <summary>
        /// 切场景用的动作（测试换成失败/挂起）：参数是场景 key，返回是否切成了。默认真的加载场景并处理异常。
        /// null 表示用默认的。门面 GameFlow.SceneLoader 转发它，热更侧 LoginFlow 直接读它，测试直接替换它。
        /// </summary>
        public static Func<string, UniTask<bool>> SceneLoader
        {
            get => _sceneLoader ?? LoadSceneAsync;
            set => _sceneLoader = value;
        }

        /// <summary>
        /// 这次运行有没有通用主场景（默认 true；在线入口是 true）。离线/L3 由入口置 false（3a-3a）：
        /// ReturnToMainAsync 直接返回 false，不加载 Scene_Main；玩法入口按它决定返回哪个场景。
        /// </summary>
        public static bool MainAvailable { get; set; } = true;

        public static bool IsInMain => Services.IsReady && Services.Scenes.CurrentSceneKey == MainSceneKey;

        // 随包代码的静态状态重置（代码规矩第 8 条）：关掉 Domain Reload 进 Play 时静态字段留着上一次的值。
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad()
        {
            MainAvailable = true;
            _sceneLoader = null;
        }

        /// <summary>登录成功后进入通用主场景（登录场景收到进入游戏事件时调用）。成功返回 true；场景切换中、或切换失败时返回 false。</summary>
        public static UniTask<bool> EnterMainAsync() => SwitchAsync(MainSceneKey, "Enter Main");

        /// <summary>进入玩法场景。成功返回 true；场景切换中、或切换失败时返回 false。</summary>
        public static UniTask<bool> EnterGameplayAsync(string sceneKey) => SwitchAsync(sceneKey, "Enter gameplay");

        /// <summary>回通用主场景（玩法场景结束时调用）。这次运行没有主场景（MainAvailable 为 false）时不去加载、返回 false。</summary>
        public static UniTask<bool> ReturnToMainAsync()
        {
            if (!MainAvailable) return UniTask.FromResult(false);
            return SwitchAsync(MainSceneKey, "Return to Main");
        }

        static async UniTask<bool> SwitchAsync(string sceneKey, string what)
        {
            if (!Services.IsReady)
            {
                GameLog.Error($"[GameFlow] {what} ({sceneKey}) failed: services are not ready (start from the Boot scene).");
                return false;
            }
            if (Services.Scenes.IsLoading)
            {
                GameLog.Warn($"[GameFlow] {what} ({sceneKey}) ignored: a scene switch is already in progress.");
                return false;
            }
            bool loaded = await SceneLoader(sceneKey);
            if (!loaded) GameLog.Error($"[GameFlow] {what} ({sceneKey}) failed.");
            return loaded;
        }

        /// <summary>默认的切场景动作：真的加载，失败打日志、开发者模式弹详情、返回 false（不抛）。</summary>
        static async UniTask<bool> LoadSceneAsync(string sceneKey)
        {
            try
            {
                await Services.Scenes.LoadAsync(sceneKey);
                return true;
            }
            catch (Exception e)
            {
                GameLog.Error($"[GameFlow] Loading scene '{sceneKey}' failed: {e}");
                await DevHooks.AskAsync("Scene load failed", $"Scene: {sceneKey}\n\n{e}", DevHooks.CloseButtons, 0);
                return false;
            }
        }
    }
}
