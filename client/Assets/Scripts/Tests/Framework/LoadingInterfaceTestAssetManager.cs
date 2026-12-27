using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 测试用资源管理器包装：包一层别的管理器，记录加载界面的资源检查、下载、加载调用，并可模拟下载量、检查失败和下载超时。
    /// 只给加载界面测试用；其余调用原样转给内层管理器。
    /// </summary>
    public sealed class LoadingInterfaceTestAssetManager : IAssetManager
    {
        readonly IAssetManager _inner;

        /// <summary>为 true 时 GetDownloadSizeAsync 直接返回 DownloadSizeOverride。</summary>
        public bool UseDownloadSizeOverride { get; set; }

        /// <summary>UseDownloadSizeOverride 为 true 时返回的大小（0、正数或 -1）。</summary>
        public long DownloadSizeOverride { get; set; }

        /// <summary>
        /// 测试夹具的预制体在当前产品里位于远端包时（如 online-webgl / online-android 的 CodeAndResources）：
        /// 本套件默认用例按“本地夹具（下载大小 0）”执行；显式远端用例仍用 SimulatedDownloadBytes 或
        /// UseDownloadSizeOverride 覆盖。实际 LoadAsync 仍经真实资源管理器按需下载/验签远端包。
        /// </summary>
        public bool TreatBundledTestPrefabAsLocal { get; set; }

        /// <summary>接下来这么多次 GetDownloadSizeAsync 抛出失败。</summary>
        public int SizeCheckFailures { get; set; }

        /// <summary>接下来这么多次 DownloadAsync 抛出 TimeoutException。</summary>
        public int DownloadTimeouts { get; set; }

        /// <summary>接下来这么多次 DownloadAsync 抛出与 scope 无关的 OperationCanceledException。</summary>
        public int DownloadCancellations { get; set; }

        /// <summary>接下来这么多次按类型 LoadAsync 抛出与 scope 无关的 OperationCanceledException。</summary>
        public int LoadCancellations { get; set; }

        public int GetDownloadSizeCalls { get; private set; }
        public int DownloadCalls { get; private set; }
        public int LoadCalls { get; private set; }

        public readonly List<string> SizeKeys = new List<string>();
        public readonly List<string> DownloadKeys = new List<string>();
        public readonly List<string> LoadKeys = new List<string>();

        public LoadingInterfaceTestAssetManager(IAssetManager inner)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        }

        public void ResetCounters()
        {
            GetDownloadSizeCalls = 0;
            DownloadCalls = 0;
            LoadCalls = 0;
            SizeKeys.Clear();
            DownloadKeys.Clear();
            LoadKeys.Clear();
        }

        public UniTask InitializeAsync(CancellationToken ct = default) => _inner.InitializeAsync(ct);

        public UniTask<AssetHandle<T>> LoadAsync<T>(string key, CancellationToken ct = default) where T : UnityEngine.Object
        {
            LoadCalls++;
            LoadKeys.Add(key);
            if (LoadCancellations > 0)
            {
                LoadCancellations--;
                return UniTask.FromException<AssetHandle<T>>(new OperationCanceledException("simulated load cancellation"));
            }
            return _inner.LoadAsync<T>(key, ct);
        }

        public UniTask<AssetHandle<T>> LoadAsync<T>(StagedCatalog staged, string key, CancellationToken ct = default) where T : UnityEngine.Object
            => _inner.LoadAsync<T>(staged, key, ct);

        public UniTask<AssetHandle<UnityEngine.Object>> LoadAsync(string key, Type type, CancellationToken ct = default)
            => _inner.LoadAsync(key, type, ct);

        public UniTask<IReadOnlyList<AssetLocation>> ResolveLabelAsync(string label, CancellationToken ct = default)
            => _inner.ResolveLabelAsync(label, ct);

        public AssetScope CreateScope(string name) => new AssetScope(this, name);

        public UniTask<StagedCatalog> StageVerifiedCatalogAsync(byte[] catalogBytes, string catalogUrl, string catalogHash,
            string catalogSha256, CancellationToken ct = default)
            => _inner.StageVerifiedCatalogAsync(catalogBytes, catalogUrl, catalogHash, catalogSha256, ct);

        public void ActivateStagedCatalog(StagedCatalog staged) => _inner.ActivateStagedCatalog(staged);

        public bool RestoreStartupCatalog() => _inner.RestoreStartupCatalog();

        public void MarkActiveAsStartup() => _inner.MarkActiveAsStartup();

        public string ActiveVerifiedCatalogHash => _inner.ActiveVerifiedCatalogHash;

        public LocatorSnapshot CaptureLocatorSnapshot() => _inner.CaptureLocatorSnapshot();

        public (long Parses, long Registers) CatalogRegistrationCounts => _inner.CatalogRegistrationCounts;

        public UniTask CleanBundleCacheAsync() => _inner.CleanBundleCacheAsync();

        public UniTask<SceneLocation> ResolveSceneAsync(string key, string labelPrefix, CancellationToken ct = default)
            => _inner.ResolveSceneAsync(key, labelPrefix, ct);

        public UniTask<UnityEngine.SceneManagement.Scene> LoadSceneAsync(string key, IProgress<float> progress = null)
            => _inner.LoadSceneAsync(key, progress);

        public UniTask<long> GetDownloadSizeAsync(IReadOnlyCollection<string> keysOrLabels, CancellationToken ct = default)
        {
            GetDownloadSizeCalls++;
            if (keysOrLabels != null)
                foreach (string key in keysOrLabels) SizeKeys.Add(key);
            if (SizeCheckFailures > 0)
            {
                SizeCheckFailures--;
                return UniTask.FromException<long>(new InvalidOperationException("simulated download size check failure"));
            }
            if (UseDownloadSizeOverride) return UniTask.FromResult(DownloadSizeOverride);
            if (TreatBundledTestPrefabAsLocal
                && _inner is FlakyAssetManager flaky
                && flaky.SimulatedDownloadBytes <= 0)
                return UniTask.FromResult(0L);
            return _inner.GetDownloadSizeAsync(keysOrLabels, ct);
        }

        public UniTask DownloadAsync(IReadOnlyCollection<string> keysOrLabels, IProgress<DownloadProgress> progress = null,
            CancellationToken ct = default)
        {
            DownloadCalls++;
            if (keysOrLabels != null)
                foreach (string key in keysOrLabels) DownloadKeys.Add(key);
            if (DownloadTimeouts > 0)
            {
                DownloadTimeouts--;
                return UniTask.FromException(new TimeoutException("simulated download timeout"));
            }
            if (DownloadCancellations > 0)
            {
                DownloadCancellations--;
                return UniTask.FromException(new OperationCanceledException("simulated download cancellation"));
            }
            return _inner.DownloadAsync(keysOrLabels, progress, ct);
        }

        public UniTask<long> GetBundleDownloadSizeAsync(IReadOnlyCollection<string> bundleFiles, CancellationToken ct = default)
            => _inner.GetBundleDownloadSizeAsync(bundleFiles, ct);

        public UniTask DownloadBundlesAsync(IReadOnlyCollection<string> bundleFiles, IProgress<DownloadProgress> progress = null,
            CancellationToken ct = default)
            => _inner.DownloadBundlesAsync(bundleFiles, progress, ct);

        public string RemoteCatalogUrl => _inner.RemoteCatalogUrl;

        public string RemoteCatalogJsonUrl => _inner.RemoteCatalogJsonUrl;

        public void RemoveStagedCatalog(StagedCatalog staged) => _inner.RemoveStagedCatalog(staged);

        public (int InPackage, int Remote) CountBundles() => _inner.CountBundles();

        public UniTask<long> GetRemoteRemainingSizeAsync(CancellationToken ct = default)
            => _inner.GetRemoteRemainingSizeAsync(ct);

        public UniTask DownloadAllRemoteAsync(IProgress<DownloadProgress> progress = null, CancellationToken ct = default)
            => _inner.DownloadAllRemoteAsync(progress, ct);

        public string RemoteContentSignature => _inner.RemoteContentSignature;

        public UniTask<DownloadCacheClearResult> ClearDownloadCacheAsync() => _inner.ClearDownloadCacheAsync();

        public IReadOnlyList<AssetInfo> Snapshot() => _inner.Snapshot();
    }
}
