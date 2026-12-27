using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Core.Assets.Signing;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.Networking;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.ResourceManagement.ResourceLocations;
using UnityEngine.ResourceManagement.ResourceProviders;

namespace JunoFramework.Core.Assets
{
    /// <summary>
    /// 生产 bundle provider。
    /// 远程 location 只按**已验证签名索引** files[] 的 bytes/SHA 下载、写唯一 `.part`、
    /// 长度+SHA-256 校验后原子提交到内容寻址缓存，装载前再用 <see cref="VerifiedContentCache.Get"/> 校验一次；
    /// 没有签名索引/缺条目/坏字节一律 fail closed，绝不退回 catalog Hash/CRC 或默认 provider。
    /// 内置/安装包 location（原始 RuntimePath 标记、展开后的 RuntimePath、本构建的 StreamingAssets 根、jar:、file:）pass-through
    /// 默认 <see cref="AssetBundleProvider"/>（安装基线由 OS/商店签名覆盖）；远程 http(s) 即使 URL 里含 `/StreamingAssets/`
    /// 也必须有签名索引，不能当内置内容放行。Editor 且没有签名索引时按开发例外
    /// pass-through 并打一次警告；Player 里没有签名索引仍然 fail closed。
    /// 每个打开的 bundle 在缓存里 Claim、Release 时注销（active[]）；DownloadOnly 只下载/校验、不装载。
    /// **必须继承 <see cref="AssetBundleProvider"/>**：Addressables 对不是 AssetBundleProvider 的 provider 用
    /// <c>LocationCacheKey</c>（只比 InternalId/ProviderId/ResourceType），会让 `DownloadOnlyLocation` 包装和同一 bundle 的
    /// 正常装载共用操作缓存/取消键；继承后 Addressables 用 <c>IdCacheKey(location.GetType(), transformedId)</c>，
    /// DownloadOnly 与正常装载是两条独立操作（下载后紧接着装载）。
    /// **一个根目录一个 cache 实例**：默认共享 <see cref="VerifiedContentCache.Shared"/>；测试注入同一个实例。
    /// 仅限主线程。
    /// </summary>
    public sealed class VerifiedAssetBundleProvider : AssetBundleProvider
    {
        const int DefaultTimeoutSeconds = 30;

        readonly VerifiedContentCache _cache;
        readonly AssetBundleProvider _passthrough = new AssetBundleProvider();
        readonly Dictionary<string, VerifiedProvideOperation> _inflight = new Dictionary<string, VerifiedProvideOperation>(StringComparer.Ordinal);

        /// <summary>
        /// WebGL进程内已验证 bundle store：下载到内存、验 SHA/长度、`AssetBundle.LoadFromMemory`，按 SHA 去重和引用计数。
        /// native 平台不使用它（文件缓存 + `LoadFromFileAsync`）。地址在同一个 provider 实例里共享，Addressables 每个
        /// ResourceManager 只创建一个 provider 实例。
        /// </summary>
        readonly VerifiedMemoryBundleStore _memory = new VerifiedMemoryBundleStore();
        static bool _editorPassthroughWarned;

        /// <summary>WebGL 路径的进程内 store（测试/证据读取；native 平台不会使用）。</summary>
        internal VerifiedMemoryBundleStore MemoryStore => _memory;

        /// <summary>默认缓存：进程级共享的 <see cref="VerifiedContentCache.Shared"/>（`persistentDataPath/JunoFrameworkContent`）。</summary>
        public VerifiedAssetBundleProvider() : this(VerifiedContentCache.Shared)
        {
        }

        /// <param name="cache">已验证缓存；生产/多 provider 注入同一个实例。</param>
        public VerifiedAssetBundleProvider(VerifiedContentCache cache)
        {
            _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        }

        /// <summary>这个 provider 使用的已验证缓存。</summary>
        public VerifiedContentCache Cache => _cache;

        public override Type GetDefaultType(IResourceLocation location) => typeof(IAssetBundleResource);

