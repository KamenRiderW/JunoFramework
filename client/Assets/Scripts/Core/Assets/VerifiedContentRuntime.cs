using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Core.Assets.Signing;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.ResourceLocations;
using UnityEngine.ResourceManagement.ResourceProviders;

namespace JunoFramework.Core.Assets
{
    /// <summary>location 的类别：内置/安装包 pass-through、远程 verified、无法判断。</summary>
    public enum VerifiedLocationKind
    {
        /// <summary>
        /// 本构建的内置/安装包内容：原始 RuntimePath 标记、展开后的 RuntimePath、本构建的 StreamingAssets 根
        /// （WebGL 是本页面 StreamingAssets 的 http URL）、jar:、file:；由 OS/商店的安装包签名覆盖，不查签名索引。
        /// 远程 http(s) 即使 URL 里含 `/StreamingAssets/` 也不属于这一类。
        /// </summary>
        Builtin,

        /// <summary>http(s) 远程内容；必须有签名索引 files[] 的 bytes/SHA 条目。</summary>
        Remote,

        /// <summary>既不是已知内置前缀也不是 http(s)：fail closed，不猜。</summary>
        Unknown,
    }

    /// <summary>
    /// 运行时已验证内容状态。
    /// 签名源验证通过后把 <see cref="ContentIndex"/> 交给 bundle provider；
    /// provider 只按这份索引的 files[] 找远程 bundle 的 bytes/SHA，没有索引就 fail closed（Editor 的开发例外除外）。
    /// 同时保存内置公钥（用于读取持久化的已验证索引做清理计划）和"缓存已验证"的内存 stamp（下载大小查询不重复整文件哈希）。
    /// 仅限主线程；`SubsystemRegistration` 清空静态状态，避免连续 Play/域重载留下上一次的结果。
    /// </summary>
    public static class VerifiedContentRuntime
    {
        /// <summary>Addressables 在 catalog 里保存内置路径的原始标记；展开前就能认出内置 location。</summary>
        public const string RuntimePathToken = "{UnityEngine.AddressableAssets.Addressables.RuntimePath}";

        static ContentIndex _index;
        static string _indexSha256;
        static string _contentDirectoryUrl;
        static ContentIndex _stagedIndex;
        static string _stagedIndexSha256;
        static string _stagedContentDirectoryUrl;
        static ContentPublicKey _publicKey;
        static string[] _pendingHashes = Array.Empty<string>();
        static readonly Dictionary<string, long> VerifiedStamps = new Dictionary<string, long>(StringComparer.Ordinal);

        /// <summary>
        /// 当前活动（已验证）的签名索引：进程启动时按持久化 active 恢复，或者上一次成功激活的索引。
        /// 没有验证过（Editor/离线/开发例外）时为 null。**暂存新内容不得替换它**，只有激活成功后才切换。
        /// </summary>
        public static ContentIndex Index => _index;

        /// <summary>当前活动签名索引精确字节的 SHA-256（guard 的 payloadHash 同一份值）。</summary>
        public static string IndexSha256 => _indexSha256;

        /// <summary>签名内容的根地址（`.../&lt;product&gt;/&lt;platform&gt;/`）；只用于日志/证据。</summary>
        public static string ContentDirectoryUrl => _contentDirectoryUrl;

        /// <summary>
        /// 正在暂存、还没激活的签名索引（失败回退）：patch 下载按它找新 bundle，
        /// 但活动目录仍由 <see cref="Index"/> 决定；中止/回退时直接丢掉，活动索引不变。
        /// </summary>
        public static ContentIndex StagedIndex => _stagedIndex;

        /// <summary>暂存索引精确字节的 SHA-256；没有暂存时为 null。</summary>
        public static string StagedIndexSha256 => _stagedIndexSha256;

        /// <summary>写 pending 时用的目标内容索引：正在暂存就取暂存索引，否则取活动索引。</summary>
        public static ContentIndex PendingIndex => _stagedIndex ?? _index;

        /// <summary>构建时注入的公钥；用于验证持久化的已验证索引。Editor/无签名构建为 null。</summary>
        public static ContentPublicKey PublicKey => _publicKey;

