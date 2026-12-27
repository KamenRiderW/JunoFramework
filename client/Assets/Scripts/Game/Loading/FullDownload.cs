using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Core.Events;
using JunoFramework.Game.Localization;
using JunoFramework.Game.UI;
using UnityEngine;
using static JunoFramework.Game.Async.Delay;

namespace JunoFramework.Game
{
    public enum FullDownloadState
    {
        /// <summary>还没算过（第一次 RefreshAsync 之前）。</summary>
        NotChecked,

        /// <summary>这个平台不提供（WebGL：Addressables 不知道浏览器缓存了什么，算出来总是全量）。</summary>
        Unsupported,

        /// <summary>没有要下载的远程内容（单机式平时、已经全部下完）。</summary>
        NothingToDownload,

        /// <summary>有没下载的远程内容（RemainingBytes），还没开始下。</summary>
        Available,

        Downloading,

        /// <summary>下到一半停了（PauseReason），点主界面的入口继续。</summary>
        Paused,

        /// <summary>这次运行里下完了。</summary>
        Done,
    }

    public enum FullDownloadPauseReason
    {
        None,
        Network,
        Content,
        Storage,

        /// <summary>下载中切到了手机流量，玩家选了不用流量继续。</summary>
        MobileData,
    }

    /// <summary>
    /// 全部下载：还有没下载的远程内容时，让玩家在后台一次下完，之后不联网也能玩全部内容。
    /// 细节见 docs/modules/assets-and-hot-update.md。
    /// 规则只有一条：有没下载的远程内容就提供（移动式平时有按需层；单机式热更之后有补丁包）；WebGL 不提供（IsSupported）。
    /// - 每次启动后第一次进主界面时问一次（OfferAsync，MainEntry 调；一次启动只问一次）：同一份远程内容（IAssetManager.RemoteContentSignature）玩家点过 Later
    ///   就不再问（记在玩家存档 PlayerPrefs 里），热更、发新版本换了远程内容再问。这次启动没连上服务器（StartedOffline）时不问
    ///   （问了玩家点下载也只会等到网络错误），也不当成点过 Later，下次联网启动再问。主界面上另有常驻入口（FullDownloadEntry），点了开始 / 继续。
    /// - 后台下载，边玩边下；属于整个应用（由 SceneLoader 持有），切场景不中断；进场景前的下载阶段照旧（两边都要的包 Addressables 只下一次）。
    /// - 用手机流量时开始前先确认（和下载阶段共用 DownloadConsent：同意过一次，这次运行里都不再问）；下载中切到手机流量就暂停
    ///   （在一批下完之后，见 IAssetManager.DownloadAllRemoteAsync）并问要不要继续用流量下。
    /// - 网络失败自动重试（NetworkRetryDelays），还失败、以及服务器内容、存储空间问题：暂停，飘字说明，不弹挡住游戏的框。
    /// 确认框、飘字、玩家存档都可以替换（测试用）。仅限主线程。玩家可见的文字在文本表的 Download sheet。
    /// </summary>
    public sealed class FullDownload
    {
        public const string DeclinedKey = "JunoFramework.FullDownload.Declined";
        static readonly TextKey OfferTitleKey = new TextKey("Download.OfferTitle");
        static readonly TextKey OfferMessageKey = new TextKey("Download.OfferMessage");
        static readonly TextKey MobileNoteKey = new TextKey("Download.MobileNote");
        static readonly TextKey LaterKey = new TextKey("Download.Later");
        static readonly TextKey MobileTitleKey = new TextKey("Download.MobileTitle");
        static readonly TextKey MobileContinueKey = new TextKey("Download.MobileContinue");
        static readonly TextKey DoneKey = new TextKey("Download.Done");
        static readonly TextKey PausedNetworkKey = new TextKey("Download.PausedNetwork");
        static readonly TextKey PausedStorageKey = new TextKey("Download.PausedStorage");
        static readonly TextKey PausedMobileKey = new TextKey("Download.PausedMobile");
        static readonly TextKey PausedFailedKey = new TextKey("Download.PausedFailed");

        public static string OfferTitle => GameText.Get(OfferTitleKey);
        public static string MobileTitle => GameText.Get(MobileTitleKey);
        public static string DownloadButton => GameText.Get(LoadingTexts.Download);
        public static string LaterButton => GameText.Get(LaterKey);
        public static string CancelButton => GameText.Get(CommonTexts.Cancel);
        public static string DoneMessage => GameText.Get(DoneKey);
        public static string MobileDataNote => GameText.Get(MobileNoteKey);

