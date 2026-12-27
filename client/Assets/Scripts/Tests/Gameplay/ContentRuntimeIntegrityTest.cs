using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Core.Assets.Signing;
using JunoFramework.Game;
using JunoFramework.Game.Contracts;
using JunoFramework.Game.HotUpdate;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 运行时签名源、活动目录存储和强更来源的直接测试。
    /// 不注册到 TestSuiteRegistry（smoke 计数不变），Editor 里直接调 <see cref="Run"/>：
    /// - signed 构建的 NeedUpdate 路径只用启动时已验证的 Policy，不 fetch/parse 未签名 app_version.json；
    ///   没有已验证要求时 fail closed。
    /// - 没有构建身份时签名源按开发例外返回 UpToDate（清单路径可达），不是 Offline。
    /// - SignedContentSource 的签名/摘要/绑定/序号/复用路径；HotUpdateGuard.AcceptsSequence；
    ///   HotUpdateGuardFile 的 schema 1 重置；HotUpdateCatalogStorage 的原子换入/meta schema/崩溃恢复。
    /// - EnsureSigningKey 只在 currentKeyId 为空时初始化，不覆盖轮换后的 key。
    /// - guard 丢失 + 签名源复用活动 store 时，备份仍把活动目录当可信当前版本。
    /// 测试数据在内存/系统 temp 构造；证据日志写 TestOutput/content-runtime-integrity/runtime-integrity.log。
    /// </summary>
    public static class ContentRuntimeIntegrityTest
    {
        const string Tag = "[ContentRuntimeTest]";
        const string EvidenceFolder = "TestOutput/content-runtime-integrity";

        const string KeyId = "contract-test-1";
        const string Product = "online-windows";
        const string Platform = "StandaloneWindows64";
        const string Distribution = "Web";
        const string RemoteCatalogUrl = "http://test.invalid/release/catalog_0.1.0.hash";

        static readonly string[] KnownFileNames =
        {
            "app_version.json",
            "bundle_a.bundle",
            "catalog_0.1.0.json",
            "code_patch.bundle",
            "patch_manifest.json",
            "shared_assets.bundle",
        };

        static readonly string[] KnownFileKinds =
        {
            "version",
            "bundle",
            "catalog",
            "code",
            "manifest",
            "bundle",
        };

        static readonly List<string> Lines = new List<string>();
        static int _pass;
        static int _fail;
        static string _tempRoot;

        // 每次 Run 用一把临时 RSA-2048 测试钥签一份索引（测试只在本机 Editor 跑，不是生产密钥）。
        static ContentPublicKey _publicKey;
        static byte[] _indexBytes;
        static byte[] _signature;
        static RSA _testRsa;

        // 轮换检查用的第二、三把临时 RSA 测试钥（不碰生产/仓库密钥）。
        static RSA _rotationRsa2;
        static RSA _rotationRsa3;
        static ContentPublicKey _publicKey2;
        static ContentPublicKey _publicKey3;
        const string KeyId2 = "contract-test-2";
        const string KeyId3 = "contract-test-3";

        /// <summary>跑全部检查；返回汇总行，raw 在 TestOutput/content-runtime-integrity/runtime-integrity.log。</summary>
        public static string Run()
        {
            Lines.Clear();
            _pass = 0;
            _fail = 0;
            _tempRoot = Path.Combine(Path.GetTempPath(), "JunoFramework-ContentProtection", "content-runtime-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(_tempRoot);
                Lines.Add($"{Tag} INFO: temp root <system-temp>/JunoFramework-ContentProtection/{Path.GetFileName(_tempRoot)} (outside the repository)");
                RunAll();
            }
            catch (Exception e)
            {
                Check(false, "测试本身抛异常：" + e);
            }
            finally
            {
                try
                {
                    _testRsa?.Dispose();
                    _testRsa = null;
                    _rotationRsa2?.Dispose();
                    _rotationRsa2 = null;
                    _rotationRsa3?.Dispose();
                    _rotationRsa3 = null;
                    if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, true);
                    Lines.Add($"{Tag} INFO: temp root deleted after the run");
                }
                catch (Exception e)
                {
                    Lines.Add($"{Tag} INFO: temp root cleanup failed: {e.Message}");
                }
            }

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            Lines.Add(summary);
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);

            try
            {
                string root = EvidenceRoot();
                Directory.CreateDirectory(root);
                string text = string.Join("\n", Lines) + "\n";
                File.WriteAllText(Path.Combine(root, "runtime-integrity.log"), text, new UTF8Encoding(false));
                // 轮换检查也写一份到自己的证据目录（同一份运行日志；原运行时证据保留）。
                string rotationRoot = EvidenceRoot(rotation: true);
                Directory.CreateDirectory(rotationRoot);
                File.WriteAllText(Path.Combine(rotationRoot, "runtime-rotation.log"), text, new UTF8Encoding(false));
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: writing {EvidenceFolder}/runtime-integrity.log failed: {e.Message}");
            }
            return summary;
        }

        static void RunAll()
        {
            BuildSignedVector();
            GuardSequenceRules();
            GuardFileSchemaReset();
            CatalogStorageAtomicAndRecovery();
            AppUpdateSignedNeedUpdate();
            GuardMissingWithActiveStoreBacksUp();
            SignedSourceRepairsMissingActiveStore();
            RuntimeIndexStagingKeepsActive();
            PersistedActiveRestoredOnRejectedProbe();
            PersistedPreviousSelectedWhenActiveMismatchesGuard();
            SignedSourceNotConfiguredIsDevPath();
            SignedSourceSignedPaths();
            SigningKeyIsOnlyInitializedWhenEmpty();
            RotationGuardRules();
            RotationContractAndStore();
            SignedSourceRotationFlow();
            GuardSaveFailureRollsBackRotation();
            RotationCommitPointAndStoreFailure();
            RotationStoreMissingOrCorruptRecovery();
        }

        // ---------------------------------------------------------------- guard

        static void GuardSequenceRules()
        {
            Lines.Add($"{Tag} -- GuardSequenceRules");
            var guard = new HotUpdateGuard();
            Check(guard.AcceptsSequence(5, "payload-a", out _), "空 guard（没有高水位）接受任何非负序号");

            guard.sequence = 5;
            guard.payloadHash = "payload-a";
            Check(guard.AcceptsSequence(5, "payload-a", out _), "seq == hw 且 payload 相同：接受");
            Check(!guard.AcceptsSequence(5, "payload-b", out string sameDiff) && sameDiff.Contains("payload"),
                "seq == hw 且 payload 不同：拒绝（" + sameDiff + "）");
            Check(!guard.AcceptsSequence(4, "payload-a", out string lower) && lower.Contains("high water"),
                "seq < hw：拒绝（" + lower + "）");
            Check(guard.AcceptsSequence(6, "payload-c", out _), "seq > hw：验签/绑定通过后接受（高水位非零）");
            Check(!guard.AcceptsSequence(-1, "payload-a", out _), "负序号：拒绝");

            var reset = new HotUpdateGuard { appVersion = "0.1.0" };
            reset.sequence = 5;
            reset.payloadHash = "p";
            reset.currentKeyId = KeyId;
            reset.verified = new HotUpdateGuard.VerifiedContent { manifestHash = "m", catalogHash = "c" };
            reset.pending = new HotUpdateGuard.PendingPatch { manifestHash = "m", catalogHash = "c" };
            reset.backup = new HotUpdateGuard.BackupInfo { kind = HotUpdateGuard.BackupInfo.RuntimeKind, catalogHash = "c" };
            Check(!reset.ResetForAppVersion("0.1.0") && reset.sequence == 5, "应用版本没变：ResetForAppVersion 不清状态");
            Check(reset.ResetForAppVersion("0.1.1") && reset.sequence == 0 && reset.payloadHash == null
                  && reset.currentKeyId == null && reset.verified == null && reset.pending == null && reset.backup == null,
                "应用版本变化：清高水位/currentKeyId/verified/pending/backup（之后可重新初始化 key）");
        }

        static void GuardFileSchemaReset()
        {
            Lines.Add($"{Tag} -- GuardFileSchemaReset");
            string dir = Path.Combine(_tempRoot, "guard");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "guard.json");

            File.WriteAllText(path, "{\"schema\":1,\"appVersion\":\"0.1.0\"}\n", new UTF8Encoding(false));
            var store = new HotUpdateGuardFile(path);
            Check(store.Load() == null && store.LastLoadWasCorrupt, "schema 1 guard 文件：按损坏返回 null（不迁移）");

            File.WriteAllText(path, "{\"schema\":2,\"appVersion\":\"0.1.0\",\"sequence\":5,\"payloadHash\":\"p\",\"currentKeyId\":\"k\"}\n",
                new UTF8Encoding(false));
            store = new HotUpdateGuardFile(path);
            var loaded = store.Load();
            Check(loaded != null && !store.LastLoadWasCorrupt && loaded.sequence == 5 && loaded.currentKeyId == "k",
                "schema 2 guard 文件：正常加载（高水位/currentKeyId 保留）");

            File.WriteAllText(path, "{ not json\n", new UTF8Encoding(false));
            store = new HotUpdateGuardFile(path);
            Check(store.Load() == null && store.LastLoadWasCorrupt, "坏 JSON guard 文件：按损坏返回 null");
        }

        // ---------------------------------------------------------------- active catalog storage

        static void CatalogStorageAtomicAndRecovery()
        {
            Lines.Add($"{Tag} -- CatalogStorageAtomicAndRecovery");
            string root = Path.Combine(_tempRoot, "storage");
            byte[] catalog = Utf8("{\"m_LocatorId\":\"TestCatalog\"}\n");
            string sha = Sha256Hex(catalog);
            var storage = new HotUpdateCatalogStorage(root);

            bool written = Wait(storage.WriteActiveCatalogAsync(catalog, sha, "hash-7", 7, "payload-7", KeyId, default));
            Check(written && storage.RuntimeCatalogExists, "写活动 catalog：成功且可见");
            Check(storage.TryReadActiveCatalog(out byte[] read, out string readSha, out string readHash)
                  && BytesEqual(read, catalog) && readSha == sha && readHash == "hash-7",
                "读活动 catalog：字节/SHA/catalogHash 一致");
            var meta = storage.ReadMeta();
            Check(meta != null && meta.schema == HotUpdateCatalogStorage.ActiveCatalogMeta.CurrentSchema && meta.sequence == 7
                  && meta.payloadHash == "payload-7" && meta.keyId == KeyId,
                "meta：schema/sequence/payloadHash/keyId 写入正确");

            // 旧/未来 schema 的 meta：按“没有活动目录”处理，避免用未知字段语义。
            string metaPath = storage.ActiveMetaPath;
            string goodMeta = File.ReadAllText(metaPath);
            File.WriteAllText(metaPath, "{\"schema\":99,\"catalogSha256\":\"" + sha + "\"}\n", new UTF8Encoding(false));
            Check(storage.ReadMeta() == null && !storage.RuntimeCatalogExists && !storage.TryReadActiveCatalog(out _, out _, out _),
                "meta schema 99：ReadMeta=null、RuntimeCatalogExists=false、TryRead=false（重新 fetch/验签）");
            File.WriteAllText(metaPath, goodMeta, new UTF8Encoding(false));

            // 换入崩溃窗口：旧目录已 rename 成 .prev、新目录还没换入；下次构造时恢复旧目录。
            string active = storage.ActiveDirectory;
            string previous = active + ".prev";
            if (Directory.Exists(previous)) Directory.Delete(previous, true);
            Directory.Move(active, previous);
            Check(!Directory.Exists(active), "模拟崩溃：活动目录暂时缺失，旧目录在 .prev");
            var recovered = new HotUpdateCatalogStorage(root);
            Check(Directory.Exists(active) && !Directory.Exists(previous)
                  && recovered.TryReadActiveCatalog(out byte[] recoveredBytes, out _, out string recoveredHash)
                  && BytesEqual(recoveredBytes, catalog) && recoveredHash == "hash-7",
                "下次构造：从 .prev 恢复活动目录（可恢复换入）");

            // 新目录已经换入、只差删 .prev：构造时清掉中间目录，保留新活动目录。
            Directory.CreateDirectory(previous);
            File.WriteAllText(Path.Combine(previous, "stale.txt"), "old");
            var cleaned = new HotUpdateCatalogStorage(root);
            Check(Directory.Exists(active) && !Directory.Exists(previous) && cleaned.RuntimeCatalogExists,
                "新目录已换入时：构造只清掉 .prev（不删新目录）");

            // 备份/恢复：runtime 备份恢复回活动目录；baseline 备份删活动目录。
            Check(Wait(storage.BackupAsync("hash-7", default)) && Directory.Exists(storage.BackupDirectory),
                "备份活动目录：catalog-backup 存在");
            Check(Wait(storage.DeleteRuntimeCatalogAsync(default)) && !storage.RuntimeCatalogExists, "删除活动目录：回到基线");
            Check(Wait(storage.RestoreAsync(new HotUpdateGuard.BackupInfo
                  {
                      kind = HotUpdateGuard.BackupInfo.RuntimeKind,
                      catalogHash = "hash-7",
                  }, default)) && storage.RuntimeCatalogExists
                  && storage.TryReadActiveCatalog(out _, out _, out string restoredHash) && restoredHash == "hash-7",
                "恢复 runtime 备份：活动目录回来（hash-7）");

            string baselineRoot = Path.Combine(_tempRoot, "storage-baseline");
            var baseline = new HotUpdateCatalogStorage(baselineRoot);
            Check(Wait(baseline.BackupAsync(null, default)), "备份安装包基线：写 baseline 标记");
            Check(File.Exists(Path.Combine(baseline.BackupDirectory, "kind.txt"))
                  && File.ReadAllText(Path.Combine(baseline.BackupDirectory, "kind.txt")).Trim() == HotUpdateGuard.BackupInfo.BaselineKind,
                "基线备份的 kind=baseline");
            Check(Wait(baseline.RestoreAsync(new HotUpdateGuard.BackupInfo { kind = HotUpdateGuard.BackupInfo.BaselineKind }, default))
                  && !Directory.Exists(baseline.ActiveDirectory),
                "恢复 baseline：活动目录被删除");
        }

        // ----------------------------------------------------------------

        static void AppUpdateSignedNeedUpdate()
        {
            Lines.Add($"{Tag} -- AppUpdateSignedNeedUpdate");
            AppUpdate.ResetOnLoad();
            int fetches = 0;
            AppUpdate.Fetch = (url, ct) =>
            {
                fetches++;
                return UniTask.FromException<string>(new InvalidOperationException("the unsigned app_version.json must not be fetched"));
            };
            try
            {
                string verifiedUrl = "http://test.invalid/release/online-windows/StandaloneWindows64/app_version.json";
                const string policyJson = "{\"minVersion\":\"\",\"latestVersion\":\"\",\"updateUrl\":\"https://verified.invalid/update\"}";
                var status = AppUpdate.CheckVerified(Utf8(policyJson), verifiedUrl);
                Check(status == AppUpdateStatus.UpToDate && AppUpdate.PolicyUrl == verifiedUrl,
                    "CheckVerified：启动时已验证的版本要求进入 Policy/PolicyUrl（" + status + "）");

                fetches = 0;
                var need = Wait(AppUpdate.ResolveNeedUpdateAsync(default, null));
                Check(fetches == 0 && need == AppUpdateStatus.UpToDate && AppUpdate.PolicyUrl == verifiedUrl
                      && AppUpdate.Policy?.updateUrl == "https://verified.invalid/update",
                    "signed 构建 NeedUpdate 只用启动已验证的 Policy/PolicyUrl，fetch=0（" + need + "）");

                AppUpdate.MarkUnavailable("simulated signed-source rejection");
                Check(AppUpdate.Policy == null && AppUpdate.PolicyUrl == null, "MarkUnavailable：清掉 Policy/PolicyUrl（fail closed）");
                fetches = 0;
                var failed = Wait(AppUpdate.ResolveNeedUpdateAsync(default, null));
                Check(fetches == 0 && failed == AppUpdateStatus.Unavailable,
                    "signed 构建没有已验证要求时不 fetch、状态 Unavailable（fail closed）");

                // 开发/Editor 例外仍允许自己取（明确的另一条分支，不是 signed 生产路径）。
                AppUpdate.ResetOnLoad();
                var assets = new FakeAssetManager { RemoteCatalogUrlValue = RemoteCatalogUrl };
                AppUpdate.Fetch = (url, ct) =>
                {
                    fetches++;
                    return UniTask.FromResult("{\"minVersion\":\"\",\"latestVersion\":\"\",\"updateUrl\":\"https://dev.invalid/update\"}");
                };
                var dev = Wait(AppUpdate.CheckAsync(assets, default));
                int afterCheck = fetches;
                var devNeed = Wait(AppUpdate.ResolveNeedUpdateAsync(default, assets));
                Check(dev == AppUpdateStatus.UpToDate && afterCheck == 1 && fetches == 2 && devNeed == AppUpdateStatus.UpToDate,
                    "Editor/无签名例外：CheckAsync/NeedUpdate 仍走未签名 fetch（开发路径保留）");
            }
            finally
            {
                AppUpdate.ResetOnLoad();
            }
        }

        static void SignedSourceNotConfiguredIsDevPath()
        {
            Lines.Add($"{Tag} -- SignedSourceNotConfiguredIsDevPath");
            var assets = new FakeAssetManager();
            var flow = NewFlow(new MemoryGuardStore(), new FakeCatalogStorage());
            var source = new SignedContentSource(assets, flow, new FakeCatalogStorage(), null);
            var result = Wait(source.ProbeAsync(default));
            Check(result.Status == CatalogStatus.UpToDate && !result.Rejected
                  && result.Signed != null && result.Signed.Status == SignedSourceStatus.NotConfigured
                  && result.Signed.Stats.PointerFetches == 0 && result.Signed.Stats.IndexFetches == 0,
                "没有构建身份 → 探针 UpToDate（开发例外，不是 Offline）且不 fetch pointer/index；HotUpdateFlow 仍会读开发清单");
        }

        // ---------------------------------------------------------------- signed source

        static void SignedSourceSignedPaths()
        {
            Lines.Add($"{Tag} -- SignedSourceSignedPaths");
            Check(_signature.Length == ContentSigningContract.RsaSignatureBytes
                  && IndexVerifier.Verify(_indexBytes, _signature, _publicKey).Ok,
                "测试向量：临时 RSA-2048 测试钥签名的索引可通过 IndexVerifier（256 字节 detached .sig）");
            var identity = Identity();

            // 正常验证：pointer/index/sig/版本要求/清单/catalog 各一次；只有验证过的字节进入 stage。
            var store = new MemoryGuardStore();
            var catalogs = new FakeCatalogStorage();
            var assets = new FakeAssetManager { RemoteCatalogUrlValue = RemoteCatalogUrl };
            var flow = NewFlow(store, catalogs);
            var source = NewSource(assets, flow, catalogs, identity);
            var probe = Wait(source.ProbeAsync(default));
            var verified = probe.Signed;
            Check(probe.Status == CatalogStatus.Updated && !probe.Rejected && verified != null
                  && verified.Status == SignedSourceStatus.Verified && verified.Stats.SignatureVerified
                  && verified.Stats.PointerFetches == 1 && verified.Stats.IndexFetches == 1 && verified.Stats.SignatureFetches == 1
                  && verified.Stats.AppVersionFetches == 1 && verified.Stats.PatchManifestFetches == 1 && verified.Stats.CatalogFetches == 1
                  && verified.Stats.IndexParses == 1 && assets.Parses == 1 && assets.Registers == 1 && assets.StageCalls == 1,
                "签名源正常路径：一次 fetch + 验签 + 三份已验证字节 + 一次解析/注册（" +
                (verified != null ? verified.Stats.Describe(assets.Parses, assets.Registers) : "no signed result") + "）");
            Check(verified != null && verified.StagedCatalog != null && verified.RequiresActivation && !verified.AlreadyVerified
                  && store.Value != null && store.Value.currentKeyId == KeyId,
                "签名源正常路径：staged locator 等待激活，guard.currentKeyId 初始化为构建身份");
            Check(verified?.CatalogBytes != null && Sha256Hex(verified.CatalogBytes) == Sha256Hex(ContentFor("catalog_0.1.0.json")),
                "签名源正常路径：catalog 字节来自已验证索引（SHA 与索引引用一致）");

            // pointer 绑定：在 index fetch 之前拒绝。
            var pointerStore = new MemoryGuardStore();
            var pointerCatalogs = new FakeCatalogStorage();
            var pointerAssets = new FakeAssetManager { RemoteCatalogUrlValue = RemoteCatalogUrl };
            var pointerFlow = NewFlow(pointerStore, pointerCatalogs);
            var pointerSource = NewSource(pointerAssets, pointerFlow, pointerCatalogs, identity,
                pointer => pointer.Product = "offline-windows");
            var pointerProbe = Wait(pointerSource.ProbeAsync(default));
            var pointerRejected = pointerProbe.Signed;
            Check(pointerProbe.Rejected && pointerRejected != null && pointerRejected.Status == SignedSourceStatus.Rejected
                  && pointerRejected.Failure == "pointer-binding"
                  && pointerRejected.Stats.PointerFetches == 1 && pointerRejected.Stats.IndexFetches == 0
                  && pointerRejected.Stats.CatalogFetches == 0 && pointerAssets.StageCalls == 0,
                "pointer 绑定不符：index 不 fetch、catalog 不解析/注册（" + pointerRejected?.Failure + "）");

            // 坏签名：验签失败后不解析索引。
            var sigStore = new MemoryGuardStore();
            var sigCatalogs = new FakeCatalogStorage();
            var sigAssets = new FakeAssetManager { RemoteCatalogUrlValue = RemoteCatalogUrl };
            var sigFlow = NewFlow(sigStore, sigCatalogs);
            var sigSource = NewSource(sigAssets, sigFlow, sigCatalogs, identity,
                signatureTransform: bytes => { bytes[0] ^= 0x01; return bytes; });
            var sigProbe = Wait(sigSource.ProbeAsync(default));
            var sigRejected = sigProbe.Signed;
            Check(sigProbe.Rejected && sigRejected != null && sigRejected.Status == SignedSourceStatus.Rejected
                  && sigRejected.Failure == "index-signature"
                  && sigRejected.Stats.IndexParses == 0 && sigRejected.Stats.AppVersionFetches == 0 && sigRejected.Stats.CatalogFetches == 0
                  && sigAssets.Parses == 0 && sigAssets.Registers == 0,
                "坏签名：indexParse=0、catalogParse/register=0（" + sigRejected?.Failure + "）");

            // 坏 app_version 摘要：不进入解析，也不 fetch catalog。
            var appStore = new MemoryGuardStore();
            var appCatalogs = new FakeCatalogStorage();
            var appAssets = new FakeAssetManager { RemoteCatalogUrlValue = RemoteCatalogUrl };
            var appFlow = NewFlow(appStore, appCatalogs);
            var appSource = NewSource(appAssets, appFlow, appCatalogs, identity,
                contentTransform: (name, bytes) => name == "app_version.json" ? AppendByte(bytes) : bytes);
            var appProbe = Wait(appSource.ProbeAsync(default));
            var appRejected = appProbe.Signed;
            Check(appProbe.Rejected && appRejected != null && appRejected.Status == SignedSourceStatus.Rejected
                  && appRejected.Failure == "app-version-digest"
                  && appRejected.Stats.CatalogFetches == 0 && appAssets.Parses == 0 && appAssets.Registers == 0,
                "坏 app_version 摘要：拒绝且 catalog 不 fetch/解析（" + appRejected?.Failure + "）");

            // 坏 catalog 摘要：catalog 取到但不解析/注册。
            var catStore = new MemoryGuardStore();
            var catCatalogs = new FakeCatalogStorage();
            var catAssets = new FakeAssetManager { RemoteCatalogUrlValue = RemoteCatalogUrl };
            var catFlow = NewFlow(catStore, catCatalogs);
            var catSource = NewSource(catAssets, catFlow, catCatalogs, identity,
                contentTransform: (name, bytes) => name == "catalog_0.1.0.json" ? AppendByte(bytes) : bytes);
            var catProbe = Wait(catSource.ProbeAsync(default));
            var catRejected = catProbe.Signed;
            Check(catProbe.Rejected && catRejected != null && catRejected.Status == SignedSourceStatus.Rejected
                  && catRejected.Failure == "catalog-digest"
                  && catRejected.Stats.CatalogFetches == 1 && catAssets.Parses == 0 && catAssets.Registers == 0,
                "坏 catalog 摘要：catalogParse/register=0（" + catRejected?.Failure + "）");

            // 序号回退：高水位 8，索引 seq 7；在 app/manifest/catalog fetch 之前拒绝。
            var seqStore = new MemoryGuardStore
            {
                Value = new HotUpdateGuard { appVersion = Application.version, currentKeyId = KeyId, sequence = 8, payloadHash = "other" },
            };
            var seqCatalogs = new FakeCatalogStorage();
            var seqAssets = new FakeAssetManager { RemoteCatalogUrlValue = RemoteCatalogUrl };
            var seqFlow = NewFlow(seqStore, seqCatalogs);
            var seqSource = NewSource(seqAssets, seqFlow, seqCatalogs, identity);
            var seqProbe = Wait(seqSource.ProbeAsync(default));
            var seqRejected = seqProbe.Signed;
            Check(seqProbe.Rejected && seqRejected != null && seqRejected.Status == SignedSourceStatus.Rejected
                  && seqRejected.Failure == "sequence"
                  && seqRejected.Stats.AppVersionFetches == 0 && seqRejected.Stats.CatalogFetches == 0
                  && seqAssets.Parses == 0 && seqAssets.Registers == 0,
                "序号回退：高水位非零时 seq<hw 拒绝且不 fetch 内容（" + seqRejected?.Failure + "）");

            // 已经验证过同一序号/payload/catalog：从活动 store 复用、直接激活、不写 pending。
            var reusedStore = new MemoryGuardStore();
            var reusedCatalogs = new FakeCatalogStorage
            {
                Exists = true,
                ActiveBytes = ContentFor("catalog_0.1.0.json"),
                ActiveSha = Sha256Hex(ContentFor("catalog_0.1.0.json")),
                ActiveHash = CatalogHash(),
            };
            reusedStore.Value = new HotUpdateGuard
            {
                appVersion = Application.version,
                currentKeyId = KeyId,
                sequence = 7,
                payloadHash = Sha256Hex(_indexBytes),
                verified = new HotUpdateGuard.VerifiedContent
                {
                    manifestHash = "m",
                    catalogHash = CatalogHash(),
                    catalogSha256 = Sha256Hex(ContentFor("catalog_0.1.0.json")),
                },
            };
            var reusedAssets = new FakeAssetManager { RemoteCatalogUrlValue = RemoteCatalogUrl };
            var reusedFlow = NewFlow(reusedStore, reusedCatalogs);
            var reusedSource = NewSource(reusedAssets, reusedFlow, reusedCatalogs, identity);
            var reusedProbe = Wait(reusedSource.ProbeAsync(default));
            var reused = reusedProbe.Signed;
            Check(reusedProbe.Status == CatalogStatus.UpToDate && reused != null
                  && reused.Status == SignedSourceStatus.Verified && reused.AlreadyVerified && !reused.RequiresActivation
                  && reused.CatalogReusedFromActiveStore && reused.Stats.CatalogFetches == 0 && reusedAssets.StageCalls == 1
                  && reusedAssets.ActivateCalls == 1 && reusedStore.Value.pending == null,
                "已验证同一内容：活动 store 复用（catalog fetch 0）、直接激活、不写 pending");
        }

        static void GuardMissingWithActiveStoreBacksUp()
        {
            Lines.Add($"{Tag} -- GuardMissingWithActiveStoreBacksUp");
            byte[] catalog = ContentFor("catalog_0.1.0.json");
            var store = new MemoryGuardStore(); // guard 文件丢失
            var catalogs = new FakeCatalogStorage
            {
                Exists = true,
                ActiveBytes = catalog,
                ActiveSha = Sha256Hex(catalog),
                ActiveHash = CatalogHash(),
            };
            var assets = new FakeAssetManager { RemoteCatalogUrlValue = RemoteCatalogUrl };
            var flow = NewFlow(store, catalogs);
            var source = NewSource(assets, flow, catalogs, Identity());
            var probe = Wait(source.ProbeAsync(default));
            var result = probe.Signed;
            Check(result != null && result.Status == SignedSourceStatus.Verified && result.RequiresActivation
                  && result.CatalogReusedFromActiveStore && result.Stats.CatalogFetches == 0,
                " 前置：guard 丢失但活动 store 与签名索引 SHA 相同 → 复用 catalog、需要激活");
            flow.AttachSignedCatalog(result.ToUpdate());
            bool backedUp = Wait(flow.BackupBeforeActivationAsync(default));
            Check(backedUp && store.Value.backup != null
                  && store.Value.backup.kind == HotUpdateGuard.BackupInfo.RuntimeKind
                  && HotUpdateGuard.Same(store.Value.backup.catalogHash, CatalogHash()) && catalogs.Backups == 1,
                "签名源证明过的活动 store 被当作可信当前版本备份（不再因 guard.verified 为空失败一次）");

            // guard 丢失、没有活动 store：仍是安装包基线，备份照常是 baseline。
            var emptyStore = new MemoryGuardStore();
            var emptyCatalogs = new FakeCatalogStorage { Exists = false };
            var emptyFlow = NewFlow(emptyStore, emptyCatalogs);
            Check(Wait(emptyFlow.BackupBeforeActivationAsync(default)) && emptyStore.Value.backup != null
                  && emptyStore.Value.backup.IsBaseline,
                "guard 丢失且没有活动 store：备份安装包基线（不误判成运行时目录）");

            // guard.verified 还在、活动 store 丢失、没有备份——当前实际是安装包基线，备份必须成功（不能拒绝启动）。
            var verifiedStore = new MemoryGuardStore
            {
                Value = new HotUpdateGuard
                {
                    appVersion = Application.version,
                    verified = new HotUpdateGuard.VerifiedContent { manifestHash = "m", catalogHash = "missing-catalog" },
                },
            };
            var missingCatalogs = new FakeCatalogStorage { Exists = false };
            var s10Flow = NewFlow(verifiedStore, missingCatalogs);
            bool s10BackedUp = Wait(s10Flow.BackupBeforeActivationAsync(default));
            Check(s10BackedUp && verifiedStore.Value.backup != null && verifiedStore.Value.backup.IsBaseline
                  && missingCatalogs.Backups == 1,
                "guard.verified 存在但活动 store 丢失、无备份 → 按安装包基线备份，不拒绝激活");
        }

        static void SignedSourceRepairsMissingActiveStore()
        {
            Lines.Add($"{Tag} -- SignedSourceRepairsMissingActiveStore");
            byte[] catalog = ContentFor("catalog_0.1.0.json");
            string catalogSha = Sha256Hex(catalog);
            string payload = Sha256Hex(_indexBytes);
            HotUpdateGuard VerifiedGuard() => new HotUpdateGuard
            {
                appVersion = Application.version,
                sequence = 7,
                payloadHash = payload,
                currentKeyId = KeyId,
                verified = new HotUpdateGuard.VerifiedContent
                {
                    manifestHash = "manifest",
                    catalogHash = CatalogHash(),
                    catalogSha256 = catalogSha,
                    sequence = 7,
                    payloadHash = payload,
                    keyId = KeyId,
                },
            };

            // guard 说已验证，但活动 store 丢了 —— 不能短路“已激活”，必须重新 stage/激活把 store 写回来。
            var missingStore = new MemoryGuardStore { Value = VerifiedGuard() };
            var missingCatalogs = new FakeCatalogStorage { Exists = false };
            var missingAssets = new FakeAssetManager { RemoteCatalogUrlValue = RemoteCatalogUrl };
            var missingFlow = NewFlow(missingStore, missingCatalogs);
            var missingSource = NewSource(missingAssets, missingFlow, missingCatalogs, Identity());
            var missingProbe = Wait(missingSource.ProbeAsync(default));
            var missing = missingProbe.Signed;
            Check(missingProbe.Status == CatalogStatus.Updated && missing != null && missing.IsVerified
                  && !missing.AlreadyVerified && missing.RequiresActivation && missing.StagedCatalog != null
                  && missingAssets.ActivateCalls == 0,
                "guard.verified 在、活动 store 缺失 → 不短路，重新 stage（RequiresActivation，等待 pending/备份后激活）");

            // 正面对照：活动 store 里确实有同一份已验证字节时才复用/直接激活。
            var activeStore = new MemoryGuardStore { Value = VerifiedGuard() };
            var activeCatalogs = new FakeCatalogStorage
            {
                Exists = true,
                ActiveBytes = catalog,
                ActiveSha = catalogSha,
                ActiveHash = CatalogHash(),
            };
            var activeAssets = new FakeAssetManager { RemoteCatalogUrlValue = RemoteCatalogUrl };
            var activeFlow = NewFlow(activeStore, activeCatalogs);
            var activeSource = NewSource(activeAssets, activeFlow, activeCatalogs, Identity());
            var activeProbe = Wait(activeSource.ProbeAsync(default));
            var active = activeProbe.Signed;
            Check(activeProbe.Status == CatalogStatus.UpToDate && active != null && active.IsVerified
                  && active.AlreadyVerified && !active.RequiresActivation && activeAssets.ActivateCalls == 1
                  && active.Stats.CatalogFetches == 0,
                " 正面对照：guard.verified 与活动 store 的 SHA 都匹配 → 复用 catalog、直接激活、不写 pending");
        }

        // ---------------------------------------------------------------- Bug A/B 回归（07 阻塞修复）

        /// <summary>
        /// Bug A：暂存新索引不得替换活动索引；中止=继续用旧索引，激活成功才切换。provider 的查找要同时覆盖两份索引。
        /// </summary>
        static void RuntimeIndexStagingKeepsActive()
        {
            Lines.Add($"{Tag} -- RuntimeIndexStagingKeepsActive");
            VerifiedContentRuntime.Reset();
            byte[] oldBytes = Utf8(BuildKnownGoodIndex(6, "zz_old_only.bundle"));
            byte[] newBytes = Utf8(BuildKnownGoodIndex(7, "zz_new_only.bundle"));
            bool oldParsed = ContentIndex.TryParse(oldBytes, out ContentIndex oldIndex, out string oldError);
            bool newParsed = ContentIndex.TryParse(newBytes, out ContentIndex newIndex, out string newError);
            Check(oldParsed && newParsed, "两份测试索引都可解析（" + oldError + " / " + newError + "）");
            if (!oldParsed || !newParsed) return;

            VerifiedContentRuntime.SetVerified(oldIndex, Sha256Hex(oldBytes), "http://test.invalid/");
            Check(VerifiedContentRuntime.Index == oldIndex && VerifiedContentRuntime.StagedIndex == null
                  && VerifiedContentRuntime.HasVerifiedIndex
                  && VerifiedContentRuntime.TryGetBundle("zz_old_only.bundle", out _)
                  && !VerifiedContentRuntime.TryGetBundle("zz_new_only.bundle", out _),
                "只有活动索引：旧 bundle 可解析，新 bundle fail closed");

            VerifiedContentRuntime.StageVerified(newIndex, Sha256Hex(newBytes), "http://test.invalid/");
            Check(VerifiedContentRuntime.Index == oldIndex && VerifiedContentRuntime.StagedIndex == newIndex
                  && VerifiedContentRuntime.PendingIndex == newIndex
                  && VerifiedContentRuntime.TryGetBundle("zz_old_only.bundle", out _)
                  && VerifiedContentRuntime.TryGetBundle("zz_new_only.bundle", out _),
                "暂存新补丁：活动索引不变，旧/新 bundle 分别按活动/暂存索引解析（Bug A）");

            Check(VerifiedContentRuntime.AbortStagedVerified() && VerifiedContentRuntime.Index == oldIndex
                  && VerifiedContentRuntime.StagedIndex == null
                  && VerifiedContentRuntime.TryGetBundle("zz_old_only.bundle", out _)
                  && !VerifiedContentRuntime.TryGetBundle("zz_new_only.bundle", out _),
                "中止暂存/用旧版本继续：暂存索引丢弃，provider 继续按旧活动索引服务旧 catalog（Bug A）");

            VerifiedContentRuntime.StageVerified(newIndex, Sha256Hex(newBytes), "http://test.invalid/");
            Check(VerifiedContentRuntime.PromoteStagedVerified() && VerifiedContentRuntime.Index == newIndex
                  && VerifiedContentRuntime.StagedIndex == null && VerifiedContentRuntime.IndexSha256 == Sha256Hex(newBytes)
                  && !VerifiedContentRuntime.TryGetBundle("zz_old_only.bundle", out _)
                  && VerifiedContentRuntime.TryGetBundle("zz_new_only.bundle", out _),
                "激活成功：暂存索引才变成活动索引（Bug A）");
            VerifiedContentRuntime.Reset();
        }

        /// <summary>
        /// Bug B：pointer/index 网络失败时，启动已按内置公钥重验持久化 active 索引并激活旧 catalog；
        /// provider 不再因为“本进程没验过 pointer”而对已缓存旧 bundle fail closed。
        /// </summary>
        static void PersistedActiveRestoredOnRejectedProbe()
        {
            Lines.Add($"{Tag} -- PersistedActiveRestoredOnRejectedProbe");
            VerifiedContentRuntime.Reset();
            byte[] catalog = ContentFor("catalog_0.1.0.json");
            string catalogSha = Sha256Hex(catalog);
            string payload = Sha256Hex(_indexBytes);
            if (!ContentIndex.TryParse(_indexBytes, out ContentIndex index, out string parseError))
            {
                Check(false, "测试索引解析失败：" + parseError);
                return;
            }
            string stateRoot = Path.Combine(_tempRoot, "persisted-active");
            var indexStore = new VerifiedContentIndexStore(stateRoot);
            Check(indexStore.SaveVerified(_indexBytes, _signature, index), "持久化 store：写入 seq7 索引+签名");
            var guardStore = new MemoryGuardStore
            {
                Value = new HotUpdateGuard
                {
                    appVersion = Application.version,
                    sequence = 7,
                    payloadHash = payload,
                    currentKeyId = KeyId,
                    verified = new HotUpdateGuard.VerifiedContent
                    {
                        manifestHash = "manifest",
                        catalogHash = CatalogHash(),
                        catalogSha256 = catalogSha,
                        sequence = 7,
                        payloadHash = payload,
                        keyId = KeyId,
                    },
                },
            };
            var catalogs = new FakeCatalogStorage
            {
                Exists = true,
                ActiveBytes = catalog,
                ActiveSha = catalogSha,
                ActiveHash = CatalogHash(),
            };
            var assets = new FakeAssetManager { RemoteCatalogUrlValue = RemoteCatalogUrl };
            var flow = NewFlow(guardStore, catalogs);
            var source = NewSource(assets, flow, catalogs, Identity(), indexStore: indexStore);
            source.FetchBytes = (url, ct) => UniTask.FromException<byte[]>(new InvalidOperationException("server offline"));

            var probe = Wait(source.ProbeAsync(default));
            var signed = probe.Signed;
            Check(probe.Rejected && signed != null && signed.Status == SignedSourceStatus.Rejected
                  && signed.Failure == "pointer-fetch",
                "pointer 取不到：签名源拒绝新内容（" + signed?.Failure + "）");
            Check(signed != null && signed.PersistedActiveRestored && VerifiedContentRuntime.HasVerifiedIndex
                  && VerifiedContentRuntime.Index?.Sequence == 7
                  && assets.StageCalls == 1 && assets.ActivateCalls == 1 && assets.MarkStartupCalls == 1
                  && HotUpdateGuard.Same(assets.ActiveHash, CatalogHash()),
                "离线/拒绝后按持久化 active 索引+内置公钥恢复旧版本（provider 能服务旧 catalog，Bug B）");
            VerifiedContentRuntime.Reset();
        }

        /// <summary>
        /// Bug B 变体：崩溃恢复把活动 catalog 换回旧版本、而 indexes/active 还停留在失败的新版本时，
        /// 按 guard（已验证内容/高水位）选择与活动 catalog 一致的 previous 索引，并把 previous 提升为 active。
        /// </summary>
        static void PersistedPreviousSelectedWhenActiveMismatchesGuard()
        {
            Lines.Add($"{Tag} -- PersistedPreviousSelectedWhenActiveMismatchesGuard");
            VerifiedContentRuntime.Reset();
            byte[] oldBytes = Utf8(BuildKnownGoodIndex(6));
            byte[] newBytes = Utf8(BuildKnownGoodIndex(7));
            bool oldParsed = ContentIndex.TryParse(oldBytes, out ContentIndex oldIndex, out string oldError);
            bool newParsed = ContentIndex.TryParse(newBytes, out ContentIndex newIndex, out string newError);
            Check(oldParsed && newParsed, "seq6/seq7 索引都可解析（" + oldError + " / " + newError + "）");
            if (!oldParsed || !newParsed) return;

            string stateRoot = Path.Combine(_tempRoot, "persisted-previous");
            var indexStore = new VerifiedContentIndexStore(stateRoot);
            Check(indexStore.SaveVerified(oldBytes, SignIndex(oldBytes), oldIndex), "持久化 store：先写 seq6");
            Check(indexStore.SaveVerified(newBytes, SignIndex(newBytes), newIndex), "持久化 store：再写 seq7（seq6 进 previous）");

            byte[] catalog = ContentFor("catalog_0.1.0.json");
            string catalogSha = Sha256Hex(catalog);
            string oldPayload = Sha256Hex(oldBytes);
            var guardStore = new MemoryGuardStore
            {
                Value = new HotUpdateGuard
                {
                    appVersion = Application.version,
                    sequence = 6,
                    payloadHash = oldPayload,
                    currentKeyId = KeyId,
                    verified = new HotUpdateGuard.VerifiedContent
                    {
                        manifestHash = "manifest",
                        catalogHash = CatalogHash(),
                        catalogSha256 = catalogSha,
                        sequence = 6,
                        payloadHash = oldPayload,
                        keyId = KeyId,
                    },
                },
            };
            var catalogs = new FakeCatalogStorage
            {
                Exists = true,
                ActiveBytes = catalog,
                ActiveSha = catalogSha,
                ActiveHash = CatalogHash(),
            };
            var assets = new FakeAssetManager { RemoteCatalogUrlValue = RemoteCatalogUrl };
            var flow = NewFlow(guardStore, catalogs);
            var source = NewSource(assets, flow, catalogs, Identity(), indexStore: indexStore);
            source.FetchBytes = (url, ct) => UniTask.FromException<byte[]>(new InvalidOperationException("server offline"));

            var probe = Wait(source.ProbeAsync(default));
            var signed = probe.Signed;
            Check(probe.Rejected && signed != null && signed.PersistedActiveRestored
                  && VerifiedContentRuntime.Index?.Sequence == 6
                  && assets.StageCalls == 1 && assets.ActivateCalls == 1,
                "崩溃恢复：活动 catalog/guard 是 seq6、active 索引是 seq7 → 按 guard 选 previous 索引");
            Check(indexStore.TryLoadActive(_publicKey, out VerifiedIndexSnapshot activeNow, out string activeError)
                  && activeNow.Sequence == 6,
                "回退用 previous 后提升为 active（下一次激活的 previous 语义正确；" + activeError + "）");
            VerifiedContentRuntime.Reset();
        }

        static void SigningKeyIsOnlyInitializedWhenEmpty()
        {
            Lines.Add($"{Tag} -- SigningKeyIsOnlyInitializedWhenEmpty");
            var store = new MemoryGuardStore
            {
                Value = new HotUpdateGuard
                {
                    appVersion = Application.version,
                    currentKeyId = "rotated-key-2",
                    trustedKeyIds = new[] { "rotated-key-2" },
                },
            };
            var flow = NewFlow(store, new FakeCatalogStorage());
            Check(!flow.EnsureSigningKey("build-key") && store.Value.currentKeyId == "rotated-key-2"
                  && store.Saves == 0,
                "已有 currentKeyId（轮换后的新钥）不被构建身份覆盖");
            store.Value.currentKeyId = null;
            Check(flow.EnsureSigningKey("build-key") && store.Value.currentKeyId == "build-key" && store.Saves == 1,
                "currentKeyId 为空时用构建身份初始化");
            Check(!flow.EnsureSigningKey("") && store.Value.currentKeyId == "build-key",
                "空 keyId 不写入");
        }

        // ---------------------------------------------------------------- rotation

        static void RotationGuardRules()
        {
            Lines.Add($"{Tag} -- RotationGuardRules");
            var guard = new HotUpdateGuard { appVersion = "0.1.0" };
            Check(guard.InitializeSigningKey(KeyId) && guard.currentKeyId == KeyId
                  && guard.trustedKeyIds.Length == 1 && guard.trustedKeyIds[0] == KeyId,
                "初始化 currentKeyId/trustedKeyIds（安装包内置 key）");
            Check(guard.TryApplyRotation(1, KeyId2, KeyId, out _) && guard.rotationEpoch == 1
                  && guard.currentKeyId == KeyId2 && guard.trustedKeyIds.Length == 1
                  && guard.trustedKeyIds[0] == KeyId2 && !guard.IsTrustedKeyId(KeyId),
                "接受 epoch 1 后 currentKeyId=新钥，旧钥从 trustedKeyIds 退役");
            Check(!guard.TryApplyRotation(1, KeyId3, KeyId2, out string sameEpoch) && sameEpoch.Contains("not newer"),
                "epoch <= stored 拒绝（" + sameEpoch + "）");
            Check(!guard.TryApplyRotation(2, KeyId3, KeyId, out string oldSigner) && oldSigner.Contains("current key"),
                "E+1 只接受 currentKeyId 签（" + oldSigner + "）");
            Check(guard.TryApplyRotation(2, KeyId3, KeyId2, out _) && guard.rotationEpoch == 2
                  && guard.currentKeyId == KeyId3 && guard.trustedKeyIds.Length == 1
                  && guard.trustedKeyIds[0] == KeyId3,
                "currentKeyId 签 E+1 接受，旧钥再次退役");
            Check(!guard.InitializeSigningKey(KeyId) && guard.currentKeyId == KeyId3,
                "已有轮换状态不被构建身份覆盖");
            Check(guard.ResetForAppVersion("9.9.9") && guard.rotationEpoch == 0
                  && guard.currentKeyId == null && guard.trustedKeyIds.Length == 0,
                "ResetForAppVersion 清 rotationEpoch/currentKeyId/trustedKeyIds（从新包内置 key 重新开始）");
        }

        static void RotationContractAndStore()
        {
            Lines.Add($"{Tag} -- RotationContractAndStore");
            byte[] rotation1 = RotationBytes(_publicKey2, 1, KeyId);
            Check(ContentRotation.TryParse(rotation1, out ContentRotation parsed, out string parseError)
                  && parsed.Epoch == 1 && parsed.NewKeyId == KeyId2 && parsed.SignedByKeyId == KeyId
                  && parsed.NewKey.KeyId == KeyId2,
                "轮换对象解析（schemaVersion/epoch/newKeyId/newModulus/newExponent/signedByKeyId）" +
                (parsed == null ? "：" + parseError : ""));
            byte[] sig1 = SignWith(_testRsa, rotation1);
            Check(IndexVerifier.Verify(rotation1, sig1, _publicKey).Ok,
                "旧根签名可通过 IndexVerifier（detached 256 字节 .sig）");
            Check(!IndexVerifier.Verify(rotation1, sig1, _publicKey2).Ok,
                "轮换对象不能用新钥验签");

            Check(!ContentRotation.TryParse(Utf8("{\"schemaVersion\":1,\"epoch\":1,\"newKeyId\":\"a\"," +
                    "\"newModulus\":\"AAAA\",\"newExponent\":\"AQAB\",\"signedByKeyId\":\"b\"}\n"), out _, out _),
                "坏 modulus 被拒绝");
            Check(!ContentRotation.TryParse(Utf8("{\"schemaVersion\":1,\"epoch\":0,\"newKeyId\":\"a\"," +
                    "\"newModulus\":\"AAAA\",\"newExponent\":\"AQAB\",\"signedByKeyId\":\"b\"}\n"), out _, out _),
                "epoch 0 被拒绝");
            Check(!ContentRotation.TryParse(RotationBytes(_publicKey2, 1, KeyId2), out _, out _),
                "newKeyId == signedByKeyId 被拒绝");

            string storeRoot = Path.Combine(_tempRoot, "rotation-store");
            var store = new ContentRotationStore(storeRoot);
            Check(store.Save(1, rotation1, sig1) && store.Has(1) && store.TryLoad(1, out ContentRotationRecord record1, out _)
                  && record1.Rotation.NewKeyId == KeyId2,
                "轮换对象原子持久化/读回（object + .sig）");
            byte[] rotation2 = RotationBytes(_publicKey3, 2, KeyId2);
            byte[] sig2 = SignWith(_rotationRsa2, rotation2);
            Check(store.Save(2, rotation2, sig2) && store.LoadAll().Count == 2,
                "第二代轮换对象持久化");
            Check(ContentRotationChain.TryResolve(_publicKey, 2, store.LoadAll(), out ContentPublicKey chainKey,
                    out long chainEpoch, out string chainError)
                  && chainKey.KeyId == KeyId3 && chainEpoch == 2,
                "从内置 key 沿 signedByKeyId 链解到 epoch 2（" + chainError + "）");
            Check(!ContentRotationChain.TryResolve(_publicKey, 3, store.LoadAll(), out _, out _, out _),
                "链只有 1–2 代时目标 epoch 3 fail closed");
            Check(!ContentRotationChain.TryResolve(_publicKey2, 1, store.LoadAll(), out _, out _, out _),
                "用错根 key 不能解链");

            string tamperRoot = Path.Combine(_tempRoot, "rotation-store-tamper");
            var tamper = new ContentRotationStore(tamperRoot);
            tamper.Save(1, rotation1, sig1);
            byte[] changed = (byte[])rotation1.Clone();
            changed[changed.Length / 2] ^= 0x01;
            File.WriteAllBytes(tamper.ObjectPath(1), changed);
            Check(!ContentRotationChain.TryResolve(_publicKey, 1, tamper.LoadAll(), out _, out _, out _),
                "持久化轮换对象被篡改 → 链解析失败（fail closed）");
        }

        static void SignedSourceRotationFlow()
        {
            Lines.Add($"{Tag} -- SignedSourceRotationFlow");
            var identity = ContentSigningIdentity.ForTests(Product, Product, Platform, Distribution, 1, "0.1.0",
                KeyId, _publicKey);
            byte[] rotation1 = RotationBytes(_publicKey2, 1, KeyId);
            byte[] rotationSig1 = SignWith(_testRsa, rotation1);

            // A. 首次轮换：内置 key 签 rotation 1，新 key 签索引。
            var guardStore = new MemoryGuardStore();
            var catalogs = new FakeCatalogStorage();
            var assets = new FakeAssetManager { RemoteCatalogUrlValue = RemoteCatalogUrl };
            var flow = NewFlow(guardStore, catalogs);
            var rotationStore = new ContentRotationStore(Path.Combine(_tempRoot, "rotation-source-a"));
            byte[] index8 = IndexForKey(KeyId2, 8);
            var wire = new RotationWire
            {
                Index = "content_index_8.json", IndexBytes = index8, IndexSig = SignWith(_rotationRsa2, index8),
                Rotation = "key_rotation_1.json", RotationBytes = rotation1, RotationSig = rotationSig1,
            };
            var source = NewRotationSource(assets, flow, catalogs, identity, rotationStore, wire);
            var probe = Wait(source.ProbeAsync(default));
            var result = probe.Signed;
            Check(probe.Status == CatalogStatus.Updated && result != null && result.Status == SignedSourceStatus.Verified
                  && result.Stats.RotationFetches == 1 && result.Stats.RotationSignatureFetches == 1
                  && result.TrustedKeyId == KeyId2 && result.RotationEpoch == 1
                  && guardStore.Value.rotationEpoch == 1 && guardStore.Value.currentKeyId == KeyId2
                  && guardStore.Value.trustedKeyIds.Length == 1 && guardStore.Value.trustedKeyIds[0] == KeyId2
                  && !guardStore.Value.IsTrustedKeyId(KeyId) && rotationStore.Has(1) && assets.StageCalls == 1,
                "首次轮换接受（旧根签新钥）→ 新钥索引通过，guard currentKeyId=新钥/旧钥退役（" +
                (result != null ? result.Stats.Describe(assets.Parses, assets.Registers) : result?.Failure) + "）");

            // B. 同一 guard/持久链重启：pointer 仍带 rotation 1，索引由新钥签。
            var catalogsB = new FakeCatalogStorage();
            var assetsB = new FakeAssetManager { RemoteCatalogUrlValue = RemoteCatalogUrl };
            var flowB = NewFlow(guardStore, catalogsB);
            byte[] index9 = IndexForKey(KeyId2, 9);
            var wireB = new RotationWire
            {
                Index = "content_index_9.json", IndexBytes = index9, IndexSig = SignWith(_rotationRsa2, index9),
                Rotation = "key_rotation_1.json", RotationBytes = rotation1, RotationSig = rotationSig1,
            };
            var sourceB = NewRotationSource(assetsB, flowB, catalogsB, identity, rotationStore, wireB);
            var probeB = Wait(sourceB.ProbeAsync(default));
            Check(probeB.Signed != null && probeB.Signed.Status == SignedSourceStatus.Verified
                  && guardStore.Value.rotationEpoch == 1 && guardStore.Value.currentKeyId == KeyId2,
                "重启后同一 rotation 幂等（从持久链解出新钥，新索引通过）");

            // C. 旧钥签的高序号索引被拒绝（验签用 currentKeyId，不是内置 key）。
            byte[] index10 = IndexForKey(KeyId2, 10);
            var wireC = new RotationWire
            {
                Index = "content_index_10.json", IndexBytes = index10, IndexSig = SignWith(_testRsa, index10),
                Rotation = "key_rotation_1.json", RotationBytes = rotation1, RotationSig = rotationSig1,
            };
            var sourceC = NewRotationSource(new FakeAssetManager { RemoteCatalogUrlValue = RemoteCatalogUrl },
                NewFlow(guardStore, new FakeCatalogStorage()), new FakeCatalogStorage(), identity, rotationStore, wireC);
            var probeC = Wait(sourceC.ProbeAsync(default));
            Check(probeC.Rejected && probeC.Signed != null && probeC.Signed.Failure == "index-signature",
                "旧钥签内容在轮换后被拒绝（" + probeC.Signed?.Failure + "）");

            // D. 旧钥签 E+1 轮换被拒绝（signedByKeyId 必须是 currentKeyId）。
            byte[] rotation2Bad = RotationBytes(_publicKey3, 2, KeyId);
            byte[] index11 = IndexForKey(KeyId3, 11);
            var wireD = new RotationWire
            {
                Index = "content_index_11.json", IndexBytes = index11, IndexSig = SignWith(_rotationRsa3, index11),
                Rotation = "key_rotation_2.json", RotationBytes = rotation2Bad,
                RotationSig = SignWith(_testRsa, rotation2Bad),
            };
            var sourceD = NewRotationSource(new FakeAssetManager { RemoteCatalogUrlValue = RemoteCatalogUrl },
                NewFlow(guardStore, new FakeCatalogStorage()), new FakeCatalogStorage(), identity, rotationStore, wireD);
            var probeD = Wait(sourceD.ProbeAsync(default));
            Check(probeD.Rejected && probeD.Signed != null && probeD.Signed.Failure == "rotation-signer",
                "旧钥签 E+1 轮换被拒绝（" + probeD.Signed?.Failure + "）");

            // E. currentKeyId 签 E+1：接受并换成新钥。
            byte[] rotation2 = RotationBytes(_publicKey3, 2, KeyId2);
            byte[] rotationSig2 = SignWith(_rotationRsa2, rotation2);
            byte[] index12 = IndexForKey(KeyId3, 12);
            var wireE = new RotationWire
            {
                Index = "content_index_12.json", IndexBytes = index12, IndexSig = SignWith(_rotationRsa3, index12),
                Rotation = "key_rotation_2.json", RotationBytes = rotation2, RotationSig = rotationSig2,
            };
            var sourceE = NewRotationSource(new FakeAssetManager { RemoteCatalogUrlValue = RemoteCatalogUrl },
                NewFlow(guardStore, new FakeCatalogStorage()), new FakeCatalogStorage(), identity, rotationStore, wireE);
            var probeE = Wait(sourceE.ProbeAsync(default));
            Check(probeE.Signed != null && probeE.Signed.Status == SignedSourceStatus.Verified
                  && guardStore.Value.rotationEpoch == 2 && guardStore.Value.currentKeyId == KeyId3
                  && rotationStore.Has(2) && probeE.Signed.TrustedKeyId == KeyId3,
                "currentKeyId 签 E+1 接受，新钥索引通过");

            // F. epoch 降级被拒绝。
            var wireF = new RotationWire
            {
                Index = "content_index_13.json", IndexBytes = IndexForKey(KeyId3, 13),
                IndexSig = SignWith(_rotationRsa3, IndexForKey(KeyId3, 13)),
                Rotation = "key_rotation_1.json", RotationBytes = rotation1, RotationSig = rotationSig1,
            };
            var sourceF = NewRotationSource(new FakeAssetManager { RemoteCatalogUrlValue = RemoteCatalogUrl },
                NewFlow(guardStore, new FakeCatalogStorage()), new FakeCatalogStorage(), identity, rotationStore, wireF);
            var probeF = Wait(sourceF.ProbeAsync(default));
            Check(probeF.Rejected && probeF.Signed != null && probeF.Signed.Failure == "rotation-downgrade",
                "epoch 降级被拒绝（" + probeF.Signed?.Failure + "）");

            // G. 同 epoch 换一个不同的对象 = 重放/篡改。
            var replayStore = new ContentRotationStore(Path.Combine(_tempRoot, "rotation-source-replay"));
            replayStore.Save(1, rotation1, rotationSig1);
            var replayGuard = new MemoryGuardStore
            {
                Value = new HotUpdateGuard
                {
                    appVersion = Application.version, currentKeyId = KeyId2, rotationEpoch = 1,
                    trustedKeyIds = new[] { KeyId2 },
                },
            };
            byte[] replayRotation = RotationBytes(_publicKey3, 1, KeyId);
            var wireG = new RotationWire
            {
                Index = "content_index_14.json", IndexBytes = IndexForKey(KeyId3, 14),
                IndexSig = SignWith(_rotationRsa3, IndexForKey(KeyId3, 14)),
                Rotation = "key_rotation_1.json", RotationBytes = replayRotation,
                RotationSig = SignWith(_testRsa, replayRotation),
            };
            var sourceG = NewRotationSource(new FakeAssetManager { RemoteCatalogUrlValue = RemoteCatalogUrl },
                NewFlow(replayGuard, new FakeCatalogStorage()), new FakeCatalogStorage(), identity, replayStore, wireG);
            var probeG = Wait(sourceG.ProbeAsync(default));
            Check(probeG.Rejected && probeG.Signed != null && probeG.Signed.Failure == "rotation-replay",
                "同 epoch 不同轮换对象（重放/篡改）被拒绝（" + probeG.Signed?.Failure + "）");

            // H. 缺轮换签名：拒绝（guard 仍在 epoch 1，pointer 带着同一个 rotation）。
            var guardH = new MemoryGuardStore
            {
                Value = new HotUpdateGuard
                {
                    appVersion = Application.version, currentKeyId = KeyId2, rotationEpoch = 1,
                    trustedKeyIds = new[] { KeyId2 },
                },
            };
            var wireH = new RotationWire
            {
                Index = "content_index_15.json", IndexBytes = IndexForKey(KeyId2, 15),
                IndexSig = SignWith(_rotationRsa2, IndexForKey(KeyId2, 15)),
                Rotation = "key_rotation_1.json", RotationBytes = rotation1, RotationSig = rotationSig1,
                OmitRotationSig = true,
            };
            var sourceH = NewRotationSource(new FakeAssetManager { RemoteCatalogUrlValue = RemoteCatalogUrl },
                NewFlow(guardH, new FakeCatalogStorage()), new FakeCatalogStorage(), identity, rotationStore, wireH);
            var probeH = Wait(sourceH.ProbeAsync(default));
            Check(probeH.Rejected && probeH.Signed != null && probeH.Signed.Failure == "rotation-fetch",
                "缺 key_rotation_*.json.sig 被拒绝（" + probeH.Signed?.Failure + "）");

            // I. 离线/pointer 失败：用轮换后的当前 key 重验持久 active 索引并恢复。
            string offlineRoot = Path.Combine(_tempRoot, "rotation-source-offline");
            var offlineGuard = new MemoryGuardStore
            {
                Value = new HotUpdateGuard
                {
                    appVersion = Application.version, currentKeyId = KeyId2, rotationEpoch = 1,
                    trustedKeyIds = new[] { KeyId2 }, sequence = 9, payloadHash = Sha256Hex(index9),
                    verified = new HotUpdateGuard.VerifiedContent
                    {
                        manifestHash = "manifest",
                        catalogHash = CatalogHash(),
                        catalogSha256 = Sha256Hex(ContentFor("catalog_0.1.0.json")),
                        sequence = 9,
                        payloadHash = Sha256Hex(index9),
                        keyId = KeyId2,
                    },
                },
            };
            var offlineIndexStore = new VerifiedContentIndexStore(offlineRoot);
            ContentIndex.TryParse(index9, out ContentIndex parsedIndex9, out _);
            Check(offlineIndexStore.SaveVerified(index9, SignWith(_rotationRsa2, index9), parsedIndex9),
                "前置：新钥签的已验证索引写入 active store");
            var offlineCatalogs = new FakeCatalogStorage
            {
                Exists = true,
                ActiveBytes = ContentFor("catalog_0.1.0.json"),
                ActiveSha = Sha256Hex(ContentFor("catalog_0.1.0.json")),
                ActiveHash = CatalogHash(),
            };
            var offlineAssets = new FakeAssetManager { RemoteCatalogUrlValue = RemoteCatalogUrl };
            var offlineFlow = NewFlow(offlineGuard, offlineCatalogs);
            var offlineStore = new ContentRotationStore(Path.Combine(_tempRoot, "rotation-source-offline-keys"));
            offlineStore.Save(1, rotation1, rotationSig1);
            var offlineWire = new RotationWire { FailPointer = true };
            var offlineSource = new SignedContentSource(offlineAssets, offlineFlow, offlineCatalogs, identity,
                offlineIndexStore, offlineStore);
            offlineSource.FetchBytes = (url, ct) => offlineWire.Fetch(url, ct);
            var offlineProbe = Wait(offlineSource.ProbeAsync(default));
            Check(offlineProbe.Signed != null && offlineProbe.Signed.PersistedActiveRestored
                  && offlineAssets.MarkStartupCalls >= 1,
                "pointer 失败时用轮换后的当前 key 重验并恢复持久 active 索引（旧钥不再信任）");
        }

        static void GuardSaveFailureRollsBackRotation()
        {
            Lines.Add($"{Tag} -- GuardSaveFailureRollsBackRotation");
            var store = new MemoryGuardStore
            {
                Value = new HotUpdateGuard
                {
                    appVersion = Application.version,
                    currentKeyId = KeyId,
                    trustedKeyIds = new[] { KeyId },
                },
            };
            var flow = NewFlow(store, new FakeCatalogStorage());
            store.FailSaves = true;
            Check(!flow.ApplyRotation(1, KeyId2, KeyId)
                  && store.Value.rotationEpoch == 0 && store.Value.currentKeyId == KeyId
                  && store.Value.trustedKeyIds.Length == 1 && store.Value.trustedKeyIds[0] == KeyId,
                "guard 写失败时 ApplyRotation 拒绝并把内存轮换状态退回旧 key（不继续验新内容）");
            store.FailSaves = false;
            Check(flow.ApplyRotation(1, KeyId2, KeyId)
                  && store.Value.rotationEpoch == 1 && store.Value.currentKeyId == KeyId2
                  && store.Value.trustedKeyIds.Length == 1 && store.Value.trustedKeyIds[0] == KeyId2,
                "guard 可写时同样的轮换接受并持久化");
        }

        static void RotationCommitPointAndStoreFailure()
        {
            Lines.Add($"{Tag} -- RotationCommitPointAndStoreFailure");
            var identity = ContentSigningIdentity.ForTests(Product, Product, Platform, Distribution, 1, "0.1.0",
                KeyId, _publicKey);
            byte[] rotation1 = RotationBytes(_publicKey2, 1, KeyId);
            byte[] rotationSig1 = SignWith(_testRsa, rotation1);

            // 提交点：rotation store 已写、guard 还没写（等价于写盘后杀进程）。下次启动重新验对象并接受。
            var store = new ContentRotationStore(Path.Combine(_tempRoot, "rotation-commit-store"));
            Check(store.Save(1, rotation1, rotationSig1), "S5 前置：rotation 对象先落盘");
            var guardStore = new MemoryGuardStore
            {
                Value = new HotUpdateGuard
                {
                    appVersion = Application.version,
                    currentKeyId = KeyId,
                    trustedKeyIds = new[] { KeyId },
                },
            };
            byte[] index = IndexForKey(KeyId2, 20);
            var wire = new RotationWire
            {
                Index = "content_index_20.json", IndexBytes = index, IndexSig = SignWith(_rotationRsa2, index),
                Rotation = "key_rotation_1.json", RotationBytes = rotation1, RotationSig = rotationSig1,
            };
            var source = NewRotationSource(new FakeAssetManager { RemoteCatalogUrlValue = RemoteCatalogUrl },
                NewFlow(guardStore, new FakeCatalogStorage()), new FakeCatalogStorage(), identity, store, wire);
            var probe = Wait(source.ProbeAsync(default));
            Check(probe.Signed != null && probe.Signed.Status == SignedSourceStatus.Verified
                  && guardStore.Value.rotationEpoch == 1 && guardStore.Value.currentKeyId == KeyId2,
                "S5：rotation store 已写/guard 未写的提交点可从 pointer 重验并补齐 guard（杀进程窗口安全）");

            // 提交点：rotation store 不可写（目录路径被占）→ 拒绝轮换，guard 不变、catalog 不解析/注册。
            string blockedRoot = Path.Combine(_tempRoot, "rotation-blocked");
            File.WriteAllText(blockedRoot, "occupied");
            var blockedStore = new ContentRotationStore(blockedRoot);
            var blockedGuard = new MemoryGuardStore
            {
                Value = new HotUpdateGuard
                {
                    appVersion = Application.version,
                    currentKeyId = KeyId,
                    trustedKeyIds = new[] { KeyId },
                },
            };
            var blockedAssets = new FakeAssetManager { RemoteCatalogUrlValue = RemoteCatalogUrl };
            var blockedWire = new RotationWire
            {
                Index = "content_index_21.json", IndexBytes = IndexForKey(KeyId2, 21),
                IndexSig = SignWith(_rotationRsa2, IndexForKey(KeyId2, 21)),
                Rotation = "key_rotation_1.json", RotationBytes = rotation1, RotationSig = rotationSig1,
            };
            var blockedSource = NewRotationSource(blockedAssets, NewFlow(blockedGuard, new FakeCatalogStorage()),
                new FakeCatalogStorage(), identity, blockedStore, blockedWire);
            var blockedProbe = Wait(blockedSource.ProbeAsync(default));
            Check(blockedProbe.Rejected && blockedProbe.Signed != null
                  && blockedProbe.Signed.Failure == "rotation-store"
                  && blockedGuard.Value.rotationEpoch == 0 && blockedGuard.Value.currentKeyId == KeyId
                  && blockedAssets.StageCalls == 0,
                "S5：rotation store 写失败→拒绝轮换、guard 不变、catalog 不解析（磁盘/权限失败的 fail closed）");
        }

        static void RotationStoreMissingOrCorruptRecovery()
        {
            Lines.Add($"{Tag} -- RotationStoreMissingOrCorruptRecovery");
            var identity = ContentSigningIdentity.ForTests(Product, Product, Platform, Distribution, 1, "0.1.0",
                KeyId, _publicKey);
            byte[] rotation1 = RotationBytes(_publicKey2, 1, KeyId);
            byte[] rotationSig1 = SignWith(_testRsa, rotation1);
            byte[] rotation2 = RotationBytes(_publicKey3, 2, KeyId2);
            byte[] rotationSig2 = SignWith(_rotationRsa2, rotation2);

            MemoryGuardStore Rotated(long epoch, string keyId) => new MemoryGuardStore
            {
                Value = new HotUpdateGuard
                {
                    appVersion = Application.version,
                    currentKeyId = keyId,
                    rotationEpoch = epoch,
                    trustedKeyIds = new[] { keyId },
                },
            };

            // trusted==null + store 可读：guard 已接受 epoch1/key2，但 store 里的 E1 签名损坏。
            // 链解析失败 → 重放检查必须先看持久对象；字节/签名不一致时拒绝，不能悄悄用内置 key 恢复。
            var corruptStore = new ContentRotationStore(Path.Combine(_tempRoot, "rotation-corrupt-sig"));
            corruptStore.Save(1, rotation1, rotationSig1);
            byte[] badSig = (byte[])rotationSig1.Clone();
            badSig[badSig.Length / 2] ^= 0xFF;
            File.WriteAllBytes(corruptStore.SignaturePath(1), badSig);
            var corruptGuard = Rotated(1, KeyId2);
            var corruptWire = new RotationWire
            {
                Index = "content_index_22.json", IndexBytes = IndexForKey(KeyId2, 22),
                IndexSig = SignWith(_rotationRsa2, IndexForKey(KeyId2, 22)),
                Rotation = "key_rotation_1.json", RotationBytes = rotation1, RotationSig = rotationSig1,
            };
            var corruptSource = NewRotationSource(new FakeAssetManager { RemoteCatalogUrlValue = RemoteCatalogUrl },
                NewFlow(corruptGuard, new FakeCatalogStorage()), new FakeCatalogStorage(), identity, corruptStore, corruptWire);
            var corruptProbe = Wait(corruptSource.ProbeAsync(default));
            Check(corruptProbe.Rejected && corruptProbe.Signed != null
                  && corruptProbe.Signed.Failure == "rotation-replay"
                  && corruptGuard.Value.rotationEpoch == 1 && corruptGuard.Value.currentKeyId == KeyId2,
                "S2/S5：guard>0 + store 可读但签名损坏 → 重放检查拒绝（不信任坏持久对象，guard 不变）");

            // trusted==null + store 不可读（文件缺失）：第一代可由内置 key 直接重验，恢复并接受。
            var missingStore = new ContentRotationStore(Path.Combine(_tempRoot, "rotation-missing-store"));
            Check(missingStore.LoadAll().Count == 0 && !missingStore.Has(1),
                "S2 前置：rotation store 为空");
            var missingGuard = Rotated(1, KeyId2);
            var missingWire = new RotationWire
            {
                Index = "content_index_23.json", IndexBytes = IndexForKey(KeyId2, 23),
                IndexSig = SignWith(_rotationRsa2, IndexForKey(KeyId2, 23)),
                Rotation = "key_rotation_1.json", RotationBytes = rotation1, RotationSig = rotationSig1,
            };
            var missingSource = NewRotationSource(new FakeAssetManager { RemoteCatalogUrlValue = RemoteCatalogUrl },
                NewFlow(missingGuard, new FakeCatalogStorage()), new FakeCatalogStorage(), identity, missingStore, missingWire);
            var missingProbe = Wait(missingSource.ProbeAsync(default));
            Check(missingProbe.Signed != null && missingProbe.Signed.Status == SignedSourceStatus.Verified
                  && missingGuard.Value.rotationEpoch == 1 && missingGuard.Value.currentKeyId == KeyId2,
                "S2：guard epoch1 + rotation store 丢失 → 第一代由内置 key 重验恢复并接受（" +
                (missingProbe.Signed != null ? missingProbe.Signed.Status + "/" + missingProbe.Signed.Failure : "no signed") + "）");

            // trusted==null + store 不可读 + epoch2：只能由 key2 验的第二代无法恢复，fail closed。
            var missing2Store = new ContentRotationStore(Path.Combine(_tempRoot, "rotation-missing-e2-store"));
            var missing2Guard = Rotated(2, KeyId3);
            var missing2Wire = new RotationWire
            {
                Index = "content_index_24.json", IndexBytes = IndexForKey(KeyId3, 24),
                IndexSig = SignWith(_rotationRsa3, IndexForKey(KeyId3, 24)),
                Rotation = "key_rotation_2.json", RotationBytes = rotation2, RotationSig = rotationSig2,
            };
            var missing2Assets = new FakeAssetManager { RemoteCatalogUrlValue = RemoteCatalogUrl };
            var missing2Source = NewRotationSource(missing2Assets, NewFlow(missing2Guard, new FakeCatalogStorage()),
                new FakeCatalogStorage(), identity, missing2Store, missing2Wire);
            var missing2Probe = Wait(missing2Source.ProbeAsync(default));
            Check(missing2Probe.Rejected && missing2Probe.Signed != null
                  && missing2Probe.Signed.Failure == "rotation-store"
                  && missing2Guard.Value.rotationEpoch == 2 && missing2Guard.Value.currentKeyId == KeyId3
                  && missing2Assets.StageCalls == 0,
                "S2/S4：guard epoch2 + rotation store 丢失 → 第二代无法从内置 key 重验，fail closed、guard 不变");
        }

        static byte[] IndexForKey(string keyId, int sequence)
        {
            List<KeyValuePair<string, string>> parts = KnownIndexParts(sequence);
            for (int i = 0; i < parts.Count; i++)
                if (parts[i].Key == "keyId")
                    parts[i] = new KeyValuePair<string, string>("keyId", "\"keyId\":\"" + keyId + "\"");
            var values = new List<string>(parts.Count);
            foreach (KeyValuePair<string, string> part in parts) values.Add(part.Value);
            return Utf8("{" + string.Join(",", values) + "}\n");
        }

        static byte[] RotationBytes(ContentPublicKey newKey, long epoch, string signedByKeyId) =>
            Utf8("{\"schemaVersion\":1,\"epoch\":" + epoch.ToString(CultureInfo.InvariantCulture) +
                 ",\"newKeyId\":\"" + newKey.KeyId + "\",\"newModulus\":\"" +
                 Convert.ToBase64String(newKey.Modulus) + "\",\"newExponent\":\"" +
                 Convert.ToBase64String(newKey.Exponent) + "\",\"signedByKeyId\":\"" + signedByKeyId + "\"}\n");

        static SignedContentSource NewRotationSource(FakeAssetManager assets, HotUpdateFlow flow, FakeCatalogStorage catalogs,
            ContentSigningIdentity identity, ContentRotationStore rotationStore, RotationWire wire)
        {
            var source = new SignedContentSource(assets, flow, catalogs, identity,
                new VerifiedContentIndexStore(NewSourceStateRoot()), rotationStore);
            source.FetchBytes = (url, ct) => wire.Fetch(url, ct);
            return source;
        }

        sealed class RotationWire
        {
            public string Index = "content_index_8.json";
            public byte[] IndexBytes;
            public byte[] IndexSig;
            public string Rotation;
            public byte[] RotationBytes;
            public byte[] RotationSig;
            public bool OmitRotationSig;
            public bool FailPointer;

            public UniTask<byte[]> Fetch(string url, CancellationToken ct)
            {
                string contentDir = RemoteContentDir();
                string path = url.StartsWith(contentDir, StringComparison.Ordinal) ? url.Substring(contentDir.Length) : url;
                if (path == "release.json")
                {
                    if (FailPointer) return UniTask.FromException<byte[]>(new InvalidOperationException("server down"));
                    string pointer = "{\"schemaVersion\":1,\"product\":\"" + Product + "\",\"platform\":\"" + Platform +
                                     "\",\"index\":\"" + Index + "\",\"signature\":\"" + Index + ".sig\"";
                    if (!string.IsNullOrEmpty(Rotation)) pointer += ",\"rotation\":\"" + Rotation + "\"";
                    pointer += "}\n";
                    return UniTask.FromResult(Utf8(pointer));
                }
                if (path == Index) return UniTask.FromResult((byte[])IndexBytes.Clone());
                if (path == Index + ".sig") return UniTask.FromResult((byte[])IndexSig.Clone());
                if (!string.IsNullOrEmpty(Rotation) && path == Rotation)
                    return UniTask.FromResult((byte[])RotationBytes.Clone());
                if (!string.IsNullOrEmpty(Rotation) && path == Rotation + ".sig")
                {
                    if (OmitRotationSig) return UniTask.FromException<byte[]>(new InvalidOperationException("missing rotation sig"));
                    return UniTask.FromResult((byte[])RotationSig.Clone());
                }
                foreach (string name in KnownFileNames)
                    if (path == name) return UniTask.FromResult(ContentFor(name));
                return UniTask.FromException<byte[]>(new InvalidOperationException("unexpected fetch: " + url));
            }
        }

        // ---------------------------------------------------------------- signed source fake

        static void BuildSignedVector()
        {
            _testRsa = NewTestRsa(out _publicKey, KeyId);
            _rotationRsa2 = NewTestRsa(out _publicKey2, KeyId2);
            _rotationRsa3 = NewTestRsa(out _publicKey3, KeyId3);
            _indexBytes = Utf8(BuildKnownGoodIndex(7));
            _signature = SignIndex(_indexBytes);
        }

        static RSA NewTestRsa(out ContentPublicKey publicKey, string keyId)
        {
            var rsa = new RSACryptoServiceProvider(2048);
            ((RSACryptoServiceProvider)rsa).PersistKeyInCsp = false;
            RSAParameters parameters = rsa.ExportParameters(false);
            if (!ContentPublicKey.TryFromBase64(keyId, Convert.ToBase64String(parameters.Modulus),
                    Convert.ToBase64String(parameters.Exponent), out publicKey, out string keyError))
                throw new InvalidOperationException("临时测试公钥构造失败：" + keyError);
            return rsa;
        }

        static byte[] SignIndex(byte[] indexBytes) =>
            _testRsa.SignData(indexBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        static byte[] SignWith(RSA rsa, byte[] bytes) =>
            rsa.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        static ContentSigningIdentity Identity() =>
            ContentSigningIdentity.ForTests(Product, Product, Platform, Distribution, 1, "0.1.0", KeyId, _publicKey);

        static HotUpdateFlow NewFlow(MemoryGuardStore store, FakeCatalogStorage catalogs) =>
            new HotUpdateFlow(new FakeAssetManager(), store, catalogs, new FakePrompts(),
                new HotUpdateFlowOptions { AppVersion = Application.version, InitialKeyId = KeyId });

        static SignedContentSource NewSource(FakeAssetManager assets, HotUpdateFlow flow, FakeCatalogStorage catalogs,
            ContentSigningIdentity identity, Action<PointerDraft> pointerTransform = null,
            Func<byte[], byte[]> signatureTransform = null, Func<string, byte[], byte[]> contentTransform = null,
            VerifiedContentIndexStore indexStore = null)
        {
            // 每个测试源一份临时持久化 store（真实的 Application.persistentDataPath 不能用来跑测试）。
            var source = new SignedContentSource(assets, flow, catalogs, identity,
                indexStore ?? new VerifiedContentIndexStore(NewSourceStateRoot()));
            string contentDir = RemoteContentDir();
            source.FetchBytes = (url, ct) =>
            {
                string path = url.StartsWith(contentDir, StringComparison.Ordinal) ? url.Substring(contentDir.Length) : url;
                if (path == "release.json")
                {
                    var draft = new PointerDraft { Product = Product, Platform = Platform, Index = "content_index_7.json", Signature = "content_index_7.json.sig" };
                    pointerTransform?.Invoke(draft);
                    return UniTask.FromResult(Utf8("{\"schemaVersion\":1,\"product\":\"" + draft.Product + "\",\"platform\":\"" +
                                                   draft.Platform + "\",\"index\":\"" + draft.Index + "\",\"signature\":\"" +
                                                   draft.Signature + "\"}\n"));
                }
                if (path == "content_index_7.json") return UniTask.FromResult((byte[])_indexBytes.Clone());
                if (path == "content_index_7.json.sig")
                {
                    byte[] signature = (byte[])_signature.Clone();
                    if (signatureTransform != null) signature = signatureTransform(signature);
                    return UniTask.FromResult(signature);
                }
                foreach (string name in KnownFileNames)
                {
                    if (path != name) continue;
                    byte[] bytes = ContentFor(name);
                    if (contentTransform != null) bytes = contentTransform(name, bytes);
                    return UniTask.FromResult(bytes);
                }
                return UniTask.FromException<byte[]>(new InvalidOperationException("unexpected fetch: " + url));
            };
            return source;
        }

        static string RemoteContentDir() => "http://test.invalid/release/" + Product + "/" + Platform + "/";

        sealed class PointerDraft
        {
            public string Product;
            public string Platform;
            public string Index;
            public string Signature;
        }

        sealed class MemoryGuardStore : IHotUpdateGuardStore
        {
            public HotUpdateGuard Value;
            public bool Corrupt;
            public int Saves;
            public bool FailSaves;

            public HotUpdateGuard Load() => Value;
            public bool LastLoadWasCorrupt => Corrupt;
            public bool Save(HotUpdateGuard guard)
            {
                Saves++;
                if (FailSaves) return false;
                Value = guard;
                return true;
            }
            public void Delete() => Value = null;
        }

        sealed class FakePrompts : IHotUpdatePrompts
        {
            public UniTask<bool> ShowNoticeAsync(long bytes, bool estimated, bool mobileData, CancellationToken ct) => UniTask.FromResult(true);
            public UniTask<HotUpdateFailureChoice> ShowFailureAsync(string reason, bool canContinueWithOldVersion, CancellationToken ct) =>
                UniTask.FromResult(HotUpdateFailureChoice.Quit);
            public UniTask<bool> ShowStorageFullAsync(CancellationToken ct) => UniTask.FromResult(false);
            public UniTask<bool> ShowMobileDataAsync(long remainingBytes, CancellationToken ct) => UniTask.FromResult(false);
            public UniTask<bool> WaitBackAsync(CancellationToken ct) => UniTask.FromResult(false);
            public void ReportProgress(DownloadProgress progress) { }
        }

        sealed class FakeCatalogStorage : IHotUpdateCatalogStorage
        {
            public bool Exists;
            public byte[] ActiveBytes;
            public string ActiveSha;
            public string ActiveHash;
            public int Backups;

            public bool SupportsRuntimeCatalog => true;
            public bool RuntimeCatalogExists => Exists;
            public string CurrentRuntimeCatalogHash => ActiveHash;

            public bool TryReadActiveCatalog(out byte[] bytes, out string sha256, out string catalogHash)
            {
                bytes = ActiveBytes;
                sha256 = ActiveSha;
                catalogHash = ActiveHash;
                return Exists && ActiveBytes != null && !string.IsNullOrEmpty(ActiveSha);
            }

            public UniTask<bool> WriteActiveCatalogAsync(byte[] catalogBytes, string catalogSha256, string catalogHash, long sequence,
                string payloadHash, string keyId, CancellationToken ct)
            {
                ActiveBytes = catalogBytes;
                ActiveSha = catalogSha256;
                ActiveHash = catalogHash;
                Exists = true;
                return UniTask.FromResult(true);
            }

            public UniTask<bool> BackupAsync(string catalogHash, CancellationToken ct)
            {
                Backups++;
                return UniTask.FromResult(true);
            }

            public UniTask<bool> RestoreAsync(HotUpdateGuard.BackupInfo backup, CancellationToken ct) => UniTask.FromResult(true);
            public UniTask<bool> DeleteBackupAsync(CancellationToken ct) => UniTask.FromResult(true);

            public UniTask<bool> DeleteRuntimeCatalogAsync(CancellationToken ct)
            {
                Exists = false;
                return UniTask.FromResult(true);
            }
        }

        sealed class FakeAssetManager : IAssetManager
        {
            public string RemoteCatalogUrlValue;
            public long Parses;
            public long Registers;
            public int StageCalls;
            public int ActivateCalls;
            public int RestoreCalls;
            public string ActiveHash;
            public StagedCatalog LastStaged;

            public UniTask<StagedCatalog> StageVerifiedCatalogAsync(byte[] catalogBytes, string catalogUrl, string catalogHash,
                string catalogSha256, CancellationToken ct = default)
            {
                StageCalls++;
                Parses++;
                Registers++;
                LastStaged = new StagedCatalog(catalogHash, catalogSha256, catalogUrl);
                return UniTask.FromResult(LastStaged);
            }

            public void ActivateStagedCatalog(StagedCatalog staged)
            {
                ActivateCalls++;
                ActiveHash = staged?.LocalHash;
            }

            public bool RestoreStartupCatalog()
            {
                RestoreCalls++;
                ActiveHash = null;
                return true;
            }

            public int MarkStartupCalls;

            public void MarkActiveAsStartup()
            {
                MarkStartupCalls++;
                StartupHash = ActiveHash;
            }

            public string StartupHash;

            public string ActiveVerifiedCatalogHash => ActiveHash;
            public (long Parses, long Registers) CatalogRegistrationCounts => (Parses, Registers);

            public LocatorSnapshot CaptureLocatorSnapshot() => new LocatorSnapshot
            {
                ProbeKey = "test-key",
                LocatorCount = 1,
                DynamicCount = 1,
                Resolved = false,
            };

            public string RemoteCatalogUrl => RemoteCatalogUrlValue;
            public string RemoteCatalogJsonUrl => null;

            public UniTask InitializeAsync(CancellationToken ct = default) => throw new NotSupportedException();
            public UniTask<AssetHandle<T>> LoadAsync<T>(string key, CancellationToken ct = default) where T : UnityEngine.Object =>
                throw new NotSupportedException();
            public UniTask<AssetHandle<T>> LoadAsync<T>(StagedCatalog staged, string key, CancellationToken ct = default)
                where T : UnityEngine.Object => throw new NotSupportedException();
            public UniTask<AssetHandle<UnityEngine.Object>> LoadAsync(string key, Type type, CancellationToken ct = default) =>
                throw new NotSupportedException();
            public UniTask<IReadOnlyList<AssetLocation>> ResolveLabelAsync(string label, CancellationToken ct = default) =>
                throw new NotSupportedException();
            public AssetScope CreateScope(string name) => throw new NotSupportedException();
            public UniTask<SceneLocation> ResolveSceneAsync(string key, string labelPrefix, CancellationToken ct = default) =>
                throw new NotSupportedException();
            public UniTask<UnityEngine.SceneManagement.Scene> LoadSceneAsync(string key, IProgress<float> progress = null) =>
                throw new NotSupportedException();
            public UniTask CleanBundleCacheAsync() => throw new NotSupportedException();
            public UniTask<long> GetDownloadSizeAsync(IReadOnlyCollection<string> keysOrLabels, CancellationToken ct = default) =>
                throw new NotSupportedException();
            public UniTask DownloadAsync(IReadOnlyCollection<string> keysOrLabels, IProgress<DownloadProgress> progress = null,
                CancellationToken ct = default) => throw new NotSupportedException();
            public UniTask<long> GetBundleDownloadSizeAsync(IReadOnlyCollection<string> bundleFiles, CancellationToken ct = default) =>
                throw new NotSupportedException();
            public UniTask DownloadBundlesAsync(IReadOnlyCollection<string> bundleFiles, IProgress<DownloadProgress> progress = null,
                CancellationToken ct = default) => throw new NotSupportedException();
            public void RemoveStagedCatalog(StagedCatalog staged) { }
            public (int InPackage, int Remote) CountBundles() => (0, 0);
            public UniTask<long> GetRemoteRemainingSizeAsync(CancellationToken ct = default) => throw new NotSupportedException();
            public UniTask DownloadAllRemoteAsync(IProgress<DownloadProgress> progress = null, CancellationToken ct = default) =>
                throw new NotSupportedException();
            public string RemoteContentSignature => "";
            public UniTask<DownloadCacheClearResult> ClearDownloadCacheAsync() =>
                UniTask.FromResult(DownloadCacheClearResult.NotAvailable);
            public IReadOnlyList<AssetInfo> Snapshot() => Array.Empty<AssetInfo>();
        }

        // ---------------------------------------------------------------- known vector

        static string BuildKnownGoodIndex(int sequence = 7, params string[] extraBundles)
        {
            var values = new List<string>();
            foreach (KeyValuePair<string, string> part in KnownIndexParts(sequence, extraBundles)) values.Add(part.Value);
            return "{" + string.Join(",", values) + "}\n";
        }

        static List<KeyValuePair<string, string>> KnownIndexParts(int sequence = 7, params string[] extraBundles)
        {
            byte[] catalog = ContentFor("catalog_0.1.0.json");
            byte[] appVersion = ContentFor("app_version.json");
            byte[] patchManifest = ContentFor("patch_manifest.json");
            return new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("schemaVersion", "\"schemaVersion\":1"),
                new KeyValuePair<string, string>("algorithm", "\"algorithm\":\"RSA-2048-SHA-256-PKCS1v15\""),
                new KeyValuePair<string, string>("product", "\"product\":\"" + Product + "\""),
                new KeyValuePair<string, string>("channel", "\"channel\":\"" + Product + "\""),
                new KeyValuePair<string, string>("platform", "\"platform\":\"" + Platform + "\""),
                new KeyValuePair<string, string>("distribution", "\"distribution\":\"" + Distribution + "\""),
                new KeyValuePair<string, string>("installBaseline", "\"installBaseline\":\"" + Application.version + "\""),
                new KeyValuePair<string, string>("contentGeneration", "\"contentGeneration\":1"),
                new KeyValuePair<string, string>("sequence", "\"sequence\":" + sequence.ToString(CultureInfo.InvariantCulture)),
                new KeyValuePair<string, string>("keyId", "\"keyId\":\"" + KeyId + "\""),
                new KeyValuePair<string, string>("minimumLoaderVersion", "\"minimumLoaderVersion\":\"0.1.0\""),
                new KeyValuePair<string, string>("catalog", "\"catalog\":" + FileRefJson("catalog_0.1.0.json", catalog)),
                new KeyValuePair<string, string>("catalogHash", "\"catalogHash\":\"" + CatalogHash() + "\""),
                new KeyValuePair<string, string>("appVersion", "\"appVersion\":" + FileRefJson("app_version.json", appVersion)),
                new KeyValuePair<string, string>("patchManifest", "\"patchManifest\":" + FileRefJson("patch_manifest.json", patchManifest)),
                new KeyValuePair<string, string>("files", "\"files\":[" + BuildFilesJson(extraBundles) + "]"),
            };
        }

        static string BuildFilesJson(params string[] extraBundles)
        {
            var names = new List<string>(KnownFileNames);
            var kinds = new List<string>(KnownFileKinds);
            if (extraBundles != null)
                foreach (string extra in extraBundles)
                {
                    if (string.IsNullOrEmpty(extra)) continue;
                    names.Add(extra);
                    kinds.Add("bundle");
                }
            var order = new List<int>(names.Count);
            for (int i = 0; i < names.Count; i++) order.Add(i);
            // files[] 必须按文件名 ordinal 排序；加入测试用的额外 bundle 后重新排序。
            order.Sort((a, b) => string.CompareOrdinal(names[a], names[b]));
            var entries = new List<string>(names.Count);
            foreach (int i in order)
                entries.Add(ListedFileJson(names[i], kinds[i], ContentFor(names[i]) ?? Utf8("extra " + names[i] + "\n")));
            return string.Join(",", entries);
        }

        static string FileRefJson(string file, byte[] content) =>
            "{\"file\":\"" + file + "\",\"bytes\":" + content.Length.ToString(CultureInfo.InvariantCulture) +
            ",\"sha256\":\"" + Sha256Hex(content) + "\"}";

        static string ListedFileJson(string file, string kind, byte[] content) =>
            "{\"file\":\"" + file + "\",\"kind\":\"" + kind + "\",\"bytes\":" +
            content.Length.ToString(CultureInfo.InvariantCulture) + ",\"sha256\":\"" + Sha256Hex(content) + "\"}";

        /// <summary>按已验证 catalog JSON 精确文本计算的 Addressables `.hash` token（运行时也用同一算法核对）。</summary>
        static string CatalogHash() =>
            Hash128.Compute(new UTF8Encoding(false).GetString(ContentFor("catalog_0.1.0.json"))).ToString();

        static byte[] ContentFor(string file)
        {
            switch (file)
            {
                case "catalog_0.1.0.json": return Utf8("{\"m_LocatorId\":\"JunoFramework.TestCatalog\"}\n");
                case "app_version.json": return Utf8("{\"version\":\"0.1.0\"}\n");
                case "patch_manifest.json": return Utf8("{\"patches\":[]}\n");
                case "bundle_a.bundle": return Utf8("bundle-a payload\n");
                case "code_patch.bundle": return Utf8("code-patch payload\n");
                case "shared_assets.bundle": return Utf8("shared-assets payload\n");
                default: return null;
            }
        }

        // ---------------------------------------------------------------- helpers

        static T Wait<T>(UniTask<T> task) => task.GetAwaiter().GetResult();

        static int _sourceStateRoots;
        static string NewSourceStateRoot() => Path.Combine(_tempRoot, "source-state-" + (++_sourceStateRoots).ToString(CultureInfo.InvariantCulture));

        static byte[] AppendByte(byte[] bytes)
        {
            var copy = new byte[bytes.Length + 1];
            Array.Copy(bytes, copy, bytes.Length);
            copy[bytes.Length] = (byte)' ';
            return copy;
        }

        static bool BytesEqual(byte[] a, byte[] b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        static byte[] Utf8(string text) => new UTF8Encoding(false).GetBytes(text);

        static string Sha256Hex(byte[] bytes)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes ?? Array.Empty<byte>());
                var text = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) text.Append(b.ToString("x2"));
                return text.ToString();
            }
        }

        static string EvidenceRoot(bool rotation = false)
        {
            string projectRoot = Path.GetDirectoryName(Application.dataPath);
            if (string.IsNullOrEmpty(projectRoot)) projectRoot = Directory.GetCurrentDirectory();
            string root = Path.Combine(projectRoot, "TestOutput", "content-runtime-integrity");
            return rotation ? Path.Combine(root, "rotation") : root;
        }

        static void Check(bool ok, string message)
        {
            if (ok)
            {
                _pass++;
                Lines.Add($"{Tag} PASS: {message}");
            }
            else
            {
                _fail++;
                Lines.Add($"{Tag} FAIL: {message}");
            }
        }
    }
}
