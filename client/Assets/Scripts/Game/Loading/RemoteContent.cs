using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Localization;
using UnityEngine;

namespace JunoFramework.Game
{
    public enum CatalogStatus
    {
        NotChecked,
        UpToDate,
        Updated,

        /// <summary>检查失败，继续用本机现有的 catalog（离线）。</summary>
        Offline,
    }

    public enum DownloadOutcome
    {
        /// <summary>本机已经有了（或没有远程内容），没有下载。</summary>
        NothingToDownload,
        Downloaded,

        /// <summary>开发者模式下选了 Continue，跳过了下载。</summary>
        Skipped,
    }

    /// <summary>
    /// 用手机流量下载前要不要询问玩家：正在用手机流量、且这一次要下载的总量达到阈值时询问。WebGL 不询问。
    /// 玩家同意后本次运行期间不再询问（只记在内存里，不写存档，下次启动重新问）。网络状态可替换（测试用）。
    /// 阈值默认取 SystemSettings（用手机流量时询问的 MB 数）。
    /// </summary>
    public sealed class DownloadConsent
    {
        /// <param name="thresholdBytes">询问的阈值（字节）；负数 = 用 SystemSettings 里的。</param>
        public DownloadConsent(long thresholdBytes = -1, Func<NetworkReachability> reachability = null)
        {
            ThresholdBytes = thresholdBytes >= 0 ? thresholdBytes : SystemSettings.Current.MobileDataAskBytes;
            Reachability = reachability ?? (() => Application.internetReachability);
        }

        public long ThresholdBytes { get; }
        public Func<NetworkReachability> Reachability { get; }
        public bool Granted { get; private set; }

        public bool OnCarrierData => Reachability() == NetworkReachability.ReachableViaCarrierDataNetwork;

        public bool NeedsConsent(long bytes)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            return false;
#else
            return !Granted && bytes >= ThresholdBytes && OnCarrierData;
#endif
        }