        public override void Provide(ProvideHandle provideHandle)
        {
            IResourceLocation location = provideHandle.Location;
            try
            {
                string raw = location?.InternalId;
                string transformed = Transform(location);
                VerifiedLocationKind kind = VerifiedContentRuntime.ClassifyLocation(raw, transformed);

                if (kind == VerifiedLocationKind.Builtin)
                {
                    _passthrough.Provide(provideHandle);
                    return;
                }
                if (kind == VerifiedLocationKind.Unknown)
                {
                    Fail(provideHandle, "provider-location-unknown",
                        $"the location '{raw}' is neither a built-in/installation prefix nor http(s); refusing to load it (fail closed).");
                    return;
                }

                if (!VerifiedContentRuntime.HasVerifiedIndex)
                {
#if UNITY_EDITOR
                    // Editor 不强制签名（Use Existing Build 的开发例外）。Player 没有这个例外。
                    if (!_editorPassthroughWarned)
                    {
                        _editorPassthroughWarned = true;
                        GameLog.Warn("[Content] Editor has no verified signed index (development exception); remote bundles fall back to the default provider. Players fail closed.");
                    }
                    _passthrough.Provide(provideHandle);
                    return;
#else
                    Fail(provideHandle, "provider-no-index",
                        $"the remote location '{raw}' has no verified signed content index in this process; refusing to download or load it (fail closed).");
                    return;
#endif
                }

                string fileName = VerifiedContentRuntime.BundleFileName(location, transformed);
                ContentFileRef entry;
                if (string.IsNullOrEmpty(fileName) || !VerifiedContentRuntime.TryGetBundle(fileName, out entry))
                {
                    Fail(provideHandle, "provider-no-entry",
                        $"the remote bundle '{fileName ?? raw}' has no bundle/code entry in the verified signed index; refusing to load it (fail closed).");
                    return;
                }

                var operation = new VerifiedProvideOperation(this, provideHandle, location, transformed, fileName, entry);
                _inflight[Key(location)] = operation;
                operation.Start();
            }
            catch (Exception e)
            {
                Fail(provideHandle, "provider-exception", e.Message);
            }
        }

        public override void Release(IResourceLocation location, object asset)
        {
            // Addressables Release 入口也可能收到 ProvideBundle 的薄句柄（测试/旧调用方）。
            if (asset is VerifiedBundleHandle handle)
            {
                handle.Release();
                return;
            }
            if (location == null)
            {
                if (asset is VerifiedBundleResource orphan) orphan.Release();
                return;
            }

            VerifiedLocationKind kind = VerifiedContentRuntime.ClassifyLocation(location.InternalId, Transform(location));
            if (kind == VerifiedLocationKind.Builtin)
            {
                _passthrough.Release(location, asset);
                return;
            }

            string key = Key(location);
            if (asset is VerifiedBundleResource resource)
            {
                _inflight.Remove(key);
                resource.Release();
                return;
            }
            if (_inflight.TryGetValue(key, out VerifiedProvideOperation pending))
            {
                _inflight.Remove(key);
                pending.CancelFromRelease();
            }
        }

        /// <summary>测试/证据入口：按 SHA-256+长度从已验证缓存取 bundle，命中后登记一次引用；未命中 fail closed。</summary>
        public VerifiedBundleHandle ProvideBundle(string sha256, long expectedBytes)
        {
            VerifiedCacheResult cached;
            try
            {
                cached = _cache.Get(sha256, expectedBytes);
            }
            catch (ArgumentException e)
            {
                return VerifiedBundleHandle.Failed(sha256, VerifiedCacheFailure.InvalidHash, e.Message);
            }

            if (!cached.Ok)
                return VerifiedBundleHandle.Failed(sha256, cached.Failure,
                    $"The verified cache does not contain this bundle ({cached.Failure}: {cached.Message}).");
            if (!_cache.Claim(sha256))
                return VerifiedBundleHandle.Failed(sha256, VerifiedCacheFailure.Missing,
                    "The cache file disappeared before it could be claimed.");
            return VerifiedBundleHandle.Success(this, sha256, cached.Path, expectedBytes);
        }

        /// <summary>Release 薄边界：注销 <see cref="ProvideBundle"/> 登记的引用；重复调用无效果。</summary>
        public void ReleaseBundle(VerifiedBundleHandle handle) => handle?.Release();

        internal void ReleaseClaim(string sha256) => _cache.Release(sha256);