        readonly IAssetManager _assets;
        readonly Func<DownloadConsent> _consent;
        CancellationTokenSource _pause;
        bool _offered;
        long _runRemaining;
        int _shownPercent = -1;

        public FullDownload(IAssetManager assets, Func<DownloadConsent> consent)
        {
            _assets = assets ?? throw new ArgumentNullException(nameof(assets));
            _consent = consent ?? throw new ArgumentNullException(nameof(consent));
        }

        /// <summary>这个平台提供不提供（WebGL 不提供）。</summary>
        public static bool IsSupported =>
#if UNITY_WEBGL && !UNITY_EDITOR
            false;
#else
            true;
#endif

        public FullDownloadState State { get; private set; } = FullDownloadState.NotChecked;
        public FullDownloadPauseReason PauseReason { get; private set; }

        /// <summary>还没下的字节数（最近一次算的；下载中随进度减少）。</summary>
        public long RemainingBytes { get; private set; }

        /// <summary>这一轮下载开始时要下的总量，和已经下了的（下载中、暂停时有意义）。</summary>
        public long TotalBytes { get; private set; }

        public long DownloadedBytes { get; private set; }

        public float Progress => TotalBytes > 0 ? Mathf.Clamp01((float)DownloadedBytes / TotalBytes) : 0f;

        /// <summary>状态、进度（按整数百分比）变化时触发。</summary>
        public event Action Changed;

        /// <summary>冒烟测试运行时关掉，免得登录后进主界面的提示框挡住测试。</summary>
        public bool OfferEnabled { get; set; } = true;

        /// <summary>这次启动的 catalog 检查没连上服务器、用本机的 catalog 继续了（离线）。SceneLoader 接到 RemoteContent.CatalogStatus 上；测试可以替换。</summary>
        public Func<bool> StartedOffline { get; set; } = () => false;

        /// <summary>网络问题自动重试的间隔（秒），个数就是自动重试的次数。默认取 SystemSettings（和下载阶段共用）。</summary>
        public IReadOnlyList<float> NetworkRetryDelays { get; set; } = SystemSettings.Current.DownloadRetryDelays;

        /// <summary>下载中多久看一次是不是切到了手机流量（秒）。默认取 SystemSettings。</summary>
        public float MobileDataCheckSeconds { get; set; } = SystemSettings.Current.MobileDataCheckSeconds;

        /// <summary>
        /// 确认框：(标题, 内容, 确定, 取消, ct) → 确定 / 玩家取消 / 被关掉（只有玩家取消才记"以后再说"）。默认是 UI 系统的确认弹窗。
        /// </summary>
        public Func<string, string, string, string, CancellationToken, UniTask<UiConfirmResult>> Confirm { get; set; } = DefaultConfirm;

        /// <summary>飘字。默认发 NoticeEvent（全局提示处理显示）。</summary>
        public Action<string> Notify { get; set; } = text => EventBus.Global.Post(new NoticeEvent(text));

        /// <summary>玩家点过 Later 的那份远程内容（玩家存档）。</summary>
        public Func<string> LoadDeclined { get; set; } = () => PlayerPrefs.GetString(DeclinedKey, "");

        public Action<string> SaveDeclined { get; set; } = value =>
        {
            PlayerPrefs.SetString(DeclinedKey, value);
            PlayerPrefs.Save();
        };

        DownloadConsent Consent => _consent();

        static UniTask<UiConfirmResult> DefaultConfirm(string title, string message, string ok, string cancel, CancellationToken ct) =>
            Services.IsReady && Services.Ui != null ? Services.Ui.ConfirmResultAsync(title, message, ok, cancel, ct) : UniTask.FromResult(UiConfirmResult.Dismissed);

        public static string PauseMessage(FullDownloadPauseReason reason)
        {
            switch (reason)
            {
                case FullDownloadPauseReason.Network: return GameText.Get(PausedNetworkKey);
                case FullDownloadPauseReason.Storage: return GameText.Get(PausedStorageKey);
                case FullDownloadPauseReason.MobileData: return GameText.Get(PausedMobileKey);
                default: return GameText.Get(PausedFailedKey);
            }
        }

