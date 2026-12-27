using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Core.Assets.Signing;
using JunoFramework.Core.Diagnostics;
using UnityEngine;
using static JunoFramework.Game.Async.Delay;

namespace JunoFramework.Game.HotUpdate
{
    /// <summary>
    /// 登录前热更新的协调器：读 guard、判定暂存、暂存新目录、通知下载、激活和失败回退。
    /// 热更新流程第 3–4 块：读 guard/已验证内容、判定要不要暂存、查磁盘空间、暂存新目录、弹通知窗、
    /// 按补丁清单下载 bundle、激活目录、失败自动重试和“重试 / 用旧版本继续”。一次启动只有一个协调器、一个下载任务。
    /// 方案和验收见 `docs/modules/assets-and-hot-update.md`。
    /// 它只经 IAssetManager（暂存/激活/按清单下载）和小的界面接口碰 Addressables，不直接引 Addressables 类型；
    /// guard/备份的判定是纯逻辑，用假端口在冒烟测试里覆盖状态转移。
    /// 顺序：Bootstrap 在 Addressables 初始化之前调 PrepareBeforeInitializeAsync；目录检查和清单读完之后调 RunAsync
    /// （有目录更新时先暂存新目录，再下载补丁包）。下载完成返回 ReadyToStage，调用方加载并验证代码、写 pending（BeginAttempt）、
    /// 备份旧目录，再调 ActivateAsync 换目录。pending 只在调用方真的要暂存时写，通知窗、下载阶段退出都不计数。
    /// 第一个场景成功后调 MarkVerified。仅限主线程。
    /// </summary>
    public sealed class HotUpdateFlow
    {
        readonly IAssetManager _assets;
        readonly IHotUpdateGuardStore _store;
        readonly IHotUpdateCatalogStorage _catalogs;
        readonly IHotUpdatePrompts _prompts;
        readonly HotUpdateFlowOptions _options;
        readonly VerifiedContentIndexStore _indexStore;

        HotUpdateGuard _guard;
        bool _guardLoaded;
        HotUpdateStartup _startup = HotUpdateStartup.Normal;
        bool _patchMobileGranted;
        StagedCatalog _stagedCatalog;
        IReadOnlyList<string> _updatedCatalogIds = Array.Empty<string>();
        SignedCatalogUpdate _signed;

        public HotUpdateFlow(IAssetManager assets, IHotUpdateGuardStore store, IHotUpdateCatalogStorage catalogs, IHotUpdatePrompts prompts,
            HotUpdateFlowOptions options = null, VerifiedContentIndexStore indexStore = null)
        {
            _assets = assets ?? throw new ArgumentNullException(nameof(assets));
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _catalogs = catalogs ?? throw new ArgumentNullException(nameof(catalogs));
            _prompts = prompts ?? throw new ArgumentNullException(nameof(prompts));
            _options = options ?? new HotUpdateFlowOptions();
            _indexStore = indexStore ?? new VerifiedContentIndexStore();
        }

        /// <summary>最近一次读到的 guard（没有状态文件时是一份新的）。</summary>
        public HotUpdateGuard Guard
        {
            get
            {
                EnsureGuardLoaded();
                return _guard;
            }
        }

        /// <summary>PrepareBeforeInitializeAsync 的结果。</summary>
        public HotUpdateStartup Startup => _startup;

        /// <summary>这次启动的签名源说有没有新的已验证目录要激活。</summary>
        public bool HasCatalogUpdate => _updatedCatalogIds.Count > 0;

        /// <summary>这次启动的签名源更新（没有签名源时为 null）。</summary>
        public SignedCatalogUpdate SignedSource => _signed;

        /// <summary>
        /// 接上签名源暂存的已验证目录：签名源已经完成一次 fetch/验签/绑定/高水位和 catalog 注册，这里只记引用；
        /// 需要激活时由 RunAsync 的补丁流程/调用方在 pending、备份之后激活。没有新目录时传 RequiresActivation=false。
        /// </summary>
        public void AttachSignedCatalog(SignedCatalogUpdate signed)
        {
            _signed = signed;
            _stagedCatalog = signed != null && signed.RequiresActivation ? signed.StagedCatalog : null;
            _updatedCatalogIds = signed != null && signed.RequiresActivation
                ? new[] { "signed-seq-" + signed.Sequence }
                : Array.Empty<string>();
            if (_stagedCatalog != null)
                GameLog.Info($"[HotUpdate] Attached the staged verified catalog (sequence {signed.Sequence}, " +
                             $"hash {Short(_stagedCatalog.LocalHash)}); activation waits for the patch flow.");
        }

        /// <summary>
        /// guard 的签名 key 初始化：**只在 currentKeyId 为空时**用构建身份写一次；应用版本变化
        /// （<see cref="HotUpdateGuard.ResetForAppVersion"/>）清掉它之后会重新初始化。已经接受过轮换的 currentKeyId
        /// 不能被构建身份覆盖（轮换状态由 guard 的 rotationEpoch/trustedKeyIds 驱动）。
        /// 顺带补齐旧 schema 2 guard 缺失的 trustedKeyIds。返回有没有写文件。
        /// </summary>
        public bool EnsureSigningKey(string keyId)
        {
            EnsureGuardLoaded();
            if (string.IsNullOrEmpty(keyId)) return false;
            if (!_guard.InitializeSigningKey(keyId)) return false;
            return SaveGuard("initializing the signing key id");
        }

        /// <summary>
        /// 接受轮换对象后更新 guard（签名源已用旧钥验签并确认 signedByKeyId 是当前 key）。
        /// 原子写 guard；失败时返回 false，调用方必须拒绝这次内容（重启后无法证明轮换状态）。
        /// </summary>
        public bool ApplyRotation(long epoch, string newKeyId, string signedByKeyId)
        {
            EnsureGuardLoaded();
            long previousEpoch = _guard.rotationEpoch;
            string previousKeyId = _guard.currentKeyId;
            string[] previousTrusted = _guard.trustedKeyIds;
            if (!_guard.TryApplyRotation(epoch, newKeyId, signedByKeyId, out string reason))
            {
                GameLog.Error($"[HotUpdate] Refusing the key rotation: {reason}.");
                return false;
            }
            if (!SaveGuard("recording the accepted key rotation"))
            {
                // 写文件失败：内存状态也退回旧 key，避免这次启动在“未持久化轮换”的状态下继续验新内容。
                _guard.rotationEpoch = previousEpoch;
                _guard.currentKeyId = previousKeyId;
                _guard.trustedKeyIds = previousTrusted;
                GameLog.Error($"[HotUpdate] The key rotation was not recorded; refusing the new content (the next start would use the old key).");
                return false;
            }
            GameLog.Info($"[HotUpdate] Accepted key rotation epoch {epoch}: {signedByKeyId} -> {newKeyId}; " +
                         $"the old key is retired for this client (trusted=[{string.Join(",", _guard.trustedKeyIds)}]).");
            return true;
        }

        /// <summary>
        /// 正在暂存的新目录：只有目录有更新、真的暂存了才非 null（RunAsync 返回 ReadyToStage 且目录有更新）。
        /// 目录 UpToDate 时是 null——当前目录就是目标，调用方直接从当前目录读代码。激活或中止之后变回 null。
        /// </summary>
        public StagedCatalog StagedCatalog => _stagedCatalog;

        // ---- 初始化之前 ----

