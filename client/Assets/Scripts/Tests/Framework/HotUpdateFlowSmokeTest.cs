using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Game;
using JunoFramework.Game.HotUpdate;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 HotUpdateFlow 组：用假端口测热更新协调器的状态转移。
    /// 热更新流程的运行时缝（见 `docs/modules/assets-and-hot-update.md` 和 `docs/modules/assets-and-hot-update.md`）：用假资源接口、假界面、假目录存储和内存里的 guard
    /// 覆盖：首次安装空清单不弹窗不计数、已验证跳过、已缓存未验证不下载但返回 ReadyToStage、通知窗/下载/进度、
    /// 网络自动重试、失败窗“重试 / 用旧版本继续”、没有旧版本只给重试、磁盘不足、手机流量授权、切流量暂停、
    /// guard 只在暂存时计数、连续 2 次隔离、清单 hash 变化保留已验证、应用版本变化、pending 恢复备份/回落基线、备份规则，
    /// 以及的暂存/激活决策（有目录更新先暂存再下载、暂存 hash 对不上/异常时不下载、目录 UpToDate 不暂存、
    /// 激活前后核对远程/活动目录 hash、暂存 locator 一定卸掉）。
    /// 暂存/激活用假端口验证决策；真实 Addressables 的暂存/激活只在真实 Boot（Editor Use Existing Build / 开发包）验，
    /// 不下载真实内容。
    /// </summary>
    public class HotUpdateFlowSmokeTest : MonoBehaviour
    {
        const string Tag = "[HotUpdateFlowSmokeTest]";

        FlakyAssetManager _assets;

        /// <summary>激活前再核一次远程 catalog 的 .hash 时返回的内容（激活相关的用例按需改）。</summary>
        string _remoteCatalogHash = "catalog-1";

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            try
            {
                if (!Services.IsReady || Services.Assets == null)
                {
                    Debug.LogError("[HotUpdateFlowSmokeTest] FAIL: start Play from the Boot scene first");
                    return;
                }
                _assets = new FlakyAssetManager(Services.Assets);

                GuardDecisions();
                GuardFileRoundTrip();
                StatusDescription();
                await CorruptGuardUsesBaselineAsync();
                await EmptyManifestDoesNotCountAsync();
                await VerifiedPatchSkipsAsync();
                await CachedPatchAsksForCodeVerificationAsync();
                await AttemptWriteFailureStopsStagingAsync();
                await PatchDownloadsAfterNoticeAsync();
                await WebGlNoticeUsesManifestTotalAsync();
                await NoticeQuitDoesNotCountAsync();
                await BackDuringDownloadQuitsAsync();
                await NetworkFailureRetriesAutomaticallyAsync();
                await ContentFailureRetriesAutomaticallyAsync();
                await PersistentFailureContinuesOldVersionAsync();
                await PersistentFailureRetrySucceedsAsync();
                await DiskSpaceBlocksDownloadAsync();
                await MobileDataNoticeAsync();
                await SwitchingToMobileDataPausesAsync();
                await ManifestFailureRetriesAsync();
                await PrepareAppVersionChangeAsync();
                await PreparePendingRestoresBackupAsync();
                await PreparePendingWithoutBackupFallsBackAsync();
                await PrepareQuarantineAsync();
                await QuarantineRetriesWhenManifestChangesAsync();
                await RetryOnlyRetriesFallbackAsync();
                await BackupRulesAsync();
                await OldVersionKeepsPendingAsync();
                await StagingBeforeDownloadAsync();
                await StagingFailureAsync();
                await NoCatalogUpdateSkipsStagingAsync();
                await ActivationChecksHashesAsync();
                await CatalogOnlyActivationWritesPendingAsync();
                await MarkVerifiedSaveFailureAsync();
                await OuterCancellationDuringDownloadAsync();
                await CodeBundleIsDownloadedAsync();
                await PreLoadFailureFallsBackAsync();
                await PreLoadFailureWithoutVerifiedContentFallsBackAsync();
                await PreLoadFailureWithNoUsableOldVersionOnlyRetriesAsync();

                Debug.Log($"{Tag} DONE");
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: unexpected exception {e}");
            }
            finally
            {
                Destroy(gameObject);
            }
        }

        // ---- 纯 guard 判定 ----

        static void GuardDecisions()
        {
            Debug.Log($"{Tag} -- GuardDecisions");
            var manifest = NewManifest("catalog-1", "a");
            var guard = new HotUpdateGuard { appVersion = Application.version };

            Check(!guard.NeedsStaging(null), "no manifest: no staging");
            Check(!guard.NeedsStaging(EmptyManifest("catalog-1", "empty")), "empty manifest: no staging, so first install does not count");
            Check(guard.NeedsStaging(manifest), "a manifest with bundles and no verified content: staging is needed");
            Check(guard.BeginAttempt(manifest.contentHash, manifest.catalogHash, "runtime-1") && guard.pending.attempts == 1,
                "BeginAttempt writes pending with attempt 1");
            Check(!guard.IsQuarantined(manifest.contentHash, manifest.catalogHash), "one attempt is not quarantine");
            guard.BeginAttempt(manifest.contentHash, manifest.catalogHash, "runtime-1");
            Check(guard.IsQuarantined(manifest.contentHash, manifest.catalogHash), "two attempts of the same manifest and catalog: quarantine");

            guard.MarkVerified(manifest.contentHash, manifest.catalogHash);
            Check(guard.IsVerified(manifest.contentHash, manifest.catalogHash) && guard.pending == null,
                "MarkVerified writes verified content and clears pending");
            Check(!guard.NeedsStaging(manifest), "verified content does not need staging again");

            guard.BeginAttempt(manifest.contentHash, manifest.catalogHash, "runtime-2");
            var other = NewManifest("catalog-2", "b");
            Check(guard.ObserveManifest(other.contentHash, other.catalogHash) && guard.pending == null,
                "a different manifest clears pending and attempts");
            Check(guard.IsVerified(manifest.contentHash, manifest.catalogHash), "a different manifest keeps the verified content");

            guard.BeginAttempt(manifest.contentHash, manifest.catalogHash, "runtime-3");
            Check(guard.ResetForAppVersion("9.9.9") && guard.verified == null && guard.pending == null && guard.backup == null,
                "an app version change clears verified, pending and backup");
            Check(!guard.ResetForAppVersion("9.9.9"), "the same app version changes nothing");
        }

        /// <summary>
        /// 真文件的往返：JsonUtility 把 null 的嵌套对象写成 `{}`，读回来必须还原成 null，否则一次成功之后
        /// 下次启动会把空 pending/空备份当成“上次失败了”。（2026-10-31 真机/开发包演练发现的 bug。）
        /// </summary>
        static void GuardFileRoundTrip()
        {
            Debug.Log($"{Tag} -- GuardFileRoundTrip");
            // 用 persistentDataPath（WebGL 上是 IndexedDB 里的虚拟文件系统）；Path.GetTempPath 在浏览器上没有可靠位置。
            string path = Path.Combine(Application.persistentDataPath, HotUpdateGuardFile.FolderName, $"guard-test-{Guid.NewGuid():N}.json");
            var store = new HotUpdateGuardFile(path);
            try
            {
                var guard = new HotUpdateGuard
                {
                    appVersion = Application.version,
                    verified = new HotUpdateGuard.VerifiedContent { manifestHash = "manifest-1", catalogHash = "catalog-1" },
                };
                Check(store.Save(guard), "the guard file is written atomically");
                var loaded = store.Load();
                Check(loaded != null && loaded.verified != null && loaded.verified.manifestHash == "manifest-1",
                    "verified content survives the file round-trip");
                Check(loaded.pending == null && loaded.backup == null,
                    "empty pending and backup objects from JSON become null again");

                guard.BeginAttempt("manifest-2", "catalog-2", "runtime-2");
                guard.SetBackup(HotUpdateGuard.BackupInfo.RuntimeKind, "catalog-1");
                Check(store.Save(guard), "a guard with pending and backup is written");
                var loaded2 = store.Load();
                Check(loaded2.pending != null && loaded2.pending.attempts == 1 && loaded2.pending.manifestHash == "manifest-2"
                      && loaded2.backup != null && loaded2.backup.kind == HotUpdateGuard.BackupInfo.RuntimeKind
                      && loaded2.backup.catalogHash == "catalog-1",
                    "pending and backup survive the file round-trip");
            }
            finally
            {
                store.Delete();
            }
        }

        /// <summary>
        /// 开发者面板的 `Hot Update`（热更新流程）：guard 的一行说明要有已验证内容、pending 的次数/结果和备份；
        /// 这次启动的 guard 去向、补丁结果、失败原因、首场景，以及本机运行时目录缓存和备份文件夹都要列出来。
        /// </summary>
        static void StatusDescription()
        {
            Debug.Log($"{Tag} -- StatusDescription");
            var guard = new HotUpdateGuard
            {
                appVersion = "1.2.3",
                verified = new HotUpdateGuard.VerifiedContent { manifestHash = "manifest-123456789abc", catalogHash = "catalog-123456789abc" },
                pending = new HotUpdateGuard.PendingPatch
                {
                    manifestHash = "manifest-2", catalogHash = "catalog-2", attempts = 2, lastResult = "failed after loading code",
                },
                backup = new HotUpdateGuard.BackupInfo { kind = HotUpdateGuard.BackupInfo.RuntimeKind, catalogHash = "catalog-0" },
            };
            string line = HotUpdateStatus.DescribeGuard(guard);
            Check(line.Contains("verified manifest-123") && line.Contains("pending attempt 2")
                  && line.Contains("failed after loading code") && line.Contains("backup runtime"),
                $"the developer panel's guard summary has verified content, pending attempts/result and backup ({line})");

            try
            {
                HotUpdateStatus.RecordStartup(HotUpdateStartup.Restored);
                HotUpdateStatus.RecordPatch(HotUpdateOutcome.ContinueOldVersion, "the player chose the old version");
                HotUpdateStatus.RecordFailure("Initialization failed: test");
                HotUpdateStatus.RecordFirstSceneReached();
                string text = HotUpdateStatus.Describe();
                Check(text.Contains("Guard: Restored") && text.Contains("Patch: ContinueOldVersion: the player chose the old version")
                      && text.Contains("Failure: Initialization failed: test") && text.Contains("First scene: reached")
                      && text.Contains("Runtime catalog:") && text.Contains("Backup folder:"),
                    "the developer panel's status lists this start's guard/patch/failure/first scene and the local files");
            }
            finally
            {
                HotUpdateStatus.ResetSession();
            }
        }

        // ---- 正常/无补丁路径 ----

        async UniTask CorruptGuardUsesBaselineAsync()
        {
            Debug.Log($"{Tag} -- CorruptGuardUsesBaseline");
            _assets.ResetSimulation();
            var store = new MemoryGuardStore { Corrupt = true };
            var catalogs = new FakeCatalogStorage { Exists = true, CurrentHash = "unreadable", BackupExists = true };
            var flow = NewFlow(store, catalogs, new FakePrompts());

            var startup = await flow.PrepareBeforeInitializeAsync(CancellationToken.None);
            Check(startup == HotUpdateStartup.Normal && catalogs.Deletes == 1 && store.Deletes == 1,
                $"a corrupt guard file: delete the runtime catalog cache and start from the built-in baseline ({startup})");
            Check(!catalogs.BackupExists && catalogs.BackupsDeleted == 1,
                "a corrupt guard file: the old backup is deleted too");
            Check(flow.Guard.appVersion == Application.version && flow.Guard.pending == null && flow.Guard.verified == null,
                "a corrupt guard file: the state starts fresh, not permanently quarantined");
        }

        async UniTask EmptyManifestDoesNotCountAsync()
        {
            Debug.Log($"{Tag} -- EmptyManifestDoesNotCount");
            _assets.ResetSimulation();
            var store = new MemoryGuardStore();
            var catalogs = new FakeCatalogStorage();
            var prompts = new FakePrompts();
            var flow = NewFlow(store, catalogs, prompts);

            var startup = await flow.PrepareBeforeInitializeAsync(CancellationToken.None);
            var result = await flow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(EmptyManifest("catalog-1", "empty"))),
                CatalogStatus.UpToDate, CancellationToken.None);

            Check(startup == HotUpdateStartup.Normal && result.Outcome == HotUpdateOutcome.NoPatch,
                $"an empty manifest: no patch, normal startup ({startup}, {result.Outcome})");
            Check(prompts.NoticeCalls == 0 && _assets.PatchDownloadCalls == 0 && store.Saves == 0,
                "no notice, no download, no pending write (the first install does not enter the guard)");
        }

        async UniTask VerifiedPatchSkipsAsync()
        {
            Debug.Log($"{Tag} -- VerifiedPatchSkips");
            _assets.ResetSimulation();
            var manifest = NewManifest("catalog-1", "verified");
            var store = new MemoryGuardStore
            {
                Value = new HotUpdateGuard
                {
                    appVersion = Application.version,
                    verified = new HotUpdateGuard.VerifiedContent { manifestHash = manifest.contentHash, catalogHash = manifest.catalogHash },
                },
            };
            var prompts = new FakePrompts();
            var flow = NewFlow(store, new FakeCatalogStorage(), prompts);

            var result = await flow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(manifest)), CatalogStatus.UpToDate,
                CancellationToken.None);
            Check(result.Outcome == HotUpdateOutcome.Verified, $"verified content is not prepared again ({result.Outcome})");
            Check(prompts.NoticeCalls == 0 && _assets.PatchSizeCalls == 0 && _assets.PatchDownloadCalls == 0,
                "verified: no notice, no size query, no download");
        }

        async UniTask CachedPatchAsksForCodeVerificationAsync()
        {
            Debug.Log($"{Tag} -- CachedPatchAsksForCodeVerification");
            _assets.ResetSimulation();
            _assets.SimulatedPatchBytes = 0; // bundles are cached: 0 bytes left
            var manifest = NewManifest("catalog-1", "cached");
            var store = new MemoryGuardStore();
            var prompts = new FakePrompts();
            var flow = NewFlow(store, new FakeCatalogStorage(), prompts);

            var result = await flow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(manifest)), CatalogStatus.UpToDate,
                CancellationToken.None);
            Check(result.Outcome == HotUpdateOutcome.ReadyToStage, $"cached but unverified: still verifies code ({result.Outcome})");
            Check(prompts.NoticeCalls == 0 && _assets.PatchDownloadCalls == 0,
                "0 bytes left: no notice and no download");
            Check(store.Saves == 0 && flow.Guard.pending == null, "the download stage does not write pending");

            Check(flow.BeginAttempt(manifest) && flow.Guard.pending.attempts == 1,
                "BeginAttempt writes pending when the caller actually stages");
            Check(flow.BeginAttempt(manifest) && flow.Guard.pending.attempts == 2,
                "a second start of the same content counts up");
            Check(flow.MarkVerified(manifest) && flow.Guard.verified != null && flow.Guard.pending == null,
                "the first successful scene marks it verified and clears pending");
        }

        UniTask AttemptWriteFailureStopsStagingAsync()
        {
            Debug.Log($"{Tag} -- AttemptWriteFailureStopsStaging");
            _assets.ResetSimulation();
            _assets.SimulatedPatchBytes = 0;
            var manifest = NewManifest("catalog-1", "write-fail");
            var store = new MemoryGuardStore { SaveOk = false };
            var flow = NewFlow(store, new FakeCatalogStorage(), new FakePrompts());

            Check(!flow.BeginAttempt(manifest) && store.Saves == 1,
                "a failed pending write refuses staging (crash detection would be lost)");
            return UniTask.CompletedTask;
        }

        // ---- 下载和窗口 ----

        async UniTask PatchDownloadsAfterNoticeAsync()
        {
            Debug.Log($"{Tag} -- PatchDownloadsAfterNotice");
            _assets.ResetSimulation();
            _assets.SimulatedPatchBytes = 3 * 1024 * 1024;
            _assets.PatchDownloadFrames = 4;
            var manifest = NewManifest("catalog-1", "download");
            var store = new MemoryGuardStore();
            var prompts = new FakePrompts();
            var flow = NewFlow(store, new FakeCatalogStorage(), prompts);

            var result = await flow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(manifest)), CatalogStatus.UpToDate,
                CancellationToken.None);

            Check(result.Outcome == HotUpdateOutcome.ReadyToStage, $"after the notice and download: ready to stage ({result.Outcome})");
            Check(prompts.NoticeCalls == 1 && prompts.LastNoticeBytes == 3 * 1024 * 1024 && !prompts.LastNoticeMobile,
                $"one notice with the exact remaining size ({prompts.NoticeCalls}, {RemoteContent.FormatSize(prompts.LastNoticeBytes)})");
            Check(_assets.PatchDownloadCalls == 1 && _assets.LastPatchFiles.SequenceEqual(new[] { manifest.bundles[0].file }),
                "only the manifest bundle is downloaded, by file name");
            Check(prompts.Progress.Count >= 4 && IsMonotonic(prompts.Progress) && prompts.Progress[prompts.Progress.Count - 1].Percent == 1f,
                $"download progress is monotonic and ends at 100% ({prompts.Progress.Count} reports)");
            Check(prompts.Progress.All(p => p.TotalBytes == 3 * 1024 * 1024) &&
                  prompts.Progress[prompts.Progress.Count - 1].DownloadedBytes == 3 * 1024 * 1024,
                "progress reports the actual total and downloaded bytes, not just a monotonic percentage");
            Check(store.Saves == 0 && flow.Guard.pending == null,
                "the notice and download do not write pending; it is written only before loading code");
        }

        async UniTask WebGlNoticeUsesManifestTotalAsync()
        {
            Debug.Log($"{Tag} -- WebGlNoticeUsesManifestTotal");
            _assets.ResetSimulation();
            _assets.SimulatedPatchBytes = 3 * 1024 * 1024; // no cache API: the size query reports the full bundle
            var manifest = NewManifest("catalog-1", "webgl");
            var prompts = new FakePrompts();
            var flow = NewFlow(new MemoryGuardStore(), new FakeCatalogStorage(), prompts, o => o.EstimatedSize = true);

            var result = await flow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(manifest)), CatalogStatus.UpToDate,
                CancellationToken.None);
            Check(result.Outcome == HotUpdateOutcome.ReadyToStage && prompts.LastNoticeEstimated,
                $"WebGL: the notice is marked estimated ({result.Outcome})");
            Check(prompts.LastNoticeBytes == manifest.TotalBytes,
                $"WebGL: the notice shows the manifest's total bytes, not the per-call size ({prompts.LastNoticeBytes} vs {manifest.TotalBytes})");
        }

        async UniTask NoticeQuitDoesNotCountAsync()
        {
            Debug.Log($"{Tag} -- NoticeQuitDoesNotCount");
            _assets.ResetSimulation();
            _assets.SimulatedPatchBytes = 1000;
            var store = new MemoryGuardStore();
            var prompts = new FakePrompts { NoticeResult = false };
            var flow = NewFlow(store, new FakeCatalogStorage(), prompts);

            var result = await flow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(NewManifest("catalog-1", "quit"))),
                CatalogStatus.UpToDate, CancellationToken.None);
            Check(result.Outcome == HotUpdateOutcome.Quit, $"closing the notice quits ({result.Outcome})");
            Check(_assets.PatchDownloadCalls == 0 && store.Saves == 0 && flow.Guard.pending == null,
                "quitting at the notice downloads nothing and does not count as an attempt");
        }

        async UniTask BackDuringDownloadQuitsAsync()
        {
            Debug.Log($"{Tag} -- BackDuringDownloadQuits");
            _assets.ResetSimulation();
            _assets.SimulatedPatchBytes = 1000;
            _assets.PatchDownloadFrames = 8;
            var prompts = new FakePrompts { BackResult = true, BackDelayFrames = 2 };
            var store = new MemoryGuardStore();
            var flow = NewFlow(store, new FakeCatalogStorage(), prompts);

            var result = await flow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(NewManifest("catalog-1", "back-download"))),
                CatalogStatus.UpToDate, CancellationToken.None);
            Check(result.Outcome == HotUpdateOutcome.Quit,
                $"back during the patch download quits ({result.Outcome})");
            Check(prompts.NoticeCalls == 1 && _assets.PatchDownloadCalls == 1,
                "the notice was accepted and the download was cancelled");
            Check(store.Saves == 0 && flow.Guard.pending == null,
                "quitting during the download does not write pending or count an attempt");
        }

        async UniTask NetworkFailureRetriesAutomaticallyAsync()
        {
            Debug.Log($"{Tag} -- NetworkFailureRetriesAutomatically");
            _assets.ResetSimulation();
            _assets.SimulatedPatchBytes = 1000;
            _assets.PatchDownloadFrames = 2;
            _assets.FailNextPatchDownload(FlakyAssetManager.DownloadError(DownloadErrorKind.Network), 0.5f);
            _assets.FailNextPatchDownload(FlakyAssetManager.DownloadError(DownloadErrorKind.Network, 503), 0.5f);
            var prompts = new FakePrompts();
            var flow = NewFlow(new MemoryGuardStore(), new FakeCatalogStorage(), prompts);

            var result = await flow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(NewManifest("catalog-1", "retry"))),
                CatalogStatus.UpToDate, CancellationToken.None);
            Check(result.Outcome == HotUpdateOutcome.ReadyToStage && _assets.PatchDownloadCalls == 3 && prompts.FailureCalls == 0,
                $"1 + 2 automatic network retries, no failure window ({result.Outcome}, {_assets.PatchDownloadCalls} calls)");
            Check(prompts.NoticeCalls == 1, "the notice is shown only once across automatic retries");
            Check(prompts.Progress.Count > 0 && prompts.Progress[prompts.Progress.Count - 1].Percent == 1f,
                "progress still ends at 100% after retries");
        }

        async UniTask ContentFailureRetriesAutomaticallyAsync()
        {
            Debug.Log($"{Tag} -- ContentFailureRetriesAutomatically");
            _assets.ResetSimulation();
            _assets.SimulatedPatchBytes = 1000;
            _assets.PatchDownloadFrames = 2;
            _assets.FailNextPatchDownload(FlakyAssetManager.DownloadError(DownloadErrorKind.Content, 404), 0.5f);
            var prompts = new FakePrompts();
            var flow = NewFlow(new MemoryGuardStore(), new FakeCatalogStorage(), prompts);

            var result = await flow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(NewManifest("catalog-1", "content-retry"))),
                CatalogStatus.UpToDate, CancellationToken.None);
            Check(result.Outcome == HotUpdateOutcome.ReadyToStage && _assets.PatchDownloadCalls == 2 && prompts.FailureCalls == 0,
                $"content failures are retried too, before the failure window ({result.Outcome}, {_assets.PatchDownloadCalls} calls)");
        }

        async UniTask PersistentFailureContinuesOldVersionAsync()
        {
            Debug.Log($"{Tag} -- PersistentFailureContinuesOldVersion");
            _assets.ResetSimulation();
            _assets.SimulatedPatchBytes = 1000;
            for (int i = 0; i < 3; i++) _assets.FailNextPatchDownload(FlakyAssetManager.DownloadError(DownloadErrorKind.Network));
            var prompts = new FakePrompts();
            prompts.FailureChoices.Enqueue(HotUpdateFailureChoice.OldVersion);
            var store = new MemoryGuardStore();
            var catalogs = new FakeCatalogStorage();
            var flow = NewFlow(store, catalogs, prompts);

            var result = await flow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(NewManifest("catalog-1", "fail-old"))),
                CatalogStatus.UpToDate, CancellationToken.None);
            Check(result.Outcome == HotUpdateOutcome.ContinueOldVersion, $"after the failure window: continue old ({result.Outcome})");
            Check(prompts.FailureCalls == 1 && prompts.LastCanContinueOldVersion == CanContinueOldVersionOnThisPlatform(),
                $"the failure window offers old version only when this platform can continue (offered {prompts.LastCanContinueOldVersion})");
            Check(catalogs.Deletes == 1 && !catalogs.Exists,
                "continuing old deletes an unverified active catalog and runs the built-in baseline");
            Check(store.Saves == 0 && flow.Guard.pending == null, "no pending was written on the download path");
        }

        async UniTask PersistentFailureRetrySucceedsAsync()
        {
            Debug.Log($"{Tag} -- PersistentFailureRetrySucceeds");
            _assets.ResetSimulation();
            _assets.SimulatedPatchBytes = 1000;
            for (int i = 0; i < 3; i++) _assets.FailNextPatchDownload(FlakyAssetManager.DownloadError(DownloadErrorKind.Network));
            var prompts = new FakePrompts();
            prompts.FailureChoices.Enqueue(HotUpdateFailureChoice.Retry);
            var flow = NewFlow(new MemoryGuardStore(), new FakeCatalogStorage(), prompts);

            var result = await flow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(NewManifest("catalog-1", "fail-retry"))),
                CatalogStatus.UpToDate, CancellationToken.None);
            Check(result.Outcome == HotUpdateOutcome.ReadyToStage && prompts.NoticeCalls == 1 && prompts.FailureCalls == 1,
                $"retry from the failure window succeeds without showing the notice again ({result.Outcome})");
            Check(_assets.PatchDownloadCalls == 4, $"the retry downloads again ({_assets.PatchDownloadCalls} calls)");
        }

        async UniTask DiskSpaceBlocksDownloadAsync()
        {
            Debug.Log($"{Tag} -- DiskSpaceBlocksDownload");
            _assets.ResetSimulation();
            _assets.SimulatedPatchBytes = 100 * 1024 * 1024;
            var prompts = new FakePrompts();
            long free = 1024;
            prompts.StorageChoices.Enqueue(true);
            prompts.OnStorageShown = () => free = long.MaxValue;
            var flow = NewFlow(new MemoryGuardStore(), new FakeCatalogStorage(), prompts, o => o.FreeDiskBytes = () => free);

            var result = await flow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(NewManifest("catalog-1", "disk"))),
                CatalogStatus.UpToDate, CancellationToken.None);
            Check(result.Outcome == HotUpdateOutcome.ReadyToStage && prompts.StorageCalls == 1 && prompts.NoticeCalls == 1,
                $"not enough disk: 'storage full' first, then the notice after retry ({result.Outcome})");
            Check(_assets.PatchDownloadCalls == 1, "it downloads only after the disk check passes");

            // 玩家不清理、关掉：不下载、不写 pending。
            _assets.ResetSimulation();
            _assets.SimulatedPatchBytes = 1000;
            free = 1;
            var quitPrompts = new FakePrompts();
            quitPrompts.StorageChoices.Enqueue(false);
            var quitFlow = NewFlow(new MemoryGuardStore(), new FakeCatalogStorage(), quitPrompts, o => o.FreeDiskBytes = () => free);
            var quit = await quitFlow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(NewManifest("catalog-2", "disk-quit"))),
                CatalogStatus.UpToDate, CancellationToken.None);
            Check(quit.Outcome == HotUpdateOutcome.Quit && _assets.PatchDownloadCalls == 0 && quitPrompts.NoticeCalls == 0,
                "quitting at 'not enough storage' never downloads and never shows the notice");
        }

        async UniTask MobileDataNoticeAsync()
        {
            Debug.Log($"{Tag} -- MobileDataNotice");
            _assets.ResetSimulation();
            _assets.SimulatedPatchBytes = 2 * 1024 * 1024;
            var prompts = new FakePrompts();
            var flow = NewFlow(new MemoryGuardStore(), new FakeCatalogStorage(), prompts, o => o.IsOnCarrierData = () => true);

            var result = await flow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(NewManifest("catalog-1", "mobile"))),
                CatalogStatus.UpToDate, CancellationToken.None);
            Check(result.Outcome == HotUpdateOutcome.ReadyToStage && _assets.PatchDownloadCalls == 1,
                "confirming the mobile-data notice downloads the patch");
            Check(prompts.NoticeCalls == 1 && prompts.LastNoticeMobile,
                "the notice says the download uses mobile data; its OK is the patch's own authorization");
        }

        async UniTask SwitchingToMobileDataPausesAsync()
        {
            Debug.Log($"{Tag} -- SwitchingToMobileDataPauses");
            _assets.ResetSimulation();
            _assets.SimulatedPatchBytes = 3 * 1024 * 1024;
            _assets.PatchDownloadFrames = 8;
            bool carrier = false;
            var prompts = new FakePrompts();
            prompts.MobileChoices.Enqueue(false);
            prompts.OnProgress = p => carrier = p.DownloadedBytes > 0; // after the first byte, the network becomes mobile data
            var flow = NewFlow(new MemoryGuardStore(), new FakeCatalogStorage(), prompts, o =>
            {
                o.IsOnCarrierData = () => carrier;
                o.MobileDataCheckSeconds = 0f;
            });

            var result = await flow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(NewManifest("catalog-1", "switch"))),
                CatalogStatus.UpToDate, CancellationToken.None);
            Check(prompts.MobileCalls == 1 && result.Outcome == HotUpdateOutcome.ContinueOldVersion,
                $"switching to mobile data pauses and asks; declining continues old ({result.Outcome})");
            long mobileRemaining = RemainingAtMobileCall(prompts);
            Check(_assets.PatchDownloadCalls == 1 && prompts.LastMobileBytes == mobileRemaining
                  && mobileRemaining > 0 && mobileRemaining < _assets.SimulatedPatchBytes,
                $"the canceled first download is not counted as a second attempt, and the mobile prompt uses the real remaining from the progress " +
                $"({_assets.PatchDownloadCalls} calls, {prompts.LastMobileBytes} left of {_assets.SimulatedPatchBytes})");

            // 同意继续：授权后接着下。
            _assets.ResetSimulation();
            _assets.SimulatedPatchBytes = 3 * 1024 * 1024;
            _assets.PatchDownloadFrames = 8;
            carrier = false;
            var acceptPrompts = new FakePrompts();
            acceptPrompts.MobileChoices.Enqueue(true);
            acceptPrompts.OnProgress = p => carrier = p.DownloadedBytes > 0;
            var acceptFlow = NewFlow(new MemoryGuardStore(), new FakeCatalogStorage(), acceptPrompts, o =>
            {
                o.IsOnCarrierData = () => carrier;
                o.MobileDataCheckSeconds = 0f;
            });
            var accepted = await acceptFlow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(NewManifest("catalog-2", "switch-ok"))),
                CatalogStatus.UpToDate, CancellationToken.None);
            long acceptRemaining = RemainingAtMobileCall(acceptPrompts);
            Check(accepted.Outcome == HotUpdateOutcome.ReadyToStage && acceptPrompts.MobileCalls == 1 && _assets.PatchDownloadCalls == 2
                  && acceptPrompts.LastMobileBytes == acceptRemaining && acceptRemaining > 0 && acceptRemaining < _assets.SimulatedPatchBytes,
                $"continuing over mobile data resumes the download; its prompt also used the real remaining ({accepted.Outcome}, " +
                $"{_assets.PatchDownloadCalls} calls, {acceptPrompts.LastMobileBytes} left)");
        }

        async UniTask ManifestFailureRetriesAsync()
        {
            Debug.Log($"{Tag} -- ManifestFailureRetries");
            _assets.ResetSimulation();
            _assets.SimulatedPatchBytes = 0;
            var reader = new ManifestReader()
                .Then(HotUpdateManifest.Failed("patch_manifest.json is not on the server"), HotUpdateManifest.Ok(NewManifest("catalog-1", "manifest")));
            var prompts = new FakePrompts();
            prompts.FailureChoices.Enqueue(HotUpdateFailureChoice.Retry);
            var flow = NewFlow(new MemoryGuardStore(), new FakeCatalogStorage(), prompts);

            var result = await flow.RunAsync(reader.Read, CatalogStatus.UpToDate, CancellationToken.None);
            Check(reader.Calls == 2 && result.Outcome == HotUpdateOutcome.ReadyToStage,
                $"a failed manifest opens the failure window; Retry reads it again ({reader.Calls} reads, {result.Outcome})");
            Check(prompts.FailureCalls == 1 && prompts.LastCanContinueOldVersion == CanContinueOldVersionOnThisPlatform(),
                $"the manifest failure window offers old version only when this platform can continue (offered {prompts.LastCanContinueOldVersion})");

            var oldPrompts = new FakePrompts();
            oldPrompts.FailureChoices.Enqueue(HotUpdateFailureChoice.OldVersion);
            var oldFlow = NewFlow(new MemoryGuardStore(), new FakeCatalogStorage(), oldPrompts);
            var old = await oldFlow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Failed("bad manifest")), CatalogStatus.UpToDate,
                CancellationToken.None);
            Check(old.Outcome == HotUpdateOutcome.ContinueOldVersion, $"choosing old on a bad manifest continues old ({old.Outcome})");
        }

        // ---- 初始化之前：应用版本、pending、恢复/隔离 ----

        async UniTask PrepareAppVersionChangeAsync()
        {
            Debug.Log($"{Tag} -- PrepareAppVersionChange");
            _assets.ResetSimulation();
            var manifest = NewManifest("catalog-1", "version");
            var store = new MemoryGuardStore
            {
                Value = new HotUpdateGuard
                {
                    appVersion = "0.0.9",
                    verified = new HotUpdateGuard.VerifiedContent { manifestHash = "old", catalogHash = "old" },
                    pending = new HotUpdateGuard.PendingPatch { manifestHash = "old", catalogHash = "old", attempts = 1 },
                    backup = new HotUpdateGuard.BackupInfo { kind = HotUpdateGuard.BackupInfo.RuntimeKind, catalogHash = "old" },
                },
            };
            var catalogs = new FakeCatalogStorage { Exists = true, CurrentHash = "old", BackupExists = true };
            var flow = NewFlow(store, catalogs, new FakePrompts());

            var startup = await flow.PrepareBeforeInitializeAsync(CancellationToken.None);
            Check(startup == HotUpdateStartup.Normal && catalogs.Deletes == 1 && store.Deletes == 1,
                $"app version changed: delete the runtime catalog cache and the guard ({startup})");
            Check(!catalogs.BackupExists && catalogs.BackupsDeleted == 1,
                "app version changed: the backup is deleted too");
            Check(flow.Guard.appVersion == Application.version && flow.Guard.verified == null && flow.Guard.pending == null && flow.Guard.backup == null,
                "app version changed: verified, pending and backup are cleared");

            var deleteFails = new FakeCatalogStorage { DeleteOk = false };
            var failFlow = NewFlow(new MemoryGuardStore
            {
                Value = new HotUpdateGuard { appVersion = "0.0.9", verified = new HotUpdateGuard.VerifiedContent { manifestHash = "old", catalogHash = "old" } },
            }, deleteFails, new FakePrompts());
            Check(await failFlow.PrepareBeforeInitializeAsync(CancellationToken.None) == HotUpdateStartup.RetryOnly,
                "if the old runtime catalog cannot be deleted after an app version change, only retry is possible");
        }

        async UniTask PreparePendingRestoresBackupAsync()
        {
            Debug.Log($"{Tag} -- PreparePendingRestoresBackup");
            _assets.ResetSimulation();
            _assets.SimulatedPatchBytes = 0;
            var manifest = NewManifest("catalog-1", "pending");
            var store = SeedPending(manifest, attempts: 1, backup: true);
            var catalogs = new FakeCatalogStorage();
            var flow = NewFlow(store, catalogs, new FakePrompts());
            var startup = await flow.PrepareBeforeInitializeAsync(CancellationToken.None);
            Check(startup == HotUpdateStartup.Restored && catalogs.Restores == 1,
                $"pending attempt 1 + backup: restore before Addressables initializes ({startup})");
            Check(flow.Guard.pending != null && flow.Guard.pending.attempts == 1,
                "restoring is not a new attempt; the count stays 1");

            var result = await flow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(manifest)), CatalogStatus.UpToDate,
                CancellationToken.None);
            Check(result.Outcome == HotUpdateOutcome.ReadyToStage, "after restoring, the new patch is tried again");
        }

        async UniTask PreparePendingWithoutBackupFallsBackAsync()
        {
            Debug.Log($"{Tag} -- PreparePendingWithoutBackupFallsBack");
            var manifest = NewManifest("catalog-1", "baseline");
            var store = SeedPending(manifest, attempts: 1, backup: false);
            var catalogs = new FakeCatalogStorage();
            var flow = NewFlow(store, catalogs, new FakePrompts());
            var startup = await flow.PrepareBeforeInitializeAsync(CancellationToken.None);
            Check(startup == HotUpdateStartup.BaselineFallback && catalogs.Deletes == 1,
                $"pending attempt 1 without a backup: delete the runtime catalog cache, use the built-in baseline ({startup})");

            var failedDelete = new FakeCatalogStorage { DeleteOk = false };
            var failFlow = NewFlow(SeedPending(manifest, attempts: 1, backup: false), failedDelete, new FakePrompts());
            Check(await failFlow.PrepareBeforeInitializeAsync(CancellationToken.None) == HotUpdateStartup.RetryOnly,
                "pending without a backup and the cache cannot be deleted: only retry");
        }

        async UniTask PrepareQuarantineAsync()
        {
            Debug.Log($"{Tag} -- PrepareQuarantine");
            var manifest = NewManifest("catalog-1", "quarantine");
            var store = SeedPending(manifest, attempts: HotUpdateGuard.QuarantineAttempts, backup: true);
            var catalogs = new FakeCatalogStorage();
            var prompts = new FakePrompts();
            var flow = NewFlow(store, catalogs, prompts);
            var startup = await flow.PrepareBeforeInitializeAsync(CancellationToken.None);
            Check(startup == HotUpdateStartup.Quarantined && catalogs.Restores == 1,
                $"2 failed starts with the same content: quarantine and restore the backup ({startup})");

            var result = await flow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(manifest)), CatalogStatus.UpToDate,
                CancellationToken.None);
            Check(result.Outcome == HotUpdateOutcome.ContinueOldVersion && prompts.NoticeCalls == 0 && _assets.PatchDownloadCalls == 0,
                "a quarantined manifest does not download or verify again; it runs the previous usable version");
        }

        async UniTask QuarantineRetriesWhenManifestChangesAsync()
        {
            Debug.Log($"{Tag} -- QuarantineRetriesWhenManifestChanges");
            _assets.ResetSimulation();
            _assets.SimulatedPatchBytes = 0;
            var oldManifest = NewManifest("catalog-1", "old");
            var newManifest = NewManifest("catalog-2", "new");
            var store = SeedPending(oldManifest, attempts: HotUpdateGuard.QuarantineAttempts, backup: true);
            var prompts = new FakePrompts();
            var flow = NewFlow(store, new FakeCatalogStorage(), prompts);
            await flow.PrepareBeforeInitializeAsync(CancellationToken.None);

            var result = await flow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(newManifest)), CatalogStatus.UpToDate,
                CancellationToken.None);
            Check(result.Outcome == HotUpdateOutcome.ReadyToStage,
                $"a changed manifest hash retries automatically even after quarantine ({result.Outcome})");
            Check(flow.Guard.pending == null && flow.Guard.verified == null,
                "the new manifest clears pending; the old verified content stays (there was none here)");
        }

        async UniTask RetryOnlyRetriesFallbackAsync()
        {
            Debug.Log($"{Tag} -- RetryOnlyRetriesFallback");
            _assets.ResetSimulation();
            _assets.SimulatedPatchBytes = 0;
            var manifest = NewManifest("catalog-1", "retry-only");
            var catalogs = new FakeCatalogStorage { DeleteOk = false };
            var prompts = new FakePrompts();
            prompts.FailureChoices.Enqueue(HotUpdateFailureChoice.Retry);
            prompts.OnFailureShown = () => catalogs.DeleteOk = true; // the retry can delete it this time
            var flow = NewFlow(SeedPending(manifest, attempts: 1, backup: false), catalogs, prompts);

            var startup = await flow.PrepareBeforeInitializeAsync(CancellationToken.None);
            Check(startup == HotUpdateStartup.RetryOnly, $"no backup and delete failed: startup is RetryOnly ({startup})");

            var result = await flow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(manifest)), CatalogStatus.UpToDate,
                CancellationToken.None);
            Check(prompts.FailureCalls == 1 && !prompts.LastCanContinueOldVersion,
                "RetryOnly shows retry without 'continue with the old version'");
            Check(result.Outcome == HotUpdateOutcome.ReadyToStage,
                $"retrying RetryOnly deletes the cache and continues on the baseline ({result.Outcome})");

            // 空清单也要先处理 RetryOnly：坏目录不能因为“没有补丁”就继续用。
            var empty = EmptyManifest("catalog-1", "retry-only-empty");
            var emptyCatalogs = new FakeCatalogStorage { DeleteOk = false };
            var emptyPrompts = new FakePrompts();
            emptyPrompts.FailureChoices.Enqueue(HotUpdateFailureChoice.Retry);
            emptyPrompts.OnFailureShown = () => emptyCatalogs.DeleteOk = true;
            var emptyFlow = NewFlow(SeedPending(manifest, attempts: 1, backup: false), emptyCatalogs, emptyPrompts);
            await emptyFlow.PrepareBeforeInitializeAsync(CancellationToken.None);
            var emptyResult = await emptyFlow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(empty)), CatalogStatus.UpToDate,
                CancellationToken.None);
            Check(emptyResult.Outcome == HotUpdateOutcome.NoPatch && emptyPrompts.FailureCalls == 1 && !emptyPrompts.LastCanContinueOldVersion,
                $"RetryOnly with an empty manifest still asks to retry before continuing ({emptyResult.Outcome})");

            // 目录检查离线也要先处理 RetryOnly：坏目录不能因为“离线”就直接继续。
            var offlineCatalogs = new FakeCatalogStorage { DeleteOk = false };
            var offlinePrompts = new FakePrompts();
            offlinePrompts.FailureChoices.Enqueue(HotUpdateFailureChoice.Retry);
            offlinePrompts.OnFailureShown = () => offlineCatalogs.DeleteOk = true;
            var offlineFlow = NewFlow(SeedPending(manifest, attempts: 1, backup: false), offlineCatalogs, offlinePrompts);
            await offlineFlow.PrepareBeforeInitializeAsync(CancellationToken.None);
            var offlineResult = await offlineFlow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(manifest)),
                CatalogStatus.Offline, CancellationToken.None);
            Check(offlineResult.Outcome == HotUpdateOutcome.Continue && offlinePrompts.FailureCalls == 1 && offlineCatalogs.Deletes >= 2,
                $"RetryOnly is retried before the offline early return ({offlineResult.Outcome})");

            // 清单也读不到时，“重试”要先重试回退，不能只在读清单成功后处理。
            var failedReadCatalogs = new FakeCatalogStorage { DeleteOk = false };
            var failedReadPrompts = new FakePrompts();
            failedReadPrompts.FailureChoices.Enqueue(HotUpdateFailureChoice.Retry);
            failedReadPrompts.FailureChoices.Enqueue(HotUpdateFailureChoice.OldVersion);
            failedReadPrompts.OnFailureShown = () => failedReadCatalogs.DeleteOk = true;
            var failedReadFlow = NewFlow(SeedPending(manifest, attempts: 1, backup: false), failedReadCatalogs, failedReadPrompts);
            await failedReadFlow.PrepareBeforeInitializeAsync(CancellationToken.None);
            int reads = 0;
            var failedReadResult = await failedReadFlow.RunAsync(_ =>
            {
                reads++;
                return UniTask.FromResult(HotUpdateManifest.Failed("the manifest is not reachable"));
            }, CatalogStatus.UpToDate, CancellationToken.None);
            Check(failedReadResult.Outcome == HotUpdateOutcome.ContinueOldVersion && failedReadCatalogs.Deletes >= 2 && reads == 1,
                $"RetryOnly retries the fallback before reading the manifest again ({failedReadResult.Outcome})");
        }

        async UniTask BackupRulesAsync()
        {
            Debug.Log($"{Tag} -- BackupRules");
            var verified = new HotUpdateGuard.VerifiedContent { manifestHash = "m", catalogHash = "catalog-1" };
            var store = new MemoryGuardStore { Value = new HotUpdateGuard { appVersion = Application.version, verified = verified } };
            var catalogs = new FakeCatalogStorage { Exists = true, CurrentHash = "catalog-1" };
            var flow = NewFlow(store, catalogs, new FakePrompts());
            Check(await flow.BackupBeforeActivationAsync(CancellationToken.None) && catalogs.Backups == 1,
                "verified current catalog: back it up before activation");
            Check(flow.Guard.backup != null && !flow.Guard.backup.IsBaseline && flow.Guard.backup.catalogHash == "catalog-1",
                "the backup records the runtime catalog and its hash");

            var unverified = new MemoryGuardStore { Value = new HotUpdateGuard { appVersion = Application.version, verified = verified } };
            var changed = new FakeCatalogStorage { Exists = true, CurrentHash = "different" };
            var changedFlow = NewFlow(unverified, changed, new FakePrompts());
            Check(!await changedFlow.BackupBeforeActivationAsync(CancellationToken.None) && changed.Backups == 0 && changedFlow.Guard.backup == null,
                "an unverified current catalog does not overwrite or create a backup");

            var baselineStore = new MemoryGuardStore { Value = new HotUpdateGuard { appVersion = Application.version } };
            var baseline = new FakeCatalogStorage { Exists = false };
            var baselineFlow = NewFlow(baselineStore, baseline, new FakePrompts());
            Check(await baselineFlow.BackupBeforeActivationAsync(CancellationToken.None) && baselineFlow.Guard.backup.IsBaseline,
                "no verified content and no runtime catalog: backup is the built-in baseline marker");

            var existingStore = new MemoryGuardStore
            {
                Value = new HotUpdateGuard
                {
                    appVersion = Application.version,
                    verified = verified,
                    backup = new HotUpdateGuard.BackupInfo { kind = HotUpdateGuard.BackupInfo.RuntimeKind, catalogHash = "older" },
                },
            };
            var existing = new FakeCatalogStorage { Exists = true, CurrentHash = "catalog-1" };
            var existingFlow = NewFlow(existingStore, existing, new FakePrompts());
            Check(await existingFlow.BackupBeforeActivationAsync(CancellationToken.None) && existing.Backups == 1
                  && existingFlow.Guard.backup.catalogHash == "catalog-1",
                "a verified current catalog refreshes an existing backup (the rollback target moves forward)");

            var keepStore = new MemoryGuardStore
            {
                Value = new HotUpdateGuard
                {
                    appVersion = Application.version,
                    verified = verified,
                    backup = new HotUpdateGuard.BackupInfo { kind = HotUpdateGuard.BackupInfo.RuntimeKind, catalogHash = "older" },
                },
            };
            var keep = new FakeCatalogStorage { Exists = true, CurrentHash = "different" };
            var keepFlow = NewFlow(keepStore, keep, new FakePrompts());
            Check(await keepFlow.BackupBeforeActivationAsync(CancellationToken.None) && keep.Backups == 0
                  && keepFlow.Guard.backup.catalogHash == "older",
                "an unverified current catalog keeps the existing backup");

            var keepBaselineStore = new MemoryGuardStore
            {
                Value = new HotUpdateGuard
                {
                    appVersion = Application.version,
                    backup = new HotUpdateGuard.BackupInfo { kind = HotUpdateGuard.BackupInfo.RuntimeKind, catalogHash = "older" },
                },
            };
            var keepBaseline = new FakeCatalogStorage { Exists = false };
            var keepBaselineFlow = NewFlow(keepBaselineStore, keepBaseline, new FakePrompts());
            Check(await keepBaselineFlow.BackupBeforeActivationAsync(CancellationToken.None) && keepBaseline.Backups == 0
                  && keepBaselineFlow.Guard.backup.catalogHash == "older",
                "a baseline with an existing backup keeps it");

            var webglStore = new MemoryGuardStore { Value = new HotUpdateGuard { appVersion = Application.version, verified = verified } };
            var webgl = new FakeCatalogStorage { Exists = false, CurrentHash = null, SupportsRuntimeCatalogValue = false };
            var webglFlow = NewFlow(webglStore, webgl, new FakePrompts());
            Check(await webglFlow.BackupBeforeActivationAsync(CancellationToken.None) && webglFlow.Guard.backup.IsBaseline,
                "a platform without a runtime catalog (WebGL): the backup is the built-in baseline marker");

            var unsavedStore = new MemoryGuardStore
            {
                Value = new HotUpdateGuard { appVersion = Application.version, verified = verified },
                SaveOk = false,
            };
            var unsavedCatalogs = new FakeCatalogStorage { Exists = true, CurrentHash = "catalog-1" };
            var unsavedFlow = NewFlow(unsavedStore, unsavedCatalogs, new FakePrompts());
            Check(!await unsavedFlow.BackupBeforeActivationAsync(CancellationToken.None) && unsavedCatalogs.Backups == 1 && unsavedStore.Saves == 1,
                "the backup folder was written but the guard file could not be saved: do not activate");
        }

        /// <summary>
        /// “用旧版本继续”不是成功：pending 和次数要留到进第一个场景成功、清单 hash 变化或应用版本变化才清；
        /// 否则连续失败永远到不了 2 次，隔离不会触发（见 `docs/modules/assets-and-hot-update.md` 的 5.5）。
        /// </summary>
        async UniTask OldVersionKeepsPendingAsync()
        {
            Debug.Log($"{Tag} -- OldVersionKeepsPending");
            _assets.ResetSimulation();
            _assets.SimulateStaging = true;
            _assets.SimulatedStagedHash = "catalog-1";
            _assets.SimulatedPatchBytes = 0;
            var manifest = NewManifest("catalog-1", "keep-pending");
            var store = SeedPending(manifest, attempts: 1, backup: true);
            store.Value.verified = new HotUpdateGuard.VerifiedContent { manifestHash = "old", catalogHash = "catalog-0" };
            var catalogs = new FakeCatalogStorage { Exists = true, CurrentHash = "catalog-0" };
            var flow = NewFlow(store, catalogs, new FakePrompts());

            await flow.PrepareBeforeInitializeAsync(CancellationToken.None);
            AttachSigned(flow, "catalog-1");
            var result = await flow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(manifest)), CatalogStatus.Updated, CancellationToken.None);
            Check(result.Outcome == HotUpdateOutcome.ReadyToStage && flow.StagedCatalog != null,
                $"the patch is ready for code verification ({result.Outcome})");

            var outcome = await flow.FallbackToOldVersionAsync(CancellationToken.None);
            Check(outcome == HotUpdateOutcome.ContinueOldVersion && flow.Guard.pending != null && flow.Guard.pending.attempts == 1,
                "continuing with the old version keeps the pending attempt (only a successful login clears it)");
        }

        // ---- 暂存与激活 ----

        async UniTask StagingBeforeDownloadAsync()
        {
            Debug.Log($"{Tag} -- StagingBeforeDownload");
            _assets.ResetSimulation();
            _assets.SimulateStaging = true;
            _assets.SimulatedStagedHash = "catalog-1";
            _assets.SimulatedPatchBytes = 1000;
            var manifest = NewManifest("catalog-1", "stage");
            var catalogs = new FakeCatalogStorage { Exists = true, CurrentHash = "catalog-0" };
            var prompts = new FakePrompts();
            var flow = NewFlow(new MemoryGuardStore(), catalogs, prompts);
            // 签名源在 RunAsync 之前暂存（stage 记在 RunAsync 之前，和 Download 的先后关系仍由 Order 证明）。
            AttachSigned(flow, _assets.StageForTest());
            _assets.OnActivated = () => catalogs.CurrentHash = "catalog-1";

            var result = await flow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(manifest)), CatalogStatus.Updated, CancellationToken.None);
            Check(result.Outcome == HotUpdateOutcome.ReadyToStage, $"a patch with a catalog update is ready to stage ({result.Outcome})");
            Check(_assets.StageCalls == 1 && _assets.PatchDownloadCalls == 1,
                $"the new catalog is staged and the patch bundles are downloaded ({_assets.StageCalls}, {_assets.PatchDownloadCalls})");
            Check(_assets.Order.IndexOf("stage") >= 0 && _assets.Order.IndexOf("download") > _assets.Order.IndexOf("stage"),
                $"the catalog is staged before the bundles are downloaded ({string.Join(", ", _assets.Order)})");
            Check(flow.StagedCatalog != null,
                "the staged catalog handle is exposed so CodeLoader can read the patch code from it before activation");

            Check(await flow.ActivateAsync(manifest, CancellationToken.None) == HotUpdateActivation.Activated,
                "activation succeeds with the same remote hash and the matching active catalog");
            Check(_assets.ActivateCalls == 1 && _assets.RemovedStagedCalls == 1,
                $"activation swaps the catalog once and always removes the staged locator ({_assets.ActivateCalls}, {_assets.RemovedStagedCalls})");
            Check(_assets.Order.IndexOf("activate") > _assets.Order.IndexOf("download")
                  && _assets.Order.IndexOf("remove-staged") > _assets.Order.IndexOf("activate"),
                $"activation happens after the download and the staged locator is removed afterwards ({string.Join(", ", _assets.Order)})");
            Check(flow.StagedCatalog == null,
                "after activation the staged catalog handle is gone (the active catalog is the target now)");
        }

        async UniTask StagingFailureAsync()
        {
            Debug.Log($"{Tag} -- StagingFailure");
            _assets.ResetSimulation();
            _assets.SimulateStaging = true;
            _assets.SimulatedStagedHash = "different-catalog";
            var manifest = NewManifest("catalog-1", "stage-mismatch");
            var prompts = new FakePrompts();
            prompts.FailureChoices.Enqueue(HotUpdateFailureChoice.OldVersion);
            var catalogs = new FakeCatalogStorage { Exists = true, CurrentHash = "catalog-0" };
            var flow = NewFlow(new MemoryGuardStore(), catalogs, prompts);
            AttachSigned(flow, "different-catalog");

            var result = await flow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(manifest)), CatalogStatus.Updated, CancellationToken.None);
            Check(result.Outcome == HotUpdateOutcome.ContinueOldVersion,
                $"a staged hash that is not the manifest's catalog hash falls back to the old version ({result.Outcome})");
            Check(prompts.FailureCalls == 1 && prompts.LastCanContinueOldVersion == CanContinueOldVersionOnThisPlatform(),
                $"a staging failure offers old version only when this platform can continue (offered {prompts.LastCanContinueOldVersion})");
            Check(_assets.PatchDownloadCalls == 0,
                "nothing is downloaded when staging does not match");
            Check(_assets.RemovedStagedCalls == 1,
                "the mismatched staged locator is removed before falling back");

            _assets.ResetSimulation();
            _assets.SimulateStaging = true;
            _assets.StageError = new InvalidOperationException("simulated staging failure");
            var errorPrompts = new FakePrompts();
            errorPrompts.FailureChoices.Enqueue(HotUpdateFailureChoice.OldVersion);
            var errorFlow = NewFlow(new MemoryGuardStore(), new FakeCatalogStorage { Exists = true, CurrentHash = "catalog-0" }, errorPrompts);
            // 签名源声称有更新、却没有可激活的已验证 locator：StageAsync 必须失败（不能退回远程目录 fetch）。
            errorFlow.AttachSignedCatalog(new SignedCatalogUpdate
            {
                Sequence = 1, PayloadHash = "p", KeyId = "test-key-1", CatalogSha256 = "sha",
                CatalogBytes = new byte[] { 1 }, StagedCatalog = null, RequiresActivation = true,
            });
            var failed = await errorFlow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(NewManifest("catalog-1", "stage-error"))),
                CatalogStatus.Updated, CancellationToken.None);
            Check(failed.Outcome == HotUpdateOutcome.ContinueOldVersion && _assets.PatchDownloadCalls == 0,
                $"an announced catalog update with no verified staged locator falls back without downloading ({failed.Outcome})");
        }

        async UniTask NoCatalogUpdateSkipsStagingAsync()
        {
            Debug.Log($"{Tag} -- NoCatalogUpdateSkipsStaging");
            _assets.ResetSimulation();
            _assets.SimulateStaging = true;
            _assets.SimulatedPatchBytes = 1000;
            var manifest = NewManifest("catalog-1", "up-to-date");
            var flow = NewFlow(new MemoryGuardStore(), new FakeCatalogStorage(), new FakePrompts());
            var result = await flow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(manifest)), CatalogStatus.UpToDate,
                CancellationToken.None);
            Check(result.Outcome == HotUpdateOutcome.ReadyToStage && _assets.StageCalls == 0 && _assets.PatchDownloadCalls == 1,
                $"with the catalog already up to date nothing is staged but the patch is still downloaded ({result.Outcome})");
            Check(flow.StagedCatalog == null,
                "with no catalog update CodeLoader reads the code from the active catalog (already the target)");
            Check(await flow.ActivateAsync(manifest, CancellationToken.None) == HotUpdateActivation.Activated
                  && _assets.ActivateCalls == 0 && _assets.RemovedStagedCalls == 0,
                "with nothing staged, activation is a no-op (the active catalog is already the target)");
        }

        async UniTask ActivationChecksHashesAsync()
        {
            Debug.Log($"{Tag} -- ActivationChecksHashes");
            _assets.ResetSimulation();
            _assets.SimulateStaging = true;
            _assets.SimulatedStagedHash = "catalog-1";
            _assets.SimulatedPatchBytes = 0;
            var manifest = NewManifest("catalog-1", "activate");
            var catalogs = new FakeCatalogStorage { Exists = true, CurrentHash = "catalog-0" };
            var noUpdateFlow = NewFlow(new MemoryGuardStore(), catalogs, new FakePrompts());
            Check(await noUpdateFlow.ActivateAsync(manifest, CancellationToken.None) == HotUpdateActivation.Activated
                  && catalogs.ActiveWrites == 0 && _assets.ActivateCalls == 0,
                "with no signed catalog update, activation is a no-op and does not persist an active catalog");

            _assets.ResetSimulation();
            _assets.SimulateStaging = true;
            _assets.SimulatedStagedHash = "catalog-1";
            _assets.SimulatedPatchBytes = 0;
            catalogs = new FakeCatalogStorage { Exists = true, CurrentHash = "catalog-0" };
            var mismatchFlow = NewFlow(new MemoryGuardStore(), catalogs, new FakePrompts());
            AttachSigned(mismatchFlow, _assets.StageForTest());
            _assets.OnActivated = () => catalogs.CurrentHash = "something-else";
            await mismatchFlow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(manifest)), CatalogStatus.Updated, CancellationToken.None);
            Check(await mismatchFlow.ActivateAsync(manifest, CancellationToken.None) == HotUpdateActivation.Failed
                  && _assets.ActivateCalls == 1 && _assets.RemovedStagedCalls == 1 && catalogs.ActiveWrites == 1,
                "an active catalog hash that is not the staged one fails activation (restart required), the staged locator is removed, and the store was written before switching");
        }

        async UniTask CatalogOnlyActivationWritesPendingAsync()
        {
            Debug.Log($"{Tag} -- CatalogOnlyActivationWritesPending");
            var manifest = EmptyManifest("catalog-1", "catalog-only");
            var store = new MemoryGuardStore
            {
                Value = new HotUpdateGuard
                {
                    appVersion = Application.version,
                    verified = new HotUpdateGuard.VerifiedContent { manifestHash = "old", catalogHash = "catalog-1" },
                },
            };
            var catalogs = new FakeCatalogStorage { Exists = true, CurrentHash = "catalog-1" };
            var flow = NewFlow(store, catalogs, new FakePrompts());

            Check(flow.BeginCatalogActivation(manifest), "a catalog-only update writes pending before activation");
            Check(flow.Guard.pending != null && flow.Guard.pending.attempts == 1,
                "the first catalog-only activation is attempt 1");
            Check(await flow.BackupBeforeActivationAsync(CancellationToken.None) && catalogs.Backups == 1,
                "the verified current catalog is backed up before the catalog-only activation");
            Check(flow.BeginCatalogActivation(manifest) && flow.Guard.pending.attempts == 2,
                "a second catalog-only activation increments the attempt");
        }

        UniTask MarkVerifiedSaveFailureAsync()
        {
            Debug.Log($"{Tag} -- MarkVerifiedSaveFailure");
            var manifest = NewManifest("catalog-1", "verify-save-fail");
            var store = new MemoryGuardStore { SaveOk = false };
            var flow = NewFlow(store, new FakeCatalogStorage(), new FakePrompts());

            Check(!flow.MarkVerified(manifest), "MarkVerified refuses to report success when the guard file cannot be written");
            Check(store.Value == null, "the failed save did not update the stored guard");
            Check(flow.Guard.verified != null && flow.Guard.pending == null,
                "the in-memory guard still holds the verified content, but it was not persisted");
            return UniTask.CompletedTask;
        }

        async UniTask OuterCancellationDuringDownloadAsync()
        {
            Debug.Log($"{Tag} -- OuterCancellationDuringDownload");
            _assets.ResetSimulation();
            _assets.SimulatedPatchBytes = 3 * 1024 * 1024;
            _assets.PatchDownloadFrames = 8;
            var cts = new CancellationTokenSource();
            var prompts = new FakePrompts();
            prompts.OnProgress = _ => { if (!cts.IsCancellationRequested) cts.Cancel(); };
            var flow = NewFlow(new MemoryGuardStore(), new FakeCatalogStorage(), prompts);

            bool canceled = false;
            try
            {
                await flow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(NewManifest("catalog-1", "outer-cancel"))),
                    CatalogStatus.UpToDate, cts.Token);
            }
            catch (OperationCanceledException)
            {
                canceled = true;
            }
            Check(canceled && prompts.FailureCalls == 0 && _assets.PatchDownloadCalls == 1,
                "outer cancellation during the download propagates and does not show the failure window");
        }

        async UniTask CodeBundleIsDownloadedAsync()
        {
            Debug.Log($"{Tag} -- CodeBundleIsDownloaded");
            _assets.ResetSimulation();
            _assets.SimulatedPatchBytes = 1000;
            var manifest = NewManifest("catalog-1", "code-bundle", code: true);
            var flow = NewFlow(new MemoryGuardStore(), new FakeCatalogStorage(), new FakePrompts());

            var result = await flow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(manifest)), CatalogStatus.UpToDate,
                CancellationToken.None);
            Check(result.Outcome == HotUpdateOutcome.ReadyToStage, $"a code bundle is ready to stage ({result.Outcome})");
            Check(manifest.bundles[0].code && _assets.LastPatchFiles.SequenceEqual(new[] { manifest.bundles[0].file }),
                "the code bundle is downloaded by file name, not filtered out");
        }

        async UniTask PreLoadFailureFallsBackAsync()
        {
            Debug.Log($"{Tag} -- PreLoadFailureFallsBack");
            _assets.ResetSimulation();
            _assets.SimulateStaging = true;
            _assets.SimulatedStagedHash = "catalog-1";
            _assets.SimulatedPatchBytes = 0;
            var manifest = NewManifest("catalog-1", "preload-fail");
            var store = new MemoryGuardStore
            {
                Value = new HotUpdateGuard
                {
                    appVersion = Application.version,
                    verified = new HotUpdateGuard.VerifiedContent { manifestHash = "old", catalogHash = "catalog-1" },
                },
            };
            var catalogs = new FakeCatalogStorage { Exists = true, CurrentHash = "catalog-1" };
            var prompts = new FakePrompts();
            var flow = NewFlow(store, catalogs, prompts);
            AttachSigned(flow, "catalog-1");

            var result = await flow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(manifest)), CatalogStatus.Updated, CancellationToken.None);
            Check(result.Outcome == HotUpdateOutcome.ReadyToStage && flow.StagedCatalog != null,
                $"the patch is ready for code verification ({result.Outcome})");
            int saves = store.Saves;

            // 第一个 Assembly.Load 之前的读取失败：当场卸暂存目录、不写 pending、跑已验证的旧版本，不弹失败窗。
            var outcome = await flow.AbandonPatchBeforeLoadAsync(CancellationToken.None);
            Check(outcome == HotUpdateOutcome.ContinueOldVersion && catalogs.Deletes == 0,
                $"a failure before any assembly load runs the verified old version ({outcome})");
            Check(_assets.RemovedStagedCalls == 1 && flow.StagedCatalog == null,
                "the staged catalog is unloaded before continuing with the old version");
            Check(store.Saves == saves && flow.Guard.pending == null,
                "no pending is written for a failure before any assembly load");
            Check(prompts.FailureCalls == 0,
                "the fallback is automatic: the failure window is not shown");
        }

        async UniTask PreLoadFailureWithoutVerifiedContentFallsBackAsync()
        {
            Debug.Log($"{Tag} -- PreLoadFailureWithoutVerifiedContentFallsBack");
            _assets.ResetSimulation();
            _assets.SimulateStaging = true;
            _assets.SimulatedStagedHash = "catalog-1";
            _assets.SimulatedPatchBytes = 0;
            var manifest = NewManifest("catalog-1", "preload-baseline");
            var store = new MemoryGuardStore { Value = new HotUpdateGuard { appVersion = Application.version } };
            var catalogs = new FakeCatalogStorage { Exists = true, CurrentHash = "catalog-0" };
            var prompts = new FakePrompts();
            var flow = NewFlow(store, catalogs, prompts);
            AttachSigned(flow, "catalog-1");

            var result = await flow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(manifest)), CatalogStatus.Updated, CancellationToken.None);
            Check(result.Outcome == HotUpdateOutcome.ReadyToStage && flow.StagedCatalog != null,
                $"the patch is ready for code verification ({result.Outcome})");

            // 当前目录没有验证过：不是可用旧版本，删掉运行时目录缓存、回落到安装包基线，再加载旧代码。
            var outcome = await flow.AbandonPatchBeforeLoadAsync(CancellationToken.None);
            Check(outcome == HotUpdateOutcome.ContinueOldVersion && catalogs.Deletes == 1 && !catalogs.Exists,
                $"an unverified active catalog is deleted and the built-in baseline is the old version ({outcome})");
            Check(_assets.RemovedStagedCalls == 1 && flow.StagedCatalog == null,
                "the staged catalog is unloaded before falling back to the baseline");
            Check(store.Saves == 0 && flow.Guard.pending == null,
                "no pending is written while falling back to the baseline");
        }

        async UniTask PreLoadFailureWithNoUsableOldVersionOnlyRetriesAsync()
        {
            Debug.Log($"{Tag} -- PreLoadFailureWithNoUsableOldVersionOnlyRetries");
            _assets.ResetSimulation();
            _assets.SimulateStaging = true;
            _assets.SimulatedStagedHash = "catalog-1";
            _assets.SimulatedPatchBytes = 0;
            var manifest = NewManifest("catalog-1", "preload-retry-only");
            var store = new MemoryGuardStore { Value = new HotUpdateGuard { appVersion = Application.version } };
            var catalogs = new FakeCatalogStorage { Exists = true, CurrentHash = "catalog-0", DeleteOk = false };
            var prompts = new FakePrompts();
            prompts.FailureChoices.Enqueue(HotUpdateFailureChoice.Retry);
            prompts.OnFailureShown = () => catalogs.DeleteOk = true; // 重试时这次删得掉
            var flow = NewFlow(store, catalogs, prompts);
            AttachSigned(flow, "catalog-1");

            await flow.RunAsync(_ => UniTask.FromResult(HotUpdateManifest.Ok(manifest)), CatalogStatus.Updated, CancellationToken.None);
            var outcome = await flow.AbandonPatchBeforeLoadAsync(CancellationToken.None);
            Check(outcome == HotUpdateOutcome.ContinueOldVersion && catalogs.Deletes == 2,
                $"no usable old version: the only-retry window retries the delete and continues on the baseline ({outcome})");
            Check(prompts.FailureCalls == 1 && !prompts.LastCanContinueOldVersion,
                "the failure window offers retry without 'continue with the old version'");
            Check(_assets.RemovedStagedCalls == 1 && flow.StagedCatalog == null,
                "the staged catalog is unloaded even when no old version can be restored");
            Check(store.Saves == 0 && flow.Guard.pending == null,
                "no pending is written when the pre-load fallback retries the delete");
        }

        // ---- 工具 ----

        HotUpdateFlow NewFlow(MemoryGuardStore store, FakeCatalogStorage catalogs, FakePrompts prompts,
            Action<HotUpdateFlowOptions> configure = null)
        {
            var options = new HotUpdateFlowOptions
            {
                AppVersion = Application.version,
                CheckDiskSpace = true,
                FreeDiskBytes = () => long.MaxValue,
                IsOnCarrierData = () => false,
                NetworkRetryDelays = new[] { 0f, 0f },
                MobileDataCheckSeconds = 0f,
                Delay = (seconds, ct) => UniTask.CompletedTask,
                FetchCatalogHash = (url, ct) => UniTask.FromResult(_remoteCatalogHash),
            };
            configure?.Invoke(options);
            return new HotUpdateFlow(_assets, store, catalogs, prompts, options);
        }

        /// <summary>
        /// WebGL 没有持久 verified store；只有本次会话已暂存一份已验证候选索引时，
        /// 失败窗才提供“用旧版本继续”。非 WebGL 平台始终提供。
        /// </summary>
        static bool CanContinueOldVersionOnThisPlatform()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            return VerifiedContentRuntime.StagedIndex != null;