        /// <summary>重新算还剩多少没下（下载中不算）。返回新的状态。</summary>
        public async UniTask<FullDownloadState> RefreshAsync(CancellationToken ct = default)
        {
            if (!IsSupported)
            {
                SetState(FullDownloadState.Unsupported);
                return State;
            }
            if (State == FullDownloadState.Downloading) return State;
            long bytes = await _assets.GetRemoteRemainingSizeAsync(ct);
            if (State == FullDownloadState.Downloading) return State; // 等的时候开始了
            RemainingBytes = Math.Max(0, bytes);
            if (RemainingBytes == 0) SetState(State == FullDownloadState.Done ? FullDownloadState.Done : FullDownloadState.NothingToDownload);
            else SetState(State == FullDownloadState.Paused ? FullDownloadState.Paused : FullDownloadState.Available);
            return State;
        }

        /// <summary>
        /// 登录后第一次进主界面时调（MainEntry）：这次运行只问一次；同一份远程内容玩家点过 Later 就不再问；这次启动没连上服务器就不问。
        /// 玩家选 Download 就开始（不等下完）。
        /// </summary>
        public async UniTask OfferAsync(CancellationToken ct)
        {
            if (!OfferEnabled || _offered) return;
            _offered = true;
            await RefreshAsync(ct);
            if (State != FullDownloadState.Available) return;
            if (StartedOffline())
            {
                GameLog.Info($"[FullDownload] Not asking this run: started offline (the catalog check did not reach the server); {RemoteContent.FormatSize(RemainingBytes)} left, the entry on the main screen is still there.");
                return;
            }
            string signature = _assets.RemoteContentSignature;
            if (LoadDeclined() == signature) return;

            bool mobile = NeedsMobileConsent;
            string message = GameText.Format(OfferMessageKey, ("size", RemoteContent.FormatSize(RemainingBytes))) + (mobile ? "\n" + MobileDataNote : "");
            var answer = await Confirm(OfferTitle, message, DownloadButton, LaterButton, ct);
            if (answer == UiConfirmResult.Confirmed)
            {
                if (mobile) Consent.Grant(); // 提示里说了在用手机流量，不再问第二次
                StartAsync(CancellationToken.None).Forget();
            }
            else if (answer == UiConfirmResult.Declined)
            {
                SaveDeclined(signature);
                GameLog.Info($"[FullDownload] The player chose Later ({RemoteContent.FormatSize(RemainingBytes)}); not asking again until the remote content changes.");
            }
            else GameLog.Info("[FullDownload] The offer was closed without an answer (scene switch or the window below it closed); asking again next run.");
        }

        bool NeedsMobileConsent => Consent.OnCarrierData && !Consent.Granted;

        /// <summary>开始或继续（主界面入口）。用手机流量、这次运行还没同意过时先确认。返回是否开始了（下载在后台进行，不等它下完）。</summary>
        public async UniTask<bool> StartAsync(CancellationToken ct)
        {
            if (!IsSupported || State == FullDownloadState.Downloading) return false;
            if (State != FullDownloadState.Available && State != FullDownloadState.Paused)
            {
                await RefreshAsync(ct);
                if (State != FullDownloadState.Available && State != FullDownloadState.Paused) return false;
            }
            if (NeedsMobileConsent)
            {
                if (await Confirm(MobileTitle, GameText.Format(LoadingTexts.MobileDataPrompt, ("size", RemoteContent.FormatSize(RemainingBytes))), DownloadButton, CancelButton, ct)
                    != UiConfirmResult.Confirmed)
                    return false;
                Consent.Grant();
            }
            if (State == FullDownloadState.Downloading) return false; // 确认的时候已经开始了
            RunAsync().Forget();
            return true;
        }

