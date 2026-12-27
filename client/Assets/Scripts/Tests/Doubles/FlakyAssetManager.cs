using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Game;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 测试用的假资源管理器：包着真的那个，能控制预加载的资源什么时候加载完、成不成功，别的照样转给真的。
    /// 测试替身：包一层真实的 manager，控制"按类型加载"（预加载走的路径）的时机和成败，其余全部转给真实 manager。
    /// 真实的 Addressables 加载失败在 Editor 里很难制造；资源被别人持有时加载又会当帧完成、测不到"加载中途"，所以用它。
    /// </summary>
    public sealed class FlakyAssetManager : IAssetManager, ICatalogUpdateProbe
    {
        readonly IAssetManager _inner;
        readonly Dictionary<string, (int Times, int DelayFrames)> _failures = new Dictionary<string, (int, int)>();

        public FlakyAssetManager(IAssetManager inner)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        }

        /// <summary>每次按类型加载前先等几帧（可被取消），用来制造"加载中途"。</summary>
        public int DelayFrames { get; set; }

        /// <summary>模拟失败的次数（累计）。</summary>
        public int SimulatedFailures { get; private set; }

        /// <summary>key 接下来 times 次按类型加载会在 delayFrames 帧后失败；times = int.MaxValue 表示一直失败。</summary>
        public void FailKey(string key, int times, int delayFrames = 1) => _failures[key] = (times, delayFrames);

        public void ClearFailures() => _failures.Clear();

        public async UniTask<AssetHandle<UnityEngine.Object>> LoadAsync(string key, Type type, CancellationToken ct = default)
        {
            await SimulateAsync(key, type, ct);
            return await _inner.LoadAsync(key, type, ct);
        }

        public UniTask InitializeAsync(CancellationToken ct = default) => _inner.InitializeAsync(ct);

        /// <summary>泛型加载（AssetScope.LoadAsync&lt;T&gt; 走这里）也按 FailKey 模拟失败（起；之前只有预加载用的非泛型加载会失败）。</summary>
        public async UniTask<AssetHandle<T>> LoadAsync<T>(string key, CancellationToken ct = default) where T : UnityEngine.Object
        {
            await SimulateAsync(key, typeof(T), ct);
            return await _inner.LoadAsync<T>(key, ct);
        }

        /// <summary>从暂存目录加载（CodeLoader 读代码补丁走这里）：转给真实 manager，失败照样按 FailKey 模拟。</summary>
        public async UniTask<AssetHandle<T>> LoadAsync<T>(StagedCatalog staged, string key, CancellationToken ct = default) where T : UnityEngine.Object
        {
            await SimulateAsync(key, typeof(T), ct);
            return await _inner.LoadAsync<T>(staged, key, ct);
        }

        async UniTask SimulateAsync(string key, Type type, CancellationToken ct)
        {
            LoadStarted?.Invoke(key);
            if (_failures.TryGetValue(key, out var failure) && failure.Times > 0)
            {
                if (failure.Times != int.MaxValue) _failures[key] = (failure.Times - 1, failure.DelayFrames);
                await UniTask.DelayFrame(Math.Max(1, failure.DelayFrames), cancellationToken: ct); // 像真实加载一样异步失败
                SimulatedFailures++;
                throw new InvalidOperationException($"simulated load failure: {key} ({type.Name})");
            }
            if (DelayFrames > 0) await UniTask.DelayFrame(DelayFrames, cancellationToken: ct);
        }

        public UniTask<IReadOnlyList<AssetLocation>> ResolveLabelAsync(string label, CancellationToken ct = default)
            => _inner.ResolveLabelAsync(label, ct);

        /// <summary>接下来这么多次 CreateScope 会抛异常（测打开界面时建作用域失败）；之后正常返回。</summary>
        public int CreateScopeFailures { get; set; }

        public int CreateScopeCalls { get; private set; }

        /// <summary>最近一次 CreateScope 建出来的作用域（测试用：检查打开失败/关闭后作用域有没有释放）。</summary>
        public AssetScope LastScope { get; private set; }

        /// <summary>每次按类型加载开始前调用（在模拟延迟/失败之前）。测试用：这时打开已经登记，可抓它的令牌和作用域。</summary>
        public Action<string> LoadStarted { get; set; }

        public AssetScope CreateScope(string name)
        {
            CreateScopeCalls++;
            if (CreateScopeFailures > 0)
            {
                CreateScopeFailures--;
                throw new InvalidOperationException($"simulated CreateScope failure: {name}");
            }
            LastScope = new AssetScope(this, name);
            return LastScope;
        }

        public UniTask<SceneLocation> ResolveSceneAsync(string key, string labelPrefix, CancellationToken ct = default)
            => _inner.ResolveSceneAsync(key, labelPrefix, ct);

        public UniTask<UnityEngine.SceneManagement.Scene> LoadSceneAsync(string key, IProgress<float> progress = null)
            => _inner.LoadSceneAsync(key, progress);

        public IReadOnlyList<AssetInfo> Snapshot() => _inner.Snapshot();

        public string RemoteCatalogUrl => SimulatedRemoteCatalogUrl ?? _inner.RemoteCatalogUrl;

        /// <summary>不为 null 时 RemoteCatalogUrl 返回它（强更检查的测试用：没有远程 catalog 的 Editor 里也能走取版本要求那条路）。</summary>
        public string SimulatedRemoteCatalogUrl { get; set; }

        public (int InPackage, int Remote) CountBundles() => _inner.CountBundles();

        public string RemoteContentSignature => SimulatedRemoteSignature ?? _inner.RemoteContentSignature;

        public UniTask<DownloadCacheClearResult> ClearDownloadCacheAsync() => _inner.ClearDownloadCacheAsync();

        // ---- 模拟签名源探测（RemoteContent 的测试用）：Editor 里没有远程内容也能测重试、提示和询问 ----

        /// <summary>接下来这么多次探测会失败；之后成功。</summary>
        public int CatalogFailures { get; set; }

        public int CatalogCalls { get; private set; }

        /// <summary>每次探测开始时的真实时间（Time.realtimeSinceStartup），测时限的用例报出来看卡在哪。</summary>
        public List<float> CatalogCallTimes { get; } = new List<float>();

        /// <summary>大于 0 时每次探测先等这么久（秒，真实时间，可以被取消）再往下走：模拟网络连得上但不回话。</summary>
        public float CatalogDelaySeconds { get; set; }

        /// <summary>成功完成的探测次数（被取消的不算）。</summary>
        public int CatalogCallsPassedThrough { get; private set; }

        /// <summary>成功探测时返回的状态（测试可以模拟“有更新”）。</summary>
        public CatalogStatus SimulatedCatalogStatus = CatalogStatus.UpToDate;

        /// <summary>Fake 签名源探测：模拟网络失败/延迟；不返回 Verified 字节（真实签名源测试在签名夹具里）。</summary>
        public async UniTask<CatalogUpdateProbeResult> ProbeAsync(CancellationToken ct)
        {
            CatalogCalls++;
            CatalogCallTimes.Add(UnityEngine.Time.realtimeSinceStartup);
            if (CatalogDelaySeconds > 0)
                await UniTask.Delay(TimeSpan.FromSeconds(CatalogDelaySeconds), DelayType.Realtime, PlayerLoopTiming.Update, ct);
            if (CatalogFailures > 0)
            {
                CatalogFailures--;
                await UniTask.NextFrame(ct);
                throw new InvalidOperationException("simulated catalog check failure: Cannot connect to destination host");
            }
            CatalogCallsPassedThrough++;
            return SimulatedCatalogStatus == CatalogStatus.Updated
                ? CatalogUpdateProbeResult.Updated("fake-update", "simulated update", null)
                : CatalogUpdateProbeResult.UpToDate("simulated up to date", null);
        }

        /// <summary>大于 0 时 GetDownloadSizeAsync / DownloadAsync 不走真实 manager：假装总共有这么多字节要下载。</summary>
        public long SimulatedDownloadBytes { get; set; }

        /// <summary>已经"下载到缓存"的字节数（失败前下完的部分保留，和真实缓存一样）。</summary>
        public long SimulatedDownloadedBytes { get; private set; }

        /// <summary>每次模拟下载分几帧完成。</summary>
        public int DownloadFrames { get; set; } = 3;

        public int DownloadCalls { get; private set; }

        /// <summary>最近一次 DownloadAsync 收到的 key / label（模拟和真实下载都记），用来检查下载阶段要了什么。</summary>
        public IReadOnlyList<string> LastDownloadKeys { get; private set; }

        readonly Queue<(AssetDownloadException Error, float FailAt)> _downloadFailures = new Queue<(AssetDownloadException, float)>();

        /// <summary>下一次模拟下载在本次进度 failAt（0–1）处失败，抛 error。可以连续排多个。</summary>
        public void FailNextDownload(AssetDownloadException error, float failAt = 0f) => _downloadFailures.Enqueue((error, failAt));

        public int PendingDownloadFailures => _downloadFailures.Count;

        // ---- 模拟"全部下载"（FullDownloadSmokeTest 用） ----

        /// <summary>大于等于 0 时 GetRemoteRemainingSizeAsync / DownloadAllRemoteAsync 不走真实 manager：假装全部远程内容还剩这么多字节没下（-1 = 转给真实 manager）。</summary>
        public long SimulatedRemoteBytes { get; set; } = -1;

        /// <summary>不为 null 时 RemoteContentSignature 返回它（模拟热更换了远程内容）。</summary>
        public string SimulatedRemoteSignature { get; set; }

        /// <summary>模拟的全部下载分几帧完成；每一帧当成一批，取消在批和批之间生效（和真实实现一样）。</summary>
        public int DownloadAllFrames { get; set; } = 3;

        public int DownloadAllCalls { get; private set; }

        /// <summary>所有模拟的设置和计数回到初始（FailKey、DelayFrames、版本要求和 catalog 的模拟也清掉）。</summary>
        public void ResetSimulation()
        {
            _failures.Clear();
            DelayFrames = 0;
            SimulatedFailures = 0;
            CreateScopeFailures = 0;
            CreateScopeCalls = 0;
            LastScope = null;
            LoadStarted = null;
            SimulatedRemoteCatalogUrl = null;
            CatalogFailures = 0;
            CatalogCalls = 0;
            CatalogCallTimes.Clear();
            CatalogDelaySeconds = 0;
            CatalogCallsPassedThrough = 0;
            SimulatedCatalogStatus = CatalogStatus.UpToDate;
            _activeVerifiedHash = null;
            SimulatedDownloadBytes = 0;
            SimulatedDownloadedBytes = 0;
            DownloadFrames = 3;
            DownloadCalls = 0;
            LastDownloadKeys = null;
            _downloadFailures.Clear();
            SimulatedRemoteBytes = -1;
            SimulatedRemoteSignature = null;
            DownloadAllFrames = 3;
            DownloadAllCalls = 0;
            SimulatedPatchBytes = -1;
            SimulatedPatchDownloadedBytes = 0;
            PatchSizeCalls = 0;
            PatchDownloadCalls = 0;
            PatchDownloadFrames = 3;
            LastPatchFiles = null;
            _patchFailures.Clear();
            SimulateStaging = false;
            SimulatedStagedHash = "staged-catalog-1";
            StageError = null;
            StageCalls = 0;
            RemovedStagedCalls = 0;
            ActivateCalls = 0;
            Order.Clear();
            OnActivated = null;
        }

        /// <summary>造一个和 AddressablesAssetManager 抛出的形状一样的下载异常。</summary>
        public static AssetDownloadException DownloadError(DownloadErrorKind kind, long responseCode = 0, string error = null, string result = null)
            => new AssetDownloadException($"simulated download failure ({kind})", kind, "http://simulated.invalid/test.bundle", responseCode,
                result ?? (responseCode > 0 ? "ProtocolError" : "ConnectionError"), error ?? "simulated error");

        public string RemoteCatalogJsonUrl => SimulateStaging ? "http://simulated.invalid/catalog_0.0.json" : _inner.RemoteCatalogJsonUrl;

        /// <summary>测试用假暂存句柄：记一次 stage（模拟签名源已经暂存）。签名源在 RunAsync 之前调用它 + AttachSignedCatalog。</summary>
        public StagedCatalog StageForTest()
        {
            StageCalls++;
            Order.Add("stage");
            if (StageError != null) throw StageError;
            return new StagedCatalog(SimulatedStagedHash);
        }

        public UniTask<StagedCatalog> StageVerifiedCatalogAsync(byte[] catalogBytes, string catalogUrl, string catalogHash,
            string catalogSha256, CancellationToken ct = default)
        {
            StageCalls++;
            Order.Add("stage");
            if (StageError != null) return UniTask.FromException<StagedCatalog>(StageError);
            return UniTask.FromResult(new StagedCatalog(SimulatedStagedHash != null ? SimulatedStagedHash : catalogHash, catalogSha256, catalogUrl));
        }

        public void RemoveStagedCatalog(StagedCatalog staged)
        {
            RemovedStagedCalls++;
            Order.Add("remove-staged");
        }

        public void ActivateStagedCatalog(StagedCatalog staged)
        {
            if (SimulateStaging)
            {
                ActivateCalls++;
                Order.Add("activate");
                _activeVerifiedHash = staged?.LocalHash;
                OnActivated?.Invoke();
                return;
            }
            _inner.ActivateStagedCatalog(staged);
        }

        public bool RestoreStartupCatalog() => SimulateStaging ? false : _inner.RestoreStartupCatalog();

        public void MarkActiveAsStartup() => _inner.MarkActiveAsStartup();

        public string ActiveVerifiedCatalogHash => SimulateStaging ? _activeVerifiedHash : _inner.ActiveVerifiedCatalogHash;

        string _activeVerifiedHash;

        public (long Parses, long Registers) CatalogRegistrationCounts =>
            SimulateStaging ? (0, ActivateCalls) : _inner.CatalogRegistrationCounts;

        /// <summary>诊断：模拟暂存时给一份最小快照；否则转给真实 manager。</summary>
        public LocatorSnapshot CaptureLocatorSnapshot()
        {
            if (!SimulateStaging) return _inner.CaptureLocatorSnapshot();
            bool active = !string.IsNullOrEmpty(_activeVerifiedHash);
            return new LocatorSnapshot
            {
                ProbeKey = "simulated-key",
                LocatorCount = active ? 2 : 1,
                DynamicCount = 1,
                StartupContentPresent = !active,
                StartupContentId = "SimulatedStartup",
                ActiveVerifiedPresent = active,
                ActiveVerifiedId = active ? "SimulatedVerified" : null,
                Resolved = true,
                ResolvedLocator = active ? "SimulatedVerified" : "SimulatedStartup",
                ResolvedFromStartup = !active,
                ResolvedFromActiveVerified = active,
                ResolvedProvider = "SimulatedProvider",
                ResolvedUrl = "simulated://catalog",
                ResolvedHash = _activeVerifiedHash,
            };
        }

        public UniTask CleanBundleCacheAsync() => _inner.CleanBundleCacheAsync();

        public UniTask<long> GetDownloadSizeAsync(IReadOnlyCollection<string> keysOrLabels, CancellationToken ct = default)
        {
            if (SimulatedDownloadBytes <= 0) return _inner.GetDownloadSizeAsync(keysOrLabels, ct);
            return UniTask.FromResult(SimulatedDownloadBytes - SimulatedDownloadedBytes);
        }

        public async UniTask DownloadAsync(IReadOnlyCollection<string> keysOrLabels, IProgress<DownloadProgress> progress = null, CancellationToken ct = default)
        {
            LastDownloadKeys = new List<string>(keysOrLabels);
            if (SimulatedDownloadBytes <= 0)
            {
                await _inner.DownloadAsync(keysOrLabels, progress, ct);
                return;
            }

            DownloadCalls++;
            long remaining = SimulatedDownloadBytes - SimulatedDownloadedBytes;
            var failure = _downloadFailures.Count > 0 ? _downloadFailures.Dequeue() : default;
            progress?.Report(new DownloadProgress(0, remaining));
            int frames = Math.Max(1, DownloadFrames);
            for (int f = 1; f <= frames; f++)
            {
                await UniTask.NextFrame(ct);
                long now = remaining * f / frames;
                if (failure.Error != null && now >= (long)(remaining * failure.FailAt))
                {
                    SimulatedDownloadedBytes += (long)(remaining * failure.FailAt);
                    throw failure.Error;
                }
                progress?.Report(new DownloadProgress(now, remaining));
            }
            SimulatedDownloadedBytes = SimulatedDownloadBytes;
        }

        public UniTask<long> GetRemoteRemainingSizeAsync(CancellationToken ct = default) =>
            SimulatedRemoteBytes < 0 ? _inner.GetRemoteRemainingSizeAsync(ct) : UniTask.FromResult(SimulatedRemoteBytes);

        // ---- 模拟按补丁清单下载（热更新流程调整HotUpdateFlowSmokeTest 用） ----

        /// <summary>大于等于 0 时 GetBundleDownloadSizeAsync / DownloadBundlesAsync 不走真实 manager：假装清单里的包还剩这么多字节（-1 = 转给真实 manager）。</summary>
        public long SimulatedPatchBytes { get; set; } = -1;

        public long SimulatedPatchDownloadedBytes { get; private set; }

        public int PatchSizeCalls { get; private set; }

        public int PatchDownloadCalls { get; private set; }

        /// <summary>每次模拟的补丁下载分几帧完成。</summary>
        public int PatchDownloadFrames { get; set; } = 3;

        /// <summary>最近一次 DownloadBundlesAsync 收到的文件名（模拟和真实下载都记）。</summary>
        public IReadOnlyList<string> LastPatchFiles { get; private set; }

        // ---- 模拟暂存/激活（热更新流程调整HotUpdateFlowSmokeTest 用） ----

        /// <summary>true = 暂存和激活都走模拟，不碰真实 Addressables（Editor 的 Use Asset Database 没有远程目录）。</summary>
        public bool SimulateStaging;

        /// <summary>模拟暂存出来的目录的本地 hash；空串 = 平台没有本地 hash（WebGL）。</summary>
        public string SimulatedStagedHash = "staged-catalog-1";

        /// <summary>非 null 时 StageCatalogAsync 抛它。</summary>
        public Exception StageError;

        public int StageCalls { get; private set; }
        public int RemovedStagedCalls { get; private set; }
        public int ActivateCalls { get; private set; }

        /// <summary>暂存、下载、激活、卸暂存的先后顺序（测试检查暂存发生在下载之前）。</summary>
        public readonly List<string> Order = new List<string>();

        /// <summary>激活时调（测试可以在这里把当前运行时目录 hash 改成新目录的）。</summary>
        public Action OnActivated;

        readonly Queue<(AssetDownloadException Error, float FailAt)> _patchFailures = new Queue<(AssetDownloadException, float)>();

        /// <summary>下一次模拟的补丁下载在本次进度 failAt（0–1）处失败，抛 error。可以连续排多个。</summary>
        public void FailNextPatchDownload(AssetDownloadException error, float failAt = 0f) => _patchFailures.Enqueue((error, failAt));

        public int PendingPatchFailures => _patchFailures.Count;

        public UniTask<long> GetBundleDownloadSizeAsync(IReadOnlyCollection<string> bundleFiles, CancellationToken ct = default)
        {
            PatchSizeCalls++;
            if (SimulatedPatchBytes < 0) return _inner.GetBundleDownloadSizeAsync(bundleFiles, ct);
            return UniTask.FromResult(Math.Max(0, SimulatedPatchBytes - SimulatedPatchDownloadedBytes));
        }

        public async UniTask DownloadBundlesAsync(IReadOnlyCollection<string> bundleFiles, IProgress<DownloadProgress> progress = null,
            CancellationToken ct = default)
        {
            Order.Add("download");
            LastPatchFiles = new List<string>(bundleFiles);
            if (SimulatedPatchBytes < 0)
            {
                await _inner.DownloadBundlesAsync(bundleFiles, progress, ct);
                return;
            }

            PatchDownloadCalls++;
            long remaining = SimulatedPatchBytes - SimulatedPatchDownloadedBytes;
            var failure = _patchFailures.Count > 0 ? _patchFailures.Dequeue() : default;
            progress?.Report(new DownloadProgress(0, remaining));
            int frames = Math.Max(1, PatchDownloadFrames);
            for (int f = 1; f <= frames; f++)
            {
                await UniTask.NextFrame(ct);
                long now = remaining * f / frames;
                if (failure.Error != null && now >= (long)(remaining * failure.FailAt))
                {
                    SimulatedPatchDownloadedBytes += (long)(remaining * failure.FailAt);
                    throw failure.Error;
                }
                progress?.Report(new DownloadProgress(now, remaining));
            }
            SimulatedPatchDownloadedBytes = SimulatedPatchBytes;
        }

        /// <summary>模拟的全部下载：失败沿用 FailNextDownload 的队列；失败前下完的部分算已缓存（SimulatedRemoteBytes 减少），和真实缓存一样。</summary>
        public async UniTask DownloadAllRemoteAsync(IProgress<DownloadProgress> progress = null, CancellationToken ct = default)
        {
            DownloadAllCalls++;
            if (SimulatedRemoteBytes < 0)
            {
                await _inner.DownloadAllRemoteAsync(progress, ct);
                return;
            }

            long total = SimulatedRemoteBytes, done;
            var failure = _downloadFailures.Count > 0 ? _downloadFailures.Dequeue() : default;
            progress?.Report(new DownloadProgress(0, total));
            int frames = Math.Max(1, DownloadAllFrames);
            for (int f = 1; f <= frames; f++)
            {
                ct.ThrowIfCancellationRequested();
                await UniTask.NextFrame(CancellationToken.None);
                long now = total * f / frames;
                if (failure.Error != null && now >= (long)(total * failure.FailAt))
                {
                    SimulatedRemoteBytes = total - (long)(total * failure.FailAt);
                    throw failure.Error;
                }
                done = now;
                SimulatedRemoteBytes = total - done;
                progress?.Report(new DownloadProgress(done, total));
            }
        }
    }
}