        /// <summary>
        /// Addressables 初始化之前调（见 `docs/modules/assets-and-hot-update.md`）：先比应用版本；版本变了删运行时目录缓存、备份、guard、已验证。
        /// 上次 pending 没成功且有备份就先恢复备份，再试新补丁；没有备份就删运行时目录缓存回落到安装包基线。
        /// 次数达到阈值时不再试这个目录（Startup = Quarantined），有备份恢复备份、没有备份回落基线。
        /// 回退不了（恢复/删除失败）时 Startup = RetryOnly，调用方初始化后只给“重试”。
        /// </summary>
        public async UniTask<HotUpdateStartup> PrepareBeforeInitializeAsync(CancellationToken ct)
        {
            EnsureGuardLoaded();
            if (_guard.pending == null) VerifiedContentRuntime.ClearPendingHashes();
            GameLog.Info($"[HotUpdate] Guard: {HotUpdateStatus.DescribeGuard(_guard)}.");

            if (_store.LastLoadWasCorrupt)
            {
                // 文件坏了，不知道上一次是什么状态：按安装包基线处理，不能永久隔离（见 `docs/modules/assets-and-hot-update.md`）。
                GameLog.Warn("[HotUpdate] The guard file is corrupt; deleting the runtime catalog cache and starting from the built-in baseline.");
                return await ResetToBaselineAsync("the guard file was corrupt", ct);
            }

            string previousVersion = _guard.appVersion;
            if (_guard.ResetForAppVersion(_options.AppVersion))
            {
                GameLog.Info($"[HotUpdate] App version {previousVersion} -> {_options.AppVersion}: clearing the runtime catalog cache, backup, guard and verified content.");
                return await ResetToBaselineAsync("the app version changed", ct);
            }

            if (_guard.pending == null)
            {
                _startup = HotUpdateStartup.Normal;
                return _startup;
            }

            bool quarantined = _guard.pending.attempts >= HotUpdateGuard.QuarantineAttempts;
            // 活动目录已经是 guard.verified 记的那份（上次崩溃发生在备份刷新/激活新目录之前，例如第二份及以上补丁的 pending
            // 刚写下去就中断）：保留当前活动目录及其备份不动，不去恢复 stale 的 backup（否则会把已验证的活动目录覆盖/删掉）。
            bool verifiedActive = _catalogs.SupportsRuntimeCatalog && _guard.verified != null
                                  && _catalogs.RuntimeCatalogExists
                                  && HotUpdateGuard.Same(_catalogs.CurrentRuntimeCatalogHash, _guard.verified.catalogHash);
            bool recovered;
            if (verifiedActive)
            {
                recovered = true;
            }
            else
            {
                recovered = _guard.backup != null
                    ? await _catalogs.RestoreAsync(_guard.backup, ct)
                    : await _catalogs.DeleteRuntimeCatalogAsync(ct);
            }
            if (!recovered)
            {
                GameLog.Error($"[HotUpdate] The previous usable version could not be restored ({DescribePreviousVersion(_guard.backup)}); " +
                              "only retry is possible.");
                _guard.FinishAttempt("fallback failed");
                SaveGuard("recording the failed fallback");
                _startup = HotUpdateStartup.RetryOnly;
                return _startup;
            }

            _guard.FinishAttempt(quarantined ? "quarantined" : verifiedActive ? "kept the verified active catalog" : "restored before retry");
            SaveGuard(verifiedActive ? "recording the kept verified active catalog" : "recording the restored backup");
            _startup = quarantined
                ? HotUpdateStartup.Quarantined
                : verifiedActive || _guard.backup != null ? HotUpdateStartup.Restored : HotUpdateStartup.BaselineFallback;
            string previousDescription = verifiedActive ? "the verified active catalog" : DescribePreviousVersion(_guard.backup);
            SignedContentSource.LogEvidence($"[Content] EVIDENCE guard-recovery startup={_startup} quarantined={quarantined} " +
                                            $"attempts={_guard.pending?.attempts ?? 0} previous={previousDescription} " +
                                            $"pendingSequence={_guard.pending?.sequence ?? 0} highWater={_guard.sequence} " +
                                            $"activeStoreHash={Short(_catalogs.CurrentRuntimeCatalogHash)}");
            if (quarantined)
                GameLog.Warn($"[HotUpdate] Quarantined {Short(_guard.pending.manifestHash)} after {_guard.pending.attempts} failed start(s); " +
                             $"{(verifiedActive ? "keeping" : "restored")} {previousDescription}. This content is not tried again until its manifest changes.");
            else
                GameLog.Info($"[HotUpdate] {(verifiedActive ? "Kept" : "Restored")} {previousDescription} after {_guard.pending.attempts} failed start(s); " +
                             $"trying {Short(_guard.pending.manifestHash)} again.");
            return _startup;
        }

        // ---- 目录检查之后 ----

