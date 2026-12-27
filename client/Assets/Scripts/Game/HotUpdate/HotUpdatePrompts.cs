using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Game.Input;
using JunoFramework.Game.Localization;
using UnityEngine;

namespace JunoFramework.Game.HotUpdate
{
    /// <summary>
    /// 热更新窗口在 Loading 上的实现：通知、失败、磁盘不足和切手机流量。
    /// 热更新流程（见 `docs/modules/assets-and-hot-update.md`）：通知窗（大小 + 确定；手机流量写明流量；WebGL 标估算）、
    /// 失败窗（重试 / 用旧版本继续）、磁盘空间不足（只有重试）、切手机流量（继续 / 不用）。进度走现有 Loading 进度条。
    /// 返回键 = 退出应用，不是跳过（见 `docs/modules/assets-and-hot-update.md`）；玩家关窗口不等于同意，下次启动再弹。
    /// 文字都在随包的启动阶段文本表（Boot sheet）、随包字体要覆盖；普通模式不显示技术细节，细节打日志。
    /// 仅限主线程。
    /// </summary>
    public sealed class HotUpdatePrompts : IHotUpdatePrompts
    {
        readonly LoadingScreen _screen;
        readonly IProgress<float> _progress;
        long _shownTenths = -1;

        /// <param name="progress">补丁下载在总启动进度里占的那一段（Bootstrap 传入；测试可以给 null）。</param>
        public HotUpdatePrompts(LoadingScreen screen, IProgress<float> progress = null, Action quit = null)
        {
            _screen = screen != null ? screen : throw new ArgumentNullException(nameof(screen));
            _progress = progress;
            QuitAction = quit ?? DefaultQuit;
        }

        /// <summary>返回键/关闭窗口时的退出动作（默认 Application.Quit；测试替换）。</summary>
        public Action QuitAction { get; set; }

        /// <summary>
        /// 这个平台能不能自己退出（和 `GameFlow.CanQuit` 一致）：WebGL（网页不能自己关）、iOS（系统不允许）不能。
        /// 不能退出的平台上，提示窗的返回键什么都不做（不能把流程结束在 Loading 上）。
        /// </summary>
        public static bool CanQuit =>
#if UNITY_WEBGL || UNITY_IOS
            false;
#else
            true;
#endif

        public async UniTask<bool> ShowNoticeAsync(long bytes, bool estimated, bool mobileData, CancellationToken ct)
        {
            string size = RemoteContent.FormatSize(bytes);
            string message = GameText.Format(LoadingTexts.PatchNotice, ("size", size));
            if (mobileData) message += "\n" + GameText.Format(LoadingTexts.PatchNoticeMobile, ("size", size));
            if (estimated)
            {
                message += "\n" + GameText.Get(LoadingTexts.PatchWebEstimate);
                message += "\n" + GameText.Get(LoadingTexts.PatchWebNetworkNote); // WebGL 不识别网络类型，统一写"可能使用网络流量"
            }
            GameLog.Info($"[HotUpdate] Showing the update notice ({size}{(estimated ? ", estimated" : "")}{(mobileData ? ", mobile data" : "")}).");
            int choice = await ChooseWithBackAsync(message, GameText.Get(LoadingTexts.Ok), null, false, ct);
            return choice == 0;
        }

        public async UniTask<HotUpdateFailureChoice> ShowFailureAsync(string reason, bool canContinueWithOldVersion, CancellationToken ct)
        {
            string message = GameText.Get(LoadingTexts.PatchFailed);
            if (!string.IsNullOrEmpty(reason)) message += "\n" + reason;
            string oldVersion = canContinueWithOldVersion ? GameText.Get(LoadingTexts.PatchContinueOld) : null;
            GameLog.Info($"[HotUpdate] Showing the failure window (old version offered: {canContinueWithOldVersion}): {reason}");
            int choice = await ChooseWithBackAsync(message, GameText.Get(LoadingTexts.Retry), oldVersion, false, ct);
            if (choice < 0) return HotUpdateFailureChoice.Quit;
            if (choice == 1) return HotUpdateFailureChoice.OldVersion;
            return HotUpdateFailureChoice.Retry;
        }

