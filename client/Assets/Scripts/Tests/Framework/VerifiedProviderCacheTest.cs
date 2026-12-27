using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Core.Assets.Signing;
using UnityEngine;
using UnityEngine.ResourceManagement;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.ResourceManagement.ResourceLocations;
using UnityEngine.ResourceManagement.ResourceProviders;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 生产 provider/cache 的直接测试（不注册到 TestSuiteRegistry，smoke 计数不变）。
    /// 覆盖运行时索引查找/分类、持久化签名索引的 active/previous 轮换与验签、派生 cache-state 的 checksum、
    /// 显式清缓存保留 pending、provider 的 Claim/Release。
    /// 每次 Run 用临时 RSA-2048 测试钥签索引（只在本机 Editor，不是生产密钥）；临时目录在系统 temp，跑完删除。
    /// 证据日志写 TestOutput/verified-provider-cache/provider-cache-test.log。
    /// </summary>
    public static class VerifiedProviderCacheTest
    {
        const string Tag = "[VerifiedProviderCacheTest]";
        const string EvidenceFolder = "TestOutput/verified-provider-cache";
        const string KeyId = "provider-test-1";
        const string Product = "online-windows";
        const string Platform = "StandaloneWindows64";
        const string Distribution = "Web";
        const string InstallBaseline = "0.1.0";
        const string CatalogHash = "0123456789abcdef0123456789abcdef";

        static readonly List<string> Lines = new List<string>();
        static int _pass;
        static int _fail;
        static string _tempRoot;

        static readonly List<string> LoadLines = new List<string>();
        static int _loadPass;
        static int _loadFail;
        static bool _loadSkipped;

        /// <summary>异步装载测试（Edit 模式下通过 UniTask 由编辑器循环驱动）的汇总；null = 还没跑/正在跑。</summary>
        public static string ProviderLoadSummary { get; private set; }

        /// <summary>异步装载测试是否正在运行（调用方轮询 <see cref="ProviderLoadSummary"/>）。</summary>
        public static bool ProviderLoadRunning { get; private set; }

        /// <summary>
        /// 启动“DownloadOnly 后同一 location 正常装载”的真实 Addressables 测试（M1 回归）。
        /// 结果写 `TestOutput/verified-provider-cache/provider-load-test.log`；调用方轮询 <see cref="ProviderLoadSummary"/>。
        /// </summary>
        public static void RunProviderLoad()
        {
            if (ProviderLoadRunning) return;
            ProviderLoadRunning = true;
            ProviderLoadSummary = null;
            RunProviderLoadAsync().Forget();
        }

        public static string Run()
        {
            Lines.Clear();
            _pass = 0;
            _fail = 0;
            _tempRoot = Path.Combine(Path.GetTempPath(), "JunoFramework-ContentProtection", "provider-cache-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(_tempRoot);
                using (var rsa = new RSACryptoServiceProvider(ContentSigningContract.RsaKeyBits))
                {
                    RSAParameters parameters = rsa.ExportParameters(false);
                    ContentPublicKey.TryFromBase64(KeyId, Convert.ToBase64String(parameters.Modulus),
                        Convert.ToBase64String(parameters.Exponent), out ContentPublicKey publicKey, out string keyError);
                    Check(publicKey != null, "测试公钥可用" + (keyError != null ? "：" + keyError : ""));
                    RunAll(rsa, publicKey);
                }
            }
            catch (Exception e)
            {
                Check(false, "测试本身抛异常：" + e);
            }
            finally
            {
                try
                {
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
                Directory.CreateDirectory(EvidenceFolder);
                File.WriteAllText(Path.Combine(EvidenceFolder, "provider-cache-test.log"), string.Join("\n", Lines) + "\n",
                    new UTF8Encoding(false));
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: writing the evidence log failed: {e.Message}");
            }
            return summary;
        }

        static void RunAll(RSACryptoServiceProvider rsa, ContentPublicKey publicKey)
        {
            Classification();
            RuntimeIndexLookup(rsa, publicKey);
            IndexStoreRotationAndTamper(rsa, publicKey);
            CacheStateChecksum();
            ExplicitClearKeepsPending();
            ProviderClaimRelease();
        }

        static void Classification()
        {
            Lines.Add($"{Tag} -- Classification");
            string token = VerifiedContentRuntime.RuntimePathToken;
            Check(VerifiedContentRuntime.ClassifyLocation(token + "\\StandaloneWindows64\\a.bundle", token + "\\StandaloneWindows64\\a.bundle")
                  == VerifiedLocationKind.Builtin, "原始 RuntimePath 标记：内置");
            // WebGL 的安装包 location 展开成本页面 StreamingAssets 的 http URL；只有本构建根下才是内置。
            const string webglRoot = "https://host/StreamingAssets";
            Check(VerifiedContentRuntime.ClassifyLocation(webglRoot + "/aa/WebGL/a.bundle", webglRoot + "/aa/WebGL/a.bundle", webglRoot)
                  == VerifiedLocationKind.Builtin, "WebGL 展开到本构建 StreamingAssets 的 http URL：内置");
            Check(VerifiedContentRuntime.ClassifyLocation("https://host/whatever/StreamingAssets/evil.bundle",
                      "https://host/whatever/StreamingAssets/evil.bundle", webglRoot) == VerifiedLocationKind.Remote,
                "远程 URL 即使含 /StreamingAssets/ 也不在本构建根下：远程，必须有签名索引");
            Check(VerifiedContentRuntime.ClassifyLocation("https://host/StreamingAssetsEvil/evil.bundle",
                      "https://host/StreamingAssetsEvil/evil.bundle", webglRoot) == VerifiedLocationKind.Remote,
                "目录边界：StreamingAssetsEvil 不是本构建 StreamingAssets 根");
            Check(VerifiedContentRuntime.ClassifyLocation("https://host/whatever/StreamingAssets/evil.bundle",
                      "https://host/whatever/StreamingAssets/evil.bundle") == VerifiedLocationKind.Remote,
                "运行时（本构建 StreamingAssets 根不是该 URL）：远程 URL 含 /StreamingAssets/ 仍是远程");
            string expandedLocal = Application.streamingAssetsPath + "/aa/StandaloneWindows64/a.bundle";
            Check(VerifiedContentRuntime.ClassifyLocation(expandedLocal, expandedLocal) == VerifiedLocationKind.Builtin,
                "本构建 StreamingAssets 展开路径：内置 pass-through");
            Check(VerifiedContentRuntime.ClassifyLocation("jar:file:/x/a.bundle", "jar:file:/x/a.bundle") == VerifiedLocationKind.Builtin,
                "jar:：内置");
            Check(VerifiedContentRuntime.ClassifyLocation("file:///C:/x/a.bundle", "file:///C:/x/a.bundle") == VerifiedLocationKind.Builtin,
                "file:：内置");
            Check(VerifiedContentRuntime.ClassifyLocation("https://cdn.example/a.bundle", "https://cdn.example/a.bundle")
                  == VerifiedLocationKind.Remote, "https：远程");
            Check(VerifiedContentRuntime.ClassifyLocation("ftp://example/a.bundle", "ftp://example/a.bundle")
                  == VerifiedLocationKind.Unknown, "未知 scheme：fail closed（Unknown）");
            Check(VerifiedContentRuntime.FileNameFromPath("https://cdn.example/a/b.bundle?x=1#f") == "b.bundle",
                "从 URL 取 bundle 文件名（去查询串/片段）");
        }

        static void RuntimeIndexLookup(RSACryptoServiceProvider rsa, ContentPublicKey publicKey)
        {
            Lines.Add($"{Tag} -- RuntimeIndexLookup");
            VerifiedContentRuntime.Reset();
            Check(!VerifiedContentRuntime.HasVerifiedIndex && VerifiedContentRuntime.PublicKey == null,
                "Reset 后没有索引/公钥（Player 没有索引时 provider fail closed 的依据）");

            byte[] indexBytes = BuildIndex(rsa, 1);
            Check(ContentIndex.TryParse(indexBytes, out ContentIndex index, out string error), "测试索引可解析" +
                (error != null ? "：" + error : ""));
            string sha = Sha256Hex(indexBytes);
            VerifiedContentRuntime.SetVerified(index, sha, "http://test.invalid/" + Product + "/" + Platform + "/");
            VerifiedContentRuntime.ConfigureSigning(publicKey);

            Check(VerifiedContentRuntime.HasVerifiedIndex && VerifiedContentRuntime.IndexSha256 == sha,
                "SetVerified 后运行时可用索引和 payloadHash");
            Check(VerifiedContentRuntime.TryGetFile("bundle_a.bundle", out ContentFileRef bundle)
                  && bundle.Kind == ContentFileKind.Bundle, "索引按文件名找到 bundle 条目");
            Check(VerifiedContentRuntime.TryGetBundle("code_patch.bundle", out ContentFileRef code)
                  && code.Kind == ContentFileKind.Code, "code bundle 条目可用");
            Check(VerifiedContentRuntime.TryGetFile("metadata_a.dat", out _)
                  && !VerifiedContentRuntime.TryGetBundle("metadata_a.dat", out _), "metadata 不是 bundle，provider 拒绝");
            Check(!VerifiedContentRuntime.TryGetBundle("missing.bundle", out _), "缺条目 → 没有 bundle（fail closed）");
            VerifiedContentRuntime.Reset();
        }

        static void IndexStoreRotationAndTamper(RSACryptoServiceProvider rsa, ContentPublicKey publicKey)
        {
            Lines.Add($"{Tag} -- IndexStoreRotationAndTamper");
            string root = Path.Combine(_tempRoot, "store");
            var store = new VerifiedContentIndexStore(root);
            Check(!store.TryLoadActive(publicKey, out _, out string none), "空 store：没有 active（" + none + "）");

            byte[] first = BuildIndex(rsa, 1);
            byte[] firstSig = rsa.SignData(first, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            ContentIndex.TryParse(first, out ContentIndex firstIndex, out _);
            Check(store.SaveVerified(first, firstSig, firstIndex), "保存第一份已验证索引");
            Check(store.TryLoadActive(publicKey, out VerifiedIndexSnapshot loaded, out string activeError)
                  && loaded.Index.Sequence == 1 && loaded.IndexSha256 == Sha256Hex(first) && loaded.SignatureBytes.Length == 256,
                "active 读回并重新验签/解析" + (activeError != null ? "：" + activeError : ""));

            byte[] second = BuildIndex(rsa, 2);
            byte[] secondSig = rsa.SignData(second, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            ContentIndex.TryParse(second, out ContentIndex secondIndex, out _);
            Check(store.SaveVerified(second, secondSig, secondIndex), "保存第二份已验证索引");
            Check(store.TryLoadActive(publicKey, out VerifiedIndexSnapshot active2, out _) && active2.Index.Sequence == 2,
                "active 换成第二份");
            Check(store.HasPrevious && store.TryLoadPrevious(publicKey, out VerifiedIndexSnapshot previous1, out _)
                  && previous1.Index.Sequence == 1, "第一份轮换成 previous（三档回滚的上一可用）");

            // 同一 payload 重存（重启幂等）：只覆盖 active，previous 保持第一份。
            Check(store.SaveVerified(second, secondSig, secondIndex), "同一 payload 重存 active=seq2（重启幂等）");
            Check(store.TryLoadActive(publicKey, out VerifiedIndexSnapshot sameActive, out _)
                  && sameActive.Index.Sequence == 2 && sameActive.IndexSha256 == Sha256Hex(second),
                "同一 payload 重存：active 仍是 seq2，字节不变");
            Check(store.TryLoadPrevious(publicKey, out VerifiedIndexSnapshot samePrevious, out _)
                  && samePrevious.Index.Sequence == 1, "同一 payload 重存：previous 仍是 seq1（没有被覆盖/丢失）");

            // 真正不同的 payload（seq1）重存：active 换成 seq1，旧 active（seq2）轮换成 previous。
            Check(store.SaveVerified(first, firstSig, firstIndex), "不同 payload 重存 seq1");
            Check(store.TryLoadActive(publicKey, out VerifiedIndexSnapshot rotated, out _)
                  && rotated.Index.Sequence == 1, "不同 payload：active 换成 seq1");
            Check(store.TryLoadPrevious(publicKey, out VerifiedIndexSnapshot rotatedPrevious, out _)
                  && rotatedPrevious.Index.Sequence == 2, "不同 payload：旧 active seq2 轮换成 previous");

            // 篡改 active 的索引字节：读取必须拒绝（清理计划 fail closed）。
            string activeIndexPath = Path.Combine(store.ActiveDirectory, VerifiedContentIndexStore.IndexFileName);
            byte[] original = File.ReadAllBytes(activeIndexPath);
            byte[] tampered = (byte[])original.Clone();
            tampered[tampered.Length - 2] ^= 0x01;
            File.WriteAllBytes(activeIndexPath, tampered);
            Check(!store.TryLoadActive(publicKey, out _, out string tamperError) && tamperError != null,
                "篡改 active 索引：验签/摘要拒绝（" + tamperError + "）");
            File.WriteAllBytes(activeIndexPath, original);
            Check(!store.TryLoadActive(null, out _, out string noKeyError) && noKeyError.Contains("public key"),
                "没有内置公钥：持久化索引不可信（" + noKeyError + "）");
        }

        static void CacheStateChecksum()
        {
            Lines.Add($"{Tag} -- CacheStateChecksum");
            string path = Path.Combine(_tempRoot, "state", VerifiedContentCacheStateStore.FileName);
            var state = new VerifiedCacheState();
            state.generations.Add(new VerifiedCacheState.Generation
            {
                sequence = 5,
                payloadHash = Sha256Hex(Utf8("payload")),
                catalogHash = CatalogHash,
                hashes = new List<string> { Sha256Hex(Utf8("a")) },
            });
            state.active.Add(Sha256Hex(Utf8("active")));
            state.pending.Add(Sha256Hex(Utf8("pending")));
            Check(VerifiedContentCacheStateStore.Write(path, state), "派生 cache-state 写入");
            Check(VerifiedContentCacheStateStore.TryRead(path, out VerifiedCacheState read, out string error)
                  && read.generations.Count == 1 && read.generations[0].sequence == 5 && read.active.Count == 1
                  && read.pending.Count == 1, "cache-state 读回（checksum 通过）" + (error != null ? "：" + error : ""));

            string text = File.ReadAllText(path);
            File.WriteAllText(path, "0000\n" + text.Substring(text.IndexOf('\n') + 1));
            Check(!VerifiedContentCacheStateStore.TryRead(path, out _, out string corrupt) && corrupt == "checksum mismatch",
                "cache-state checksum 不符：按损坏处理（不作为清理依据）");

            // S7：已有文件时用 temp+replace 换入，不删除原文件；第二次写入后读到新内容且不留下 .tmp。
            var updated = new VerifiedCacheState();
            updated.active.Add(Sha256Hex(Utf8("updated-active")));
            Check(VerifiedContentCacheStateStore.Write(path, updated), "cache-state 覆盖已有文件（temp+replace）");
            Check(VerifiedContentCacheStateStore.TryRead(path, out VerifiedCacheState reread, out string rereadError)
                  && reread.active.Count == 1 && reread.active[0] == Sha256Hex(Utf8("updated-active")),
                "cache-state 覆盖后可读回新内容" + (rereadError != null ? "：" + rereadError : ""));
            Check(!File.Exists(path + ".tmp"), "cache-state 覆盖后没有残留 .tmp");

            File.Delete(path);
            Check(!VerifiedContentCacheStateStore.TryRead(path, out _, out string missing) && missing == "missing",
                "cache-state 丢失：按缺失处理");
        }

        static void ExplicitClearKeepsPending()
        {
            Lines.Add($"{Tag} -- ExplicitClearKeepsPending");
            VerifiedContentCache cache = NewCache("clear");
            byte[] stale = Utf8("stale-bundle");
            byte[] current = Utf8("current-bundle");
            byte[] pending = Utf8("pending-bundle");
            string staleSha = Sha256Hex(stale);
            string currentSha = Sha256Hex(current);
            string pendingSha = Sha256Hex(pending);
            cache.PutBytes(staleSha, stale.Length, stale);
            cache.PutBytes(currentSha, current.Length, current);
            cache.PutBytes(pendingSha, pending.Length, pending);
            cache.Claim(currentSha);

            var cleared = cache.ClearAllNonActive(new[] { pendingSha });
            Check(cleared.Performed && cleared.DeletedCount == 1 && cleared.DeletedHashes.Contains(staleSha),
                "显式清缓存：删除非 active/pending（含上一版/基线语义）");
            Check(cache.Contains(currentSha) && cache.Contains(pendingSha)
                  && cleared.SkippedActiveHashes.Contains(currentSha) && cleared.KeptHashes.Contains(pendingSha),
                "显式清缓存：active 被跳过、pending 在保留集合里，两者都保留");
            cache.Release(currentSha);

            var all = cache.ClearAllNonActive();
            Check(all.Performed && all.DeletedCount == 2 && !cache.Contains(currentSha) && !cache.Contains(pendingSha),
                "没有 pending 时显式清缓存删除全部非 active");
        }

        static void ProviderClaimRelease()
        {
            Lines.Add($"{Tag} -- ProviderClaimRelease");
            VerifiedContentCache cache = NewCache("provider");
            byte[] bytes = Utf8("provider-bundle-bytes");
            string sha = Sha256Hex(bytes);
            long length = bytes.Length;
            cache.PutBytes(sha, length, bytes);
            var provider = new VerifiedAssetBundleProvider(cache);

            VerifiedBundleHandle handle = provider.ProvideBundle(sha, length);
            Check(handle.Ok && cache.ReferenceCount(sha) == 1, "provider 命中已验证缓存并 Claim（active=1）");
            var during = cache.CleanupForPlan(new[] { Sha256Hex(Utf8("other")) });
            Check(during.Performed && during.SkippedActiveCount == 1 && cache.Contains(sha),
                "持有引用时清理跳过 active（P0-7：文件锁不保护）");
            provider.ReleaseBundle(handle);
            Check(!handle.IsClaimActive && cache.ReferenceCount(sha) == 0, "Release 注销引用");

            VerifiedBundleHandle missing = provider.ProvideBundle(Sha256Hex(Utf8("missing")), 7);
            Check(!missing.Ok && missing.Failure == VerifiedCacheFailure.Missing, "未命中 fail closed（不下载/不退回默认 provider）");
            Check(!provider.ProvideBundle("not-a-sha", 1).Ok, "非法 sha：失败而不是抛给 Addressables");
        }

        // ---------------------------------------------------------------- DownloadOnly 后正常装载（M1 回归）

        static async UniTaskVoid RunProviderLoadAsync()
        {
            LoadLines.Clear();
            _loadPass = 0;
            _loadFail = 0;
            _loadSkipped = false;
            string loadRoot = Path.Combine(Path.GetTempPath(), "JunoFramework-ContentProtection", "provider-load-" + Guid.NewGuid().ToString("N"));
            ResourceManager manager = null;
            try
            {
                Directory.CreateDirectory(loadRoot);
                LoadLines.Add($"{Tag} INFO: unloaded stale test bundles at start: {UnloadLoadedBundles()}");
                string source = FindBundleFixture(out string fixtureNote);
                if (source == null)
                {
                    _loadSkipped = true;
                    LoadLines.Add($"{Tag} SKIPPED: 没有真实 bundle 夹具，跳过 DownloadOnly 与正常装载用例{fixtureNote}");
                    return;
                }
                CheckLoad(source != null, "找到真实 bundle 夹具" + fixtureNote);

                string fixture = KeepFixtureCopy(source);
                byte[] bytes = File.ReadAllBytes(fixture);
                long length = bytes.Length;
                string sha = Sha256Hex(bytes);
                LoadLines.Add($"{Tag} INFO: fixture={fixture} bytes={length} sha256={sha}");

                var cache = new VerifiedContentCache(loadRoot);
                VerifiedCacheResult put = cache.PutFile(sha, length, fixture);
                CheckLoad(put.Ok, "真实 bundle 写入已验证缓存（" + put + "）");

                byte[] indexBytes = BuildProviderLoadIndex(Path.GetFileName(fixture), sha, length);
                bool parsed = ContentIndex.TryParse(indexBytes, out ContentIndex index, out string indexError);
                CheckLoad(parsed, "单 bundle 运行时索引可解析" + (indexError != null ? "：" + indexError : ""));
                if (!parsed) return;
                VerifiedContentRuntime.SetVerified(index, Sha256Hex(indexBytes), "http://test.invalid/");

                string url = "http://test.invalid/" + Path.GetFileName(fixture);
                var provider = new VerifiedAssetBundleProvider(cache);
                var inner = new ResourceLocationBase("provider-load", url, typeof(VerifiedAssetBundleProvider).FullName,
                    typeof(IAssetBundleResource));
                IResourceLocation downloadOnly = CreateDownloadOnlyLocation(inner);

                manager = new ResourceManager();
                manager.ResourceProviders.Add(provider);

                // M1 根因：不是 AssetBundleProvider 时 Addressables 用 LocationCacheKey（wrapper 与内层相等）；
                // 继承后必须用 IdCacheKey（location 运行时类型区分）。
                object normalKey = CreateCacheKey(provider, manager, inner);
                object downloadKey = CreateCacheKey(provider, manager, downloadOnly);
                CheckLoad(!Equals(normalKey, downloadKey), "M1：DownloadOnly 与正常装载的 Addressables 操作缓存键不同");
                CheckLoad(!string.Equals(InflightKey(inner), InflightKey(downloadOnly), StringComparison.Ordinal),
                    "M1：provider 在途键按 location 运行时类型区分");

                AsyncOperationHandle<IAssetBundleResource> download = manager.ProvideResource<IAssetBundleResource>(downloadOnly);
                await WaitHandle(manager, download);
                CheckLoad(download.Status == AsyncOperationStatus.Succeeded &&
                          download.Result is VerifiedBundleResource downloadResult && downloadResult.Bundle == null,
                    "DownloadOnly 完成：校验并缓存、不装载（Bundle=null）");
                CheckLoad(cache.ReferenceCount(sha) == 0, "DownloadOnly 不持有 active 引用");

                // 保持 DownloadOnly 句柄不释放，直接对同一 bundle 正常 Provide：旧实现会命中空的 DownloadOnly 操作。
                AsyncOperationHandle<IAssetBundleResource> load = manager.ProvideResource<IAssetBundleResource>(inner);
                // 旧实现的第二条分支：下载组 Release 按同一 location 键取消刚启动的正常操作。
                download.Release();
                await WaitHandle(manager, load);
                CheckLoad(load.Status == AsyncOperationStatus.Succeeded &&
                          load.Result is VerifiedBundleResource loadedResult && loadedResult.Bundle != null,
                    "DownloadOnly 之后同一 location 正常装载成功（真实 AssetBundle）");
                CheckLoad(cache.ReferenceCount(sha) == 1, "正常装载持有一次 active 引用");

                AsyncOperationHandle<IAssetBundleResource> downloadAgain = manager.ProvideResource<IAssetBundleResource>(downloadOnly);
                await WaitHandle(manager, downloadAgain);
                AsyncOperationHandle<IAssetBundleResource> loadAgain = manager.ProvideResource<IAssetBundleResource>(inner);
                await WaitHandle(manager, loadAgain);
                CheckLoad(downloadAgain.Status == AsyncOperationStatus.Succeeded && loadAgain.Status == AsyncOperationStatus.Succeeded &&
                          loadAgain.Result is VerifiedBundleResource againResult && againResult.Bundle != null,
                    "重复 DownloadOnly + 正常装载仍成功");
                downloadAgain.Release();

                AssetBundle heldBundle = ((VerifiedBundleResource)loadAgain.Result).Bundle;
                CheckLoad(heldBundle != null, "持有句柄期间 bundle 可用");
                loadAgain.Release();
                load.Release();
                CheckLoad(cache.ReferenceCount(sha) == 0, "Release 全部句柄后 active 引用归零");
                CheckLoad(heldBundle == null, "bundle 已卸载（Release 后引用失效）");

                AsyncOperationHandle<IAssetBundleResource> reload = manager.ProvideResource<IAssetBundleResource>(inner);
                await WaitHandle(manager, reload);
                CheckLoad(reload.Status == AsyncOperationStatus.Succeeded &&
                          reload.Result is VerifiedBundleResource reloaded && reloaded.Bundle != null,
                    "Release 之后重新正常装载成功（缓存命中、重新 Claim）");
                reload.Release();
                CheckLoad(cache.ReferenceCount(sha) == 0, "最后一次 Release 后 active 引用归零");
            }
            catch (Exception e)
            {
                CheckLoad(false, "provider 装载测试抛异常：" + e);
            }
            finally
            {
                if (manager != null)
                {
                    try { manager.Dispose(); } catch (Exception) { }
                }
                VerifiedContentRuntime.Reset();
                try
                {
                    if (Directory.Exists(loadRoot)) Directory.Delete(loadRoot, true);
                    LoadLines.Add($"{Tag} INFO: load temp root deleted after the run");
                }
                catch (Exception e)
                {
                    LoadLines.Add($"{Tag} INFO: load temp root cleanup failed: {e.Message}");
                }

                string summary = _loadSkipped
                    ? $"{Tag} SKIPPED: 缺少真实 bundle 夹具（{_loadPass} PASS, {_loadFail} FAIL）"
                    : $"{Tag} {(_loadFail == 0 ? "ALL OK" : "HAS FAILURES")}: {_loadPass} PASS, {_loadFail} FAIL";
                LoadLines.Add(summary);
                if (_loadSkipped || _loadFail == 0) Debug.Log(summary);
                else Debug.LogError(summary);
                try
                {
                    Directory.CreateDirectory(EvidenceFolder);
                    File.WriteAllText(Path.Combine(EvidenceFolder, "provider-load-test.log"),
                        string.Join("\n", LoadLines) + "\n", new UTF8Encoding(false));
                }
                catch (Exception e)
                {
                    Debug.LogError($"{Tag} FAIL: writing provider-load-test.log failed: {e.Message}");
                }
                ProviderLoadSummary = summary;
                ProviderLoadRunning = false;
            }
        }

        static void CheckLoad(bool ok, string message)
        {
            LoadLines.Add((ok ? "PASS " : "FAIL ") + message);
            if (ok) _loadPass++;
            else _loadFail++;
        }

        /// <summary>测试开始前卸掉上一次中断的测试运行留下的 bundle（Edit 模式没有 Play 退出清理）。</summary>
        static string UnloadLoadedBundles()
        {
            var names = new List<string>();
            foreach (AssetBundle bundle in AssetBundle.GetAllLoadedAssetBundles())
            {
                if (bundle == null) continue;
                names.Add(bundle.name);
                bundle.Unload(true);
            }
            return names.Count == 0 ? "none" : string.Join(",", names);
        }

        /// <summary>
        /// Edit 模式没有 Play 的 MonoBehaviour 更新，ResourceManager 的延迟完成回调需要手动 Update；
        /// 每帧驱动一次，让 ProviderOperation 的 Complete 真正落到句柄上。
        /// </summary>
        static async UniTask WaitHandle(ResourceManager manager, AsyncOperationHandle handle)
        {
            MethodInfo update = typeof(ResourceManager).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic);
            if (update == null) throw new MissingMethodException("ResourceManager.Update");
            int guard = 0;
            while (!handle.IsDone)
            {
                update.Invoke(manager, new object[] { 0.016f });
                if (++guard > 100000) throw new TimeoutException("ResourceManager handle did not complete.");
                await UniTask.Yield();
            }
        }

        /// <summary>真实 bundle 夹具：看 TestOutput/verified-provider-cache/fixture/provider-load.bundle；没有就明示跳过真实 bundle 装载用例。</summary>
        static string FindBundleFixture(out string note)
        {
            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string fixture = Path.Combine(projectRoot, "TestOutput", "verified-provider-cache", "fixture", "provider-load.bundle");
            if (File.Exists(fixture))
            {
                note = "（TestOutput 固定副本）";
                return fixture;
            }
            note = "（没有 TestOutput/verified-provider-cache/fixture/provider-load.bundle；把发布构建里的任意 .bundle 放到这里再跑真实装载用例）";
            return null;
        }

        static string KeepFixtureCopy(string source)
        {
            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string fixture = Path.Combine(projectRoot, "TestOutput", "verified-provider-cache", "fixture", "provider-load.bundle");
            if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(fixture), StringComparison.OrdinalIgnoreCase))
                return fixture;
            Directory.CreateDirectory(Path.GetDirectoryName(fixture) ?? projectRoot);
            File.Copy(source, fixture, true);
            return fixture;
        }

        static object CreateCacheKey(IResourceProvider provider, ResourceManager manager, IResourceLocation location)
        {
            if (provider is AssetBundleProvider bundleProvider)
            {
                MethodInfo method = typeof(AssetBundleProvider).GetMethod("CreateCacheKeyForLocation",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                if (method == null) throw new MissingMethodException("AssetBundleProvider.CreateCacheKeyForLocation");
                return method.Invoke(bundleProvider, new object[] { manager, location, typeof(IAssetBundleResource) });
            }
            // 不是 AssetBundleProvider 时 ResourceManager 用 LocationCacheKey（只比 InternalId/ProviderId/ResourceType）。
            Type locationKey = typeof(AssetBundleProvider).Assembly.GetType(
                "UnityEngine.ResourceManagement.Util.LocationCacheKey", true);
            ConstructorInfo ctor = locationKey.GetConstructor(new[] { typeof(IResourceLocation), typeof(Type) });
            if (ctor == null) throw new MissingMethodException("LocationCacheKey(IResourceLocation, Type)");
            return ctor.Invoke(new object[] { location, typeof(IAssetBundleResource) });
        }

        static string InflightKey(IResourceLocation location)
        {
            MethodInfo method = typeof(VerifiedAssetBundleProvider).GetMethod("InflightKey",
                BindingFlags.Static | BindingFlags.NonPublic);
            if (method == null) throw new MissingMethodException("VerifiedAssetBundleProvider.InflightKey");
            return (string)method.Invoke(null, new object[] { location });
        }

        static IResourceLocation CreateDownloadOnlyLocation(IResourceLocation inner)
        {
            Type type = typeof(AssetBundleProvider).Assembly.GetType(
                "UnityEngine.ResourceManagement.ResourceProviders.DownloadOnlyLocation", true);
            ConstructorInfo ctor = type.GetConstructor(new[] { typeof(IResourceLocation) });
            if (ctor == null) throw new MissingMethodException("DownloadOnlyLocation(IResourceLocation)");
            return (IResourceLocation)ctor.Invoke(new object[] { inner });
        }

        static byte[] BuildProviderLoadIndex(string bundleFile, string bundleSha, long bundleBytes)
        {
            var files = new SortedDictionary<string, (string Kind, string Sha, long Bytes)>(StringComparer.Ordinal)
            {
                [bundleFile] = ("bundle", bundleSha, bundleBytes),
                ["app_version.json"] = ("version", Sha256Hex(Utf8("ver")), 3),
                ["catalog_test.json"] = ("catalog", Sha256Hex(Utf8("cat")), 3),
                ["patch_manifest.json"] = ("manifest", Sha256Hex(Utf8("man")), 3),
            };
            var list = new StringBuilder();
            bool first = true;
            foreach (KeyValuePair<string, (string Kind, string Sha, long Bytes)> pair in files)
            {
                if (!first) list.Append(",\n");
                first = false;
                list.Append("    {\"file\":\"").Append(pair.Key).Append("\",\"kind\":\"").Append(pair.Value.Kind)
                    .Append("\",\"bytes\":").Append(pair.Value.Bytes).Append(",\"sha256\":\"")
                    .Append(pair.Value.Sha).Append("\"}");
            }
            string Ref(string name)
            {
                var value = files[name];
                return "{\"file\":\"" + name + "\",\"bytes\":" + value.Bytes + ",\"sha256\":\"" + value.Sha + "\"}";
            }
            string json =
                "{\n" +
                "  \"schemaVersion\": 1,\n" +
                "  \"algorithm\": \"" + ContentSigningContract.Algorithm + "\",\n" +
                "  \"product\": \"" + Product + "\",\n" +
                "  \"channel\": \"" + Product + "\",\n" +
                "  \"platform\": \"" + Platform + "\",\n" +
                "  \"distribution\": \"" + Distribution + "\",\n" +
                "  \"installBaseline\": \"" + InstallBaseline + "\",\n" +
                "  \"contentGeneration\": 1,\n" +
                "  \"sequence\": 1,\n" +
                "  \"keyId\": \"" + KeyId + "\",\n" +
                "  \"minimumLoaderVersion\": \"" + InstallBaseline + "\",\n" +
                "  \"catalog\": " + Ref("catalog_test.json") + ",\n" +
                "  \"catalogHash\": \"" + CatalogHash + "\",\n" +
                "  \"appVersion\": " + Ref("app_version.json") + ",\n" +
                "  \"patchManifest\": " + Ref("patch_manifest.json") + ",\n" +
                "  \"files\": [\n" + list + "\n  ]\n" +
                "}\n";
            return Utf8(json);
        }

        // ---------------------------------------------------------------- helpers

        static VerifiedContentCache NewCache(string name)
        {
            string root = Path.Combine(_tempRoot, "cache-" + name);
            Directory.CreateDirectory(root);
            return new VerifiedContentCache(root);
        }

        static byte[] BuildIndex(RSACryptoServiceProvider rsa, long sequence)
        {
            var files = new List<(string File, string Kind, byte[] Bytes)>
            {
                ("app_version.json", "version", Utf8("version-" + sequence)),
                ("bundle_a.bundle", "bundle", Utf8("bundle-a-" + sequence)),
                ("catalog_0.1.0.json", "catalog", Utf8("catalog-" + sequence)),
                ("code_patch.bundle", "code", Utf8("code-" + sequence)),
                ("metadata_a.dat", "metadata", Utf8("metadata-" + sequence)),
                ("patch_manifest.json", "manifest", Utf8("manifest-" + sequence)),
            };
            files.Sort((a, b) => string.CompareOrdinal(a.File, b.File));
            string Ref(string file, out byte[] bytes)
            {
                var entry = files.First(f => f.File == file);
                bytes = entry.Bytes;
                return "{\"file\":\"" + file + "\",\"bytes\":" + entry.Bytes.Length + ",\"sha256\":\"" +
                       Sha256Hex(entry.Bytes) + "\"}";
            }
            string catalogRef = Ref("catalog_0.1.0.json", out _);
            string appRef = Ref("app_version.json", out _);
            string manifestRef = Ref("patch_manifest.json", out _);
            var list = new StringBuilder();
            for (int i = 0; i < files.Count; i++)
            {
                if (i > 0) list.Append(",\n");
                list.Append("    {\"file\":\"").Append(files[i].File).Append("\",\"kind\":\"").Append(files[i].Kind)
                    .Append("\",\"bytes\":").Append(files[i].Bytes.Length).Append(",\"sha256\":\"")
                    .Append(Sha256Hex(files[i].Bytes)).Append("\"}");
            }
            string json =
                "{\n" +
                "  \"schemaVersion\": 1,\n" +
                "  \"algorithm\": \"" + ContentSigningContract.Algorithm + "\",\n" +
                "  \"product\": \"" + Product + "\",\n" +
                "  \"channel\": \"" + Product + "\",\n" +
                "  \"platform\": \"" + Platform + "\",\n" +
                "  \"distribution\": \"" + Distribution + "\",\n" +
                "  \"installBaseline\": \"" + InstallBaseline + "\",\n" +
                "  \"contentGeneration\": 0,\n" +
                "  \"sequence\": " + sequence + ",\n" +
                "  \"keyId\": \"" + KeyId + "\",\n" +
                "  \"minimumLoaderVersion\": \"" + InstallBaseline + "\",\n" +
                "  \"catalog\": " + catalogRef + ",\n" +
                "  \"catalogHash\": \"" + CatalogHash + "\",\n" +
                "  \"appVersion\": " + appRef + ",\n" +
                "  \"patchManifest\": " + manifestRef + ",\n" +
                "  \"files\": [\n" + list + "\n  ]\n" +
                "}\n";
            return Utf8(json);
        }

        static byte[] Utf8(string text) => new UTF8Encoding(false).GetBytes(text);

        static string Sha256Hex(byte[] bytes)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes);
                var builder = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) builder.Append(b.ToString("x2"));
                return builder.ToString();
            }
        }

        static void Check(bool ok, string message)
        {
            Lines.Add((ok ? "PASS " : "FAIL ") + message);
            if (ok) _pass++;
            else _fail++;
        }
    }
}