        /// <summary>
        /// 目录探针之后、登录之前调。readManifest 每次都重新读并校验补丁清单（重试时也用它）；目录更新由调用方在
        /// RunAsync 之前用 <see cref="AttachSignedCatalog"/> 接上（签名源已经暂存了已验证 locator）。
        /// 返回 Continue / NoPatch / Verified 时调用方按原流程继续（NoPatch / Verified 但目录有更新时，调用方在 pending、
        /// 备份之后调 ActivateAsync 换 locator）；ReadyToStage 时补丁已经下完、新目录已经暂存（如果有更新），调用方验证代码后
        /// 调 ActivateAsync；ContinueOldVersion 表示跑上一个可用版本；Quit 表示玩家退出；RetryOnly 表示只能重启重试。
        /// 不抛异常（取消除外）。
        /// </summary>
        public async UniTask<HotUpdateResult> RunAsync(Func<CancellationToken, UniTask<HotUpdateManifest>> readManifest,
            CatalogStatus catalogStatus, CancellationToken ct)
        {
            if (readManifest == null) throw new ArgumentNullException(nameof(readManifest));
            EnsureGuardLoaded();
            // 目录更新由签名源在 RunAsync 之前 AttachSignedCatalog 提供；_stagedCatalog/_updatedCatalogIds 已经在那时设置。

            while (true)
            {
                ct.ThrowIfCancellationRequested();

                // 初始化前的回退失败（没有备份、删运行时目录缓存也失败）：初始化后只给“重试”。重试就是再删一次，
                // 删成功就按安装包基线继续；还是失败就再问（见 `docs/modules/assets-and-hot-update.md`）。
                // 放在读清单之前：清单也读不到时，“重试”仍要重试回退，不能只在读清单成功后才处理。
                if (_startup == HotUpdateStartup.RetryOnly)
                {
                    if (await _catalogs.DeleteRuntimeCatalogAsync(ct))
                    {
                        _startup = HotUpdateStartup.BaselineFallback;
                    }
                    else
                    {
                        var choice = await AskFailureAsync(RemoteContent.ContentErrorMessage, false, ct);
                        if (choice == HotUpdateFailureChoice.Retry) continue;
                        AbortStaging();
                        return new HotUpdateResult(HotUpdateOutcome.Quit, null, "no usable previous version");
                    }
                }

                // 目录检查没完成：不读清单、不下载补丁。放在 RetryOnly 之后：坏目录的“重试”不能因为离线就不做。
                if (catalogStatus == CatalogStatus.NotChecked || catalogStatus == CatalogStatus.Offline)
                {
                    GameLog.Info($"[HotUpdate] The catalog check did not finish ({catalogStatus}); not reading the patch manifest and not downloading patches.");
                    return new HotUpdateResult(HotUpdateOutcome.Continue, null, "the catalog check did not finish");
                }

                HotUpdateManifest input;
                try
                {
                    input = await readManifest(ct);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception e)
                {
                    GameLog.Error($"[HotUpdate] Reading the patch manifest failed: {e}");
                    var choice = await AskFailureAsync(RemoteContent.ContentErrorMessage, CanContinueOldVersion(), ct);
                    if (choice == HotUpdateFailureChoice.Retry) continue;
                    return await OldVersionOrQuitAsync(choice, null, ct);
                }

                if (input.Status == PatchManifestStatus.NoRemote)
                    return new HotUpdateResult(HotUpdateOutcome.Continue, null, input.Detail ?? "no remote catalog");
                if (input.Status != PatchManifestStatus.Ok || input.Manifest == null)
                {
                    GameLog.Error($"[HotUpdate] The patch manifest failed: {input.Detail}");
                    var choice = await AskFailureAsync(RemoteContent.ContentErrorMessage, CanContinueOldVersion(), ct);
                    if (choice == HotUpdateFailureChoice.Retry) continue;
                    return await OldVersionOrQuitAsync(choice, null, ct);
                }

                var manifest = input.Manifest;
                bool verified = _guard.IsVerified(manifest.contentHash, manifest.catalogHash);
                GameLog.Info($"[HotUpdate] Manifest {Short(manifest.contentHash)}: {manifest.Describe()}; " +
                             $"verified {verified}, pending {DescribePending()}, startup {_startup}.");
                if (_guard.ObserveManifest(manifest.contentHash, manifest.catalogHash))
                    SaveGuard("clearing the previous attempt after the manifest changed");

                if (_startup == HotUpdateStartup.Quarantined && _guard.IsQuarantined(manifest.contentHash, manifest.catalogHash))
                {
                    GameLog.Warn($"[HotUpdate] This content directory is quarantined after {_guard.pending.attempts} failed start(s); running the previous usable version.");
                    AbortStaging();
                    return new HotUpdateResult(HotUpdateOutcome.ContinueOldVersion, manifest, "quarantined after repeated failures");
                }

                if (manifest.bundles == null || manifest.bundles.Length == 0)
                {
                    GameLog.Info("[HotUpdate] The manifest has no bundles; nothing to download before login.");
                    // 有目录更新时保留签名源暂存的已验证 locator，由调用方在 pending/备份之后激活；没有更新时才卸掉。
                    if (_updatedCatalogIds.Count == 0) AbortStaging();
                    return new HotUpdateResult(HotUpdateOutcome.NoPatch, manifest, "the manifest has no bundles");
                }
                if (verified)
                {
                    GameLog.Info("[HotUpdate] This patch and catalog are already verified; not downloading or verifying again.");
                    if (_updatedCatalogIds.Count == 0) AbortStaging();
                    return new HotUpdateResult(HotUpdateOutcome.Verified, manifest, "the patch and catalog are verified");
                }

                // 有目录更新时先暂存新目录：补丁包按新目录里的位置下载，但当前目录还是旧的（下载失败能当场回退）。
                if (!await StageAsync(manifest, ct))
                {
                    var choice = await AskFailureAsync(RemoteContent.ContentErrorMessage, CanContinueOldVersion(), ct);
                    if (choice == HotUpdateFailureChoice.Retry)
                    {
                        AbortStaging();
                        continue;
                    }
                    return await OldVersionOrQuitAsync(choice, manifest, ct);
                }

                var outcome = await DownloadPatchAsync(manifest, ct);
                switch (outcome)
                {
                    case HotUpdateOutcome.ReadyToStage:
                        return new HotUpdateResult(HotUpdateOutcome.ReadyToStage, manifest, "the patch bundles are ready");
                    case HotUpdateOutcome.ContinueOldVersion:
                        AbortStaging();
                        return new HotUpdateResult(HotUpdateOutcome.ContinueOldVersion, manifest, "the player chose the old version");
                    case HotUpdateOutcome.Quit:
                        AbortStaging();
                        return new HotUpdateResult(HotUpdateOutcome.Quit, manifest, "the player quit");
                    default:
                        AbortStaging();
                        return new HotUpdateResult(HotUpdateOutcome.RetryOnly, manifest, "no usable previous version");
                }
            }
        }

        // ---- guard 的写入口（Bootstrap 在加载代码前、第一个场景成功后调） ----

        /// <summary>
        /// 真要暂存新内容时、第一个 Assembly.Load 之前调（见 `docs/modules/assets-and-hot-update.md`）：写 pending 并递增次数。
        /// 空清单、已缓存且已验证、通知窗/下载阶段退出都不会走到这里；不满足暂存条件时拒绝并打警告。
        /// </summary>
        public bool BeginAttempt(PatchManifest manifest)
        {
            if (manifest == null) throw new ArgumentNullException(nameof(manifest));
            EnsureGuardLoaded();
            if (!_guard.NeedsStaging(manifest))
            {
                GameLog.Warn("[HotUpdate] BeginAttempt was called but this manifest needs no staging; pending was not written.");
                return false;
            }
            _guard.ObserveManifest(manifest.contentHash, manifest.catalogHash);
            _guard.BeginAttempt(manifest.contentHash, manifest.catalogHash, _catalogs.CurrentRuntimeCatalogHash,
                _signed?.Sequence ?? 0, _signed?.PayloadHash, _signed?.KeyId, _signed?.CatalogSha256);
            VerifiedContentRuntime.SetPendingHashes(CurrentIndexHashes());
            if (!_store.Save(_guard))
            {
                GameLog.Error("[HotUpdate] Could not write pending before loading code; not staging this patch (crash detection would be lost).");
                return false;
            }
            GameLog.Info($"[HotUpdate] Pending {Short(manifest.contentHash)} attempt {_guard.pending.attempts} written before loading code.");
            return true;
        }

        /// <summary>
        /// 没有 bundle、只有目录更新时，激活新目录之前调：写 pending（目录激活也可能失败，下次启动才知道要恢复）。
        /// 和 BeginAttempt 分开：不改变“补丁只在有 bundle 时计数”的语义。
        /// </summary>
        public bool BeginCatalogActivation(PatchManifest manifest)
        {
            if (manifest == null) throw new ArgumentNullException(nameof(manifest));
            EnsureGuardLoaded();
            _guard.ObserveManifest(manifest.contentHash, manifest.catalogHash);
            _guard.BeginAttempt(manifest.contentHash, manifest.catalogHash, _catalogs.CurrentRuntimeCatalogHash,
                _signed?.Sequence ?? 0, _signed?.PayloadHash, _signed?.KeyId, _signed?.CatalogSha256);
            VerifiedContentRuntime.SetPendingHashes(CurrentIndexHashes());
            if (!_store.Save(_guard))
            {
                GameLog.Error("[HotUpdate] Could not write pending before activating the catalog update; not activating (crash detection would be lost).");
                return false;
            }
            GameLog.Info($"[HotUpdate] Pending {Short(manifest.contentHash)} attempt {_guard.pending.attempts} written before activating the catalog update.");
            return true;
        }

        /// <summary>尝试失败时记原因（第一个 Assembly.Load 之后的失败由调用方报告）。</summary>
        public void ReportAttemptResult(string result)
        {
            EnsureGuardLoaded();
            if (_guard.FinishAttempt(result)) SaveGuard("recording the attempt result");
        }