        internal void RemoveInflight(IResourceLocation location, VerifiedProvideOperation operation)
        {
            string key = Key(location);
            if (_inflight.TryGetValue(key, out VerifiedProvideOperation current) && ReferenceEquals(current, operation))
                _inflight.Remove(key);
        }

        void Fail(ProvideHandle handle, string failure, string detail)
        {
            string message = $"[Content] SIGN-PROVIDER rejected the bundle ({failure}): {detail}";
            GameLog.Error(message);
            try
            {
                handle.Complete<object>(null, false, new InvalidOperationException(message));
            }
            catch (Exception e)
            {
                GameLog.Warn($"[Content] Could not complete the failed provider request: {e.Message}");
            }
        }

        static string Key(IResourceLocation location) => InflightKey(location);

        /// <summary>
        /// 进程内“正在 Provide 的操作”键：和 Addressables 的 <c>IdCacheKey</c> 一样带上 location 的运行时类型
        /// （`DownloadOnlyLocation` 包装与正常 location 的 InternalId 相同，只按 InternalId 会把两条操作混在一起）。
        /// </summary>
        internal static string InflightKey(IResourceLocation location) =>
            location == null ? "" : location.GetType().FullName + "|" + location.InternalId;

        static string Transform(IResourceLocation location)
        {
            if (location == null) return null;
            try
            {
                return Addressables.ResourceManager.TransformInternalId(location);
            }
            catch (Exception)
            {
                return location.InternalId;
            }
        }

        internal static bool IsDownloadOnly(IResourceLocation location) =>
            location != null && string.Equals(location.GetType().Name, "DownloadOnlyLocation", StringComparison.Ordinal);

        /// <summary>一次远程 bundle 的下载/校验/装载；Release 时取消并清理，不把半成品留在缓存里。</summary>
        internal sealed class VerifiedProvideOperation
        {
            readonly VerifiedAssetBundleProvider _provider;
            readonly ProvideHandle _handle;
            readonly IResourceLocation _location;
            readonly string _url;
            readonly string _fileName;
            readonly ContentFileRef _entry;
            readonly CancellationTokenSource _cts = new CancellationTokenSource();
            UnityWebRequest _request;
            VerifiedCacheWrite _write;
            AssetBundle _bundle;
            bool _claimed;
            bool _cancelled;
            bool _completed;
            long _downloadedBytes;

            public VerifiedProvideOperation(VerifiedAssetBundleProvider provider, ProvideHandle handle, IResourceLocation location,
                string url, string fileName, ContentFileRef entry)
            {
                _provider = provider;
                _handle = handle;
                _location = location;
                _url = url;
                _fileName = fileName;
                _entry = entry;
            }

            public void Start()
            {
                _handle.SetDownloadProgressCallbacks(() => new DownloadStatus
                {
                    DownloadedBytes = _downloadedBytes,
                    TotalBytes = _entry.Bytes,
                    IsDone = _completed,
                });
                RunAsync().Forget();
            }