        async UniTaskVoid RunAsync()
        {
            // 暂停后继续：百分比接着原来的往下走（总量不变，已下的 = 总量 - 还剩的），不从 0% 重新开始。
            bool resume = State == FullDownloadState.Paused && TotalBytes > 0;
            PauseReason = FullDownloadPauseReason.None;
            _shownPercent = -1;
            SetState(FullDownloadState.Downloading);
            // 重新算一次：上次算完以后，进场景前的下载阶段可能已经下了一部分。
            try
            {
                RemainingBytes = Math.Max(0, await _assets.GetRemoteRemainingSizeAsync());
            }
            catch (Exception e)
            {
                Pause(FullDownloadPauseReason.Content, e);
                return;
            }
            _runRemaining = RemainingBytes;
            if (!resume || RemainingBytes > TotalBytes) TotalBytes = RemainingBytes;
            DownloadedBytes = TotalBytes - RemainingBytes;
            GameLog.Info($"[FullDownload] Started: {RemoteContent.FormatSize(TotalBytes)}.");
            int autoRetries = 0;
            while (true)
            {
                var pause = new CancellationTokenSource();
                _pause = pause;
                WatchMobileDataAsync(pause).Forget();
                try
                {
                    await _assets.DownloadAllRemoteAsync(new ProgressSink(this), pause.Token);
                    RemainingBytes = 0;
                    DownloadedBytes = TotalBytes;
                    SetState(FullDownloadState.Done);
                    GameLog.Info($"[FullDownload] Done: {RemoteContent.FormatSize(TotalBytes)}.");
                    Notify(DoneMessage);
                    return;
                }
                catch (OperationCanceledException) when (pause.IsCancellationRequested)
                {
                    // 切到了手机流量：已经停在一批下完的地方，问要不要继续用流量下。
                    Pause(FullDownloadPauseReason.MobileData, null);
                    bool go = await Confirm(MobileTitle, GameText.Format(MobileContinueKey, ("size", RemoteContent.FormatSize(RemainingBytes))),
                        DownloadButton, LaterButton, CancellationToken.None) == UiConfirmResult.Confirmed;
                    if (!go) return;
                    Consent.Grant();
                    Resume();
                    autoRetries = 0;
                }
                catch (AssetDownloadException e) when (e.Kind == DownloadErrorKind.Network && autoRetries < NetworkRetryDelays.Count)
                {
                    float delay = NetworkRetryDelays[autoRetries++];
                    GameLog.Warn($"[FullDownload] Network error (attempt {autoRetries}), retrying in {delay}s: {e.Message}");
                    await DelayOrNextFrame(delay);
                }
                catch (AssetDownloadException e)
                {
                    var reason = e.Kind == DownloadErrorKind.Network ? FullDownloadPauseReason.Network
                        : e.Kind == DownloadErrorKind.Storage ? FullDownloadPauseReason.Storage : FullDownloadPauseReason.Content;
                    Pause(reason, e);
                    return;
                }
                catch (Exception e)
                {
                    Pause(FullDownloadPauseReason.Content, e);
                    return;
                }
                finally
                {
                    if (_pause == pause) _pause = null;
                    pause.Dispose();
                }
            }
        }

        void Pause(FullDownloadPauseReason reason, Exception error)
        {
            PauseReason = reason;
            SetState(FullDownloadState.Paused);
            if (reason == FullDownloadPauseReason.MobileData)
            {
                GameLog.Info($"[FullDownload] Paused: switched to mobile data ({RemoteContent.FormatSize(RemainingBytes)} left).");
                return;
            }
            GameLog.Warn($"[FullDownload] Paused ({reason}, {RemoteContent.FormatSize(RemainingBytes)} left): {error}");
            Notify(PauseMessage(reason));
        }

        void Resume()
        {
            PauseReason = FullDownloadPauseReason.None;
            SetState(FullDownloadState.Downloading);
        }

        /// <summary>下载中切到手机流量（这次运行没同意过用流量）就取消这一轮（在一批下完之后生效）。</summary>
        async UniTaskVoid WatchMobileDataAsync(CancellationTokenSource pause)
        {
            while (_pause == pause && State == FullDownloadState.Downloading)
            {
                if (NeedsMobileConsent)
                {
                    pause.Cancel();
                    return;
                }
                await DelayOrNextFrame(MobileDataCheckSeconds);
            }
        }

        /// <summary>一轮下载报的进度 → 整体进度（重试、继续时每一轮只报它自己要下的）。</summary>
        sealed class ProgressSink : IProgress<DownloadProgress>
        {
            readonly FullDownload _owner;
            public ProgressSink(FullDownload owner) => _owner = owner;

            public void Report(DownloadProgress value)
            {
                var o = _owner;
                if (value.TotalBytes > 0) o._runRemaining = value.TotalBytes; // 这一轮开始时还剩的
                long before = Math.Max(0, o.TotalBytes - o._runRemaining); // 前几轮（或别处的下载阶段）已经下完的
                o.DownloadedBytes = Math.Min(o.TotalBytes, before + value.DownloadedBytes);
                o.RemainingBytes = Math.Max(0, o.TotalBytes - o.DownloadedBytes);
                int percent = Mathf.FloorToInt(o.Progress * 100f);
                if (percent != o._shownPercent)
                {
                    o._shownPercent = percent;
                    o.RaiseChanged();
                }
            }
        }

        void SetState(FullDownloadState state)
        {
            if (State == state) return;
            State = state;
            RaiseChanged();
        }

        void RaiseChanged()
        {
            try
            {
                Changed?.Invoke();
            }
            catch (Exception e)
            {
                GameLog.Exception(e);
            }
        }
    }
}
