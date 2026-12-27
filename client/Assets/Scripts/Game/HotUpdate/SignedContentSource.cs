using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Core.Assets.Signing;
using JunoFramework.Core.Diagnostics;
using UnityEngine;
using UnityEngine.Networking;

namespace JunoFramework.Game.HotUpdate
{
    public enum SignedSourceStatus
    {
        /// <summary>
        /// 没有构建身份/公钥（Editor、开发包、update=None）：签名源不参与，按开发/Editor 例外继续。
        /// 探针结果按“本机目录就是目标”（UpToDate）返回，让开发清单路径仍可到达，不是网络失败。
        /// </summary>
        NotConfigured,

        /// <summary>有签名身份，但没有远程内容地址（没有远程 catalog、离线）：不解析未签名内容。</summary>
        NoRemote,

        /// <summary>pointer/index/sig 一次 fetch + 验签 + 绑定 + 高水位通过；catalog/版本要求/清单都已按索引校验。</summary>
        Verified,

        /// <summary>签名/绑定/序号/摘要/解析任一失败：拒绝新内容，不解析/注册坏字节。</summary>
        Rejected,
    }

    /// <summary>一次签名源探测的计数（日志/证据用；拒绝路径的 IndexParses/CatalogRegisters 应为 0）。</summary>
    public sealed class SignedSourceStats
    {
        public int PointerFetches;
        public int IndexFetches;
        public int SignatureFetches;
        public int RotationFetches;
        public int RotationSignatureFetches;
        public int CatalogFetches;
        public int AppVersionFetches;
        public int PatchManifestFetches;
        public bool SignatureVerified;
        public int IndexParses;
        public long RotationEpoch;
        public string TrustedKeyId;

        public string Describe(long catalogParses, long catalogRegisters) =>
            $"fetch(pointer={PointerFetches},index={IndexFetches},signature={SignatureFetches},rotation={RotationFetches}," +
            $"rotationSig={RotationSignatureFetches},catalog={CatalogFetches}," +
            $"appVersion={AppVersionFetches},patchManifest={PatchManifestFetches}) sig={(SignatureVerified ? "ok" : "not-ok")} " +
            $"indexParse={IndexParses} catalogParse={catalogParses} locatorRegister={catalogRegisters} " +
            $"rotationEpoch={RotationEpoch} trustedKey={TrustedKeyId ?? "none"}";
    }

    /// <summary>
    /// 一次启动的签名源结果。只有 Status=Verified 时 Index/已验证字节非空；Rejected 时 Failure 是稳定错误码，
    /// 且没有任何远程字节进入解析/注册。
    /// </summary>
    public sealed class SignedSourceResult
    {
        public SignedSourceStatus Status;
        public string Failure;

        public ContentPointer Pointer;
        public ContentIndex Index;
        public string IndexSha256;

        /// <summary>已验证索引的原始字节和 detached 签名；激活成功后写持久化 store。</summary>
        public byte[] IndexBytes;
        public byte[] SignatureBytes;
        public string PointerUrl;
        public string ContentDirectoryUrl;

        public byte[] AppVersionBytes;
        public string AppVersionUrl;
        public byte[] PatchManifestBytes;
        public string PatchManifestUrl;

        public byte[] CatalogBytes;
        public string CatalogUrl;
        public bool CatalogReusedFromActiveStore;

        /// <summary>需要激活时非 null（由调用方在 pending/备份之后激活）；已经验证过并在探测中直接激活时为 null。</summary>
        public StagedCatalog StagedCatalog;
        public bool RequiresActivation;
        public bool AlreadyVerified;

        /// <summary>这次探测开始前已经按持久化 active/previous 索引恢复了旧版本（离线/拒绝回退）。</summary>
        public bool PersistedActiveRestored;

        /// <summary>这次索引验签用的可信 key（未轮换时是安装包内置 key，轮换后是 newKeyId）。</summary>
        public string TrustedKeyId;

        /// <summary>这次探测结束时 guard 的轮换代际（0 = 没有接受过轮换）。</summary>
        public long RotationEpoch;

        public SignedSourceStats Stats = new SignedSourceStats();

        public bool IsVerified => Status == SignedSourceStatus.Verified;

        /// <summary>热更新流程只需要的高水位/目录字段（不把 ContentIndex 传进流程，测试可以构造假 update）。</summary>
        public SignedCatalogUpdate ToUpdate() => new SignedCatalogUpdate
        {
            Sequence = Index?.Sequence ?? 0,
            PayloadHash = IndexSha256,
            KeyId = Index?.KeyId,
            CatalogSha256 = Index?.Catalog.Sha256,
            CatalogHash = Index?.CatalogHash,
            CatalogBytes = CatalogBytes,
            StagedCatalog = StagedCatalog,
            RequiresActivation = RequiresActivation,
            AlreadyVerified = AlreadyVerified,
            CatalogReusedFromActiveStore = CatalogReusedFromActiveStore,
            Index = Index,
            IndexBytes = IndexBytes,
            SignatureBytes = SignatureBytes,
        };
    }

    /// <summary>签名源交给热更新流程的一份已验证目录；不含 fetch/验签逻辑。</summary>
    public sealed class SignedCatalogUpdate
    {
        public long Sequence;
        public string PayloadHash;
        public string KeyId;
        public string CatalogSha256;
        public string CatalogHash;
        public byte[] CatalogBytes;
        public StagedCatalog StagedCatalog;
        public bool RequiresActivation;
        public bool AlreadyVerified;

        /// <summary>已验证索引对象/原始字节/签名；激活成功后写持久化已验证索引（离线回退用）。</summary>
        public ContentIndex Index;
        public byte[] IndexBytes;
        public byte[] SignatureBytes;

        /// <summary>
        /// 这次 catalog 字节来自活动 store（其 SHA-256 已按签名索引核对）而不是这次 fetch。备份规则用它把
        /// “签名源已证明可信、但 guard.verified 因本地状态丢失而为空”的活动目录也当成可备份的当前版本。
        /// </summary>
        public bool CatalogReusedFromActiveStore;
    }