            async UniTaskVoid RunAsync()
            {
#if UNITY_WEBGL && !UNITY_EDITOR
                // WebGL 没有持久已验证 store，下载到内存、验 SHA/长度后 LoadFromMemory（见 RunWebGLAsync）。
                // RunAsync 本身没有后续工作；异常在 RunWebGLAsync 内部按 provider 失败路径处理。
                RunWebGLAsync().Forget();
                await UniTask.CompletedTask; // 保持 async 方法有 await（WebGL 下不产生 CS1998 警告）
                return;
#else
                try
                {
                    string path;
                    // 跨帧增量整包校验：每帧最多读一块，让 Loading/主界面继续走帧；完整 SHA-256 仍然算。
                    VerifiedCacheResult cached = await _provider.Cache.GetAsync(_entry.Sha256, _entry.Bytes,
                        fraction => _downloadedBytes = (long)(fraction * (double)_entry.Bytes), _cts.Token);
                    if (cached.Ok)
                    {
                        path = cached.Path;
                        GameLog.Info($"[Content] Verified cache hit {Short(_entry.Sha256)} ({_entry.Bytes} B) for '{_fileName}'; no download.");
                    }
                    else
                    {
                        bool downloaded = await DownloadAsync();
                        if (!downloaded || _cancelled || _cts.IsCancellationRequested) return;
                        path = _provider.Cache.CommittedPath(_entry.Sha256);
                    }

                    if (_cancelled || _cts.IsCancellationRequested) return;
                    VerifiedContentRuntime.MarkCachedVerified(_provider.Cache, _entry.Sha256);

                    bool downloadOnly = IsDownloadOnly(_location);
                    if (!downloadOnly)
                    {
                        if (!_provider.Cache.Claim(_entry.Sha256))
                        {
                            Reject("provider-claim", "the verified cache file disappeared before it could be claimed.");
                            return;
                        }
                        _claimed = true;
                    }

                    if (downloadOnly)
                    {
                        GameLog.Info($"[Content] DownloadOnly '{_fileName}' verified and cached ({_entry.Bytes} B); not loading it into memory.");
                        Complete(new VerifiedBundleResource(this, _entry.Sha256, _fileName, null, false));
                        return;
                    }

                    var load = AssetBundle.LoadFromFileAsync(path);
                    if (load == null)
                    {
                        Reject("provider-load", $"AssetBundle.LoadFromFileAsync returned null for {path}.");
                        return;
                    }
                    await load.ToUniTask(cancellationToken: _cts.Token);
                    if (_cancelled || _cts.IsCancellationRequested)
                    {
                        if (load.assetBundle != null) load.assetBundle.Unload(true);
                        ReleaseClaim();
                        return;
                    }
                    _bundle = load.assetBundle;
                    if (_bundle == null)
                    {
                        Reject("provider-load", $"AssetBundle.LoadFromFile did not return a bundle for {path}.");
                        return;
                    }
                    GameLog.Info($"[Content] Verified bundle '{_fileName}' loaded from the verified cache (sha {Short(_entry.Sha256)}, {_entry.Bytes} B).");
                    Complete(new VerifiedBundleResource(this, _entry.Sha256, _fileName, _bundle, true));
                }
                catch (OperationCanceledException)
                {
                    CleanupAfterCancel();
                }
                catch (Exception e)
                {
                    if (_cancelled || _cts.IsCancellationRequested) CleanupAfterCancel();
                    else Reject("provider-exception", e.ToString());
                }
                finally
                {
                    _provider.RemoveInflight(_location, this);
                }
#endif
            }

#if UNITY_WEBGL && !UNITY_EDITOR
            /// <summary>
            /// WebGL：下载整包到内存、先核对长度和 SHA-256，再 `AssetBundle.LoadFromMemory`；按 SHA 去重，
            /// 最后一个引用 Release 时卸载。不写持久文件/ Cache API / IndexedDB；DownloadOnly 只验不装载（浏览器 HTTP 缓存负责下次复用）。
            /// </summary>
            async UniTask RunWebGLAsync()
            {
                try
                {
                    bool downloadOnly = IsDownloadOnly(_location);
                    if (!downloadOnly && _provider._memory.TryClaim(_entry.Sha256, out AssetBundle cachedBundle))
                    {
                        _claimed = true;
                        _downloadedBytes = _entry.Bytes;
                        VerifiedContentRuntime.LogEvidence($"[Content] EVIDENCE webgl-provider reuse file={_fileName} sha={_entry.Sha256} " +
                                                           $"bytes={_entry.Bytes} active={_provider._memory.Count} unloads={_provider._memory.Unloads}");
                        Complete(new VerifiedBundleResource(this, _entry.Sha256, _fileName, cachedBundle, true));
                        return;
                    }

                    var options = _location?.Data as AssetBundleRequestOptions;
                    var request = new UnityWebRequest(_url, UnityWebRequest.kHttpVerbGET, new DownloadHandlerBuffer(), null);
                    request.timeout = options != null && options.Timeout > 0 ? options.Timeout : DefaultTimeoutSeconds;
                    _request = request;
                    GameLog.Info($"[Content] WebGL downloading verified bundle '{_fileName}' ({_entry.Bytes} B) from {_url}.");
                    await request.SendWebRequest().ToUniTask(cancellationToken: _cts.Token, cancelImmediately: true);
                    if (_cancelled || _cts.IsCancellationRequested) return;
                    if (request.result != UnityWebRequest.Result.Success)
                    {
                        Reject("provider-download", $"{request.result} (HTTP {request.responseCode}) {request.error}");
                        return;
                    }

                    byte[] bytes = request.downloadHandler?.data;
                    _downloadedBytes = bytes?.LongLength ?? 0;
                    if (bytes == null || bytes.LongLength != _entry.Bytes)
                    {
                        Reject("provider-digest", $"downloaded {_downloadedBytes} B from {_url}, the signed index says {_entry.Bytes} B.");
                        return;
                    }
                    // WebGL 没有后台线程：下载到内存的字节也按块校验，每块让一帧；进度同时给场景装载进度条。
                    string actual = await VerifiedContentCache.ComputeBytesSha256Async(bytes, _cts.Token,
                        fraction => _downloadedBytes = (long)(fraction * (double)_entry.Bytes));
                    if (!string.Equals(actual, _entry.Sha256, StringComparison.Ordinal))
                    {
                        Reject("provider-digest", $"downloaded sha256 {actual} != signed {_entry.Sha256} for '{_fileName}'.");
                        return;
                    }
                    VerifiedContentRuntime.LogEvidence($"[Content] EVIDENCE webgl-provider verified file={_fileName} sha={_entry.Sha256} " +
                                                       $"bytes={_entry.Bytes} downloadOnly={downloadOnly} verifiedInMemory=true");

                    if (downloadOnly)
                    {
                        GameLog.Info($"[Content] WebGL DownloadOnly '{_fileName}' verified in memory ({_entry.Bytes} B); " +
                                     "not kept (no persistent verified store; the browser HTTP cache may reuse it).");
                        Complete(new VerifiedBundleResource(this, _entry.Sha256, _fileName, null, false));
                        return;
                    }

                    AssetBundle bundle;
                    try
                    {
                        bundle = AssetBundle.LoadFromMemory(bytes);
                    }
                    catch (Exception e)
                    {
                        Reject("provider-load", $"AssetBundle.LoadFromMemory threw for '{_fileName}': {e.Message}");
                        return;
                    }
                    if (bundle == null)
                    {
                        Reject("provider-load", $"AssetBundle.LoadFromMemory returned null for '{_fileName}'.");
                        return;
                    }
                    bool inserted = _provider._memory.PutOrClaim(_entry.Sha256, bundle, out AssetBundle owned);
                    _claimed = true;
                    if (!inserted)
                        VerifiedContentRuntime.LogEvidence($"[Content] EVIDENCE webgl-provider dedup file={_fileName} sha={_entry.Sha256} " +
                                                           "a concurrent load of the same SHA won; the extra bundle was unloaded.");
                    GameLog.Info($"[Content] WebGL verified bundle '{_fileName}' loaded from memory (sha {Short(_entry.Sha256)}, " +
                                 $"{_entry.Bytes} B; store active {_provider._memory.Count}, unloads {_provider._memory.Unloads}).");
                    Complete(new VerifiedBundleResource(this, _entry.Sha256, _fileName, owned, true));
                }
                catch (OperationCanceledException)
                {
                    CleanupAfterCancel();
                }
                catch (Exception e)
                {
                    if (_cancelled || _cts.IsCancellationRequested) CleanupAfterCancel();
                    else Reject("provider-exception", e.ToString());
                }
                finally
                {
                    _provider.RemoveInflight(_location, this);
                    DisposeRequest();
                }
            }
#endif