        public async UniTask<bool> ShowStorageFullAsync(CancellationToken ct)
        {
            GameLog.Warn("[HotUpdate] Not enough storage space; asking the player to free some and retry.");
            int choice = await ChooseWithBackAsync(GameText.Get(LoadingTexts.PatchStorageFull), GameText.Get(LoadingTexts.Retry), null, false, ct);
            return choice == 0;
        }

        public async UniTask<bool> ShowMobileDataAsync(long remainingBytes, CancellationToken ct)
        {
            string message = GameText.Format(LoadingTexts.PatchMobileAsk, ("size", RemoteContent.FormatSize(remainingBytes)));
            GameLog.Info($"[HotUpdate] Switched to mobile data with {RemoteContent.FormatSize(remainingBytes)} left; asking whether to continue.");
            int choice = await ChooseWithBackAsync(message, GameText.Get(LoadingTexts.PatchMobileContinue), GameText.Get(LoadingTexts.PatchMobileStop), false, ct);
            if (choice < 0) return false;
            return choice == 0;
        }

        public void ReportProgress(DownloadProgress progress)
        {
            _progress?.Report(progress.Percent);

            // 阶段文字按 0.1 MB（或 1 KB）变化时才更新，和 RemoteContent 一样，免得每帧拼字符串。
            long done = progress.DownloadedBytes, total = progress.TotalBytes;
            long tenths = total < 1024 * 1024 ? done / 1024 : done * 10 / (1024 * 1024);
            if (tenths == _shownTenths) return;
            _shownTenths = tenths;
            _screen.Progress.SetStage(GameText.Format(LoadingTexts.Downloading,
                ("done", RemoteContent.FormatSize(done)), ("total", RemoteContent.FormatSize(total))));
        }

        /// <summary>
        /// 显示提示并等按钮；返回 -1 表示返回键/退出。返回键是退出应用，不是跳过（见 `docs/modules/assets-and-hot-update.md`）。
        /// 用两个能吞掉取消的等待，避免 Unfaulted 的任务留下未观察的取消异常。
        /// </summary>
        async UniTask<int> ChooseWithBackAsync(string message, string first, string second, bool hideBar, CancellationToken ct)
        {
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var choose = SafeChooseAsync(message, first, second, hideBar, cts.Token);
                var back = WaitBackAsync(cts.Token);
                var when = await UniTask.WhenAny(choose, back);
                cts.Cancel();
                if (when.winArgumentIndex == 1 && when.result2 && !ct.IsCancellationRequested)
                {
                    GameLog.Info("[HotUpdate] Back key / close while the update window was showing; quitting the app (not skipping the update).");
                    QuitAction?.Invoke();
                    return -1;
                }
                ct.ThrowIfCancellationRequested();
                return when.result1;
            }
        }

        async UniTask<int> SafeChooseAsync(string message, string first, string second, bool hideBar, CancellationToken ct)
        {
            try
            {
                return await _screen.ChooseAsync(message, first, second, hideBar, ct);
            }
            catch (OperationCanceledException)
            {
                return -1;
            }
        }

        /// <summary>
        /// 等返回键（退出应用）；不弹窗，提示窗和下载阶段共用。开发者界面挡着时返回键归它处理；
        /// 不能退出的平台（WebGL/iOS）忽略返回键，不能把启动流程留在 Loading 上。ct 取消时返回 false。
        /// </summary>
        public async UniTask<bool> WaitBackAsync(CancellationToken ct)
        {
            try
            {
                // PostLateUpdate：安卓的返回键在 GameInputRunner.Update（执行顺序 -31000）里才记成“这一帧按下”，
                // UniTask 的 Update 时机排在 MonoBehaviour 的 Update 之前，在那里查会每一帧都错过这一帧的标记。
                await UniTask.WaitUntil(() => GameInput.BackPressed && !DevHooks.IsCoveringScreen && CanQuit,
                    PlayerLoopTiming.PostLateUpdate, ct);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        static void DefaultQuit()
        {
            GameLog.Info("[HotUpdate] Application.Quit requested (does nothing in the Editor).");
            Application.Quit();
        }
    }
}