    /// <summary>
    /// 运行时签名源。
    /// 启动时在 `Addressables.InitializeAsync` 之后、任何远程字节被解析/注册之前，
    /// 一次 fetch pointer → index/.sig，用内置公钥验签，验签通过后才 `ContentIndex.TryParse`；然后校验产品/渠道/平台/
    /// 发行方式/安装基线/内容代际 exact、minimumLoaderVersion 数值 `>=`、keyId==guard.currentKeyId、序号高水位。
    /// 再按同一份已验证索引 fetch/校验 `app_version.json`、`patch_manifest.json`、catalog（catalog 已在活动 store 且 SHA 匹配时不再 fetch）。
    /// 全部通过后才 `StageVerifiedCatalogAsync`（解析 + 手动 locator 注册）；签名/摘要/绑定/序号失败只打错误码并拒绝，不解析/注册。
    /// 只经 IAssetManager 和 guard；不调用 Addressables 的远程目录 API。仅限主线程。
    /// </summary>
    public sealed class SignedContentSource : ICatalogUpdateProbe
    {
        public const string LogTag = "[Content]";
        const int RequestTimeoutSeconds = 30;

        /// <summary>
        /// 证据日志开关：默认关（所有构建都走 Info，Editor/正常包不会因证据行产生 Warn）；
        /// 加启动参数 `-contentSigningDiag`（WebGL 网址参数 `?contentSigningDiag=1`）打开。
        /// 打开时关键状态用 `GameLog.Warn` 打（ReleaseLocal 会过滤 Info），这样证据 Player 也能留下
        /// fetch 计数、parser/register 计数、locator/guard 状态；正常玩家不会看到这些警告。
        /// 它只改变日志级别，不执行激活/回滚/网络请求；会改变状态的 `-contentSigningRollbackProbe` 只在 Editor/开发包编译。
        /// </summary>
        public static bool EvidenceLogging { get; set; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetEvidenceLogging() => EvidenceLogging = false;

        /// <summary>启动时按命令行开证据日志（默认关，只在显式要求时把证据行升为 Warn）。WebGL 没有命令行：同一个开关用网址参数 `?contentSigningDiag=1`。</summary>
        public static void ApplyCommandLineEvidenceFlag()
        {
            bool enabled = false;
            try
            {
                enabled = Array.IndexOf(Environment.GetCommandLineArgs(), "-contentSigningDiag") >= 0;
            }
            catch (Exception)
            {
                // 平台没有命令行（例如 WebGL）：只按网址参数判断。
            }
#if UNITY_WEBGL && !UNITY_EDITOR
            // WebGL Player 的 ReleaseLocal 也会过滤 Info；发布/证据页面用网址参数打开同一诊断日志（只改级别，不改验证/流程）。
            if (!enabled && HasUrlFlag("contentSigningDiag")) enabled = true;
#endif
            if (!enabled) return;
            EvidenceLogging = true;
            VerifiedContentRuntime.EvidenceLogging = true;
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        /// <summary>网址查询串里是否有 `name=1`（精确匹配键，值去转义后等于 "1"）。</summary>
        static bool HasUrlFlag(string name)
        {
            string url = Application.absoluteURL ?? "";
            int start = url.IndexOf('?');
            if (start < 0) return false;
            int end = url.IndexOf('#', start);
            string query = end < 0 ? url.Substring(start + 1) : url.Substring(start + 1, end - start - 1);
            foreach (string part in query.Split('&'))
            {
                int equals = part.IndexOf('=');
                if (equals <= 0) continue;
                if (part.Substring(0, equals) != name) continue;
                return Uri.UnescapeDataString(part.Substring(equals + 1)) == "1";
            }
            return false;
        }
#endif

        /// <summary>证据行：开关打开时用 Warn（正式包保留），否则走普通 Info。</summary>
        public static void LogEvidence(string message)
        {
            if (EvidenceLogging) GameLog.Warn(message);
            else GameLog.Info(message);
        }

        readonly IAssetManager _assets;
        readonly HotUpdateFlow _flow;
        readonly IHotUpdateCatalogStorage _catalogs;
        readonly ContentSigningIdentity _identity;
        readonly VerifiedContentIndexStore _indexStore;
        readonly ContentRotationStore _rotations;
        ContentPublicKey _trustedKey;

        public SignedContentSource(IAssetManager assets, HotUpdateFlow flow, IHotUpdateCatalogStorage catalogs,
            ContentSigningIdentity identity, VerifiedContentIndexStore indexStore = null,
            ContentRotationStore rotationStore = null)
        {
            _assets = assets ?? throw new ArgumentNullException(nameof(assets));
            _flow = flow ?? throw new ArgumentNullException(nameof(flow));
            _catalogs = catalogs ?? throw new ArgumentNullException(nameof(catalogs));
            _identity = identity;
            _indexStore = indexStore ?? new VerifiedContentIndexStore();
            _rotations = rotationStore ?? new ContentRotationStore();
        }

        /// <summary>最近一次 ProbeAsync 的结果（Bootstrap 用它做版本要求/补丁清单单源和激活）。</summary>
        public SignedSourceResult LastResult { get; private set; }

        /// <summary>取字节（测试可替换）；失败抛异常。默认 UnityWebRequest，带 cache-busting（指针不缓存）。</summary>
        public Func<string, CancellationToken, UniTask<byte[]>> FetchBytes { get; set; } = FetchBytesAsync;

        long _baseParses;
        long _baseRegisters;

        long ProbeParses => _assets.CatalogRegistrationCounts.Parses - _baseParses;
        long ProbeRegisters => _assets.CatalogRegistrationCounts.Registers - _baseRegisters;

        public async UniTask<CatalogUpdateProbeResult> ProbeAsync(CancellationToken ct)
        {
            long catalogParsesBefore = _assets.CatalogRegistrationCounts.Parses;
            long catalogRegistersBefore = _assets.CatalogRegistrationCounts.Registers;
            _baseParses = catalogParsesBefore;
            _baseRegisters = catalogRegistersBefore;
            var stats = new SignedSourceStats();
            var result = new SignedSourceResult { Stats = stats };

            if (_identity == null)
            {
                result.Status = SignedSourceStatus.NotConfigured;
                VerifiedContentRuntime.Reset();
                result.Failure = "no-build-identity";
                LastResult = result;
                GameLog.Info($"{LogTag} Signed source: not configured (no build identity/public key); continuing with the built-in baseline. " +
                             stats.Describe(ProbeParses, ProbeRegisters));
                // 开发/Editor 例外：没有签名身份不是网络失败。按“本机目录就是目标”继续，
                // 让 HotUpdateFlow 仍走未签名的开发清单路径；签名构建没有远程地址时才保持 Offline/fail closed。
                return CatalogUpdateProbeResult.UpToDate("no build identity/public key (development/Editor exception)", result);
            }

            // 清理计划验证持久化的当前/上一版索引要用构建身份里的公钥。
            VerifiedContentRuntime.ConfigureSigning(_identity.PublicKey);
            string baseUrl = ResolveBaseUrl(_assets.RemoteCatalogUrl);
            if (string.IsNullOrEmpty(baseUrl))
            {
                VerifiedContentRuntime.Reset();
                result.Status = SignedSourceStatus.NoRemote;
                result.Failure = "no-remote-catalog-url";
                LastResult = result;
                GameLog.Warn($"{LogTag} Signed source: this build is signed but there is no remote content URL; " +
                             $"not treating the built-in catalog as a remote verification. {stats.Describe(ProbeParses, ProbeRegisters)}");
                return CatalogUpdateProbeResult.Offline("no remote content URL", result);
            }

            string contentDir = baseUrl + Uri.EscapeDataString(_identity.Product) + "/" + Uri.EscapeDataString(_identity.Platform) + "/";
            result.ContentDirectoryUrl = contentDir;
            string pointerUrl = contentDir + "release.json";
            result.PointerUrl = pointerUrl;

            // guard 的 currentKeyId 初始化成构建身份；轮换后已存在的 currentKeyId 不被覆盖。
            _flow.EnsureSigningKey(_identity.KeyId);
            var guard = _flow.Guard;
            result.RotationEpoch = guard.rotationEpoch;
            result.TrustedKeyId = guard.currentKeyId;

            // 0a. guard 已经接受过轮换时，当前可信 key 不是内置 key。先从持久化的轮换对象链
            //     （内置 key → epoch 1 → … → rotationEpoch）重验出当前公钥；链缺失/坏时 fail closed，
            //     不用安装包内置 key 验新内容，也不信任本地文件里的“裸公钥”。
            TryResolvePersistedTrustedKey(out ContentPublicKey trusted, out string trustError);
            _trustedKey = trusted;
            stats.RotationEpoch = guard.rotationEpoch;
            stats.TrustedKeyId = trusted?.KeyId;
            if (trusted != null)
            {
                result.TrustedKeyId = trusted.KeyId;
                VerifiedContentRuntime.ConfigureSigning(trusted);
            }
            else
            {
                GameLog.Warn($"{LogTag} The persisted rotation chain is not usable ({trustError}); " +
                             "only an online pointer rotation that can be verified from the built-in key can recover this start.");
            }

            // 0. pointer/index 网络失败或验签拒绝时旧版本仍要可玩。先按当前可信公钥重验持久化 active/previous 索引，
            //    用 guard + 活动 catalog store 选一份一致的索引并注册/激活它；后面任何拒绝/离线路径 provider 都能
            //    用旧索引/缓存服务旧 catalog。没有可用索引时保持 fail closed。
            bool restoredPersisted = trusted != null && await TryActivatePersistedVerifiedAsync(result, contentDir, trusted, ct);
            result.PersistedActiveRestored = restoredPersisted;
            // 统计只算“这次候选新内容”的解析/注册：恢复旧版本时也会 Stage/Activate 一次已验证旧 catalog，
            // 不能让它混进拒绝路径的 indexParse/catalogParse/locatorRegister 计数（A3 证据）。
            _baseParses = _assets.CatalogRegistrationCounts.Parses;
            _baseRegisters = _assets.CatalogRegistrationCounts.Registers;

            // 1. pointer（不签名、不缓存；只能引用已签名对象）。
            byte[] pointerBytes;
            try
            {
                stats.PointerFetches++;
                pointerBytes = await FetchBytes(pointerUrl, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e)
            {
                return Fail(result, "pointer-fetch", $"{pointerUrl}: {e.Message}", stats);
            }
            if (!ContentPointer.TryParse(pointerBytes, out ContentPointer pointer, out string pointerError))
                return Fail(result, "pointer-parse", pointerError, stats);
            result.Pointer = pointer;
            if (!string.Equals(pointer.Product, _identity.Product, StringComparison.Ordinal) ||
                !string.Equals(pointer.Platform, _identity.Platform, StringComparison.Ordinal))
                return Fail(result, "pointer-binding",
                    $"pointer {pointer.Product}/{pointer.Platform} is not {_identity.Product}/{_identity.Platform}", stats);

            // 1b. 轮换：pointer.rotation 指向 key_rotation_<epoch>.json；先用旧钥验签再持久化/换 key。
            //     epoch 降级/重放拒绝；接受后内容索引必须由 currentKeyId 签，旧钥只能用于轮换对象。
            var rotationFailure = await ApplyPointerRotationAsync(result, pointer, contentDir, trusted, stats, ct);
            if (rotationFailure != null)
            {
                (string rule, string detail) = rotationFailure.Value;
                return Fail(result, rule, detail, stats);
            }
            trusted = _trustedKey;
            guard = _flow.Guard;
            if (trusted == null)
                return Fail(result, "trusted-key-unavailable",
                    $"guard rotation epoch {guard.rotationEpoch} has no verified public key", stats);
            result.TrustedKeyId = trusted.KeyId;
            result.RotationEpoch = guard.rotationEpoch;

            // 2. index + detached .sig，各一次 fetch；验签之前不解析索引。验签用当前可信 key（轮换后是新钥），
            //    不用安装包内置 key；旧钥签的索引在这一步被拒绝。
            byte[] indexBytes, signatureBytes;
            try
            {
                stats.IndexFetches++;
                stats.SignatureFetches++;
                var indexTask = FetchBytes(contentDir + pointer.IndexFile, ct);
                var signatureTask = FetchBytes(contentDir + pointer.SignatureFile, ct);
                indexBytes = await indexTask;
                signatureBytes = await signatureTask;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e)
            {
                return Fail(result, "index-fetch", e.Message, stats);
            }
            string indexSha = Sha256Hex(indexBytes);
            result.IndexSha256 = indexSha;
            result.IndexBytes = indexBytes;
            result.SignatureBytes = signatureBytes;
            var verification = IndexVerifier.Verify(indexBytes, signatureBytes, trusted);
            stats.SignatureVerified = verification.Ok;
            if (!verification.Ok)
                return Fail(result, "index-signature",
                    $"trusted key {trusted.KeyId}: {verification.Failure}: {verification.Detail}", stats);

            stats.IndexParses++;
            if (!ContentIndex.TryParse(indexBytes, out ContentIndex index, out string indexError))
            {
                stats.IndexParses = 0;
                return Fail(result, "index-parse", indexError, stats);
            }
            result.Index = index;

            // 3. 绑定：product/channel/platform/distribution/installBaseline/contentGeneration exact；
            //    minimumLoaderVersion 数值 >=；keyId == guard.currentKeyId（不是固定等于构建身份 keyId；轮换后是新钥）。
            string bindingFailure = CheckBinding(index);
            if (bindingFailure != null) return Fail(result, bindingFailure, "binding mismatch", stats);

            // 4. 序号高水位：seq < hw 拒绝；seq == hw 只接受相同 payloadHash；seq > hw 通过。
            guard = _flow.Guard;
            if (!guard.AcceptsSequence(index.Sequence, indexSha, out string sequenceReason))
                return Fail(result, "sequence", sequenceReason, stats);

            // 5. app_version / patch_manifest：同一份已验证索引 files[] 引用，各一次 fetch，先校验长度/SHA 再交给解析方。
            try
            {
                stats.AppVersionFetches++;
                stats.PatchManifestFetches++;
                var appTask = FetchBytes(contentDir + index.AppVersion.File, ct);
                var manifestTask = FetchBytes(contentDir + index.PatchManifest.File, ct);
                result.AppVersionBytes = await appTask;
                result.PatchManifestBytes = await manifestTask;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e)
            {
                return Fail(result, "app-manifest-fetch", e.Message, stats);
            }
            result.AppVersionUrl = contentDir + index.AppVersion.File;
            result.PatchManifestUrl = contentDir + index.PatchManifest.File;
            if (!CheckDigest(result.AppVersionBytes, index.AppVersion))
                return Fail(result, "app-version-digest", "app_version.json length/SHA-256 mismatch", stats);
            if (!CheckDigest(result.PatchManifestBytes, index.PatchManifest))
                return Fail(result, "patch-manifest-digest", "patch_manifest.json length/SHA-256 mismatch", stats);

            // 6. catalog：活动 store 里已有同一 SHA 的已验证字节就复用（重启不重复 fetch）；否则一次 fetch。
            bool hasActive = _catalogs.TryReadActiveCatalog(out byte[] activeBytes, out string activeSha, out string activeHash);
            if (hasActive && string.Equals(activeSha, index.Catalog.Sha256, StringComparison.Ordinal))
            {
                result.CatalogBytes = activeBytes;
                result.CatalogReusedFromActiveStore = true;
                GameLog.Info($"{LogTag} Reusing the verified active catalog {Short(activeSha)} from the local store (catalog fetch 0).");
            }
            else
            {
                try
                {
                    stats.CatalogFetches++;
                    result.CatalogBytes = await FetchBytes(contentDir + index.Catalog.File, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception e)
                {
                    return Fail(result, "catalog-fetch", e.Message, stats);
                }
            }
            if (!CheckDigest(result.CatalogBytes, index.Catalog))
                return Fail(result, "catalog-digest", "catalog length/SHA-256 mismatch", stats);

            // 7. catalogHash 是 Addressables 的 .hash token：用已验证 JSON 精确文本重算 Hash128 并比较（不作完整性证明）。
            string catalogText;
            try
            {
                catalogText = new UTF8Encoding(false, true).GetString(result.CatalogBytes);
            }
            catch (Exception e)
            {
                return Fail(result, "catalog-encoding", e.Message, stats);
            }
            string computedHash = Hash128.Compute(catalogText).ToString();
            if (!string.Equals(computedHash, index.CatalogHash, StringComparison.Ordinal))
                return Fail(result, "catalog-hash", $"computed {computedHash}, index {index.CatalogHash}", stats);

            // 8. 已验证字节才进入解析/注册：手动 locator + catalog location，不 fetch。
            result.CatalogUrl = contentDir + index.Catalog.File;
            StagedCatalog staged;
            try
            {
                staged = await _assets.StageVerifiedCatalogAsync(result.CatalogBytes, result.CatalogUrl, index.CatalogHash,
                    index.Catalog.Sha256, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e)
            {
                return Fail(result, "catalog-parse", e.Message, stats);
            }

            // 8b. 已验证字节才交给 provider：远程 bundle 只按这份索引的 files[] 找 bytes/SHA。
            // 注意：这里**不能**替换活动索引（Bug A）。新索引在激活成功前只作为“暂存索引”供 patch 下载/校验用；
            // 失败/回退时丢掉它，provider 仍按旧活动索引服务旧 catalog。持久化处理也推迟到激活成功之后。

            // 9. 已经验证过同一序号/同一 payload/同一 catalog、且活动 store 里确实有这份字节时，直接换成已验证 locator
            //   （重启复用，不写 pending）。guard.verified 还在但活动 store 丢失时不能短路，按“需要激活”走
            //    pending/备份/Activate，把活动 store 重建回来；否则每次启动都以为已经有活动目录。
            bool alreadyVerified = guard.verified != null
                                   && guard.sequence == index.Sequence
                                   && Same(guard.payloadHash, indexSha)
                                   && Same(guard.verified.catalogSha256, index.Catalog.Sha256)
                                   && hasActive
                                   && Same(activeSha, index.Catalog.Sha256);
            result.AlreadyVerified = alreadyVerified;
            if (alreadyVerified)
            {
                _assets.ActivateStagedCatalog(staged);
                _assets.MarkActiveAsStartup();
                VerifiedContentRuntime.SetVerified(index, indexSha, contentDir);
                PersistVerifiedIndexIfNeeded(indexBytes, signatureBytes, index);
                LogActiveLocators();
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                RunRollbackProbeIfRequested(staged);
#endif
                result.Status = SignedSourceStatus.Verified;
                result.StagedCatalog = null;
                LastResult = result;
                LogEvidence($"{LogTag} EVIDENCE status=Verified reused=True sequence={index.Sequence} payload={indexSha} " +
                            $"keyId={index.KeyId} catalog={index.Catalog.Sha256} active={_assets.ActiveVerifiedCatalogHash ?? "none"} " +
                            stats.Describe(ProbeParses, ProbeRegisters) +
                            $" guard(sequence={guard.sequence},payload={guard.payloadHash},currentKeyId={guard.currentKeyId})");
                return CatalogUpdateProbeResult.UpToDate("the signed content is already verified", result);
            }

            // 暂存索引只用于新补丁 bundle 的下载/校验；活动索引保持不变，直到激活成功（Bug A）。
            VerifiedContentRuntime.StageVerified(index, indexSha, contentDir);

#if UNITY_EDITOR || DEVELOPMENT_BUILD
            RunRollbackProbeIfRequested(staged);
#endif
            result.Status = SignedSourceStatus.Verified;
            result.RequiresActivation = true;
            result.StagedCatalog = staged;
            LastResult = result;
            LogEvidence($"{LogTag} EVIDENCE status=Verified reused=False sequence={index.Sequence} payload={indexSha} " +
                        $"keyId={index.KeyId} catalog={index.Catalog.Sha256} staged=True " +
                        stats.Describe(ProbeParses, ProbeRegisters) +
                        $" guard(sequence={guard.sequence},payload={guard.payloadHash},currentKeyId={guard.currentKeyId})");
            return CatalogUpdateProbeResult.Updated("signed-seq-" + index.Sequence + "-" + Short(indexSha),
                "the signed content is new", result);
        }

        /// <summary>
        /// 激活后打一行只读 locator 快照：启动 content locator 是否已移除、Dynamic 数量、同一个 key 解析到的
        /// locator/provider/URL/hash。只在证据日志打开时计算；不改变 locator 列表（默认不打）。
        /// </summary>
        void LogActiveLocators()
        {
            if (!EvidenceLogging) return;
            LogEvidence($"{LogTag} EVIDENCE locator-active {_assets.CaptureLocatorSnapshot()}");
        }

        /// <summary>
        /// 激活成功后把已验证索引+签名持久化（离线/回滚/清理计划用；读回时必须用内置公钥重新验签）。
        /// 已经存在同一 payload 的 active 索引时只补齐缺失（不把 previous 换成同一份）。
        /// </summary>
        void PersistVerifiedIndexIfNeeded(byte[] indexBytes, byte[] signatureBytes, ContentIndex index)
        {
            if (indexBytes == null || indexBytes.Length == 0 || signatureBytes == null || signatureBytes.Length == 0 || index == null)
                return;
            if (!_catalogs.SupportsRuntimeCatalog) return; // WebGL 没有持久已验证 store。
            try
            {
                string sha = Sha256Hex(indexBytes);
                ContentPublicKey key = _trustedKey ?? _identity.PublicKey;
                if (_indexStore.TryLoadActive(key, out VerifiedIndexSnapshot active, out _)
                    && Same(active.IndexSha256, sha))
                    return;
                if (!_indexStore.SaveVerified(indexBytes, signatureBytes, index))
                    GameLog.Warn($"{LogTag} Could not persist the verified content index (sequence {index.Sequence}).");
            }
            catch (Exception e)
            {
                GameLog.Warn($"{LogTag} Could not persist the verified content index: {e.Message}");
            }
        }

        /// <summary>
        /// 从安装包内置公钥出发，沿持久化轮换对象链验证出 guard.rotationEpoch 对应的当前公钥。
        /// 未轮换时直接返回内置公钥（并拒绝 guard 里“epoch=0 但 currentKeyId 不是内置 key”的不一致状态）。
        /// WebGL 没有持久 store，轮换后的持久链不可用，返回 false；在线 pointer 的 rotation 仍可单独恢复。
        /// </summary>
        bool TryResolvePersistedTrustedKey(out ContentPublicKey key, out string error)
        {
            key = null;
            error = null;
            var guard = _flow.Guard;
            if (guard.rotationEpoch == 0)
            {
                if (!string.IsNullOrEmpty(guard.currentKeyId) &&
                    !string.Equals(guard.currentKeyId, _identity.KeyId, StringComparison.Ordinal))
                {
                    error = $"guard has no rotation epoch but currentKeyId '{guard.currentKeyId}' is not the built-in " +
                            $"key '{_identity.KeyId}'";
                    return false;
                }
                key = _identity.PublicKey;
                return true;
            }
            if (_catalogs == null || !_catalogs.SupportsRuntimeCatalog)
            {
                error = "WebGL has no persistent rotation store ";
                return false;
            }
            IReadOnlyList<ContentRotationRecord> records = _rotations.LoadAll();
            if (!ContentRotationChain.TryResolve(_identity.PublicKey, guard.rotationEpoch, records,
                    out key, out long epoch, out error))
            {
                key = null;
                return false;
            }
            if (epoch != guard.rotationEpoch)
            {
                error = $"rotation chain resolved epoch {epoch}, guard stored {guard.rotationEpoch}";
                key = null;
                return false;
            }
            if (!string.Equals(key.KeyId, guard.currentKeyId, StringComparison.Ordinal))
            {
                error = $"rotation chain ends at key '{key.KeyId}', guard.currentKeyId is '{guard.currentKeyId}'";
                key = null;
                return false;
            }
            if (!guard.IsTrustedKeyId(key.KeyId))
            {
                error = $"guard.trustedKeyIds does not contain the current key '{key.KeyId}'";
                key = null;
                return false;
            }
            return true;
        }

        /// <summary>
        /// 轮换对象处理：pointer 带 rotation 时 fetch 对象 + detached `.sig`，按 guard 状态做
        /// 首次轮换（内置 key 签）、后续轮换（currentKeyId 签）、同 epoch 幂等/重放检查、epoch 降级拒绝。
        /// 成功时把新 key 设为 <see cref="_trustedKey"/>；返回 (失败码, 说明) 或 null。
        /// </summary>
        async UniTask<(string, string)?> ApplyPointerRotationAsync(SignedSourceResult result, ContentPointer pointer,
            string contentDir, ContentPublicKey trusted, SignedSourceStats stats, CancellationToken ct)
        {
            var guard = _flow.Guard;
            if (pointer.RotationFile == null)
            {
                // 没有轮换对象：索引仍必须由当前可信 key 签。guard 已轮换但本地链不可用时上面已经 fail closed。
                return trusted == null ? ("trusted-key-unavailable",
                    $"guard rotation epoch {guard.rotationEpoch} has no verified public key (persisted chain unavailable)") : null;
            }
            if (!ContentRotation.TryParseEpochFromFileName(pointer.RotationFile, out long epoch))
                return ("rotation-name", $"release.json.rotation must be key_rotation_<epoch>.json: {pointer.RotationFile}");

            string rotationUrl = contentDir + pointer.RotationFile;
            byte[] rotationBytes, rotationSignature;
            try
            {
                stats.RotationFetches++;
                stats.RotationSignatureFetches++;
                var bytesTask = FetchBytes(rotationUrl, ct);
                var signatureTask = FetchBytes(rotationUrl + ContentRotation.SignatureSuffix, ct);
                rotationBytes = await bytesTask;
                rotationSignature = await signatureTask;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e)
            {
                return ("rotation-fetch", $"{rotationUrl}: {e.Message}");
            }
            if (!ContentRotation.TryParse(rotationBytes, out ContentRotation rotation, out string parseError))
                return ("rotation-parse", parseError);
            if (rotation.Epoch != epoch)
                return ("rotation-epoch", $"file name says epoch {epoch}, object says {rotation.Epoch}");

            long storedEpoch = guard.rotationEpoch;
            string storedKeyId = guard.currentKeyId;
            if (epoch < storedEpoch)
                return ("rotation-downgrade", $"rotation epoch {epoch} is older than the stored epoch {storedEpoch}");

            if (epoch == storedEpoch)
            {
                // 同一 epoch 的轮换对象在每个启动都会随 pointer 出现：只接受与已持久化对象完全相同的字节（幂等），
                // 不同字节 = 重放/篡改；没有持久 store（WebGL）时，只接受能由内置 key 直接验证的第一代轮换。
                if (storedEpoch > 0 && _catalogs != null && _catalogs.SupportsRuntimeCatalog)
                {
                    if (_rotations.TryLoad(epoch, out ContentRotationRecord persisted, out string loadError))
                    {
                        if (!BytesEqual(persisted.Bytes, rotationBytes) || !BytesEqual(persisted.Signature, rotationSignature))
                            return ("rotation-replay", $"rotation epoch {epoch} differs from the persisted accepted object");
                        if (!string.Equals(rotation.NewKeyId, storedKeyId, StringComparison.Ordinal))
                            return ("rotation-replay", $"rotation epoch {epoch} introduces '{rotation.NewKeyId}', " +
                                                       $"but the stored current key is '{storedKeyId}'");
                        // 持久链已经在上面的 TryResolvePersistedTrustedKey 里验过；这里只需要确认对象没有换。
                        _trustedKey = trusted;
                    }
                    else if (trusted == null && string.Equals(rotation.SignedByKeyId, _identity.KeyId, StringComparison.Ordinal))
                    {
                        // JunoFrameworkContent 被清掉但 guard 还在：第一代轮换还可以由内置 key 直接重验恢复。
                        var recovered = IndexVerifier.Verify(rotationBytes, rotationSignature, _identity.PublicKey);
                        if (!recovered.Ok)
                            return ("rotation-signature", $"epoch {epoch}: {recovered.Failure}: {recovered.Detail}");
                        if (!string.Equals(rotation.NewKeyId, storedKeyId, StringComparison.Ordinal))
                            return ("rotation-replay", $"epoch {epoch} introduces '{rotation.NewKeyId}', " +
                                                       $"but the stored current key is '{storedKeyId}'");
                        _trustedKey = rotation.NewKey;
                        VerifiedContentRuntime.ConfigureSigning(_trustedKey);
                    }
                    else
                    {
                        return ("rotation-store", $"epoch {epoch}: {loadError}");
                    }
                }
                else if (trusted == null)
                {
                    if (!string.Equals(rotation.SignedByKeyId, _identity.KeyId, StringComparison.Ordinal))
                        return ("rotation-chain", $"epoch {epoch} is signed by '{rotation.SignedByKeyId}', which cannot be " +
                                                  "verified from the built-in key");
                    var recovered = IndexVerifier.Verify(rotationBytes, rotationSignature, _identity.PublicKey);
                    if (!recovered.Ok)
                        return ("rotation-signature", $"epoch {epoch}: {recovered.Failure}: {recovered.Detail}");
                    if (!string.Equals(rotation.NewKeyId, storedKeyId, StringComparison.Ordinal))
                        return ("rotation-replay", $"epoch {epoch} introduces '{rotation.NewKeyId}', " +
                                                   $"but the stored current key is '{storedKeyId}'");
                    _trustedKey = rotation.NewKey;
                    VerifiedContentRuntime.ConfigureSigning(_trustedKey);
                }
                else
                {
                    if (!string.Equals(rotation.NewKeyId, storedKeyId, StringComparison.Ordinal))
                        return ("rotation-replay", $"epoch {epoch} introduces '{rotation.NewKeyId}', " +
                                                   $"but the stored current key is '{storedKeyId}'");
                    _trustedKey = trusted;
                }
                result.RotationEpoch = epoch;
                result.TrustedKeyId = _trustedKey?.KeyId;
                stats.RotationEpoch = epoch;
                stats.TrustedKeyId = _trustedKey?.KeyId;
                LogEvidence($"{LogTag} EVIDENCE rotation status=stored epoch={epoch} keyId={rotation.NewKeyId} " +
                            $"signedBy={rotation.SignedByKeyId}");
                return null;
            }

            // epoch > stored：首次轮换（stored=0）必须由安装包内置 key 签；已接受过轮换时只接受 currentKeyId 签。
            // trusted 是上面从持久链解出的当前可信 key（stored=0 时就是内置 key）。
            if (trusted == null)
                return ("rotation-chain", $"guard rotation epoch {storedEpoch} has no verified public key");
            if (!string.Equals(rotation.SignedByKeyId, trusted.KeyId, StringComparison.Ordinal))
                return ("rotation-signer", $"rotation epoch {epoch} is signed by '{rotation.SignedByKeyId}', " +
                                           $"not the current key '{trusted.KeyId}'");
            var verified = IndexVerifier.Verify(rotationBytes, rotationSignature, trusted);
            if (!verified.Ok)
                return ("rotation-signature", $"epoch {epoch} signed by {trusted.KeyId}: {verified.Failure}: {verified.Detail}");

            bool supportsStore = _catalogs != null && _catalogs.SupportsRuntimeCatalog;
            if (supportsStore && !_rotations.Save(epoch, rotationBytes, rotationSignature))
                return ("rotation-store", $"could not persist rotation epoch {epoch}; refusing the new key");

            // 持久化轮换对象之后写 guard（旧钥验 → 持久化 → 新钥验后续索引）。
            if (!_flow.ApplyRotation(epoch, rotation.NewKeyId, rotation.SignedByKeyId))
                return ("rotation-persist", $"guard refused/rotation not recorded for epoch {epoch}");
            _trustedKey = rotation.NewKey;
            VerifiedContentRuntime.ConfigureSigning(_trustedKey);
            result.RotationEpoch = epoch;
            result.TrustedKeyId = _trustedKey.KeyId;
            stats.RotationEpoch = epoch;
            stats.TrustedKeyId = _trustedKey.KeyId;
            LogEvidence($"{LogTag} EVIDENCE rotation status=accepted epoch={epoch} signedBy={rotation.SignedByKeyId} " +
                        $"newKeyId={rotation.NewKeyId} trusted=[{string.Join(",", _flow.Guard.trustedKeyIds)}]");
            return null;
        }

        /// <summary>
        /// 启动回退：新 pointer/index 还没验过之前，用当前可信公钥重验持久化 `indexes/active|previous`，选一份同时满足
        /// 「签名通过、与活动 catalog store 的 SHA/hash 一致、与 guard.verified/高水位一致、绑定通过」的索引，
        /// 注册并激活它作为这次启动的旧版本。pointer/index 网络失败或验签拒绝时，provider 仍能用旧索引/缓存服务旧 catalog。
        /// 没有可用索引时什么都不改，provider 继续 fail closed。
        /// </summary>
        async UniTask<bool> TryActivatePersistedVerifiedAsync(SignedSourceResult result, string contentDir,
            ContentPublicKey key, CancellationToken ct)
        {
            string source = null;
            VerifiedIndexSnapshot snapshot = null;
            try
            {
                if (!_catalogs.SupportsRuntimeCatalog || key == null || string.IsNullOrEmpty(contentDir))
                    return false;
                if (!_catalogs.TryReadActiveCatalog(out byte[] catalogBytes, out string catalogSha, out string catalogHash)
                    || catalogBytes == null || catalogBytes.Length == 0
                    || string.IsNullOrEmpty(catalogSha) || string.IsNullOrEmpty(catalogHash))
                    return false;
                // 活动 catalog store 按自己的 meta 校验过 SHA；这里再按索引引用核对一次，防止两份状态不同步。
                if (!Same(Sha256Hex(catalogBytes), catalogSha)) return false;

                var guard = _flow.Guard;
                if (guard.verified == null) return false;

                if (_indexStore.TryLoadActive(key, out VerifiedIndexSnapshot active, out _)
                    && MatchesPersisted(active, guard, catalogSha, catalogHash))
                {
                    snapshot = active;
                    source = VerifiedContentIndexStore.ActiveFolderName;
                }
                else if (_indexStore.TryLoadPrevious(key, out VerifiedIndexSnapshot previous, out _)
                         && MatchesPersisted(previous, guard, catalogSha, catalogHash))
                {
                    snapshot = previous;
                    source = VerifiedContentIndexStore.PreviousFolderName;
                }
                if (snapshot == null) return false;

                string binding = CheckBinding(snapshot.Index);
                if (binding != null)
                {
                    GameLog.Warn($"{LogTag} Persisted verified index rejected ({binding}); the previous verified version cannot be served from it.");
                    return false;
                }
                if (!guard.AcceptsSequence(snapshot.Sequence, snapshot.IndexSha256, out string sequenceReason))
                {
                    GameLog.Warn($"{LogTag} Persisted verified index rejected ({sequenceReason}); the previous verified version cannot be served from it.");
                    return false;
                }

                string catalogUrl = contentDir + snapshot.Index.Catalog.File;
                StagedCatalog staged = await _assets.StageVerifiedCatalogAsync(catalogBytes, catalogUrl,
                    snapshot.Index.CatalogHash, snapshot.Index.Catalog.Sha256, ct);
                _assets.ActivateStagedCatalog(staged);
                // 这次启动的旧版本就是它：后续激活失败/回退恢复这个已验证目录，而不是安装包基线。
                _assets.MarkActiveAsStartup();
                VerifiedContentRuntime.SetVerified(snapshot.Index, snapshot.IndexSha256, contentDir);
                if (string.Equals(source, VerifiedContentIndexStore.PreviousFolderName, StringComparison.Ordinal))
                    _indexStore.PromotePreviousToActive();
                LogEvidence($"{LogTag} EVIDENCE persisted-active restored=True source={source} sequence={snapshot.Sequence} " +
                            $"payload={snapshot.IndexSha256} catalog={snapshot.Index.Catalog.Sha256} " +
                            $"guard(sequence={guard.sequence},payload={guard.payloadHash},currentKeyId={guard.currentKeyId})");
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                GameLog.Warn($"{LogTag} Could not restore the persisted verified index ({source ?? "none"}): {e.Message}");
                return false;
            }
        }

        /// <summary>持久化索引必须同时匹配活动 catalog store 和 guard 的已验证内容/高水位/当前 key。</summary>
        static bool MatchesPersisted(VerifiedIndexSnapshot snapshot, HotUpdateGuard guard, string catalogSha, string catalogHash)
        {
            if (snapshot?.Index == null || guard?.verified == null) return false;
            if (!Same(snapshot.Index.KeyId, guard.currentKeyId)) return false;
            if (!Same(snapshot.Index.Catalog.Sha256, catalogSha)) return false;
            if (!Same(snapshot.CatalogHash, catalogHash)) return false;
            if (!Same(snapshot.Index.CatalogHash, catalogHash)) return false;
            if (!Same(snapshot.PayloadHash, snapshot.IndexSha256)) return false;
            if (!Same(guard.verified.catalogHash, catalogHash)) return false;
            if (!Same(guard.verified.catalogSha256, catalogSha)) return false;
            if (guard.sequence != snapshot.Sequence) return false;
            if (!Same(guard.payloadHash, snapshot.IndexSha256)) return false;
            return true;
        }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        /// <summary>
        /// G5 证据用、命令行显式打开（-contentSigningRollbackProbe，只在 Editor/开发包编译）：在真实 Player 里
        /// 激活已验证 locator、回滚到启动 locator、再重新激活；除活动 hash 外，还记录 locator 组成、Dynamic 数量、
        /// 同一个 key 在激活/回滚后解析到的 locator/provider/URL/hash。正常启动不受影响。
        /// </summary>
        void RunRollbackProbeIfRequested(StagedCatalog staged)
        {
            bool requested;
            try
            {
                requested = Array.IndexOf(Environment.GetCommandLineArgs(), "-contentSigningRollbackProbe") >= 0;
            }
            catch (Exception)
            {
                return; // 平台没有命令行
            }
            if (!requested) return;
            var beforeLocators = _assets.CaptureLocatorSnapshot();
            string before = _assets.ActiveVerifiedCatalogHash;
            _assets.ActivateStagedCatalog(staged);
            string activated = _assets.ActiveVerifiedCatalogHash;
            var activatedLocators = _assets.CaptureLocatorSnapshot();
            bool restored = _assets.RestoreStartupCatalog();
            string afterRestore = _assets.ActiveVerifiedCatalogHash;
            var restoredLocators = _assets.CaptureLocatorSnapshot();
            _assets.ActivateStagedCatalog(staged);
            string reactivated = _assets.ActiveVerifiedCatalogHash;
            var reactivatedLocators = _assets.CaptureLocatorSnapshot();

            bool activationOk = !activatedLocators.StartupContentPresent && activatedLocators.ActiveVerifiedPresent
                                && activatedLocators.DynamicCount == 1 && activatedLocators.ResolvedFromActiveVerified;
            bool restoreOk = restored && restoredLocators.StartupContentPresent && !restoredLocators.ActiveVerifiedPresent
                             && restoredLocators.DynamicCount == 1 && restoredLocators.ResolvedFromStartup;
            bool reactivateOk = !reactivatedLocators.StartupContentPresent && reactivatedLocators.ActiveVerifiedPresent
                                && reactivatedLocators.DynamicCount == 1 && reactivatedLocators.ResolvedFromActiveVerified;
            bool sameKey = Same(beforeLocators.ProbeKey, activatedLocators.ProbeKey)
                           && Same(beforeLocators.ProbeKey, restoredLocators.ProbeKey)
                           && Same(beforeLocators.ProbeKey, reactivatedLocators.ProbeKey);
            LogEvidence($"{LogTag} EVIDENCE locator-rollback startupActive={before ?? "none"} activated={activated ?? "none"} " +
                        $"restoreOk={restored} afterRestore={afterRestore ?? "none"} reactivated={reactivated ?? "none"}");
            LogEvidence($"{LogTag} EVIDENCE locator-before {beforeLocators}");
            LogEvidence($"{LogTag} EVIDENCE locator-activated {activatedLocators}");
            LogEvidence($"{LogTag} EVIDENCE locator-restored {restoredLocators}");
            LogEvidence($"{LogTag} EVIDENCE locator-reactivated {reactivatedLocators}");
            LogEvidence($"{LogTag} EVIDENCE locator-assertions sameKey={sameKey} activationOk={activationOk} " +
                        $"restoreOk={restoreOk} reactivateOk={reactivateOk}");
        }
#endif

        /// <summary>产品/渠道/平台/发行方式/安装基线/内容代际 exact；最低加载器版本按数值 &gt;=；keyId 对 guard.currentKeyId。</summary>
        string CheckBinding(ContentIndex index)
        {
            if (!string.Equals(index.Product, _identity.Product, StringComparison.Ordinal)) return "binding-product";
            if (!string.Equals(index.Channel, _identity.Channel, StringComparison.Ordinal)) return "binding-channel";
            if (!string.Equals(index.Platform, _identity.Platform, StringComparison.Ordinal)) return "binding-platform";
            if (!string.Equals(index.Distribution, _identity.Distribution, StringComparison.Ordinal)) return "binding-distribution";
            if (!string.Equals(index.InstallBaseline, Application.version, StringComparison.Ordinal)) return "binding-install-baseline";
            if (index.ContentGeneration != _identity.ContentGeneration) return "binding-content-generation";
            if (!Version.TryParse(Application.version, out Version clientVersion)) return "binding-client-version";
            if (clientVersion < index.MinimumLoaderVersionValue) return "binding-minimum-loader-version";
            var guard = _flow.Guard;
            if (string.IsNullOrEmpty(guard.currentKeyId) ||
                !string.Equals(index.KeyId, guard.currentKeyId, StringComparison.Ordinal)) return "binding-key-id";
            return null;
        }

        static bool CheckDigest(byte[] bytes, ContentFileRef reference)
        {
            if (bytes == null || reference == null) return false;
            if (bytes.LongLength != reference.Bytes) return false;
            return string.Equals(Sha256Hex(bytes), reference.Sha256, StringComparison.Ordinal);
        }

        CatalogUpdateProbeResult Fail(SignedSourceResult result, string failure, string detail, SignedSourceStats stats)
        {
            result.Status = SignedSourceStatus.Rejected;
            result.Failure = failure;
            result.StagedCatalog = null;
            result.RequiresActivation = false;
            LastResult = result;
            GameLog.Error($"{LogTag} EVIDENCE status=Rejected reason={failure} ({detail}); the verified catalog/version/manifest were not parsed or registered. " +
                          stats.Describe(ProbeParses, ProbeRegisters) +
                          $" guard(sequence={_flow.Guard.sequence},payload={_flow.Guard.payloadHash},currentKeyId={_flow.Guard.currentKeyId})");
            return CatalogUpdateProbeResult.Reject($"{failure}: {detail}", result);
        }

        /// <summary>远程 catalog 地址所在目录（`http://host/path/catalog_x.hash` → `http://host/path/`）；没有查询串影响。</summary>
        public static string ResolveBaseUrl(string remoteCatalogUrl)
        {
            if (string.IsNullOrEmpty(remoteCatalogUrl)) return null;
            int end = remoteCatalogUrl.Length;
            int query = remoteCatalogUrl.IndexOf('?');
            int fragment = remoteCatalogUrl.IndexOf('#');
            if (query >= 0 && (fragment < 0 || query < fragment)) end = query;
            else if (fragment >= 0) end = fragment;
            int slash = remoteCatalogUrl.LastIndexOf('/', Math.Max(0, end - 1));
            if (slash < 0) return null;
            return remoteCatalogUrl.Substring(0, slash + 1);
        }

        static async UniTask<byte[]> FetchBytesAsync(string url, CancellationToken ct)
        {
            string busted = url + (url.IndexOf('?') < 0 ? "?" : "&") + "t=" + DateTime.UtcNow.Ticks / TimeSpan.TicksPerMinute;
            using (var request = UnityWebRequest.Get(busted))
            {
                request.timeout = RequestTimeoutSeconds;
                try
                {
                    await request.SendWebRequest().ToUniTask(cancellationToken: ct, cancelImmediately: true);
                }
                catch (UnityWebRequestException e)
                {
                    throw new InvalidOperationException($"GET {url}: {e.Message}", e);
                }
                if (request.result != UnityWebRequest.Result.Success)
                    throw new InvalidOperationException($"GET {url}: {request.result} (HTTP {request.responseCode}) {request.error}");
                byte[] data = request.downloadHandler.data;
                return data != null ? (byte[])data.Clone() : Array.Empty<byte>();
            }
        }

        public static string Sha256Hex(byte[] bytes)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes ?? Array.Empty<byte>());
                var text = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) text.Append(b.ToString("x2"));
                return text.ToString();
            }
        }

        static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        static bool BytesEqual(byte[] a, byte[] b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        static string Short(string hash) => string.IsNullOrEmpty(hash) ? "-" : hash.Length <= 12 ? hash : hash.Substring(0, 12);
    }
}