            async UniTask<bool> DownloadAsync()
            {
                _write = _provider.Cache.BeginWrite(_entry.Sha256);
                var handler = new VerifiedDownloadHandler(_write.Stream, bytes => _downloadedBytes = bytes);
                var request = new UnityWebRequest(_url, UnityWebRequest.kHttpVerbGET, handler, null);
                var options = _location?.Data as AssetBundleRequestOptions;
                request.timeout = options != null && options.Timeout > 0 ? options.Timeout : DefaultTimeoutSeconds;
                _request = request;
                try
                {
                    GameLog.Info($"[Content] Downloading verified bundle '{_fileName}' ({_entry.Bytes} B) from {_url}.");
                    await request.SendWebRequest().ToUniTask(cancellationToken: _cts.Token, cancelImmediately: true);
                    if (_cancelled || _cts.IsCancellationRequested) return false;
                    if (request.result != UnityWebRequest.Result.Success)
                    {
                        RejectDownload($"{request.result} (HTTP {request.responseCode}) {request.error}");
                        return false;
                    }

                    // 不在这里关流：CommitAsync 取走并 Flush/Dispose 同一个 FileStream（提前关会变成 IoError）。
                    // 校验按块跨帧，下载完的大文件不会整包卡住主线程；取消时由缓存删掉临时文件。
                    VerifiedCacheWrite write = _write;
                    _write = null;
                    VerifiedCacheResult commit = await _provider.Cache.CommitAsync(write, _entry.Bytes, _cts.Token);
                    if (!commit.Ok)
                    {
                        Reject("provider-digest", $"downloaded bytes rejected: {commit.Failure} ({commit.Message}).");
                        return false;
                    }
                    return true;
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
                catch (Exception e)
                {
                    if (!_cancelled) RejectDownload(e.Message);
                    return false;
                }
                finally
                {
                    DisposeRequest();
                }
            }

            void RejectDownload(string detail)
            {
                if (_write != null)
                {
                    _provider.Cache.Abort(_write);
                    _write = null;
                }
                Reject("provider-download", $"'{_fileName}' from {_url}: {detail}");
            }

            void Reject(string failure, string detail)
            {
                if (_completed) return;
                _completed = true;
                if (_write != null)
                {
                    _provider.Cache.Abort(_write);
                    _write = null;
                }
                if (_bundle != null)
                {
                    _bundle.Unload(true);
                    _bundle = null;
                }
                ReleaseClaim();
                string message = $"[Content] SIGN-PROVIDER rejected '{_fileName}' ({failure}): {detail}";
                GameLog.Error(message);
                try
                {
                    _handle.Complete<object>(null, false, new InvalidOperationException(message));
                }
                catch (Exception e)
                {
                    GameLog.Warn($"[Content] Could not complete the failed provider request: {e.Message}");
                }
            }

            void Complete(VerifiedBundleResource resource)
            {
                if (_completed)
                {
                    resource.Release();
                    return;
                }
                _completed = true;
                try
                {
                    _handle.Complete<VerifiedBundleResource>(resource, true, null);
                }
                catch (Exception e)
                {
                    GameLog.Warn($"[Content] Could not complete the provider request: {e.Message}");
                    resource.Release();
                }
            }

            /// <summary>Addressables 在完成前释放（取消/失败/场景卸载）：取消下载、删 `.part`、卸 bundle、注销引用。</summary>
            public void CancelFromRelease()
            {
                if (_completed) return;
                _cancelled = true;
                try { _cts.Cancel(); } catch (Exception) { }
                DisposeRequest();
                if (_write != null)
                {
                    _provider.Cache.Abort(_write);
                    _write = null;
                }
                if (_bundle != null)
                {
                    _bundle.Unload(true);
                    _bundle = null;
                }
                ReleaseClaim();
            }

            void CleanupAfterCancel()
            {
                if (_bundle != null)
                {
                    _bundle.Unload(true);
                    _bundle = null;
                }
                ReleaseClaim();
            }

            void ReleaseClaim()
            {
                if (!_claimed) return;
                _claimed = false;
#if UNITY_WEBGL && !UNITY_EDITOR
                // store 拥有 bundle；归零时由它卸载。
                _provider._memory.Release(_entry.Sha256);
#else
                _provider.Cache.Release(_entry.Sha256);
#endif
            }

            void DisposeRequest()
            {
                UnityWebRequest request = _request;
                _request = null;
                if (request == null) return;
                try { request.Dispose(); } catch (Exception) { }
            }

            internal void ReleaseResource(VerifiedBundleResource resource)
            {
                if (_bundle != null && ReferenceEquals(_bundle, resource.Bundle))
                {
                    _bundle.Unload(true);
                    _bundle = null;
                }
                ReleaseClaim();
            }

            static string Short(string hash) => string.IsNullOrEmpty(hash) ? "-" : hash.Length <= 12 ? hash : hash.Substring(0, 12);
        }