        public void Grant() => Granted = true;
    }

    /// <summary>
    /// 远程内容：启动时检查更新，进场景前的下载阶段下载本机还没有的内容，失败时提示玩家重试。
    /// 启动时 Bootstrap 只探测（CheckAsync，真实实现是签名源）；有更新时由热更新流程在补丁下载、代码验证之后激活签名源
    /// 暂存的已验证 locator（CheckAndActivateAsync 是“探测 → 激活 → 清缓存”的旧组合，只保留给冒烟测试）。
    /// 下载阶段在 SceneLoader 里，下载这个场景需要、本机还没有的内容。
    /// 失败处理：
    /// - catalog：自动重试（CatalogRetryDelays），仍失败、或者总时间超过 CatalogTimeBudgetSeconds，就用本机现有的 catalog 继续（离线），
    ///   只打警告；开发者模式弹框 Retry / Continue。之后真正需要下载时才会提示玩家。
    /// - 下载：按 AssetDownloadException.Kind 分类。网络问题再自动重试（NetworkRetryDelays）；之后（以及服务器内容、存储空间问题）
    ///   在 Loading 界面显示提示和 Retry。这类失败玩家能自己处理，所以普通模式下也给玩家看。
    ///   开发者模式另外弹出详情，多一个 Continue（跳过下载强行进入，用来测缺内容时的表现）。
    /// - 用手机流量且这一次要下载的总量达到阈值时，先询问（Consent）。
    /// 由 SceneLoader 持有（Services.Scenes.RemoteContent）。仅限主线程。玩家可见的文字在文本表里（LoadingTexts，随包的启动阶段文字）。
    /// </summary>
    public sealed class RemoteContent
    {
        public static string CheckingStage => GameText.Get(LoadingTexts.Checking);
        public static string NetworkErrorMessage => GameText.Get(LoadingTexts.NetworkError);
        public static string ContentErrorMessage => GameText.Get(LoadingTexts.ContentError);
        public static string StorageErrorMessage => GameText.Get(LoadingTexts.StorageError);
        public static string RetryButton => GameText.Get(LoadingTexts.Retry);
        public static string DownloadButton => GameText.Get(LoadingTexts.Download);

        static readonly string[] DownloadFailureButtons = { "Retry", "Continue", "Close" };
        const int CloseDialogIndex = 2;

        readonly IAssetManager _assets;
        readonly LoadingScreen _screen;
        long _shownStageTenths = -1;

        public RemoteContent(IAssetManager assets, LoadingScreen screen)
        {
            _assets = assets ?? throw new ArgumentNullException(nameof(assets));
            _screen = screen != null ? screen : throw new ArgumentNullException(nameof(screen));
        }

        /// <summary>用手机流量下载前的询问策略。测试可以换成假的网络状态和阈值。</summary>
        public DownloadConsent Consent { get; set; } = new DownloadConsent();

        /// <summary>catalog 检查失败后自动重试的间隔（秒），个数就是自动重试的次数。默认取 SystemSettings。</summary>
        public IReadOnlyList<float> CatalogRetryDelays { get; set; } = SystemSettings.Current.CatalogRetryDelays;

        /// <summary>下载遇到网络问题后自动重试的间隔（秒），个数就是自动重试的次数。默认取 SystemSettings（和"全部下载"共用）。</summary>
        public IReadOnlyList<float> NetworkRetryDelays { get; set; } = SystemSettings.Current.DownloadRetryDelays;

        /// <summary>
        /// catalog 检查总共最多等多久（秒，包括自动重试；三种分发方式、各平台统一）。到时间还没检查完，
        /// 和"重试完仍失败"一样处理：用本机现有的 catalog 继续，这次运行不再换 catalog（晚到的结果丢掉，中途换会新旧内容混用），下次启动再检查。
        /// 只管"检查"这一步：检查到有更新、开始换 catalog 以后停不下来，等它结束（它的超时是 Addressables 设置里的 catalog 请求超时）。
        /// 默认取 SystemSettings。
        /// </summary>
        public float CatalogTimeBudgetSeconds { get; set; } = SystemSettings.Current.CatalogTimeBudgetSeconds;

        public CatalogStatus CatalogStatus { get; private set; } = CatalogStatus.NotChecked;

        /// <summary>最近一次探测说有更新的 catalog id（签名源给的是 synthetic id）；空 = 本机已经是目标。</summary>
        public IReadOnlyList<string> UpdatedCatalogIds { get; private set; } = Array.Empty<string>();

        /// <summary>
        /// 启动时的目录探针：真实实现是签名源（SignedContentSource）。测试可以换假探针；为 null 时按“没有远程目录”处理。
        /// Bootstrap 在 CheckAsync 之前设它。
        /// </summary>
        public ICatalogUpdateProbe Probe { get; set; }

        /// <summary>最近一次探测的签名源结果（Status=Verified 时非 null；版本要求/补丁清单/catalog 从同一份已验证索引取）。</summary>
        public SignedSourceResult SignedResult { get; private set; }

        // ---- catalog ----

        /// <summary>
        /// 探测远程内容有没有更新、能不能用：调用签名源一次 fetch/验签/绑定/高水位；失败按现有规则重试/离线继续。
        /// 签名/绑定/序号/摘要被拒绝（ProbeResult.Rejected）时**不自动重试**同一份坏对象；网络/超时才重试。
        /// 不换当前目录：有更新时由热更新流程在补丁下载、代码验证、pending/备份之后激活签名源暂存的已验证 locator。
        /// </summary>
        public async UniTask<CatalogStatus> CheckAsync(IProgress<float> progress, CancellationToken ct)
        {
            progress?.Report(0f);
            int autoRetries = 0;
            UpdatedCatalogIds = Array.Empty<string>();
            SignedResult = null;
            var budget = NewBudget(ct);
            try
            {
                for (int attempt = 1; ; attempt++)
                {
                    Exception error = null;
                    CatalogUpdateProbeResult probeResult = null;
                    try
                    {
                        probeResult = Probe == null
                            ? CatalogUpdateProbeResult.Offline("no catalog update probe")
                            : await Probe.ProbeAsync(budget.Token);
                        if (probeResult.Rejected)
                        {
                            // 签名/绑定/序号/摘要失败：拒绝新内容，继续旧版本/安装包基线；不重试同一份坏对象。
                            SignedResult = probeResult.Signed;
                            UpdatedCatalogIds = Array.Empty<string>();
                            CatalogStatus = CatalogStatus.Offline;
                            GameLog.Error($"[Remote] The signed content was rejected; continuing with the previous usable version/baseline " +
                                           $"(no retry): {probeResult.Detail}");
                            progress?.Report(1f);
                            return CatalogStatus;
                        }
                        SignedResult = probeResult.Signed;
                        UpdatedCatalogIds = probeResult.UpdatedCatalogIds;
                        CatalogStatus = probeResult.Status;
                        GameLog.Info(probeResult.Status == CatalogStatus.Updated
                            ? $"[Remote] {probeResult.UpdatedCatalogIds.Count} catalog(s) have updates ({probeResult.Detail})."
                            : $"[Remote] Catalog is up to date ({probeResult.Detail}).");
                        progress?.Report(1f);
                        return CatalogStatus;
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        error = BudgetExceeded();
                    }
                    catch (Exception e) when (!(e is OperationCanceledException))
                    {
                        error = e;
                    }

                    if (!budget.IsCancellationRequested && autoRetries < CatalogRetryDelays.Count)
                    {
                        float delay = CatalogRetryDelays[autoRetries++];
                        GameLog.Warn($"[Remote] Catalog check failed (attempt {attempt}), retrying in {delay}s: {error.Message}");
                        _screen.Progress.SetStage(GameText.Format(LoadingTexts.CheckingRetry, ("retry", autoRetries), ("retries", CatalogRetryDelays.Count)));
                        try
                        {
                            await DelayAsync(delay, budget.Token);
                            continue;
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            error = BudgetExceeded();
                        }
                    }

                    GameLog.Warn(error is TimeoutException
                        ? $"[Remote] Catalog check did not finish within {CatalogTimeBudgetSeconds:0.#} s ({attempt} attempt(s)), continuing with the local catalog (offline)."
                        : $"[Remote] Catalog check failed {attempt} time(s), continuing with the local catalog (offline): {error}");
                    string details = $"Attempts: {attempt}\n\n" +
                                     "Retry: check again.\nContinue: keep using the catalog on this device (offline). " +
                                     "Content that is not downloaded yet will fail later, with a prompt for the player.\n\n" + error;
                    // 普通模式（fallback）= Continue。
                    int choice = await DevHooks.AskAsync("Catalog update failed", details, DevHooks.RetryContinueButtons, 1, ct);
                    if (choice == 0)
                    {
                        autoRetries = 0;
                        budget.Dispose();
                        budget = NewBudget(ct);
                        continue;
                    }
                    UpdatedCatalogIds = Array.Empty<string>();
                    SignedResult = null;
                    CatalogStatus = CatalogStatus.Offline;
                    progress?.Report(1f);
                    return CatalogStatus;
                }
            }
            finally
            {
                budget.Dispose();
            }
        }

        /// <summary>
        /// 检查、有更新就激活签名源暂存的已验证目录、再清旧缓存。仅给冒烟测试/旧调用方；启动流程用 CheckAsync，
        /// 把激活推迟到补丁下载、代码验证、pending/备份之后。没有签名源暂存目录时什么都不做。
        /// </summary>
        public async UniTask<CatalogStatus> CheckAndActivateAsync(IProgress<float> progress, CancellationToken ct)
        {
            var status = await CheckAsync(progress, ct);
            if (status == CatalogStatus.Updated && SignedResult?.StagedCatalog != null)
            {
                _assets.ActivateStagedCatalog(SignedResult.StagedCatalog);
                VerifiedContentRuntime.PromoteStagedVerified();
                await _assets.CleanBundleCacheAsync();
            }
            return status;
        }

        /// <summary>这一轮检查的总时限（按真实时间；和 AppUpdate 共用 RealtimeBudget）。</summary>
        RealtimeBudget NewBudget(CancellationToken ct) => new RealtimeBudget(ct, CatalogTimeBudgetSeconds);

        TimeoutException BudgetExceeded() => new TimeoutException($"The catalog check did not finish within {CatalogTimeBudgetSeconds:0.#} s.");

        // ---- 下载 ----

        /// <summary>这些 key / label 还要下载多少字节。查询本身出错时返回 -1（未知），交给 DownloadAsync 去处理和提示。</summary>
        public async UniTask<long> GetDownloadSizeAsync(IReadOnlyList<string> keys, CancellationToken ct)
        {
            if (keys == null || keys.Count == 0) return 0;
            try
            {
                return await _assets.GetDownloadSizeAsync(keys, ct);
            }
            catch (Exception e) when (!(e is OperationCanceledException))
            {
                GameLog.Warn($"[Remote] Failed to get the download size of [{string.Join(", ", keys)}]: {e.Message}");
                return -1;
            }
        }

        /// <summary>
        /// 下载这些 key / label 需要、本机还没有的内容，进度（0–1，按字节）报告到 progress，阶段文字显示已下载多少。
        /// what 用在日志和开发者对话框里（例如场景 key）。失败时按上面的规则处理，不抛异常（取消除外）。
        /// </summary>
        public async UniTask<DownloadOutcome> DownloadAsync(IReadOnlyList<string> keys, string what, IProgress<float> progress, CancellationToken ct)
        {
            if (keys == null || keys.Count == 0) return DownloadOutcome.NothingToDownload;

            _shownStageTenths = -1;
            long total = -1;
            bool announced = false;
            int autoRetries = 0;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    long remaining = await _assets.GetDownloadSizeAsync(keys, ct);
                    if (total < 0) total = remaining;
                    if (remaining <= 0)
                    {
                        if (attempt == 1) return DownloadOutcome.NothingToDownload;
                        ReportBytes(progress, total, total); // 重试前其实已经下完了
                        return DownloadOutcome.Downloaded;
                    }
                    if (remaining > total) total = remaining; // catalog 换过之类的情况，按大的算

                    if (!announced)
                    {
                        announced = true;
                        GameLog.Info($"[Remote] '{what}': {FormatSize(remaining)} to download ([{string.Join(", ", keys)}]).");
                        if (Consent.NeedsConsent(remaining)) await AskConsentAsync(remaining, ct);
                    }

                    long before = total - remaining; // 之前的尝试已经下载到缓存的部分
                    ReportBytes(progress, before, total);
                    await _assets.DownloadAsync(keys, new BytesProgress(this, progress, before, total), ct);
                    ReportBytes(progress, total, total);
                    GameLog.Info($"[Remote] '{what}': downloaded {FormatSize(remaining)} (attempt {attempt}).");
                    return DownloadOutcome.Downloaded;
                }
                catch (Exception e) when (!(e is OperationCanceledException))
                {
                    var kind = (e as AssetDownloadException)?.Kind ?? DownloadErrorKind.Content;
                    GameLog.Error($"[Remote] '{what}': download failed ({kind}, attempt {attempt}): {e.Message}");

                    if (kind == DownloadErrorKind.Network && autoRetries < NetworkRetryDelays.Count)
                    {
                        float delay = NetworkRetryDelays[autoRetries++];
                        _screen.Progress.SetStage(GameText.Format(LoadingTexts.NetworkRetrying, ("retry", autoRetries), ("retries", NetworkRetryDelays.Count)));
                        _shownStageTenths = -1;
                        await DelayAsync(delay, ct);
                        continue;
                    }

                    if (!await AskRetryAsync(kind, e, what, keys, attempt, ct))
                    {
                        GameLog.Warn($"[Remote] '{what}': download skipped (developer mode Continue). Content that is not downloaded will fail to load.");
                        return DownloadOutcome.Skipped;
                    }
                    autoRetries = 0; // 玩家点了 Retry：重新来一轮（含自动重试）
                    _screen.Progress.SetStage(GameText.Get(LoadingTexts.Retrying));
                    _shownStageTenths = -1;
                }
            }
        }

        /// <summary>等玩家点 Download；等待期间网络切到了非手机流量（例如连上 Wi-Fi）就不用问了，直接继续。</summary>
        async UniTask AskConsentAsync(long bytes, CancellationToken ct)
        {
            GameLog.Info($"[Remote] Asking before downloading {FormatSize(bytes)} over mobile data.");
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var prompt = _screen.PromptAsync(GameText.Format(LoadingTexts.MobileDataPrompt, ("size", FormatSize(bytes))), DownloadButton, cts.Token);
                var offCarrier = UniTask.WaitUntil(() => !Consent.OnCarrierData, PlayerLoopTiming.Update, cts.Token);
                int winner;
                try
                {
                    winner = await UniTask.WhenAny(prompt, offCarrier);
                }
                finally
                {
                    cts.Cancel(); // 收起提示 / 停止等待
                }

                if (winner == 0)
                {
                    Consent.Grant();
                    GameLog.Info("[Remote] The player agreed to download over mobile data; not asking again in this session.");
                }
                else
                {
                    GameLog.Info("[Remote] No longer on mobile data, downloading without asking.");
                }
            }
        }

        /// <summary>
        /// 下载失败后的提示。返回 true = Retry，false = 跳过下载（开发者模式的 Continue）。
        /// Loading 界面显示一行提示 + Retry（两种模式都有）；开发者模式另外弹详情（Retry / Continue / Close，Close 只关掉对话框）。
        /// </summary>
        async UniTask<bool> AskRetryAsync(DownloadErrorKind kind, Exception error, string what, IReadOnlyList<string> keys, int attempt, CancellationToken ct)
        {
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                // 选了 Close 之后还要再等一次 Loading 界面上的 Retry。UniTask 不能在没完成时被等两次（Preserve 也不行，
                // 实测报 "Already continuation registered"），所以转成 UniTaskCompletionSource，它允许多个等待方。
                var screenRetry = ToMultiAwaitable(_screen.PromptAsync(PlayerMessage(kind), RetryButton, cts.Token));
                try
                {
                    if (DevHooks.Enabled)
                    {
                        string details = $"What: {what}\nKeys / labels: {string.Join(", ", keys)}\nAttempt: {attempt}\n\n" +
                                         ((error as AssetDownloadException)?.DescribeRequest() ?? $"Kind: {kind} (no request information)") + "\n\n" +
                                         "Retry: download again.\n" +
                                         "Continue: skip the download and enter anyway (testing only; content that is not downloaded will fail to load).\n" +
                                         "Close: close this dialog; the player prompt stays on the loading screen.\n\n" + error;
                        var dialog = DevHooks.AskAsync($"Download failed ({kind})", details, DownloadFailureButtons, CloseDialogIndex, cts.Token);
                        var (dialogFirst, choice) = await UniTask.WhenAny(dialog, screenRetry);
                        if (!dialogFirst || choice == 0) return true;
                        if (choice == 1) return false;
                        // Close（或开发者模式被关掉）：继续等 Loading 界面上的 Retry。
                    }
                    await screenRetry;
                    return true;
                }
                finally
                {
                    cts.Cancel();
                }
            }
        }

        static UniTask ToMultiAwaitable(UniTask task)
        {
            var source = new UniTaskCompletionSource();
            Forward(task, source).Forget();
            return source.Task;

            static async UniTaskVoid Forward(UniTask inner, UniTaskCompletionSource target)
            {
                try
                {
                    await inner;
                    target.TrySetResult();
                }
                catch (OperationCanceledException e)
                {
                    target.TrySetCanceled(e.CancellationToken);
                }
                catch (Exception e)
                {
                    target.TrySetException(e);
                }
            }
        }

        public static string PlayerMessage(DownloadErrorKind kind)
        {
            switch (kind)
            {
                case DownloadErrorKind.Network: return NetworkErrorMessage;
                case DownloadErrorKind.Storage: return StorageErrorMessage;
                default: return ContentErrorMessage;
            }
        }

        /// <summary>1 MB 以下显示 KB，以上显示一位小数的 MB（1 MB = 1024 × 1024 字节）。</summary>
        public static string FormatSize(long bytes)
        {
            const double Mb = 1024.0 * 1024.0;
            if (bytes < 1024 * 1024) return $"{Math.Max(0, bytes) / 1024.0:0} KB";
            return $"{bytes / Mb:0.0} MB";
        }

        void ReportBytes(IProgress<float> progress, long done, long total)
        {
            progress?.Report(total > 0 ? (float)((double)done / total) : 1f);

            // 阶段文字按 0.1 MB（或 1 KB）变化时才更新，免得每帧拼字符串。
            long tenths = total < 1024 * 1024 ? done / 1024 : done * 10 / (1024 * 1024);
            if (tenths == _shownStageTenths) return;
            _shownStageTenths = tenths;
            _screen.Progress.SetStage(GameText.Format(LoadingTexts.Downloading, ("done", FormatSize(done)), ("total", FormatSize(total))));
        }

        static UniTask DelayAsync(float seconds, CancellationToken ct)
            => seconds > 0f
                ? UniTask.Delay(TimeSpan.FromSeconds(seconds), DelayType.UnscaledDeltaTime, PlayerLoopTiming.Update, ct)
                : UniTask.NextFrame(ct);

        sealed class BytesProgress : IProgress<DownloadProgress>
        {
            readonly RemoteContent _owner;
            readonly IProgress<float> _progress;
            readonly long _before;
            readonly long _total;

            public BytesProgress(RemoteContent owner, IProgress<float> progress, long before, long total)
            {
                _owner = owner;
                _progress = progress;
                _before = before;
                _total = total;
            }

            public void Report(DownloadProgress value) => _owner.ReportBytes(_progress, Math.Min(_total, _before + value.DownloadedBytes), _total);
        }
    }
}