#else
            return true;
#endif
        }

        /// <summary>签名源在 RunAsync 之前接上一个假暂存目录（模拟已验证 catalog 已经 stage）。</summary>
        static StagedCatalog AttachSigned(HotUpdateFlow flow, string stagedHash, string payloadHash = "payload-1", long sequence = 1)
        {
            var staged = new StagedCatalog(stagedHash);
            AttachSigned(flow, staged, payloadHash, sequence);
            return staged;
        }

        static void AttachSigned(HotUpdateFlow flow, StagedCatalog staged, string payloadHash = "payload-1", long sequence = 1)
        {
            flow.AttachSignedCatalog(new SignedCatalogUpdate
            {
                Sequence = sequence,
                PayloadHash = payloadHash,
                KeyId = "test-key-1",
                CatalogSha256 = "sha-" + (staged?.LocalHash ?? "none"),
                CatalogHash = staged?.LocalHash,
                CatalogBytes = new byte[] { 1, 2, 3 },
                StagedCatalog = staged,
                RequiresActivation = staged != null,
            });
        }

        static MemoryGuardStore SeedPending(PatchManifest manifest, int attempts, bool backup) => new MemoryGuardStore
        {
            Value = new HotUpdateGuard
            {
                appVersion = Application.version,
                pending = new HotUpdateGuard.PendingPatch
                {
                    manifestHash = manifest.contentHash,
                    catalogHash = manifest.catalogHash,
                    runtimeCatalogHash = "runtime-1",
                    attempts = attempts,
                    lastResult = "failed",
                },
                backup = backup
                    ? new HotUpdateGuard.BackupInfo { kind = HotUpdateGuard.BackupInfo.RuntimeKind, catalogHash = "catalog-0" }
                    : null,
            },
        };

        static PatchManifest NewManifest(string catalogHash, string seed, bool code = false)
        {
            var bundles = new[] { new PatchManifest.PatchBundle { file = $"patch_{seed}.bundle", bytes = 1000, code = code } };
            return new PatchManifest
            {
                schema = PatchManifest.CurrentSchema,
                version = Application.version,
                platform = PatchManifest.PlatformName,
                catalogHash = catalogHash,
                contentHash = PatchManifest.ComputeContentHash(Application.version, PatchManifest.PlatformName, bundles),
                bundles = bundles,
            };
        }

        static PatchManifest EmptyManifest(string catalogHash, string seed)
        {
            var bundles = Array.Empty<PatchManifest.PatchBundle>();
            return new PatchManifest
            {
                schema = PatchManifest.CurrentSchema,
                version = Application.version,
                platform = PatchManifest.PlatformName,
                catalogHash = catalogHash,
                contentHash = PatchManifest.ComputeContentHash(Application.version, PatchManifest.PlatformName, bundles),
                bundles = bundles,
            };
        }

        static bool IsMonotonic(List<DownloadProgress> values)
        {
            for (int i = 1; i < values.Count; i++)
                if (values[i].Percent < values[i - 1].Percent) return false;
            return true;
        }

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);

        sealed class MemoryGuardStore : IHotUpdateGuardStore
        {
            public HotUpdateGuard Value;
            public int Saves;
            public int Deletes;
            public bool Corrupt;
            public bool SaveOk = true;

            public HotUpdateGuard Load() => Value;

            public bool LastLoadWasCorrupt => Corrupt;

            public bool Save(HotUpdateGuard guard)
            {
                Saves++;
                if (!SaveOk) return false;
                Value = guard;
                return true;
            }

            public void Delete()
            {
                Value = null;
                Deletes++;
            }
        }

        sealed class FakeCatalogStorage : IHotUpdateCatalogStorage
        {
            public bool Exists = true;
            public bool BackupExists;
            public bool SupportsRuntimeCatalogValue = true;
            public string CurrentHash = "catalog-1";
            public bool DeleteOk = true;
            public bool BackupOk = true;
            public bool RestoreOk = true;

            public int Deletes, Backups, Restores, BackupsDeleted, ActiveWrites;
            public byte[] ActiveBytes;
            public string ActiveSha;
            public bool WriteOk = true;

            public bool SupportsRuntimeCatalog => SupportsRuntimeCatalogValue;
            public bool RuntimeCatalogExists => Exists;
            public string CurrentRuntimeCatalogHash => CurrentHash;

            public bool TryReadActiveCatalog(out byte[] bytes, out string sha256, out string catalogHash)
            {
                bytes = ActiveBytes;
                sha256 = ActiveSha;
                catalogHash = CurrentHash;
                return ActiveBytes != null && !string.IsNullOrEmpty(ActiveSha);
            }

            public UniTask<bool> WriteActiveCatalogAsync(byte[] catalogBytes, string catalogSha256, string catalogHash, long sequence,
                string payloadHash, string keyId, CancellationToken ct)
            {
                ActiveWrites++;
                if (!WriteOk) return UniTask.FromResult(false);
                ActiveBytes = catalogBytes;
                ActiveSha = catalogSha256;
                CurrentHash = catalogHash;
                Exists = true;
                return UniTask.FromResult(true);
            }

            public UniTask<bool> BackupAsync(string catalogHash, CancellationToken ct)
            {
                Backups++;
                if (BackupOk) Exists = catalogHash != null;
                return UniTask.FromResult(BackupOk);
            }

            public UniTask<bool> RestoreAsync(HotUpdateGuard.BackupInfo backup, CancellationToken ct)
            {
                Restores++;
                if (RestoreOk) Exists = backup == null || !backup.IsBaseline;
                return UniTask.FromResult(RestoreOk);
            }

            public UniTask<bool> DeleteBackupAsync(CancellationToken ct)
            {
                BackupsDeleted++;
                BackupExists = false;
                return UniTask.FromResult(true);
            }

            public UniTask<bool> DeleteRuntimeCatalogAsync(CancellationToken ct)
            {
                Deletes++;
                if (DeleteOk) Exists = false;
                return UniTask.FromResult(DeleteOk);
            }
        }

        /// <summary>手机流量提示那一刻最近一条进度里的真实剩余（提示前最后一条；没有时 -1）。</summary>
        static long RemainingAtMobileCall(FakePrompts prompts)
        {
            int index = prompts.ProgressCountAtMobileCall - 1;
            if (index < 0 || index >= prompts.Progress.Count) return -1;
            var progress = prompts.Progress[index];
            return Math.Max(0, progress.TotalBytes - progress.DownloadedBytes);
        }

        sealed class FakePrompts : IHotUpdatePrompts
        {
            public bool NoticeResult = true;
            public bool BackResult; // true = WaitBackAsync 返回“按了返回键”
            public int BackDelayFrames; // > 0 时先等几帧再返回，用来测“下载中途”按返回键
            public readonly Queue<HotUpdateFailureChoice> FailureChoices = new Queue<HotUpdateFailureChoice>();
            public readonly Queue<bool> StorageChoices = new Queue<bool>();
            public readonly Queue<bool> MobileChoices = new Queue<bool>();
            public readonly List<DownloadProgress> Progress = new List<DownloadProgress>();

            public int NoticeCalls;
            public int FailureCalls;
            public int StorageCalls;
            public int MobileCalls;
            public long LastMobileBytes;
            public int ProgressCountAtMobileCall;
            public long LastNoticeBytes;
            public bool LastNoticeMobile;
            public bool LastNoticeEstimated;
            public bool LastCanContinueOldVersion;

            public Action<DownloadProgress> OnProgress;
            public Action OnStorageShown;
            public Action OnFailureShown;

            public UniTask<bool> ShowNoticeAsync(long bytes, bool estimated, bool mobileData, CancellationToken ct)
            {
                NoticeCalls++;
                LastNoticeBytes = bytes;
                LastNoticeEstimated = estimated;
                LastNoticeMobile = mobileData;
                return UniTask.FromResult(NoticeResult);
            }

            public UniTask<HotUpdateFailureChoice> ShowFailureAsync(string reason, bool canContinueWithOldVersion, CancellationToken ct)
            {
                FailureCalls++;
                LastCanContinueOldVersion = canContinueWithOldVersion;
                OnFailureShown?.Invoke();
                return UniTask.FromResult(FailureChoices.Count > 0 ? FailureChoices.Dequeue() : HotUpdateFailureChoice.Quit);
            }

            public UniTask<bool> ShowStorageFullAsync(CancellationToken ct)
            {
                StorageCalls++;
                OnStorageShown?.Invoke();
                return UniTask.FromResult(StorageChoices.Count > 0 && StorageChoices.Dequeue());
            }

            public UniTask<bool> ShowMobileDataAsync(long remainingBytes, CancellationToken ct)
            {
                MobileCalls++;
                LastMobileBytes = remainingBytes;
                ProgressCountAtMobileCall = Progress.Count;
                return UniTask.FromResult(MobileChoices.Count > 0 && MobileChoices.Dequeue());
            }

            public async UniTask<bool> WaitBackAsync(CancellationToken ct)
            {
                if (BackDelayFrames > 0) await UniTask.DelayFrame(BackDelayFrames, cancellationToken: ct);
                return BackResult;
            }

            public void ReportProgress(DownloadProgress progress)
            {
                Progress.Add(progress);
                OnProgress?.Invoke(progress);
            }
        }

        sealed class ManifestReader
        {
            readonly Queue<HotUpdateManifest> _results = new Queue<HotUpdateManifest>();
            public int Calls;
            HotUpdateManifest _last;

            public ManifestReader Then(params HotUpdateManifest[] results)
            {
                foreach (var result in results) _results.Enqueue(result);
                return this;
            }

            public UniTask<HotUpdateManifest> Read(CancellationToken ct)
            {
                Calls++;
                if (_results.Count > 0) _last = _results.Dequeue();
                return UniTask.FromResult(_last);
            }
        }
    }
}