        /// <summary>把下载字节直接写进 `.part` 流；写失败让请求失败，Commit 前不会有有效缓存。</summary>
        sealed class VerifiedDownloadHandler : DownloadHandlerScript
        {
            readonly Stream _stream;
            readonly Action<long> _progress;
            long _downloaded;

            public VerifiedDownloadHandler(Stream stream, Action<long> progress)
                : base(new byte[64 * 1024])
            {
                _stream = stream ?? throw new ArgumentNullException(nameof(stream));
                _progress = progress;
            }

            protected override bool ReceiveData(byte[] data, int dataLength)
            {
                if (data == null) return false;
                if (dataLength <= 0) return true;
                try
                {
                    _stream.Write(data, 0, dataLength);
                    _downloaded += dataLength;
                    _progress?.Invoke(_downloaded);
                    return true;
                }
                catch (Exception)
                {
                    return false;
                }
            }

            /// <summary>请求结束后由下载方关闭流，Commit 自己会关一次（幂等）。</summary>
            public void DisposeStream()
            {
                try { _stream.Dispose(); } catch (Exception) { }
            }
        }
    }

    /// <summary>
    /// provider 交给 Addressables 的 bundle 结果：Release 时卸载 AssetBundle 并注销缓存引用。
    /// DownloadOnly 的实例没有 AssetBundle、也不持有引用。
    /// </summary>
    public sealed class VerifiedBundleResource : IAssetBundleResource
    {
        readonly VerifiedAssetBundleProvider.VerifiedProvideOperation _operation;
        bool _released;

