using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Core.Diagnostics;
using UnityEngine;

namespace JunoFramework.Game
{
    /// <summary>远程版 Loading 表现的去向（RemoteLoadingView.StartAsync 的结果）。</summary>
    public enum RemoteLoadingViewStatus
    {
        /// <summary>本机已缓存，已经交给 LoadingScreen（启动时渐变换过去）。</summary>
        InUse,

        /// <summary>本机没有，已在后台下载；下载完加载好，从下一次 Loading 开始用。</summary>
        Downloading,

        /// <summary>用不了（查不到、加载失败），继续用随包保底版。</summary>
        Unavailable,
    }

    /// <summary>
    /// 换上远程版的 Loading 样子：本机已经有就马上换，没有就在后台下载，从下一次 Loading 开始用。
    /// 远程版是 UI/LoadingView（UI_Loading 组，可以热更）。Bootstrap 在 catalog 更新之后调 StartAsync：
    /// - 本机已缓存：加载进常驻作用域，交给 LoadingScreen（启动那一次渐变换过去）。读的是本机缓存，不联网。
    /// - 没缓存（第一次、或者热更了新版本）：后台静默下载（跟着 scope 的生命周期，不跟调用方的 ct），不提示玩家、不挡进游戏（它只是表现，离线时不该卡住玩家）；
    ///   下载完加载好，交给 LoadingScreen，从下一次 Loading 开始用。下载失败打 [Loading] 警告，这次启动继续用保底版，下次启动再试。
    /// - 加载失败、预制体上没有 LoadingView（本地配置类失败）：打 [Loading] 错误日志，开发者模式另外弹详情，继续用保底版。
    /// WebGL 上 Addressables 不知道浏览器缓存了什么，总是走"没缓存"的路（从浏览器缓存读，很快），所以启动那一次用保底版。
    /// </summary>
    public static class RemoteLoadingView
    {
        public const string Key = FrameworkKeys.UI_LoadingView;

        /// <summary>最近一次后台下载的结果（测试和排查用）：null = 没有后台下载或还没结束。</summary>
        public static bool? LastBackgroundDownloadSucceeded { get; private set; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad() => LastBackgroundDownloadSucceeded = null;

        public static async UniTask<RemoteLoadingViewStatus> StartAsync(IAssetManager assets, AssetScope scope, LoadingScreen screen,
            CancellationToken ct = default, string key = Key)
        {
            if (assets == null) throw new ArgumentNullException(nameof(assets));
            if (scope == null) throw new ArgumentNullException(nameof(scope));
            if (screen == null) throw new ArgumentNullException(nameof(screen));

            long size;
            try
            {
                size = await assets.GetDownloadSizeAsync(new[] { key }, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                GameLog.Warn($"[Loading] Could not check the remote loading view '{key}', using the built-in one: {e.Message}");
                return RemoteLoadingViewStatus.Unavailable;
            }

            if (size == 0)
                return await LoadAndUseAsync(scope, screen, key, true, ct) ? RemoteLoadingViewStatus.InUse : RemoteLoadingViewStatus.Unavailable;

            GameLog.Info($"[Loading] Remote loading view '{key}' is not cached ({RemoteContent.FormatSize(size)}), downloading it in the background.");
            // 后台下载跟着 scope（常驻作用域）走，不跟调用方的 ct：Bootstrap 在 Boot 场景里，进第一个场景时就销毁了。
            DownloadInBackgroundAsync(assets, scope, screen, key, scope.Token).Forget();
            return RemoteLoadingViewStatus.Downloading;
        }

        static async UniTaskVoid DownloadInBackgroundAsync(IAssetManager assets, AssetScope scope, LoadingScreen screen, string key, CancellationToken ct)
        {
            LastBackgroundDownloadSucceeded = null;
            try
            {
                await assets.DownloadAsync(new[] { key }, null, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                LastBackgroundDownloadSucceeded = false;
                GameLog.Warn($"[Loading] Downloading the remote loading view '{key}' failed; keeping the built-in one this session: {e.Message}");
                return;
            }
            if (scope.IsDisposed || screen == null) return;
            try
            {
                LastBackgroundDownloadSucceeded = await LoadAndUseAsync(scope, screen, key, false, ct);
            }
            catch (OperationCanceledException)
            {
            }
        }

        /// <summary>加载进 scope，交给 screen（crossfade：正在显示时渐变换过去）。失败按本地配置类失败处理，返回 false。</summary>
        static async UniTask<bool> LoadAndUseAsync(AssetScope scope, LoadingScreen screen, string key, bool crossfade, CancellationToken ct)
        {
            GameObject prefab;
            try
            {
                prefab = await scope.LoadAsync<GameObject>(key, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                Fail(key, e);
                return false;
            }
            if (prefab.GetComponent<LoadingView>() == null)
            {
                Fail(key, new InvalidOperationException($"'{key}' has no LoadingView component on its root."));
                return false;
            }
            screen.SetRemoteView(prefab, crossfade);
            GameLog.Info($"[Loading] Remote loading view '{key}' {(screen.HasPendingView ? "will be used from the next loading" : "is in use")}.");
            return true;
        }

        static void Fail(string key, Exception e)
        {
            GameLog.Error($"[Loading] The remote loading view '{key}' could not be used, keeping the built-in one: {e}");
            DevHooks.AskAsync($"Loading view failed: {key}", e.ToString(), DevHooks.CloseButtons, 0).Forget();
        }
    }
}