        /// <summary>第一个场景成功后调：写已验证内容、清 pending；有签名源时同时写签名高水位。</summary>
        public bool MarkVerified(PatchManifest manifest)
        {
            if (manifest == null) throw new ArgumentNullException(nameof(manifest));
            EnsureGuardLoaded();
            bool changed = _signed != null
                ? _guard.MarkVerified(manifest.contentHash, manifest.catalogHash, _signed.Sequence, _signed.PayloadHash,
                    _signed.KeyId, _signed.CatalogSha256)
                : _guard.MarkVerified(manifest.contentHash, manifest.catalogHash);
            VerifiedContentRuntime.ClearPendingHashes();
            SignedContentSource.LogEvidence($"[Content] EVIDENCE verified sequence={_guard.sequence} payload={_guard.payloadHash} " +
                                            $"currentKeyId={_guard.currentKeyId} catalog={_guard.verified?.catalogSha256} " +
                                            $"active={_assets.ActiveVerifiedCatalogHash ?? (_catalogs.SupportsRuntimeCatalog ? "store:none" : "none")}");
            if (!changed) return false;
            if (!SaveGuard("recording the verified content"))
            {
                GameLog.Error("[HotUpdate] The verified content was not recorded; the next start will treat this as a failed attempt.");
                return false;
            }
            GameLog.Info($"[HotUpdate] Verified {Short(manifest.contentHash)} / {Short(manifest.catalogHash)}; pending cleared.");
            return true;
        }

        /// <summary>清掉 pending（成功进第一个场景、或者玩家明确选择旧版本时）。</summary>
        public bool ClearPending()
        {
            EnsureGuardLoaded();
            bool changed = _guard.ClearPending();
            if (!changed) return false;
            VerifiedContentRuntime.ClearPendingHashes();
            return SaveGuard("clearing the pending attempt");
        }

        // ---- 已验证缓存的清理/派生状态 ----

        /// <summary>
        /// 第一个场景成功（MarkVerified）之后调用：清理计划 = 当前已验证签名索引 + 上一版已验证索引（+ pending）的文件 sha，
        /// active 引用由 cache 跳过。**计划不可信时不清理**（NoPlan）：没有内存索引、上一版索引验签失败/缺失但有 runtime 备份、
        /// pending 序号和当前索引对不上。cache-state 只是派生文件，从来不作为删除依据。
        /// </summary>
        public UniTask<VerifiedCacheCleanupResult> CleanupVerifiedCacheAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            EnsureGuardLoaded();
#if UNITY_WEBGL && !UNITY_EDITOR
            // WebGL 没有持久已验证 store/三档缓存；不扫描/删除任何文件，也不写派生 cache-state。
            return UniTask.FromResult(NoCleanup("WebGL has no persistent verified cache; nothing to clean "));
#else
            ContentIndex current = VerifiedContentRuntime.Index;
            if (current == null)
                return UniTask.FromResult(NoCleanup("there is no verified signed content index in this process (offline/unsigned/Editor exception)"));

            var store = _indexStore;
            VerifiedIndexSnapshot previous = null;
            if (store.HasPrevious)
            {
                if (!store.TryLoadPrevious(VerifiedContentRuntime.PublicKey, out previous, out string previousError))
                    return UniTask.FromResult(NoCleanup("the previous verified index cannot be re-verified: " + previousError));
            }

            if (_guard.pending != null && _guard.pending.sequence != 0 && _guard.pending.sequence != current.Sequence)
                return UniTask.FromResult(NoCleanup(
                    $"guard pending sequence {_guard.pending.sequence} is not the current verified index {current.Sequence}"));
            if (_guard.backup != null && !_guard.backup.IsBaseline && previous == null)
                return UniTask.FromResult(NoCleanup(
                    "guard has a runtime backup but the previous verified index is missing; keeping the cache untouched"));

            var keep = new List<string>();
            foreach (ContentFileRef file in current.Files)
                if (!string.IsNullOrEmpty(file.Sha256)) keep.Add(file.Sha256);
            if (previous != null)
                foreach (string hash in previous.Hashes())
                    if (!keep.Contains(hash)) keep.Add(hash);

            VerifiedContentCache cache = VerifiedContentCache.Shared;
            IReadOnlyList<string> activeBefore = cache.ActiveHashes();
            VerifiedCacheCleanupResult cleanup = cache.CleanupForPlan(keep);
            WriteCacheState(previous);
            SignedContentSource.LogEvidence($"[Content] EVIDENCE cache-cleanup status={cleanup.Status} performed={cleanup.Performed} " +
                                            $"currentSeq={current.Sequence} previousSeq={(previous != null ? previous.Sequence.ToString() : "none")} " +
                                            $"plan={keep.Count} active=[{string.Join(",", activeBefore)}] " +
                                            $"deleted=[{string.Join(",", cleanup.DeletedHashes)}] " +
                                            $"kept={cleanup.KeptHashes.Count} skippedActive={cleanup.SkippedActiveCount} failed={cleanup.FailedHashes.Count}");
            return UniTask.FromResult(cleanup);
#endif
        }

        VerifiedCacheCleanupResult NoCleanup(string reason)
        {
            SignedContentSource.LogEvidence($"[Content] EVIDENCE cache-cleanup status=NoPlan reason={reason}; no file was deleted.");
            return VerifiedCacheCleanupResult.NoPlan(reason);
        }

