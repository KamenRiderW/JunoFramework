using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Game;
using JunoFramework.Dev;
using JunoFramework.Generated;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 RemoteContent 组：用假的资源管理器测资源目录更新、下载阶段、各类失败的提示和用手机流量前的询问。
    /// 测的是远程内容流程 RemoteContent：catalog 更新、下载阶段、失败分类和提示、用手机流量下载前的询问。
    /// 用 FlakyAssetManager 模拟 catalog 失败、下载量和各类下载失败，Fast Mode 下就能跑；真实网络失败另外在 Use Existing Build + Hosting Service 下手动测。
    /// 不挂在场景里（它会切换开发者模式、弹对话框、切换场景）。用法：从 Boot 启动，SampleScene 里的自动测试都 DONE 之后执行
    /// new GameObject("RemoteContentSmokeTest").AddComponent&lt;RemoteContentSmokeTest&gt;()；测试结束时停在 PreloadFlowTest 场景。
    /// 预期 53 个 PASS（WebGL 45）；额外日志正好是 16 条 [Remote] 警告、14 条 [Remote] 错误（模拟失败时打的），其余不应出现。
    /// Fast Mode 和 Use Existing Build 下都能跑（后者要开 Hosting Service）；Simulate Groups 不行，见 docs/modules/assets-and-hot-update.md。
    /// </summary>
    public class RemoteContentSmokeTest : MonoBehaviour
    {
        const string Tag = "[RemoteContentSmokeTest]";

        const string FlowSceneKey = SmokeTestRunner.FlowSceneKey;
        static readonly string[] Labels = { AssetLabels.Preload_TestScene };

        DevOverlay _overlay;
        LoadingScreen _screen;
        FlakyAssetManager _flaky;

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            bool initialDevMode = DevMode.Enabled;
            try
            {
#if UNITY_EDITOR
                Application.runInBackground = true;
#endif
                _overlay = DevOverlay.Instance;
                _screen = LoadingScreen.Instance;
                if (!Services.IsReady || _overlay == null || _screen == null)
                {
                    Debug.LogError("[RemoteContentSmokeTest] FAIL: start Play from the Boot scene first");
                    return;
                }
                _flaky = new FlakyAssetManager(Services.Assets);

                Classifier();
                ConsentPolicy();
                await CatalogUpToDate();
                await CatalogAutoRetry();
                await CatalogOfflineNormalMode();
                await CatalogDevModeRetryThenContinue();
                await CatalogTimeBudget();
                await DownloadNothingNeeded();
                await DownloadSucceeds();
                await DownloadNetworkAutoRetry();
                await DownloadNetworkPromptNormalMode();
                await DownloadNoAutoRetryFor(DownloadErrorKind.Content, 404, RemoteContent.ContentErrorMessage);
                await DownloadNoAutoRetryFor(DownloadErrorKind.Storage, 0, RemoteContent.StorageErrorMessage);
                await DownloadDevModeDialog();
                await DownloadDevModeTurnedOff();
                await DownloadCancelledWhilePrompting();
#if UNITY_WEBGL && !UNITY_EDITOR
                await ConsentNeverAsked();
#else
                await ConsentPrompt();
                await ConsentSwitchToWifi();
#endif
                await SceneLoaderDownloadStage();

                Debug.Log("[RemoteContentSmokeTest] DONE");
            }
            catch (Exception e)
            {
                Debug.LogError($"[RemoteContentSmokeTest] FAIL: unexpected exception {e}");
            }
            finally
            {
                DevMode.Enabled = initialDevMode;
                if (_screen != null && Services.IsReady && !Services.Scenes.IsLoading) _screen.Hide(); // 没就绪时 Services.Scenes 会抛异常
                Destroy(gameObject);
            }
        }

        RemoteContent NewRemote(Func<NetworkReachability> reachability = null, long threshold = -1)
        {
            _flaky.ResetSimulation();
            return new RemoteContent(_flaky, _screen)
            {
                Probe = _flaky, // 假签名源探测：同样的失败/延迟/时限口子，不依赖真实签名夹具
                CatalogRetryDelays = new[] { 0f, 0f },
                NetworkRetryDelays = new[] { 0f, 0f },
                Consent = new DownloadConsent(threshold, reachability ?? (() => NetworkReachability.ReachableViaLocalAreaNetwork)),
            };
        }

        // ---- 纯逻辑 ----

        static void Classifier()
        {
            Debug.Log("[RemoteContentSmokeTest] -- Classifier");
            var cases = new (string Result, long Code, string Error, bool Retryable, DownloadErrorKind Expected)[]
            {
                ("ConnectionError", 0, "Cannot connect to destination host", true, DownloadErrorKind.Network),
                ("ConnectionError", 0, "Cannot resolve destination host", true, DownloadErrorKind.Network),
                ("ConnectionError", 0, "Request timeout", true, DownloadErrorKind.Network),
                ("ProtocolError", 500, "HTTP/1.1 500 Internal Server Error", true, DownloadErrorKind.Network),
                ("ProtocolError", 503, "HTTP/1.1 503 Service Unavailable", true, DownloadErrorKind.Network),
                ("ProtocolError", 408, "HTTP/1.1 408 Request Timeout", true, DownloadErrorKind.Network),
                ("ProtocolError", 429, "HTTP/1.1 429 Too Many Requests", true, DownloadErrorKind.Network),
                ("ProtocolError", 404, "HTTP/1.1 404 Not Found", true, DownloadErrorKind.Content),
                ("ProtocolError", 403, "HTTP/1.1 403 Forbidden", true, DownloadErrorKind.Content),
                ("ProtocolError", 400, "HTTP/1.1 400 Bad Request", true, DownloadErrorKind.Content),
                ("DataProcessingError", 200, "Data Processing Error, see Download Handler error : CRC Mismatch", true, DownloadErrorKind.Content),
                ("ConnectionError", 0, "Insecure connection not allowed", false, DownloadErrorKind.Content),
                ("ConnectionError", 0, "Malformed URL", false, DownloadErrorKind.Content),
                ("ConnectionError", 0, "Destination host has an erroneous SSL certificate", false, DownloadErrorKind.Content),
                ("ConnectionError", 0, "Unable to write data", false, DownloadErrorKind.Storage),
                ("DataProcessingError", 200, "Data Processing Error : No space left on device", true, DownloadErrorKind.Storage),
                (null, 0, null, true, DownloadErrorKind.Network),
            };
            int wrong = 0;
            foreach (var c in cases)
            {
                var kind = DownloadErrorClassifier.Classify(c.Result, c.Code, c.Error, c.Retryable);
                if (kind == c.Expected) continue;
                wrong++;
                Debug.LogError($"[RemoteContentSmokeTest] FAIL: classify({c.Result}, {c.Code}, '{c.Error}', retryable {c.Retryable}) = {kind}, expected {c.Expected}");
            }
            Check(wrong == 0, $"classifier: {cases.Length - wrong}/{cases.Length} cases as expected");

            Check(RemoteContent.PlayerMessage(DownloadErrorKind.Network) == RemoteContent.NetworkErrorMessage
                  && RemoteContent.PlayerMessage(DownloadErrorKind.Content) == RemoteContent.ContentErrorMessage
                  && RemoteContent.PlayerMessage(DownloadErrorKind.Storage) == RemoteContent.StorageErrorMessage, "player message per kind");
            Check(RemoteContent.FormatSize(0) == "0 KB" && RemoteContent.FormatSize(53 * 1024) == "53 KB"
                  && RemoteContent.FormatSize(50L * 1024 * 1024) == "50.0 MB", "size formatting (KB below 1 MB, one decimal MB above)");
        }

        static void ConsentPolicy()
        {
            Debug.Log("[RemoteContentSmokeTest] -- ConsentPolicy");
            var net = NetworkReachability.ReachableViaCarrierDataNetwork;
            var consent = new DownloadConsent(reachability: () => net);
            long T = consent.ThresholdBytes;
            Check(T == SystemSettings.Current.MobileDataAskBytes && T == 50L * 1024 * 1024, "default threshold comes from SystemSettings (50 MB)");
#if UNITY_WEBGL && !UNITY_EDITOR
            Check(!consent.NeedsConsent(T * 10), "WebGL: never ask, even on mobile data above the threshold");
#else
            Check(consent.NeedsConsent(T) && !consent.NeedsConsent(T - 1), "on mobile data: ask at >= 50 MB, not below");
            net = NetworkReachability.ReachableViaLocalAreaNetwork;
            Check(!consent.NeedsConsent(T * 10), "on Wi-Fi / LAN: never ask");
            net = NetworkReachability.NotReachable;
            Check(!consent.NeedsConsent(T * 10), "offline: do not ask (the download will fail and show the network prompt instead)");
            net = NetworkReachability.ReachableViaCarrierDataNetwork;
            consent.Grant();
            Check(!consent.NeedsConsent(T * 10), "after the player agreed once: never ask again in this session");
#endif
        }

        // ---- catalog ----

        async UniTask CatalogUpToDate()
        {
            Debug.Log("[RemoteContentSmokeTest] -- CatalogUpToDate");
            var remote = NewRemote();
            var status = await remote.CheckAndActivateAsync(null, destroyCancellationToken);
            // 这里用的是 FlakyAssetManager 的假签名源探测（Probe=_flaky），不调用真实 manager；
            // 真实 Addressables 初始化/目录检查不在 Editor smoke 覆盖。
            Check(status == CatalogStatus.UpToDate && remote.CatalogStatus == CatalogStatus.UpToDate && _flaky.CatalogCalls == 1,
                $"catalog check through the fake signed-source probe: {status}, probe calls {_flaky.CatalogCalls}");
        }

        async UniTask CatalogAutoRetry()
        {
            Debug.Log("[RemoteContentSmokeTest] -- CatalogAutoRetry (expect 2 [Remote] warnings)");
            var remote = NewRemote();
            _flaky.CatalogFailures = 2;
            var status = await remote.CheckAndActivateAsync(null, destroyCancellationToken);
            Check(status == CatalogStatus.UpToDate && _flaky.CatalogCalls == 3, $"2 failures then success within the 2 automatic retries: {status}, calls {_flaky.CatalogCalls}");
        }

        async UniTask CatalogOfflineNormalMode()
        {
            Debug.Log("[RemoteContentSmokeTest] -- CatalogOfflineNormalMode (expect 3 [Remote] warnings)");
            DevMode.Enabled = false;
            var remote = NewRemote();
            _flaky.CatalogFailures = 100;
            var status = await remote.CheckAndActivateAsync(null, destroyCancellationToken);
            Check(status == CatalogStatus.Offline && _flaky.CatalogCalls == 3 && !DevOverlay.IsDialogShowing && !_screen.IsPrompting,
                $"normal mode: 1 + 2 automatic retries, then continue offline without any dialog or prompt ({status}, calls {_flaky.CatalogCalls})");
        }

        async UniTask CatalogDevModeRetryThenContinue()
        {
            Debug.Log("[RemoteContentSmokeTest] -- CatalogDevModeRetryThenContinue (expect 6 [Remote] warnings)");
            DevMode.Enabled = true;
            var remote = NewRemote();
            _flaky.CatalogFailures = 100;
            var task = remote.CheckAndActivateAsync(null, destroyCancellationToken);

            await SmokeTest.WaitUntil(Tag, () => DevOverlay.IsDialogShowing, 10f);
            Check(_overlay.CurrentDialogTitle == "Catalog update failed" && _flaky.CatalogCalls == 3,
                $"developer mode: after 3 attempts a dialog opens ({_overlay.CurrentDialogTitle}, calls {_flaky.CatalogCalls})");
            _overlay.ClickDialogButton(0); // Retry
            await SmokeTest.WaitUntil(Tag, () => _flaky.CatalogCalls == 6 && DevOverlay.IsDialogShowing, 10f);
            Check(_flaky.CatalogCalls == 6 && DevOverlay.IsDialogShowing, $"Retry runs another round of 3 attempts, then asks again (calls {_flaky.CatalogCalls})");
            _overlay.ClickDialogButton(1); // Continue
            var status = await task;
            Check(status == CatalogStatus.Offline && !DevOverlay.IsDialogShowing, $"Continue goes offline ({status})");
        }

        /// <summary>检查的总时限：检查不回话、重试超时都在时限到时离线继续，晚到的结果不用。</summary>
        async UniTask CatalogTimeBudget()
        {
            Debug.Log("[RemoteContentSmokeTest] -- CatalogTimeBudget (expect 4 [Remote] warnings)");
            DevMode.Enabled = false;

            // 检查一直不回话：时限到就离线继续，不等它
            var remote = NewRemote();
            remote.CatalogTimeBudgetSeconds = 0.3f;
            _flaky.CatalogDelaySeconds = 1.5f;
            float start = Time.realtimeSinceStartup;
            var status = await remote.CheckAndActivateAsync(null, destroyCancellationToken);
            float elapsed = Time.realtimeSinceStartup - start;
            Check(status == CatalogStatus.Offline && elapsed < 1f && _flaky.CatalogCalls == 1 && !DevOverlay.IsDialogShowing && !_screen.IsPrompting,
                $"normal mode: a check that does not answer is abandoned when the time budget runs out, then continue offline ({status}, {elapsed:F2} s, calls {_flaky.CatalogCalls})");
            await UniTask.Delay(TimeSpan.FromSeconds(1.5), DelayType.Realtime, PlayerLoopTiming.Update, destroyCancellationToken);
            Check(_flaky.CatalogCallsPassedThrough == 0 && remote.CatalogStatus == CatalogStatus.Offline,
                $"the late result is dropped: nothing reaches the real manager after the budget (passed through {_flaky.CatalogCallsPassedThrough})");

            // 慢但在时限内：照常检查
            remote = NewRemote();
            remote.CatalogTimeBudgetSeconds = 2f;
            _flaky.CatalogDelaySeconds = 0.3f;
            status = await remote.CheckAndActivateAsync(null, destroyCancellationToken);
            Check(status == CatalogStatus.UpToDate && _flaky.CatalogCallsPassedThrough == 1, $"a slow check within the budget still completes ({status})");

            // 重试的间隔里时限到了：不再重试，离线继续（2 条"重试"警告 + 1 条"超时"警告）。
            // 第 2 次在 0.3 秒左右、第 2 次等待（1 秒）里 1.2 秒的时限到；前两次调用加起来卡 0.9 秒以内都是这个结果
            // （原来 0.8 秒时限、0.5 秒间隔，第 1 次调用那一帧卡 0.3 秒就只剩一次，Windows 开发包上连着两遍是这样，代码审查第 6 批）。
            remote = NewRemote();
            remote.CatalogTimeBudgetSeconds = 1.2f;
            remote.CatalogRetryDelays = new[] { 0.3f, 1f };
            _flaky.CatalogFailures = 100;
            start = Time.realtimeSinceStartup;
            status = await remote.CheckAndActivateAsync(null, destroyCancellationToken);
            elapsed = Time.realtimeSinceStartup - start;
            string calls = string.Join(" / ", _flaky.CatalogCallTimes.ConvertAll(t => $"{t - start:F2}"));
            Check(status == CatalogStatus.Offline && _flaky.CatalogCalls == 2 && elapsed < 2f,
                $"retries stop when the budget runs out during a retry delay ({status}, calls {_flaky.CatalogCalls} at {calls} s, {elapsed:F2} s)");
        }

        // ---- 下载 ----

        async UniTask DownloadNothingNeeded()
        {
            Debug.Log("[RemoteContentSmokeTest] -- DownloadNothingNeeded");
            var remote = NewRemote();
            // 不模拟下载量：转给真实 manager。Fast Mode 下没有远程内容；Use Existing Build 下 SampleScene 进场景时已经下载过。
            long size = await remote.GetDownloadSizeAsync(Labels, destroyCancellationToken);
            var outcome = await remote.DownloadAsync(Labels, "test", null, destroyCancellationToken);
#if UNITY_WEBGL && !UNITY_EDITOR
            // WebGL 没有 Caching API，Addressables 不知道浏览器里缓存了什么，下载大小总是报全量（AssetBundleResource.ComputeSize）；
            // "下载"时浏览器（Unity 的 IndexedDB 缓存）向服务器验证，没变就回 304、不重新传。
            Check(size > 0 && outcome == DownloadOutcome.Downloaded, $"WebGL: the size is always reported in full and downloading again succeeds: size {size}, outcome {outcome}");
#else
            Check(size == 0 && outcome == DownloadOutcome.NothingToDownload, $"already on this device: size {size}, outcome {outcome}");
#endif
            Check(await remote.DownloadAsync(Array.Empty<string>(), "test", null, destroyCancellationToken) == DownloadOutcome.NothingToDownload,
                "no labels: nothing to download");
        }

        async UniTask DownloadSucceeds()
        {
            Debug.Log("[RemoteContentSmokeTest] -- DownloadSucceeds");
            DevMode.Enabled = false;
            var remote = NewRemote();
            _flaky.SimulatedDownloadBytes = 3 * 1024 * 1024;
            _flaky.DownloadFrames = 6;
            var reported = new List<float>();
            var stages = new HashSet<string>();
            var progress = new Recorder(reported);

            var task = remote.DownloadAsync(Labels, "test", progress, destroyCancellationToken);
            while (task.Status == UniTaskStatus.Pending)
            {
                stages.Add(_screen.Progress.Stage);
                await UniTask.Yield();
            }
            var outcome = await task;
            stages.Add(_screen.Progress.Stage);
            Check(outcome == DownloadOutcome.Downloaded && _flaky.DownloadCalls == 1, $"downloaded in one call ({outcome}, calls {_flaky.DownloadCalls})");
            Check(IsMonotonic(reported) && reported.Count >= 6 && reported[reported.Count - 1] == 1f, $"byte progress is monotonic and ends at 1 ({reported.Count} reports)");
            Check(stages.Contains("Downloading 3.0 MB / 3.0 MB") && stages.Contains("Downloading 1.5 MB / 3.0 MB"),
                $"stage text shows the downloaded size: {string.Join(" | ", stages)}");
            Check(!_screen.IsPrompting, "no prompt on success");
        }

        async UniTask DownloadNetworkAutoRetry()
        {
            Debug.Log("[RemoteContentSmokeTest] -- DownloadNetworkAutoRetry (expect 2 [Remote] errors)");
            DevMode.Enabled = false;
            var remote = NewRemote();
            _flaky.SimulatedDownloadBytes = 1000;
            _flaky.FailNextDownload(FlakyAssetManager.DownloadError(DownloadErrorKind.Network), 0.5f);
            _flaky.FailNextDownload(FlakyAssetManager.DownloadError(DownloadErrorKind.Network, 503), 0.5f);
            var reported = new List<float>();
            var outcome = await remote.DownloadAsync(Labels, "test", new Recorder(reported), destroyCancellationToken);
            Check(outcome == DownloadOutcome.Downloaded && _flaky.DownloadCalls == 3 && !_screen.IsPrompting,
                $"2 network failures are retried automatically, no prompt ({outcome}, calls {_flaky.DownloadCalls})");
            Check(IsMonotonic(reported) && reported[reported.Count - 1] == 1f && reported.Contains(0.5f) && reported.Contains(0.75f),
                "progress continues from the bytes already downloaded (0.5 after the 1st failure, 0.75 after the 2nd)");
        }

        async UniTask DownloadNetworkPromptNormalMode()
        {
            Debug.Log("[RemoteContentSmokeTest] -- DownloadNetworkPromptNormalMode (expect 3 [Remote] errors)");
            DevMode.Enabled = false;
            var remote = NewRemote();
            _flaky.SimulatedDownloadBytes = 1000;
            for (int i = 0; i < 3; i++) _flaky.FailNextDownload(FlakyAssetManager.DownloadError(DownloadErrorKind.Network));
            var task = remote.DownloadAsync(Labels, "test", null, destroyCancellationToken);

            await SmokeTest.WaitUntil(Tag, () => _screen.IsPrompting, 10f);
            Check(_flaky.DownloadCalls == 3 && _screen.Message == RemoteContent.NetworkErrorMessage && _screen.PromptButtonText == RemoteContent.RetryButton,
                $"after 1 + 2 automatic retries the loading screen shows '{_screen.Message}' + [{_screen.PromptButtonText}] (calls {_flaky.DownloadCalls})");
            Check(!DevOverlay.IsDialogShowing, "normal mode: no developer dialog");
            _screen.ClickPromptButton();
            var outcome = await task;
            Check(outcome == DownloadOutcome.Downloaded && _flaky.DownloadCalls == 4 && !_screen.IsPrompting && _screen.Message == null,
                $"Retry downloads again and the prompt goes away ({outcome}, calls {_flaky.DownloadCalls})");
        }

        async UniTask DownloadNoAutoRetryFor(DownloadErrorKind kind, long code, string expectedMessage)
        {
            Debug.Log($"[RemoteContentSmokeTest] -- DownloadNoAutoRetryFor {kind} (expect 1 [Remote] error)");
            DevMode.Enabled = false;
            var remote = NewRemote();
            _flaky.SimulatedDownloadBytes = 1000;
            _flaky.FailNextDownload(FlakyAssetManager.DownloadError(kind, code, kind == DownloadErrorKind.Storage ? "Unable to write data" : null));
            var task = remote.DownloadAsync(Labels, "test", null, destroyCancellationToken);
            await SmokeTest.WaitUntil(Tag, () => _screen.IsPrompting, 10f);
            Check(_flaky.DownloadCalls == 1 && _screen.Message == expectedMessage,
                $"{kind}: no automatic retry, the prompt says '{_screen.Message}' (calls {_flaky.DownloadCalls})");
            _screen.ClickPromptButton();
            var outcome = await task;
            Check(outcome == DownloadOutcome.Downloaded && _flaky.DownloadCalls == 2, $"{kind}: Retry succeeds ({outcome})");
        }

        async UniTask DownloadDevModeDialog()
        {
            Debug.Log("[RemoteContentSmokeTest] -- DownloadDevModeDialog (expect 5 [Remote] errors, 1 [Remote] warning)");
            DevMode.Enabled = true;

            // Retry（对话框）
            var remote = NewRemote();
            _flaky.SimulatedDownloadBytes = 1000;
            for (int i = 0; i < 3; i++) _flaky.FailNextDownload(FlakyAssetManager.DownloadError(DownloadErrorKind.Network, 0, "Cannot connect to destination host"));
            var task = remote.DownloadAsync(Labels, "test", null, destroyCancellationToken);
            await SmokeTest.WaitUntil(Tag, () => DevOverlay.IsDialogShowing, 10f);
            string details = _overlay.CurrentDialogDetails ?? "";
            Check(_overlay.CurrentDialogTitle == "Download failed (Network)" && _screen.IsPrompting && _screen.Message == RemoteContent.NetworkErrorMessage,
                $"developer mode: the player prompt and a details dialog ('{_overlay.CurrentDialogTitle}') are both shown");
            Check(details.Contains("URL: http://simulated.invalid/test.bundle") && details.Contains("Error: Cannot connect to destination host") && details.Contains("Attempt: 3"),
                "the dialog shows the URL, the error text and the attempt count");
            _overlay.ClickDialogButton(0);
            var outcome = await task;
            Check(outcome == DownloadOutcome.Downloaded && !_screen.IsPrompting && !DevOverlay.IsDialogShowing, $"dialog Retry: downloaded, prompt and dialog closed ({outcome})");

            // Continue
            remote = NewRemote();
            _flaky.SimulatedDownloadBytes = 1000;
            _flaky.FailNextDownload(FlakyAssetManager.DownloadError(DownloadErrorKind.Content, 404));
            task = remote.DownloadAsync(Labels, "test", null, destroyCancellationToken);
            await SmokeTest.WaitUntil(Tag, () => DevOverlay.IsDialogShowing, 10f);
            _overlay.ClickDialogButton(1);
            outcome = await task;
            Check(outcome == DownloadOutcome.Skipped && _flaky.DownloadCalls == 1 && !_screen.IsPrompting, $"dialog Continue skips the download ({outcome})");

            // Close：只关对话框，玩家提示留着
            remote = NewRemote();
            _flaky.SimulatedDownloadBytes = 1000;
            _flaky.FailNextDownload(FlakyAssetManager.DownloadError(DownloadErrorKind.Storage, 0, "Unable to write data"));
            task = remote.DownloadAsync(Labels, "test", null, destroyCancellationToken);
            await SmokeTest.WaitUntil(Tag, () => DevOverlay.IsDialogShowing, 10f);
            _overlay.ClickDialogButton(2);
            await UniTask.NextFrame();
            Check(!DevOverlay.IsDialogShowing && _screen.IsPrompting && _screen.Message == RemoteContent.StorageErrorMessage && task.Status == UniTaskStatus.Pending,
                "dialog Close: the dialog closes, the player prompt stays and the download waits for it");
            _screen.ClickPromptButton();
            outcome = await task;
            Check(outcome == DownloadOutcome.Downloaded && _flaky.DownloadCalls == 2, $"then the loading screen's Retry downloads ({outcome})");
        }

        async UniTask DownloadDevModeTurnedOff()
        {
            Debug.Log("[RemoteContentSmokeTest] -- DownloadDevModeTurnedOff (expect 1 [Remote] error)");
            DevMode.Enabled = true;
            var remote = NewRemote();
            _flaky.SimulatedDownloadBytes = 1000;
            _flaky.FailNextDownload(FlakyAssetManager.DownloadError(DownloadErrorKind.Content, 403));
            var task = remote.DownloadAsync(Labels, "test", null, destroyCancellationToken);
            await SmokeTest.WaitUntil(Tag, () => DevOverlay.IsDialogShowing, 10f);
            DevMode.Enabled = false;
            await UniTask.NextFrame();
            Check(!DevOverlay.IsDialogShowing && _screen.IsPrompting && task.Status == UniTaskStatus.Pending,
                "turning developer mode off closes the dialog; the player prompt stays");
            _screen.ClickPromptButton();
            var outcome = await task;
            Check(outcome == DownloadOutcome.Downloaded, $"and its Retry still works ({outcome})");
        }

        async UniTask DownloadCancelledWhilePrompting()
        {
            Debug.Log("[RemoteContentSmokeTest] -- DownloadCancelledWhilePrompting (expect 1 [Remote] error)");
            DevMode.Enabled = true;
            var remote = NewRemote();
            _flaky.SimulatedDownloadBytes = 1000;
            _flaky.FailNextDownload(FlakyAssetManager.DownloadError(DownloadErrorKind.Content, 404));
            using (var cts = new CancellationTokenSource())
            {
                var task = remote.DownloadAsync(Labels, "test", null, cts.Token);
                await SmokeTest.WaitUntil(Tag, () => DevOverlay.IsDialogShowing, 10f);
                cts.Cancel();
                bool cancelled = false;
                try { await task; }
                catch (OperationCanceledException) { cancelled = true; }
                Check(cancelled && !_screen.IsPrompting && !DevOverlay.IsDialogShowing, "cancelling while prompting throws OperationCanceledException and closes the prompt and the dialog");
            }
        }

        // ---- 用手机流量下载前的询问 ----

        async UniTask ConsentPrompt()
        {
            Debug.Log("[RemoteContentSmokeTest] -- ConsentPrompt");
            DevMode.Enabled = false;
            var net = NetworkReachability.ReachableViaCarrierDataNetwork;
            var remote = NewRemote(() => net, threshold: 2 * 1024 * 1024);
            _flaky.SimulatedDownloadBytes = 3 * 1024 * 1024;
            var task = remote.DownloadAsync(Labels, "test", null, destroyCancellationToken);
            await SmokeTest.WaitUntil(Tag, () => _screen.IsPrompting, 10f);
            Check(_screen.PromptButtonText == RemoteContent.DownloadButton && _screen.Message == "3.0 MB of game data will be downloaded over mobile data."
                  && _flaky.DownloadCalls == 0, $"mobile data and >= threshold: ask first ('{_screen.Message}' [{_screen.PromptButtonText}]), nothing downloaded yet");
            _screen.ClickPromptButton();
            var outcome = await task;
            Check(outcome == DownloadOutcome.Downloaded && remote.Consent.Granted, $"after Download: downloaded and the consent is remembered ({outcome})");

            // 同一个 RemoteContent（= 本次运行）里再下载一批：不再询问。
            _flaky.ResetSimulation();
            _flaky.SimulatedDownloadBytes = 5 * 1024 * 1024;
            var second = remote.DownloadAsync(Labels, "test", null, destroyCancellationToken);
            await UniTask.NextFrame();
            Check(!_screen.IsPrompting, "the next large download in the same session does not ask again");
            Check(await second == DownloadOutcome.Downloaded, "and it downloads");

            // 低于阈值不问
            remote = NewRemote(() => net, threshold: 2 * 1024 * 1024);
            _flaky.SimulatedDownloadBytes = 2 * 1024 * 1024 - 1;
            var small = remote.DownloadAsync(Labels, "test", null, destroyCancellationToken);
            await UniTask.NextFrame();
            Check(!_screen.IsPrompting, "below the threshold: no question");
            await small;
        }

        async UniTask ConsentSwitchToWifi()
        {
            Debug.Log("[RemoteContentSmokeTest] -- ConsentSwitchToWifi");
            DevMode.Enabled = false;
            var net = NetworkReachability.ReachableViaCarrierDataNetwork;
            var remote = NewRemote(() => net, threshold: 1000);
            _flaky.SimulatedDownloadBytes = 5000;
            var task = remote.DownloadAsync(Labels, "test", null, destroyCancellationToken);
            await SmokeTest.WaitUntil(Tag, () => _screen.IsPrompting, 10f);
            net = NetworkReachability.ReachableViaLocalAreaNetwork;
            var outcome = await task;
            Check(outcome == DownloadOutcome.Downloaded && !remote.Consent.Granted && !_screen.IsPrompting,
                "switching to Wi-Fi while asking: the prompt goes away and it downloads, without recording consent");
        }

        /// <summary>WebGL 不询问（DownloadConsent.NeedsConsent）：用手机流量、超过阈值也直接下载。</summary>
        async UniTask ConsentNeverAsked()
        {
            Debug.Log("[RemoteContentSmokeTest] -- ConsentNeverAsked (WebGL)");
            DevMode.Enabled = false;
            var remote = NewRemote(() => NetworkReachability.ReachableViaCarrierDataNetwork, threshold: 2 * 1024 * 1024);
            _flaky.SimulatedDownloadBytes = 3 * 1024 * 1024;
            var task = remote.DownloadAsync(Labels, "test", null, destroyCancellationToken);
            await UniTask.NextFrame();
            bool prompted = _screen.IsPrompting;
            var outcome = await task;
            Check(!prompted && outcome == DownloadOutcome.Downloaded && !remote.Consent.Granted,
                $"WebGL: mobile data and >= threshold downloads without asking ({outcome}, prompted {prompted})");
        }

        // ---- 接进 SceneLoader ----

        async UniTask SceneLoaderDownloadStage()
        {
            Debug.Log("[RemoteContentSmokeTest] -- SceneLoaderDownloadStage");
            DevMode.Enabled = false;
            _flaky.ResetSimulation();
            _flaky.SimulatedDownloadBytes = 2 * 1024 * 1024;
            _flaky.DownloadFrames = 8;
            var loader = new SceneLoader(_flaky, _screen, Game.UI.UiManager.Instance);
            loader.RemoteContent.Consent = new DownloadConsent(reachability: () => NetworkReachability.ReachableViaLocalAreaNetwork);

            var samples = new List<float>();
            var stages = new List<string>();
            var task = loader.LoadAsync(FlowSceneKey);
            while (task.Status == UniTaskStatus.Pending)
            {
                // 只记 Loading 界面显示着的帧：显示之前（查场景时）阶段文字还是上一次切换留下的。
                if (_screen.IsVisible)
                {
                    samples.Add(_screen.Progress.Value);
                    if (stages.Count == 0 || stages[stages.Count - 1] != _screen.Progress.Stage) stages.Add(_screen.Progress.Stage);
                }
                await UniTask.Yield();
            }
            await task;

            int download = stages.FindIndex(s => s.StartsWith("Downloading"));
            int loadingScene = stages.IndexOf("Loading scene");
            int preparing = stages.IndexOf("Preparing");
            Check(_flaky.DownloadCalls == 1 && download >= 0 && loadingScene > download && preparing > loadingScene,
                $"the download stage runs before loading the scene: {string.Join(" → ", stages)}");
            var keys = _flaky.LastDownloadKeys;
            Check(keys != null && keys.Count == 2 && keys[0] == FlowSceneKey && keys[1] == AssetLabels.Preload_TestScene,
                $"it downloads the scene itself plus the labels on the scene file ([{(keys != null ? string.Join(", ", keys) : "none")}])");
            Check(IsMonotonic(samples) && _screen.Progress.Value == 1f && !_screen.IsVisible, "progress is monotonic, ends at 100%, and the loading screen hides");
            var entry = loader.CurrentEntry as TestSceneEntry;
            Check(entry != null && entry.HasEntered && entry.Pool != null, "the scene was entered after the download");

            // 不需要下载时没有下载阶段（WebGL 上下载大小总是报全量，所以总有下载阶段）。换回全局 SceneLoader，让 Services.Scenes.CurrentEntry 和当前场景一致。
            stages.Clear();
            task = Services.Scenes.LoadAsync(FlowSceneKey);
            while (task.Status == UniTaskStatus.Pending)
            {
                if (_screen.IsVisible && (stages.Count == 0 || stages[stages.Count - 1] != _screen.Progress.Stage)) stages.Add(_screen.Progress.Stage);
                await UniTask.Yield();
            }
            await task;
#if UNITY_WEBGL && !UNITY_EDITOR
            Check(stages.Exists(s => s.StartsWith("Downloading")), $"WebGL: the download stage always runs, sizes are reported in full ({string.Join(" → ", stages)})");
#else
            Check(!stages.Exists(s => s.StartsWith("Downloading")), $"nothing to download: no download stage ({string.Join(" → ", stages)})");
#endif
        }

        // ---- 工具 ----

        sealed class Recorder : IProgress<float>
        {
            readonly List<float> _values;
            public Recorder(List<float> values) => _values = values;
            public void Report(float value) => _values.Add(value);
        }

        static bool IsMonotonic(List<float> values)
        {
            for (int i = 1; i < values.Count; i++)
                if (values[i] < values[i - 1]) return false;
            return true;
        }

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);
    }
}