        /// <summary>
        /// Core 层证据日志开关（只改日志级别，不改变验签/缓存行为）：ReleaseLocal 过滤 Info，native 用
        /// `-contentSigningDiag`、WebGL 用网址参数 `?contentSigningDiag=1` 打开后，provider 的验证/去重证据行用 Warn 保留。
        /// 由 Game 层的 `SignedContentSource.ApplyCommandLineEvidenceFlag` 设置（Game 层引用 Core）。
        /// </summary>
        public static bool EvidenceLogging { get; set; }

        /// <summary>Core 层证据行：开关打开时用 Warn（ReleaseLocal 保留），否则走普通 Info。</summary>
        public static void LogEvidence(string message)
        {
            if (EvidenceLogging) GameLog.Warn(message);
            else GameLog.Info(message);
        }

        /// <summary>这次启动是否有可用的已验证签名索引（活动或暂存；provider 可以服务远程内容）。</summary>
        public static bool HasVerifiedIndex => _index != null || _stagedIndex != null;

        /// <summary>guard 里 pending 内容引用的缓存 sha（显式清缓存要跳过 pending；没有 pending 时为空）。</summary>
        public static IReadOnlyList<string> PendingCacheHashes => _pendingHashes;

        /// <summary>写 pending 时由热更流程调用：这次尝试的内容索引里的全部文件 sha。</summary>
        public static void SetPendingHashes(IEnumerable<string> hashes)
        {
            var list = new List<string>();
            if (hashes != null)
                foreach (string hash in hashes)
                    if (!string.IsNullOrEmpty(hash)) list.Add(hash);
            _pendingHashes = list.ToArray();
        }

        /// <summary>pending 被清除/验证通过/重置时调用。</summary>
        public static void ClearPendingHashes() => _pendingHashes = Array.Empty<string>();

        /// <summary>签名源验证/绑定/高水位通过后调用（只保存已验证的索引对象，不 fetch/不解析）。</summary>
        public static void SetVerified(ContentIndex index, string indexSha256, string contentDirectoryUrl)
        {
            _index = index;
            _indexSha256 = indexSha256;
            _contentDirectoryUrl = contentDirectoryUrl;
            _stagedIndex = null;
            _stagedIndexSha256 = null;
            _stagedContentDirectoryUrl = null;
            VerifiedStamps.Clear();
        }

        /// <summary>
        /// 签名源暂存新内容时调用：暂存索引只用于下载/校验新补丁，不替换活动索引；
        /// 激活成功后调用 <see cref="PromoteStagedVerified"/>，失败/回退时调用 <see cref="AbortStagedVerified"/>。
        /// </summary>
        public static void StageVerified(ContentIndex index, string indexSha256, string contentDirectoryUrl)
        {
            _stagedIndex = index;
            _stagedIndexSha256 = indexSha256;
            _stagedContentDirectoryUrl = contentDirectoryUrl;
        }

        /// <summary>激活成功：暂存索引成为活动索引（provider 从这一刻起按新索引服务）。返回是否有可提升的暂存索引。</summary>
        public static bool PromoteStagedVerified()
        {
            if (_stagedIndex == null) return false;
            _index = _stagedIndex;
            _indexSha256 = _stagedIndexSha256;
            _contentDirectoryUrl = _stagedContentDirectoryUrl;
            _stagedIndex = null;
            _stagedIndexSha256 = null;
            _stagedContentDirectoryUrl = null;
            VerifiedStamps.Clear();
            return true;
        }

        /// <summary>中止暂存/回退旧版本：丢掉暂存索引，活动索引和它的 locator 不变。返回是否丢掉了一份暂存索引。</summary>
        public static bool AbortStagedVerified()
        {
            if (_stagedIndex == null) return false;
            _stagedIndex = null;
            _stagedIndexSha256 = null;
            _stagedContentDirectoryUrl = null;
            return true;
        }

        /// <summary>构建身份加载后调用；允许清理计划验证持久化的当前/上一版索引。</summary>
        public static void ConfigureSigning(ContentPublicKey publicKey) => _publicKey = publicKey;

        /// <summary>清空（SubsystemRegistration/测试）：不留下一次运行的索引、公钥或缓存 stamp。</summary>
        public static void Reset()
        {
            _index = null;
            _indexSha256 = null;
            _contentDirectoryUrl = null;
            _stagedIndex = null;
            _stagedIndexSha256 = null;
            _stagedContentDirectoryUrl = null;
            _publicKey = null;
            _pendingHashes = Array.Empty<string>();
            VerifiedStamps.Clear();
        }