        /// <summary>
        /// 写派生 `cache-state.json`（schema/installBaseline/generations/active/pending；temp+replace+checksum）。
        /// 写失败只警告，不影响回滚/清理（权威是 guard + 已验证签名索引）。
        /// </summary>
        public void WriteCacheState(VerifiedIndexSnapshot previous = null)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            // WebGL 没有持久已验证 store，不写派生 cache-state；provider 的引用集合只在这个页面进程的内存里。
            return;
#else
            try
            {
                var state = new VerifiedCacheState { installBaseline = Application.version };
                ContentIndex current = VerifiedContentRuntime.Index;
                if (current != null) state.generations.Add(ToGeneration(current, VerifiedContentRuntime.IndexSha256));
                if (previous?.Index != null)
                    state.generations.Add(ToGeneration(previous.Index, previous.IndexSha256));
                foreach (string hash in VerifiedContentCache.Shared.ActiveHashes()) state.active.Add(hash);
                if (_guard.pending != null)
                    foreach (string hash in VerifiedContentRuntime.PendingCacheHashes) state.pending.Add(hash);
                VerifiedContentCacheStateStore.Write(VerifiedContentCacheStateStore.PathFor(), state);
            }
            catch (Exception e)
            {
                GameLog.Warn($"[HotUpdate] Could not write the derived cache state: {e.Message}");
            }
#endif
        }

        static VerifiedCacheState.Generation ToGeneration(ContentIndex index, string payloadHash)
        {
            var generation = new VerifiedCacheState.Generation
            {
                sequence = index.Sequence,
                payloadHash = payloadHash,
                catalogHash = index.CatalogHash,
            };
            foreach (ContentFileRef file in index.Files)
                if (!string.IsNullOrEmpty(file.Sha256)) generation.hashes.Add(file.Sha256);
            return generation;
        }

        IReadOnlyList<string> CurrentIndexHashes()
        {
            // pending 保护的是这次要激活的目标内容：暂存了就用暂存索引，否则用活动索引。
            ContentIndex current = VerifiedContentRuntime.PendingIndex;
            if (current == null) return Array.Empty<string>();
            var hashes = new List<string>(current.Files.Count);
            foreach (ContentFileRef file in current.Files)
                if (!string.IsNullOrEmpty(file.Sha256)) hashes.Add(file.Sha256);
            return hashes;
        }

        /// <summary>写 guard；失败时打错误日志。guard 是崩溃检测的依据，调用方要按各自语义处理 false。</summary>
        bool SaveGuard(string context)
        {
            if (_store.Save(_guard)) return true;
            GameLog.Error($"[HotUpdate] Could not write the guard file ({context}); the next start may repeat this decision.");
            return false;
        }

        /// <summary>
        /// 激活新目录之前调（见 `docs/modules/assets-and-hot-update.md`）：按“只从已验证内容或安装包基线写”的规则备份当前运行时目录。
        /// 已经有备份时保留；当前目录没验证过又不满足基线条件时保留旧备份并返回 false。
        /// 备份目录写成功但备份信息写不进 guard 文件时也返回 false：调用方不能激活，否则崩溃后 guard 里没有回退目标。
        /// 签名源按索引 SHA-256 证明过的活动 store 也算可信当前版本（guard 丢失时不会让启动先失败一次）。
        /// </summary>
        public async UniTask<bool> BackupBeforeActivationAsync(CancellationToken ct)
        {
            EnsureGuardLoaded();

            string currentHash = _catalogs.CurrentRuntimeCatalogHash;
            // WebGL 没有运行时目录缓存（平台例外）：备份只能是安装包基线标记，不能按“未验证”拒绝。
            // 没有活动 store（无论 guard.verified 是否还在）时当前内容实际就是安装包基线。
            // 旧条件要求 guard.verified == null，导致“guard 说已验证、活动 store 丢失、没有备份”时永远拒绝激活。
            bool baseline = !_catalogs.SupportsRuntimeCatalog || !_catalogs.RuntimeCatalogExists;
            // 签名源这次复用了活动 store：它的字节 SHA-256 已等于签名索引里的 catalog.sha256。guard 可能因为
            // 本地状态丢失而为空，但这不妨碍它作为“上一个可用版本”的备份来源。
            bool signedVerifiedActive = _catalogs.SupportsRuntimeCatalog && _signed != null && _signed.CatalogReusedFromActiveStore
                                        && !string.IsNullOrEmpty(currentHash)
                                        && HotUpdateGuard.Same(currentHash, _signed.CatalogHash);
            bool verifiedCurrent = (_catalogs.SupportsRuntimeCatalog && _guard.verified != null
                                    && HotUpdateGuard.Same(currentHash, _guard.verified.catalogHash))
                                   || signedVerifiedActive;

            // 当前目录未验证：保留旧备份，不用它覆盖。已验证的当前目录要重新备份（上一个可用版本换成刚验证过的那份）；
            // 安装包基线只在还没有备份时写基线标记。
            if (!verifiedCurrent)
            {
                if (_guard.backup != null)
                {
                    GameLog.Info("[HotUpdate] Keeping the existing backup: the current catalog is not verified.");
                    return true;
                }
                if (!baseline)
                {
                    GameLog.Warn("[HotUpdate] Not backing up: the current catalog is neither verified nor the built-in baseline.");
                    return false;
                }
            }

            string hash = verifiedCurrent ? currentHash : null;
            if (!await _catalogs.BackupAsync(hash, ct))
            {
                GameLog.Error("[HotUpdate] Backing up the runtime catalog failed.");
                return false;
            }
            _guard.SetBackup(verifiedCurrent ? HotUpdateGuard.BackupInfo.RuntimeKind : HotUpdateGuard.BackupInfo.BaselineKind, hash);
            if (!_store.Save(_guard))
            {
                GameLog.Error("[HotUpdate] Backed up the runtime catalog but could not record the backup in the guard file; the patch will not be activated.");
                return false;
            }
            GameLog.Info($"[HotUpdate] Backed up the previous usable version ({_guard.backup.kind}{(hash != null ? $" {Short(hash)}" : "")}).");
            return true;
        }

        // ---- 暂存与激活 ----

        /// <summary>
        /// 校验签名源已经暂存的已验证目录：调用之前 RunAsync 已经读过清单。目录 UpToDate 时什么都不做。
        /// 暂存目录的 hash 必须等于清单的 catalogHash；没有暂存目录却声称有更新时失败（不能退回远程目录 API）。
        /// </summary>
        UniTask<bool> StageAsync(PatchManifest manifest, CancellationToken ct)
        {
            if (_updatedCatalogIds.Count == 0)
            {
                GameLog.Info("[HotUpdate] No catalog update; the active catalog is already the one this manifest was built for.");
                return UniTask.FromResult(true);
            }
            if (_stagedCatalog == null)
            {
                GameLog.Error("[HotUpdate] A catalog update was announced but the signed source staged no verified catalog; " +
                              "refusing to activate (there is no remote catalog fetch fallback).");
                return UniTask.FromResult(false);
            }
            if (!string.IsNullOrEmpty(_stagedCatalog.LocalHash) && !HotUpdateGuard.Same(_stagedCatalog.LocalHash, manifest.catalogHash))
            {
                GameLog.Error($"[HotUpdate] The staged verified catalog hash {Short(_stagedCatalog.LocalHash)} is not the manifest's " +
                              $"catalog hash {Short(manifest.catalogHash)}.");
                _assets.RemoveStagedCatalog(_stagedCatalog);
                _stagedCatalog = null;
                VerifiedContentRuntime.AbortStagedVerified();
                return UniTask.FromResult(false);
            }
            GameLog.Info($"[HotUpdate] Using the verified staged catalog {Short(manifest.catalogHash)} " +
                         $"(local hash {(string.IsNullOrEmpty(_stagedCatalog.LocalHash) ? "none" : Short(_stagedCatalog.LocalHash))}); " +
                         "no second catalog fetch before activation .");
            return UniTask.FromResult(true);
        }

        /// <summary>
        /// 激活暂存的已验证目录（暂存成功、代码验证之后调）。没有暂存目录时（目录 UpToDate）直接返回 Activated：当前目录就是目标。
        /// 不再取远程 .hash；激活前先把已验证 catalog 原子写进活动 store，激活后核对活动 hash 与清单一致。
        /// NotActivated 时当前目录没动，可以当场回退旧版本；Failed 时目录可能已经换了，只能重启（由 guard 下次恢复）。
        /// </summary>
        public async UniTask<HotUpdateActivation> ActivateAsync(PatchManifest manifest, CancellationToken ct)
        {
            if (manifest == null) throw new ArgumentNullException(nameof(manifest));
            EnsureGuardLoaded();

            var staged = _stagedCatalog;
            if (staged == null)
            {
                GameLog.Info("[HotUpdate] No staged catalog; the active catalog is already the target, nothing to activate.");
                return HotUpdateActivation.Activated;
            }

            try
            {
                if (_signed == null || _signed.StagedCatalog != staged)
                {
                    GameLog.Error("[HotUpdate] The staged catalog has no matching verified signed source result; not activating.");
                    return HotUpdateActivation.NotActivated;
                }

                // 活动 store 在备份之后、激活之前写：失败/中断时 guard pending 指向它，下次启动按备份/基线恢复。
                if (_catalogs.SupportsRuntimeCatalog)
                {
                    bool written = await _catalogs.WriteActiveCatalogAsync(_signed.CatalogBytes, _signed.CatalogSha256,
                        _signed.CatalogHash, _signed.Sequence, _signed.PayloadHash, _signed.KeyId, ct);
                    if (!written)
                    {
                        GameLog.Error("[HotUpdate] The verified catalog could not be persisted before activation.");
                        return HotUpdateActivation.NotActivated;
                    }
                }

                try
                {
                    _assets.ActivateStagedCatalog(staged);
                }
                catch (Exception e)
                {
                    // 换 locator 失败时把启动 locator 恢复回来，当前进程还能继续用旧版本；活动 store 已写，
                    // 由回退路径/下一次启动的 guard pending 恢复。NotActivated 时当前目录没动，可以当场回退旧版本。
                    bool restored = _assets.RestoreStartupCatalog();
                    GameLog.Error($"[HotUpdate] Activating the verified catalog failed before switching ({e.Message}); " +
                                  $"startup locator restored={restored}; not activating.");
                    return HotUpdateActivation.NotActivated;
                }

                // 激活之后活动目录必须是暂存的那份：原生读活动 store 的 hash；WebGL 没有持久 store。
                if (_catalogs.SupportsRuntimeCatalog)
                {
                    string active = _catalogs.CurrentRuntimeCatalogHash;
                    if (string.IsNullOrEmpty(active) || !HotUpdateGuard.Same(active, manifest.catalogHash))
                    {
                        GameLog.Error($"[HotUpdate] After activation the active catalog hash {Short(active)} is not the staged " +
                                      $"{Short(manifest.catalogHash)}.");
                        return HotUpdateActivation.Failed;
                    }
                }

                // 激活成功后才把暂存索引提升为活动索引（Bug A）；失败/回退时 AbortStaging 丢掉暂存索引，
                // provider 继续按旧活动索引和旧 locator 服务旧 catalog。
                VerifiedContentRuntime.PromoteStagedVerified();
                PersistVerifiedIndex();

                GameLog.Info($"[HotUpdate] Activated the verified catalog {Short(manifest.catalogHash)} (staged local hash " +
                             $"{(string.IsNullOrEmpty(staged.LocalHash) ? "none" : Short(staged.LocalHash))}); the old bundle cache is kept until the first scene.");
                if (SignedContentSource.EvidenceLogging)
                    SignedContentSource.LogEvidence($"[Content] EVIDENCE locator-active {_assets.CaptureLocatorSnapshot()}");
                SignedContentSource.LogEvidence($"[Content] EVIDENCE activated catalog={_signed.CatalogSha256} hash={_signed.CatalogHash} " +
                                                $"sequence={_signed.Sequence} active={_assets.ActiveVerifiedCatalogHash ?? "none"} " +
                                                $"pending(sequence={_guard.pending?.sequence},payload={_guard.pending?.payloadHash},keyId={_guard.pending?.keyId})");
                // 句柄不再是暂存目录（locator 已经归管理器所有）；Remove 在管理器里是空操作，保留调用方的“用完要卸”契约。
                _assets.RemoveStagedCatalog(staged);
                _stagedCatalog = null;
                return HotUpdateActivation.Activated;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                GameLog.Error($"[HotUpdate] Activating the staged catalog failed: {e}");
                return HotUpdateActivation.Failed;
            }
            finally
            {
                // 激活之后（不管成没成）暂存 locator 都不再有用了：成功时当前目录已经换成它，失败时按旧版本回退。
                AbortStaging();
            }
        }

        /// <summary>
        /// 激活成功后持久化已验证签名索引+签名（离线/回退/清理计划用；读回时必须用内置公钥重新验签）。
        /// 只在 native 持久 store 平台写；WebGL 没有。失败只警告：这次启动的索引仍在内存里，下一次联网会重新验证。
        /// </summary>
        void PersistVerifiedIndex()
        {
            if (_signed?.Index == null || _signed.IndexBytes == null || _signed.IndexBytes.Length == 0
                || _signed.SignatureBytes == null || _signed.SignatureBytes.Length == 0)
                return;
            if (!_catalogs.SupportsRuntimeCatalog) return;
            try
            {
                if (!_indexStore.SaveVerified(_signed.IndexBytes, _signed.SignatureBytes, _signed.Index))
                    GameLog.Warn($"[HotUpdate] The verified content index (sequence {_signed.Sequence}) could not be persisted; " +
                                 "an offline start cannot re-verify it.");
            }
            catch (Exception e)
            {
                GameLog.Warn($"[HotUpdate] Could not persist the verified content index: {e.Message}");
            }
        }

        /// <summary>卸掉暂存目录（还没激活就退出、失败、回退旧版本时）。没有暂存时什么都不做。</summary>
        public void AbortStaging()
        {
            // Bug A：暂存索引只服务于这次尝试；中止/回退时丢掉它，provider 继续按旧活动索引服务旧 catalog。
            VerifiedContentRuntime.AbortStagedVerified();
            var staged = _stagedCatalog;
            if (staged == null) return;
            _stagedCatalog = null;
            _assets.RemoveStagedCatalog(staged);
        }

        // ---- 下载 ----

        /// <summary>下载清单里的 bundle。返回 ReadyToStage / ContinueOldVersion / Quit / RetryOnly。</summary>
        async UniTask<HotUpdateOutcome> DownloadPatchAsync(PatchManifest manifest, CancellationToken ct)
        {
            string[] files = manifest.bundles.Where(b => b != null && !string.IsNullOrEmpty(b.file)).Select(b => b.file).ToArray();
            if (files.Length == 0) return HotUpdateOutcome.ReadyToStage;

            long total = 0;
            bool noticeShown = false;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                long remaining;
                try
                {
                    remaining = await _assets.GetBundleDownloadSizeAsync(files, ct);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception e)
                {
                    GameLog.Error($"[HotUpdate] Could not get the patch download size: {e}");
                    var choice = await AskFailureAsync(RemoteContent.ContentErrorMessage, CanContinueOldVersion(), ct);
                    if (choice == HotUpdateFailureChoice.Retry) continue;
                    if (choice == HotUpdateFailureChoice.OldVersion)
                        return await FallbackToOldVersionAsync(ct);
                    return HotUpdateOutcome.Quit;
                }

                if (remaining <= 0)
                {
                    GameLog.Info($"[HotUpdate] All {files.Length} patch bundle(s) are already on this device; verifying code without downloading.");
                    // 写序：下载/校验/rename 之后写派生 cache-state，再进入代码校验。
                    WriteCacheState();
                    return HotUpdateOutcome.ReadyToStage;
                }
                if (remaining > total) total = remaining;

                if (!await HasDiskSpaceAsync(remaining, ct)) return HotUpdateOutcome.Quit;

                bool mobile = _options.IsOnCarrierData();
                if (!noticeShown)
                {
                    noticeShown = true;
                    long shown = _options.EstimatedSize ? manifest.TotalBytes : remaining;
                    GameLog.Info($"[HotUpdate] {files.Length} patch bundle(s), {RemoteContent.FormatSize(remaining)} to download" +
                                 (_options.EstimatedSize ? " (estimated)" : "") + (mobile ? " over mobile data" : "") + ".");
                    if (!await _prompts.ShowNoticeAsync(shown, _options.EstimatedSize, mobile, ct))
                    {
                        GameLog.Info("[HotUpdate] The player closed the update notice; quitting without downloading.");
                        return HotUpdateOutcome.Quit;
                    }
                    if (mobile) _patchMobileGranted = true;
                }

                var result = await DownloadLoopAsync(files, total, remaining, ct);
                if (result == HotUpdateOutcome.ReadyToStage)
                {
                    // 写序：`.part` → 校验/rename → 派生 cache-state → 代码校验 → pending → 备份 → 激活。
                    WriteCacheState();
                    await LogDownloadResultAsync(files, total, ct);
                }
                if (result != HotUpdateOutcome.RetryOnly) return result;
                // 失败窗选了重试：重新算还要下多少，不重新弹通知窗（见 `docs/modules/assets-and-hot-update.md`）。
                GameLog.Info("[HotUpdate] Retrying the patch download; the notice is not shown again.");
            }
        }

        /// <summary>下载一轮。RetryOnly 是内部“回到外层重新算大小”的信号，其余原样返回。</summary>
        async UniTask<HotUpdateOutcome> DownloadLoopAsync(string[] files, long total, long remaining, CancellationToken ct)
        {
            // 进度出口在这一轮里共用一个：自动重试、切流量续下时，手机流量提示要用最近一次报上来的真实剩余，不能用开轮时的旧值。
            var progress = new ProgressSink(_prompts, total, remaining);
            int autoRetries = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                using (var download = CancellationTokenSource.CreateLinkedTokenSource(ct))
                using (var watch = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    bool backRequested = false;
                    WatchMobileDataAsync(download, watch.Token).Forget();
                    WatchBackAsync(download, watch.Token, () => backRequested = true).Forget();
                    try
                    {
                        await _assets.DownloadBundlesAsync(files, progress, download.Token);
                        return HotUpdateOutcome.ReadyToStage;
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested && download.IsCancellationRequested)
                    {
                        if (backRequested)
                        {
                            GameLog.Info("[HotUpdate] The player pressed back during the patch download; quitting without counting an attempt.");
                            return HotUpdateOutcome.Quit;
                        }
                        GameLog.Info("[HotUpdate] Switched to mobile data while downloading; pausing after the current batch.");
                        bool go = await _prompts.ShowMobileDataAsync(progress.Remaining, ct);
                        if (!go)
                        {
                            GameLog.Info("[HotUpdate] The player chose not to continue over mobile data.");
                            return await FallbackToOldVersionAsync(ct);
                        }
                        _patchMobileGranted = true;
                        autoRetries = 0;
                        return HotUpdateOutcome.RetryOnly; // 外层重新查大小，接着下
                    }
                    catch (OperationCanceledException)
                    {
                        // 下载 token 或外层 token 取消（退出/返回键等）：不是内容失败，不能弹失败窗或重试。
                        // 不用 `ct.IsCancellationRequested` 过滤：WebGL 上外层取消和下载 token 的传播有先后，
                        // 过滤会让 OCE 落进通用 catch，被当成 Content 失败（2026-11-01 最终代码回归发现）。
                        throw;
                    }
                    catch (AssetDownloadException e) when (autoRetries < _options.NetworkRetryDelays.Count)
                    {
                        float delay = _options.NetworkRetryDelays[autoRetries++];
                        GameLog.Warn($"[HotUpdate] Patch download failed ({e.Kind}, attempt {autoRetries}), retrying in {delay:0.#} s: {e.Message}");
                        await _options.Delay(delay, ct);
                        continue;
                    }
                    catch (Exception e)
                    {
                        // 上面的 OCE catch 可能位于内层 try；异步状态机/嵌套 catch 会把 rethrow 的 OCE
                        // 再送进这个通用 catch。取消不是内容失败，必须在日志和失败窗之前抛出。
                        if (e is OperationCanceledException) throw;
                        var kind = (e as AssetDownloadException)?.Kind ?? DownloadErrorKind.Content;
                        GameLog.Error($"[HotUpdate] Patch download failed ({kind}): {e}");
                        var choice = await _prompts.ShowFailureAsync(RemoteContent.PlayerMessage(kind), CanContinueOldVersion(), ct);
                        switch (choice)
                        {
                            case HotUpdateFailureChoice.Retry:
                                autoRetries = 0;
                                return HotUpdateOutcome.RetryOnly;
                            case HotUpdateFailureChoice.OldVersion:
                                return await FallbackToOldVersionAsync(ct);
                            default:
                                return HotUpdateOutcome.Quit;
                        }
                    }
                    finally
                    {
                        watch.Cancel();
                    }
                }
            }
        }

        /// <summary>下载完成后记一行：这次要下多少、现在还差多少（日志证据用；查不到大小只记未知）。</summary>
        async UniTask LogDownloadResultAsync(string[] files, long total, CancellationToken ct)
        {
            long left;
            try
            {
                left = await _assets.GetBundleDownloadSizeAsync(files, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                GameLog.Warn($"[HotUpdate] Could not read the remaining patch size after downloading: {e.Message}");
                left = -1;
            }
            string estimated = _options.EstimatedSize ? " (estimated)" : "";
            GameLog.Info($"[HotUpdate] Patch download finished{estimated}: {RemoteContent.FormatSize(total)} to download, " +
                         (left < 0 ? "remaining size unknown." : $"{RemoteContent.FormatSize(left)} left."));
        }

        /// <summary>下载前查磁盘空间（原生）：不足时只弹“存储空间不足，请清理后重试”，重试就再查，不开始下载。</summary>
        async UniTask<bool> HasDiskSpaceAsync(long remaining, CancellationToken ct)
        {
            if (!_options.CheckDiskSpace) return true;
            while (true)
            {
                long free = _options.FreeDiskBytes();
                if (free < 0 || free >= remaining) return true;
                GameLog.Warn($"[HotUpdate] Not enough disk space: {RemoteContent.FormatSize(free)} free, {RemoteContent.FormatSize(remaining)} needed.");
                if (!await _prompts.ShowStorageFullAsync(ct)) return false;
            }
        }

        /// <summary>下载中按返回键（退出应用）：取消这一轮下载，由调用方退出；不写 pending。</summary>
        async UniTaskVoid WatchBackAsync(CancellationTokenSource download, CancellationToken ct, Action onBack)
        {
            if (!await _prompts.WaitBackAsync(ct)) return;
            onBack();
            download.Cancel();
        }

        /// <summary>下载中切到手机流量（还没授权）时取消这一轮；取消在一批下完之后生效。</summary>
        async UniTaskVoid WatchMobileDataAsync(CancellationTokenSource download, CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await DelayOrNextFrame(_options.MobileDataCheckSeconds, ct);
                    if (_patchMobileGranted || !_options.IsOnCarrierData()) continue;
                    download.Cancel();
                    return;
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        // ---- 失败去向 ----

        /// <summary>
        /// 回退到上一个可用版本：已验证的活动目录/安装包基线直接继续；未验证的运行时目录先删掉回落到基线（没有可用旧版本时只给重试）。
        /// 下载失败、激活失败、玩家选“用旧版本继续”都走这里。返回 ContinueOldVersion / RetryOnly / Quit。
        /// </summary>
        public async UniTask<HotUpdateOutcome> FallbackToOldVersionAsync(CancellationToken ct)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            // WebGL 没有持久 verified store；这次会话里唯一可用的已验证索引是签名源暂存的候选索引。
            // 回退到启动目录（安装包 catalog）时把它提升为活动索引：旧目录里未变化、文件名/SHA 相同的 bundle 仍可按签名索引
            // 校验后装载（浏览器缓存/本机服务器）；旧目录引用了这次被改名的 bundle 时，provider 仍按约定fail closed。
            if (VerifiedContentRuntime.Index == null && VerifiedContentRuntime.StagedIndex != null)
            {
                VerifiedContentRuntime.PromoteStagedVerified();
                SignedContentSource.LogEvidence("[Content] EVIDENCE webgl-fallback kept the staged verified index as the active " +
                                                "bytes index for the restored startup catalog (changed bundle names still fail closed).");
            }
#endif
            AbortStaging();
            if (_startup == HotUpdateStartup.RetryOnly)
            {
                while (true)
                {
                    if (await _catalogs.DeleteRuntimeCatalogAsync(ct))
                    {
                        _startup = HotUpdateStartup.BaselineFallback;
                        LogContinuingOldVersion();
                        return HotUpdateOutcome.ContinueOldVersion;
                    }
                    var choice = await AskFailureAsync(RemoteContent.ContentErrorMessage, false, ct);
                    if (choice != HotUpdateFailureChoice.Retry) return HotUpdateOutcome.Quit;
                }
            }

            // “用旧版本继续”只跑上一个可用版本：当前目录已验证、或者本来就是安装包基线才直接继续；
            // 未验证的运行时目录不是可用旧版本，先删掉回落到安装包基线；删不掉时只给“重试”，重试就再删一次。
            bool verifiedActive = _catalogs.SupportsRuntimeCatalog && _guard.verified != null
                                  && HotUpdateGuard.Same(_catalogs.CurrentRuntimeCatalogHash, _guard.verified.catalogHash);
            bool baselineActive = !_catalogs.SupportsRuntimeCatalog || !_catalogs.RuntimeCatalogExists;
            while (!verifiedActive && !baselineActive)
            {
                GameLog.Info("[HotUpdate] The active catalog is not verified; deleting it and continuing on the built-in baseline.");
                if (await _catalogs.DeleteRuntimeCatalogAsync(ct))
                {
                    LogContinuingOldVersion();
                    return HotUpdateOutcome.ContinueOldVersion;
                }
                var choice = await AskFailureAsync(RemoteContent.ContentErrorMessage, false, ct);
                if (choice != HotUpdateFailureChoice.Retry) return HotUpdateOutcome.Quit;
            }
            LogContinuingOldVersion();
            return HotUpdateOutcome.ContinueOldVersion;
        }

        /// <summary>
        /// 第一个 Assembly.Load 之前（清单/元数据/DLL 读取）失败：卸掉暂存目录，不写 pending，按上一个可用版本继续。
        /// 读取失败时新目录没有激活，旧目录和旧代码还在；调用方随后从当前目录重新加载旧代码。返回 ContinueOldVersion / RetryOnly / Quit。
        /// </summary>
        public async UniTask<HotUpdateOutcome> AbandonPatchBeforeLoadAsync(CancellationToken ct)
        {
            GameLog.Warn("[HotUpdate] The patch code could not be read before any assembly was loaded; unloading the staged catalog and " +
                         "continuing with the previous usable version (no pending was written).");
            // 不在这里先 AbortStaging：WebGL 的 FallbackToOldVersionAsync 需要在丢掉暂存 locator 之前把已验证的候选索引
            // 提升为活动索引，旧目录里未变化的 bundle 才能按它继续校验；native 仍在 Fallback 里丢弃暂存索引。
            return await FallbackToOldVersionAsync(ct);
        }

        async UniTask<HotUpdateResult> OldVersionOrQuitAsync(HotUpdateFailureChoice choice, PatchManifest manifest, CancellationToken ct)
        {
            if (choice == HotUpdateFailureChoice.OldVersion)
            {
                var outcome = await FallbackToOldVersionAsync(ct);
                return new HotUpdateResult(outcome, manifest, "the player chose the old version");
            }
            AbortStaging();
            return new HotUpdateResult(HotUpdateOutcome.Quit, manifest, "the player quit");
        }

        async UniTask<HotUpdateFailureChoice> AskFailureAsync(string reason, bool canContinueWithOldVersion, CancellationToken ct)
        {
            GameLog.Info($"[HotUpdate] Asking the player: retry or continue with the old version (offered: {canContinueWithOldVersion}).");
            return await _prompts.ShowFailureAsync(reason, canContinueWithOldVersion, ct);
        }

        bool CanContinueOldVersion()
        {
            if (_startup == HotUpdateStartup.RetryOnly) return false;
#if UNITY_WEBGL && !UNITY_EDITOR
            // 没有持久 verified store；只有这次会话已暂存一份已验证的候选索引时，回退到启动目录才可能按它校验
            // 未变化的旧 bundle。连候选索引都没有（签名/绑定/序号在解析前就被拒）时不提供“用旧版本继续”，避免死路按钮；
            // 旧目录引用了这次被改名的 bundle 时 provider 仍按约定fail closed（见 FallbackToOldVersionAsync 的 EVIDENCE）。
            if (VerifiedContentRuntime.StagedIndex == null) return false;
#endif
            return true;
        }

        /// <summary>
        /// 回退到旧版本时只记日志，**不清 pending**：pending 只由“进第一个场景成功”、清单 hash 变化或应用版本变化清除。
        /// 回退说明这次没成功，次数要留着，连续 2 次后才隔离（见 `docs/modules/assets-and-hot-update.md` 的 5.5）。
        /// </summary>
        void LogContinuingOldVersion()
        {
            if (_guard.pending == null)
            {
                GameLog.Info("[HotUpdate] Continuing with the previous usable version; there is no pending attempt.");
                return;
            }
            GameLog.Info($"[HotUpdate] Continuing with the previous usable version; keeping pending {Short(_guard.pending.manifestHash)} attempt " +
                         $"{_guard.pending.attempts}, which will be tried again next start.");
        }

        // ---- 工具 ----

        /// <summary>应用版本变化或 guard 文件损坏：删运行时目录缓存、备份和 guard，按安装包基线重新开始。</summary>
        async UniTask<HotUpdateStartup> ResetToBaselineAsync(string reason, CancellationToken ct)
        {
            bool deleted = await _catalogs.DeleteRuntimeCatalogAsync(ct);
            if (!deleted) GameLog.Error($"[HotUpdate] Could not delete the runtime catalog cache because {reason}; Addressables may start from the old catalog.");
            if (!await _catalogs.DeleteBackupAsync(ct))
                GameLog.Warn($"[HotUpdate] Could not delete the previous usable version backup because {reason}.");
            _store.Delete();
            _guard = new HotUpdateGuard { appVersion = _options.AppVersion };
            _guard.InitializeSigningKey(_options.InitialKeyId);
            VerifiedContentRuntime.ClearPendingHashes();
            SaveGuard("resetting to the built-in baseline");
            _startup = deleted ? HotUpdateStartup.Normal : HotUpdateStartup.RetryOnly;
            return _startup;
        }

        void EnsureGuardLoaded()
        {
            if (_guardLoaded) return;
            _guardLoaded = true;
            _guard = _store.Load() ?? new HotUpdateGuard();
            if (string.IsNullOrEmpty(_guard.appVersion)) _guard.appVersion = _options.AppVersion;
        }

        string DescribePending() => _guard.pending == null
            ? "none"
            : $"{Short(_guard.pending.manifestHash)} attempt {_guard.pending.attempts} ({_guard.pending.lastResult})";

        static string DescribePreviousVersion(HotUpdateGuard.BackupInfo backup) =>
            backup == null || backup.IsBaseline
                ? "the built-in baseline (runtime catalog cache deleted)"
                : $"the runtime catalog backup {Short(backup.catalogHash)}";

        static string Short(string hash) => string.IsNullOrEmpty(hash) ? "-" : hash.Length <= 12 ? hash : hash.Substring(0, 12);

        sealed class ProgressSink : IProgress<DownloadProgress>
        {
            readonly IHotUpdatePrompts _prompts;
            readonly long _total;

            public ProgressSink(IHotUpdatePrompts prompts, long total, long remaining)
            {
                _prompts = prompts;
                _total = total;
                Remaining = Math.Max(0, remaining);
            }

            /// <summary>
            /// 最近一次报上来的真实剩余（这一轮还要下的量 - 这一轮已经下了的）。取消、自动重试以后手机流量提示用它；
            /// 每轮开始时下载接口报的是这一轮自己的 remaining，重试/续下会变小。
            /// </summary>
            public long Remaining { get; private set; }

            public void Report(DownloadProgress value)
            {
                // DownloadBundlesAsync 报的是这一轮自己还要下多少（remaining）和这一轮已经下了多少；自动重试、切流量续下时
                // 每一轮的 remaining 会变小。已经下完的部分 = 总量 - 这一轮的 remaining，和 RemoteContent 的算法一致。
                long currentRemaining = Math.Max(0, value.TotalBytes);
                long total = Math.Max(_total, currentRemaining);
                long before = Math.Max(0, total - currentRemaining);
                long downloaded = Math.Min(total, before + Math.Max(0, value.DownloadedBytes));
                Remaining = Math.Max(0, total - downloaded);
                _prompts.ReportProgress(new DownloadProgress(downloaded, total));
            }
        }
    }
}