        internal VerifiedBundleResource(VerifiedAssetBundleProvider.VerifiedProvideOperation operation, string sha256, string fileName,
            AssetBundle bundle, bool claimed)
        {
            _operation = operation;
            Sha256 = sha256;
            FileName = fileName;
            Bundle = bundle;
            Claimed = claimed;
        }

        public string Sha256 { get; }
        public string FileName { get; }
        public AssetBundle Bundle { get; }
        public bool Claimed { get; }

        public AssetBundle GetAssetBundle() => Bundle;

        public void Release()
        {
            if (_released) return;
            _released = true;
            _operation?.ReleaseResource(this);
        }
    }

    /// <summary>
    /// <see cref="VerifiedAssetBundleProvider.ProvideBundle"/> 的结果句柄：成功时持有一次缓存引用，Release/Dispose 注销。
    /// 失败句柄不带引用；重复 Release 无效果。
    /// </summary>
    public sealed class VerifiedBundleHandle : IDisposable
    {
        readonly VerifiedAssetBundleProvider _owner;
        bool _released;

        VerifiedBundleHandle(VerifiedAssetBundleProvider owner, bool ok, string sha256, string path, long bytes,
            VerifiedCacheFailure failure, string error)
        {
            _owner = owner;
            Ok = ok;
            Sha256 = sha256;
            Path = path;
            Bytes = bytes;
            Failure = failure;
            Error = error;
        }

        public bool Ok { get; }

        /// <summary>请求的完整 SHA-256；输入不合法时是调用方传进来的原文。</summary>
        public string Sha256 { get; }

        /// <summary>成功时是已验证缓存文件 `files/&lt;sha256&gt;` 的完整路径。</summary>
        public string Path { get; }

        public long Bytes { get; }

        public VerifiedCacheFailure Failure { get; }

        public string Error { get; }

        /// <summary>成功 Provide 且还没 Release 时为 true（缓存里当前有一次活动引用）。</summary>
        public bool IsClaimActive => Ok && !_released;

        internal static VerifiedBundleHandle Success(VerifiedAssetBundleProvider owner, string sha256, string path, long bytes) =>
            new VerifiedBundleHandle(owner, true, sha256, path, bytes, VerifiedCacheFailure.None, null);

        internal static VerifiedBundleHandle Failed(string sha256, VerifiedCacheFailure failure, string error) =>
            new VerifiedBundleHandle(null, false, sha256, null, 0, failure, error);

        public void Release()
        {
            if (!Ok || _released) return;
            _released = true;
            _owner?.ReleaseClaim(Sha256);
        }

        public void Dispose() => Release();
    }
}