        /// <summary>按签名索引找远程文件（文件名精确匹配；索引里的相对路径有子目录时按末尾段匹配）。</summary>
        public static bool TryGetFile(string fileName, out ContentFileRef entry)
        {
            if (TryGetFile(_index, fileName, out entry)) return true;
            return TryGetFile(_stagedIndex, fileName, out entry);
        }

        static bool TryGetFile(ContentIndex index, string fileName, out ContentFileRef entry)
        {
            entry = null;
            if (string.IsNullOrEmpty(fileName) || index == null) return false;
            if (index.TryGetFile(fileName, out entry) && entry != null) return true;
            string suffix = "/" + fileName;
            foreach (ContentFileRef file in index.Files)
            {
                if (file.File.EndsWith(suffix, StringComparison.Ordinal))
                {
                    entry = file;
                    return true;
                }
            }
            return false;
        }

        /// <summary>bundle location 对应的索引条目；只接受 kind=bundle 或 code。</summary>
        public static bool TryGetBundle(string fileName, out ContentFileRef entry)
        {
            if (!TryGetFile(fileName, out entry)) return false;
            if (entry.Kind == ContentFileKind.Bundle || entry.Kind == ContentFileKind.Code) return true;
            entry = null;
            return false;
        }

        /// <summary>从 location 的内部地址取 bundle 文件名（URL 用绝对路径；本地路径取最后一段）。</summary>
        public static string BundleFileName(IResourceLocation location, string transformedInternalId)
        {
            string name = FileNameFromPath(transformedInternalId);
            if (!string.IsNullOrEmpty(name)) return name;
            var options = location?.Data as AssetBundleRequestOptions;
            if (options != null && !string.IsNullOrEmpty(options.BundleName))
            {
                string bundle = options.BundleName.EndsWith(".bundle", StringComparison.OrdinalIgnoreCase)
                    ? options.BundleName
                    : options.BundleName + ".bundle";
                return bundle;
            }
            return null;
        }

        /// <summary>
        /// location 分类：只有**本构建**的内置前缀才算 Builtin——原始 `{Addressables.RuntimePath}` 标记、
        /// 展开后的 `Addressables.RuntimePath`、本构建的 StreamingAssets 根（WebGL 是本页面 StreamingAssets 的 http URL，
        /// Android 是 `jar:...!/assets`）、jar:、file:。所有前缀都按目录边界匹配，不做 URL 中间子串匹配：
        /// 任意其它 http(s)（即使路径里含 `/StreamingAssets/`）都是 Remote，必须有签名索引；其余 Unknown（fail closed）。
        /// </summary>
        public static VerifiedLocationKind ClassifyLocation(string rawInternalId, string transformedInternalId) =>
            ClassifyLocation(rawInternalId, transformedInternalId, GetStreamingAssetsRoot());

        /// <summary>
        /// 同上；<paramref name="streamingAssetsRoot"/> 显式给出本构建的 StreamingAssets 根（测试/构建检查可传，
        /// 运行时传 null 则取 `Application.streamingAssetsPath`）。只接受该根下的路径，防止把名字里带
        /// `StreamingAssets` 的远程 URL 当内置内容放行。
        /// </summary>
        public static VerifiedLocationKind ClassifyLocation(string rawInternalId, string transformedInternalId, string streamingAssetsRoot)
        {
            string raw = rawInternalId ?? "";
            string transformed = string.IsNullOrEmpty(transformedInternalId) ? raw : transformedInternalId;
            if (IsUnderPrefix(raw, RuntimePathToken) || IsUnderPrefix(transformed, RuntimePathToken))
                return VerifiedLocationKind.Builtin;

            string runtimePath = GetRuntimePath();
            if (!string.IsNullOrEmpty(runtimePath) &&
                (IsUnderPrefix(raw, runtimePath) || IsUnderPrefix(transformed, runtimePath)))
                return VerifiedLocationKind.Builtin;

            // WebGL 的内置 location 展开成 http(s) URL；只有本构建 StreamingAssets 根下的 URL 才是安装包内容。
            if (!string.IsNullOrEmpty(streamingAssetsRoot) &&
                (IsUnderPrefix(raw, streamingAssetsRoot) || IsUnderPrefix(transformed, streamingAssetsRoot)))
                return VerifiedLocationKind.Builtin;

            // 相对 `StreamingAssets/` 前缀没有 scheme，不可能是远程 URL（真正的远程必须 http(s)）。
            if (IsUnderPrefix(raw, "StreamingAssets") || IsUnderPrefix(transformed, "StreamingAssets"))
                return VerifiedLocationKind.Builtin;
            if (HasLocalScheme(raw) || HasLocalScheme(transformed))
                return VerifiedLocationKind.Builtin;
            if (IsHttp(raw) || IsHttp(transformed)) return VerifiedLocationKind.Remote;
            return VerifiedLocationKind.Unknown;
        }

