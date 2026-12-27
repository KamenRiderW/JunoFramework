using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Game;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试 DevMode 组用的假启动脚本：启动必定失败，看启动失败时弹不弹详情、服务有没有就绪。
    /// 测试替身：Bootstrap 的失败分支。InitializeAsync 必抛异常，用来验证失败时不发布 Services、不进入下一个场景。
    /// </summary>
    public class FailingBootstrap : Bootstrap
    {
        protected override IAssetManager CreateManager() => new FailingAssetManager();

        sealed class FailingAssetManager : IAssetManager
        {
            public async UniTask InitializeAsync(CancellationToken ct = default)
            {
                await UniTask.Yield();
                throw new InvalidOperationException("simulated init failure");
            }

            public UniTask<AssetHandle<T>> LoadAsync<T>(string key, CancellationToken ct = default) where T : UnityEngine.Object
                => throw new NotSupportedException();

            public UniTask<AssetHandle<T>> LoadAsync<T>(StagedCatalog staged, string key, CancellationToken ct = default) where T : UnityEngine.Object
                => throw new NotSupportedException();

            public UniTask<AssetHandle<UnityEngine.Object>> LoadAsync(string key, Type type, CancellationToken ct = default)
                => throw new NotSupportedException();

            public UniTask<IReadOnlyList<AssetLocation>> ResolveLabelAsync(string label, CancellationToken ct = default)
                => throw new NotSupportedException();

            public AssetScope CreateScope(string name) => throw new NotSupportedException();

            public UniTask<SceneLocation> ResolveSceneAsync(string key, string labelPrefix, CancellationToken ct = default)
                => throw new NotSupportedException();

            public UniTask<UnityEngine.SceneManagement.Scene> LoadSceneAsync(string key, IProgress<float> progress = null)
                => throw new NotSupportedException();

            public UniTask<StagedCatalog> StageVerifiedCatalogAsync(byte[] catalogBytes, string catalogUrl, string catalogHash,
                string catalogSha256, CancellationToken ct = default) => throw new NotSupportedException();

            public void ActivateStagedCatalog(StagedCatalog staged) => throw new NotSupportedException();

            public bool RestoreStartupCatalog() => throw new NotSupportedException();

            public void MarkActiveAsStartup() => throw new NotSupportedException();

            public string ActiveVerifiedCatalogHash => null;

            public LocatorSnapshot CaptureLocatorSnapshot() => new LocatorSnapshot();

            public (long Parses, long Registers) CatalogRegistrationCounts => (0, 0);

            public UniTask CleanBundleCacheAsync() => throw new NotSupportedException();

            public UniTask<long> GetDownloadSizeAsync(IReadOnlyCollection<string> keysOrLabels, CancellationToken ct = default)
                => throw new NotSupportedException();

            public UniTask DownloadAsync(IReadOnlyCollection<string> keysOrLabels, IProgress<DownloadProgress> progress = null, CancellationToken ct = default)
                => throw new NotSupportedException();

            public UniTask<long> GetBundleDownloadSizeAsync(IReadOnlyCollection<string> bundleFiles, CancellationToken ct = default)
                => throw new NotSupportedException();

            public UniTask DownloadBundlesAsync(IReadOnlyCollection<string> bundleFiles, IProgress<DownloadProgress> progress = null,
                CancellationToken ct = default) => throw new NotSupportedException();

            public string RemoteCatalogUrl => null;

            public string RemoteCatalogJsonUrl => null;

            public void RemoveStagedCatalog(StagedCatalog staged)
            {
            }

            public (int InPackage, int Remote) CountBundles() => (0, 0);

            public UniTask<long> GetRemoteRemainingSizeAsync(CancellationToken ct = default) => throw new NotSupportedException();

            public UniTask DownloadAllRemoteAsync(IProgress<DownloadProgress> progress = null, CancellationToken ct = default)
                => throw new NotSupportedException();

            public string RemoteContentSignature => "";

            public UniTask<DownloadCacheClearResult> ClearDownloadCacheAsync() =>
                UniTask.FromResult(DownloadCacheClearResult.NotAvailable);

            public IReadOnlyList<AssetInfo> Snapshot() => Array.Empty<AssetInfo>();
        }
    }
}