        static string GetRuntimePath()
        {
            try
            {
                return Addressables.RuntimePath;
            }
            catch (Exception)
            {
                // 还没初始化时（只可能出现在错误调用路径）按前缀判断。
                return null;
            }
        }

        static string GetStreamingAssetsRoot()
        {
            try
            {
                return Application.streamingAssetsPath;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// 按目录边界判断前缀：相等，或前缀后面紧跟 `/`/`\`；不做 URL 中间子串匹配。
        /// 前缀允许带尾部分隔符（部分平台上 `Application.streamingAssetsPath` 以 `/` 结尾）。
        /// </summary>
        static bool IsUnderPrefix(string value, string prefix)
        {
            if (string.IsNullOrEmpty(value) || string.IsNullOrEmpty(prefix)) return false;
            prefix = prefix.TrimEnd('/', '\\');
            if (prefix.Length == 0) return false;
            if (!value.StartsWith(prefix, StringComparison.Ordinal)) return false;
            if (value.Length == prefix.Length) return true;
            char next = value[prefix.Length];
            return next == '/' || next == '\\';
        }

        static bool HasLocalScheme(string value) =>
            value.StartsWith("jar:", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("file:", StringComparison.OrdinalIgnoreCase);

        static bool IsHttp(string value) =>
            value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

        /// <summary>文件名（去掉查询串/片段）；URL 用转义后的绝对路径的最后一段。</summary>
        public static string FileNameFromPath(string value)
        {
            if (string.IsNullOrEmpty(value)) return null;
            string path = value;
            int end = path.Length;
            int query = path.IndexOf('?');
            int fragment = path.IndexOf('#');
            if (query >= 0 && (fragment < 0 || query < fragment)) end = query;
            else if (fragment >= 0) end = fragment;
            path = path.Substring(0, end);
            if (Uri.TryCreate(path, UriKind.Absolute, out Uri uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                path = Uri.UnescapeDataString(uri.AbsolutePath);
            int slash = path.LastIndexOfAny(new[] { '/', '\\' });
            return slash >= 0 ? path.Substring(slash + 1) : path;
        }

        /// <summary>
        /// 已验证缓存里是否已有这个文件（长度 + SHA-256 与索引一致），跨帧增量校验版：没有 stamp 时每帧只读一块，
        /// 校验期间 Loading/主界面继续走帧；完整 SHA-256 仍然算，不跳过。取消时抛出，不删除缓存文件。
        /// 命中时记 stamp，下次大小查询不再整文件重算；文件长度/写入时间变了就重新校验。
        /// </summary>
        public static async UniTask<bool> IsCachedAndVerifiedAsync(VerifiedContentCache cache, string sha256, long expectedBytes,
            Action<float> onProgress = null, CancellationToken ct = default, VerifiedContentCache.VerificationBatch batch = null)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            // WebGL 不建持久已验证 store，下载大小总是估算全量；provider 在内存里分块校验下载内容。
            await UniTask.CompletedTask;
            return false;
#else
            if (cache == null || string.IsNullOrEmpty(sha256) || expectedBytes < 0) return false;
            string path = cache.CommittedPath(sha256);
            if (!File.Exists(path)) return false;
            long stamp;
            try
            {
                var info = new FileInfo(path);
                if (info.Length != expectedBytes)
                {
                    VerifiedStamps.Remove(sha256);
                    return false;
                }
                stamp = info.Length ^ info.LastWriteTimeUtc.Ticks;
            }
            catch (Exception)
            {
                return false;
            }
            if (VerifiedStamps.TryGetValue(sha256, out long known) && known == stamp) return true;
            VerifiedCacheResult result = await cache.GetAsync(sha256, expectedBytes, onProgress, ct, batch);
            if (!result.Ok)
            {
                VerifiedStamps.Remove(sha256);
                return false;
            }
            try
            {
                var info = new FileInfo(path);
                VerifiedStamps[sha256] = info.Length ^ info.LastWriteTimeUtc.Ticks;
            }
            catch (Exception)
            {
                // 文件刚被删/改：这次当作已验证，下一次调用会重新查。
            }
            return true;
#endif
        }

        /// <summary>缓存文件被删除/替换后清掉 memo（provider 下载提交/清理后调用）。</summary>
        public static void InvalidateCachedStamp(string sha256)
        {
            if (!string.IsNullOrEmpty(sha256)) VerifiedStamps.Remove(sha256);
        }

        /// <summary>provider 刚校验/装载过这个文件：记下长度+写入时间的 stamp，后续大小查询不重复整文件哈希。</summary>
        public static void MarkCachedVerified(VerifiedContentCache cache, string sha256)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            return; // 没有持久缓存：下载/装载的内存校验不记文件 stamp。
#else
            if (cache == null || string.IsNullOrEmpty(sha256)) return;
            try
            {
                string path = cache.CommittedPath(sha256);
                if (!File.Exists(path)) return;
                var info = new FileInfo(path);
                VerifiedStamps[sha256] = info.Length ^ info.LastWriteTimeUtc.Ticks;
            }
            catch (Exception)
            {
            }
#endif
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad() => Reset();
    }

    /// <summary>一份持久化的已验证签名索引（active 或 previous）：原始字节 + detached 签名 + 解析结果。</summary>
    public sealed class VerifiedIndexSnapshot
    {
        public byte[] IndexBytes;
        public byte[] SignatureBytes;
        public string IndexSha256;
        public string CatalogHash;
        public long Sequence;
        public string PayloadHash;
        public ContentIndex Index;

        /// <summary>索引里所有文件的 SHA-256（清理计划用）。</summary>
        public IReadOnlyList<string> Hashes()
        {
            var hashes = new List<string>(Index?.Files.Count ?? 0);
            if (Index == null) return hashes;
            foreach (ContentFileRef file in Index.Files)
                if (!string.IsNullOrEmpty(file.Sha256)) hashes.Add(file.Sha256);
            return hashes;
        }
    }

    /// <summary>
    /// 持久化的已验证签名索引（离线/回滚/清理计划）：`persistentDataPath/JunoFrameworkContent/indexes/{active,previous}/`
    /// 各存 index.json + index.sig + meta.json。只写签名源已经验签通过的原始字节；读取时用内置公钥重新验签+解析，
    /// 校验失败一律当作“没有这一份”，清理计划随之 fail closed。原子换入（旧目录 rename 成 .prev，构造时恢复）。
    /// </summary>
    public sealed class VerifiedContentIndexStore
    {
        public const string FolderName = "indexes";
        public const string ActiveFolderName = "active";
        public const string PreviousFolderName = "previous";
        public const string IndexFileName = "index.json";
        public const string SignatureFileName = "index.sig";
        public const string MetaFileName = "meta.json";
        const string PreviousSuffix = ".prev";

        readonly string _root;

        /// <param name="persistentDataPath">null = Application.persistentDataPath；测试可指定临时目录。</param>
        public VerifiedContentIndexStore(string persistentDataPath = null)
        {
            string root = string.IsNullOrEmpty(persistentDataPath) ? Application.persistentDataPath : persistentDataPath;
            _root = Path.Combine(root, VerifiedContentCache.RootFolderName, FolderName);
        }

        public string RootPath => _root;
        public string ActiveDirectory => Path.Combine(_root, ActiveFolderName);
        public string PreviousDirectory => Path.Combine(_root, PreviousFolderName);

        /// <summary>
        /// 保存一份已验证索引：内容和 active 相同（相同 payloadHash）时只覆盖 active 字节；不同时先把旧 active 换成
        /// previous，再写新 active。失败只返回 false，不影响这次启动（索引仍以内存里的为准）。
        /// </summary>
        public bool SaveVerified(byte[] indexBytes, byte[] signatureBytes, ContentIndex index)
        {
            if (indexBytes == null || indexBytes.Length == 0 || signatureBytes == null || signatureBytes.Length == 0 || index == null)
                return false;
            string sha = Sha256Hex(indexBytes);
            try
            {
                ActiveMeta existing = ReadMeta(ActiveDirectory);
                if (existing != null && string.Equals(existing.payloadHash, sha, StringComparison.Ordinal))
                {
                    WriteFolder(ActiveDirectory, indexBytes, signatureBytes, index, sha);
                    return true;
                }
                if (Directory.Exists(ActiveDirectory) && existing != null)
                    CopyDirectory(ActiveDirectory, PreviousDirectory);
                WriteFolder(ActiveDirectory, indexBytes, signatureBytes, index, sha);
                return true;
            }
            catch (Exception e)
            {
                GameLog.Warn($"[Content] Could not persist the verified content index: {e.Message}");
                return false;
            }
        }

        public bool HasPrevious => Directory.Exists(PreviousDirectory) && File.Exists(Path.Combine(PreviousDirectory, MetaFileName));

        /// <summary>
        /// 启动回退用了 previous（活动 store 因崩溃恢复换回旧 catalog、active 索引已不匹配）时，把 previous 提升为 active，
        /// 让持久化索引与真正在用的活动目录重新一致；下一次激活的 SaveVerified 才能把当前版本正确记成 previous。
        /// 拷贝失败只返回 false（这次启动仍按内存里的 previous 服务旧版本）。
        /// </summary>
        public bool PromotePreviousToActive()
        {
            try
            {
                if (!HasPrevious) return false;
                CopyDirectory(PreviousDirectory, ActiveDirectory);
                return true;
            }
            catch (Exception e)
            {
                GameLog.Warn($"[Content] Could not promote the previous verified index to active: {e.Message}");
                return false;
            }
        }

        /// <summary>读 active 并重新验签/解析；没有/坏/公钥缺失时返回 false（error 说明原因）。</summary>
        public bool TryLoadActive(ContentPublicKey key, out VerifiedIndexSnapshot snapshot, out string error) =>
            TryLoad(ActiveDirectory, "active", key, out snapshot, out error);

        public bool TryLoadPrevious(ContentPublicKey key, out VerifiedIndexSnapshot snapshot, out string error) =>
            TryLoad(PreviousDirectory, "previous", key, out snapshot, out error);

        bool TryLoad(string directory, string what, ContentPublicKey key, out VerifiedIndexSnapshot snapshot, out string error)
        {
            snapshot = null;
            error = null;
            if (key == null)
            {
                error = "no built-in public key; the persisted signed index cannot be re-verified (fail closed)";
                return false;
            }
            try
            {
                string indexPath = Path.Combine(directory, IndexFileName);
                string sigPath = Path.Combine(directory, SignatureFileName);
                ActiveMeta meta = ReadMeta(directory);
                if (meta == null || !File.Exists(indexPath) || !File.Exists(sigPath))
                {
                    error = $"{what}: missing index/signature/meta";
                    return false;
                }
                byte[] bytes = File.ReadAllBytes(indexPath);
                byte[] signature = File.ReadAllBytes(sigPath);
                string sha = Sha256Hex(bytes);
                if (!string.Equals(sha, meta.indexSha256, StringComparison.Ordinal))
                {
                    error = $"{what}: index SHA-256 does not match meta";
                    return false;
                }
                SignatureVerificationResult verified = IndexVerifier.Verify(bytes, signature, key);
                if (!verified.Ok)
                {
                    error = $"{what}: signature rejected ({verified.Failure}: {verified.Detail})";
                    return false;
                }
                if (!ContentIndex.TryParse(bytes, out ContentIndex index, out string parseError))
                {
                    error = $"{what}: index rejected ({parseError})";
                    return false;
                }
                if (!string.Equals(index.KeyId, key.KeyId, StringComparison.Ordinal))
                {
                    error = $"{what}: index keyId '{index.KeyId}' is not the trusted key '{key.KeyId}'";
                    return false;
                }
                if (index.Sequence != meta.sequence || !string.Equals(sha, meta.payloadHash, StringComparison.Ordinal) ||
                    !string.Equals(index.CatalogHash, meta.catalogHash, StringComparison.Ordinal) ||
                    !string.Equals(index.KeyId, meta.keyId, StringComparison.Ordinal))
                {
                    error = $"{what}: meta does not match the verified index";
                    return false;
                }
                snapshot = new VerifiedIndexSnapshot
                {
                    IndexBytes = bytes,
                    SignatureBytes = signature,
                    IndexSha256 = sha,
                    CatalogHash = index.CatalogHash,
                    Sequence = index.Sequence,
                    PayloadHash = sha,
                    Index = index,
                };
                return true;
            }
            catch (Exception e)
            {
                error = $"{what}: {e.Message}";
                return false;
            }
        }

        void WriteFolder(string directory, byte[] indexBytes, byte[] signatureBytes, ContentIndex index, string sha)
        {
            string temp = directory + ".tmp";
            DeleteDirectory(temp);
            DeleteDirectory(directory + PreviousSuffix);
            Directory.CreateDirectory(temp);
            File.WriteAllBytes(Path.Combine(temp, IndexFileName), indexBytes);
            File.WriteAllBytes(Path.Combine(temp, SignatureFileName), signatureBytes);
            var meta = new ActiveMeta
            {
                schema = ActiveMeta.CurrentSchema,
                indexSha256 = sha,
                sequence = index.Sequence,
                payloadHash = sha,
                catalogHash = index.CatalogHash,
                keyId = index.KeyId,
                timeUtc = DateTime.UtcNow.ToString("o"),
            };
            File.WriteAllText(Path.Combine(temp, MetaFileName), JsonUtility.ToJson(meta, true), new UTF8Encoding(false));
            ReplaceDirectory(temp, directory);
        }

        /// <summary>同 HotUpdateCatalogStorage 的可恢复换入：旧目录先 rename 成 .prev，失败时挪回。</summary>
        void ReplaceDirectory(string temp, string target)
        {
            string previous = target + PreviousSuffix;
            string parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            DeleteDirectory(previous);
            if (Directory.Exists(target)) Directory.Move(target, previous);
            try
            {
                Directory.Move(temp, target);
            }
            catch
            {
                if (!Directory.Exists(target) && Directory.Exists(previous))
                {
                    try { Directory.Move(previous, target); }
                    catch (Exception restore) { GameLog.Warn($"[Content] Could not restore {target}: {restore.Message}"); }
                }
                throw;
            }
            DeleteDirectory(previous);
        }

        ActiveMeta ReadMeta(string directory)
        {
            string path = Path.Combine(directory, MetaFileName);
            if (!File.Exists(path)) return null;
            try
            {
                var meta = JsonUtility.FromJson<ActiveMeta>(File.ReadAllText(path));
                if (meta == null || meta.schema != ActiveMeta.CurrentSchema || string.IsNullOrEmpty(meta.indexSha256)) return null;
                return meta;
            }
            catch (Exception)
            {
                return null;
            }
        }

        static void CopyDirectory(string source, string target)
        {
            string temp = target + ".tmp";
            DeleteDirectory(temp);
            Directory.CreateDirectory(temp);
            foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                string relative = file.Substring(source.Length).TrimStart('/', '\\');
                string destination = Path.Combine(temp, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination) ?? temp);
                File.Copy(file, destination, true);
            }
            ReplaceDirectoryStatic(temp, target);
        }

        static void ReplaceDirectoryStatic(string temp, string target)
        {
            string previous = target + PreviousSuffix;
            DeleteDirectory(previous);
            if (Directory.Exists(target)) Directory.Move(target, previous);
            try
            {
                Directory.Move(temp, target);
            }
            catch
            {
                if (!Directory.Exists(target) && Directory.Exists(previous))
                {
                    try { Directory.Move(previous, target); } catch { }
                }
                throw;
            }
            DeleteDirectory(previous);
        }

        static void DeleteDirectory(string path)
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }

        internal static string Sha256Hex(byte[] bytes)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes ?? Array.Empty<byte>());
                var text = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) text.Append(b.ToString("x2"));
                return text.ToString();
            }
        }

        [Serializable]
        sealed class ActiveMeta
        {
            public const int CurrentSchema = 1;

            public int schema = CurrentSchema;
            public string indexSha256;
            public long sequence;
            public string payloadHash;
            public string catalogHash;
            public string keyId;
            public string timeUtc;
        }
    }
}
