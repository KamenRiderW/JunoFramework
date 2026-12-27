using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets.Signing;
using JunoFramework.Core.Diagnostics;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.AddressableAssets.ResourceLocators;
using UnityEngine.AddressableAssets.ResourceProviders;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.ResourceManagement.Exceptions;
using UnityEngine.ResourceManagement.ResourceLocations;
using UnityEngine.ResourceManagement.ResourceProviders;
using UnityEngine.SceneManagement;

namespace JunoFramework.Core.Assets
{
    /// <summary>
    /// 资源管理的 Addressables 实现：同一份资源只加载一次，记着引用数，都还了才真正释放。
    /// 同一份指 key 和类型 (key, type) 都相同。
    /// 仅限主线程使用（兼容 WebGL）。
    /// </summary>
    public sealed class AddressablesAssetManager : IAssetManager
    {
        sealed class Entry
        {
            public string Key;
            public Type Type;
            public AsyncOperationHandle Handle;
            public int RefCount;
        }

        /// <summary>暂存的已验证目录：StagedCatalog 对外是不透明的，locator 和 catalog location 只留在这里。</summary>
        sealed class Staged
        {
            public IResourceLocator Locator;
            public IResourceLocation CatalogLocation;
            public StagedCatalog Public;
            public bool Registered;
            public bool Active;
        }

        /// <summary>Addressables 初始化后快照的启动 locator：content catalog locator + 它的 LocalHash/CatalogLocation。</summary>
        sealed class StartupLocator
        {
            public IResourceLocator Locator;
            public string LocalHash;
            public IResourceLocation CatalogLocation;
        }

        // 按运行时类型加载要调用 Addressables.LoadAssetAsync<T>；Addressables 按 Type 加载的 ProvideResource(location, Type) 是 private 的，
        // 所以对 StartLoad<T> 用 MakeGenericMethod 构造一次、按类型缓存。T 都是引用类型，IL2CPP 走共享泛型代码（第 11 项真机验证）。
        static readonly MethodInfo StartLoadMethod = typeof(AddressablesAssetManager).GetMethod(nameof(StartLoad), BindingFlags.NonPublic | BindingFlags.Static);
        static readonly Dictionary<Type, Func<string, AsyncOperationHandle>> Starters = new Dictionary<Type, Func<string, AsyncOperationHandle>>();

        readonly Dictionary<(string, Type), Entry> _entries = new Dictionary<(string, Type), Entry>();
        readonly Dictionary<StagedCatalog, Staged> _staged = new Dictionary<StagedCatalog, Staged>();
        bool _catalogDependencyWarned;
        StartupLocator _startupLocator;
        IResourceLocator _dynamicLocator;
        bool _startupCaptured;
        Staged _activeVerified;
        long _catalogParses;
        long _catalogRegisters;

        // 下面三个策略值由 Bootstrap 用游戏层的 SystemSettings 覆盖（核心层不引用游戏层）；这里的默认值只给单独建的管理器（测试）用。

        /// <summary>更新 catalog 后清理旧缓存前，最多等下载缓存准备好多久（秒）。</summary>
        public float CacheReadyTimeoutSeconds { get; set; } = 5f;

        /// <summary>"全部下载"每批最多几个包、多少字节：取消（比如切到手机流量）在一批下完后生效，所以一批不能太大。</summary>
        public int DownloadAllBatchBundles { get; set; } = 8;

        public long DownloadAllBatchBytes { get; set; } = 8L * 1024 * 1024;

        /// <param name="name">调试窗口里显示的名字。</param>
        public AddressablesAssetManager(string name = "AssetManager")
        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            AssetDebugRegistry.Register(this, name);
#endif
        }

        public async UniTask InitializeAsync(CancellationToken ct = default)
        {
            var op = Addressables.InitializeAsync(false);
            try
            {
                await WaitAsync(op, null, ct);
                ThrowIfFailed(op, "Addressables initialization failed");
            }
            finally
            {
                ReleaseWhenDone(op);
            }
            CaptureStartupLocators();
        }

        /// <summary>
        /// 快照启动 locator：Addressables 初始化结果里的 content catalog locator（有 CatalogLocation 的那个，
        /// 不是 "CatalogLocator" 临时 map，也不是 DynamicResourceLocator）和 DynamicResourceLocator 引用。
        /// 生产路径激活/回滚只动这两个，不清空 locator 列表。
        /// </summary>
        void CaptureStartupLocators()
        {
            _startupLocator = null;
            _dynamicLocator = null;
            foreach (var locator in Addressables.ResourceLocators)
            {
                if (locator == null) continue;
                if (string.Equals(locator.LocatorId, "DynamicResourceLocator", StringComparison.Ordinal))
                {
                    _dynamicLocator = locator;
                    continue;
                }
                var info = Addressables.GetLocatorInfo(locator);
                if (_startupLocator == null && info?.CatalogLocation != null)
                    _startupLocator = new StartupLocator { Locator = locator, LocalHash = info.LocalHash, CatalogLocation = info.CatalogLocation };
            }
            _startupCaptured = true;
            var names = new List<string>();
            foreach (var locator in Addressables.ResourceLocators)
            {
                if (locator == null) continue;
                var info = Addressables.GetLocatorInfo(locator);
                names.Add($"{locator.LocatorId} (local hash {(string.IsNullOrEmpty(info?.LocalHash) ? "none" : info.LocalHash)}, " +
                          $"catalog location {(info?.CatalogLocation == null ? "none" : "present")})");
            }
            GameLog.Info($"[Assets] Startup locators: {string.Join("; ", names)}. " +
                         $"Content catalog locator: {(_startupLocator == null ? "none" : _startupLocator.Locator.LocatorId)}; " +
                         $"dynamic locator: {(_dynamicLocator == null ? "none" : "present")}.");
        }

        public async UniTask<AssetHandle<T>> LoadAsync<T>(string key, CancellationToken ct = default) where T : UnityEngine.Object
        {
            var entry = await AcquireAsync(key, typeof(T), StartLoad<T>, ct);
            return new AssetHandle<T>((T)ResultOf(entry, typeof(T)), () => ReleaseRef(entry));
        }

        public async UniTask<AssetHandle<T>> LoadAsync<T>(StagedCatalog staged, string key, CancellationToken ct = default) where T : UnityEngine.Object
        {
            if (staged == null) throw new ArgumentNullException(nameof(staged));
            if (string.IsNullOrEmpty(key)) throw new ArgumentException("Asset key is null or empty.", nameof(key));
            if (!_staged.TryGetValue(staged, out var entry))
                throw new InvalidOperationException("The staged content catalog is no longer available (it was removed).");
            if (!entry.Locator.Locate(key, typeof(T), out var locations) || locations == null || locations.Count == 0)
                throw new InvalidOperationException($"Asset '{key}' ({typeof(T).Name}) is not in the staged content catalog.");
            ct.ThrowIfCancellationRequested();

            // 固定按暂存目录里的位置加载：Addressables 不会再按 key 在当前目录里找一次，同名资源不会解析到旧目录。
            var op = Addressables.LoadAssetAsync<T>(locations[0]);
            try
            {
                await WaitAsync(op, null, ct);
                ThrowIfFailed(op, $"Failed to load asset '{key}' ({typeof(T).Name}) from the staged content catalog");
                var asset = op.Result;
                if (asset == null)
                    throw new InvalidOperationException($"Asset '{key}' ({typeof(T).Name}) from the staged content catalog is null.");
                return new AssetHandle<T>(asset, () => ReleaseWhenDone(op));
            }
            catch
            {
                // 取消/失败时加载可能还在跑：等它结束再释放（和当前目录的加载一样），不留没有主人的操作。
                ReleaseWhenDone(op);
                throw;
            }
        }

        public async UniTask<AssetHandle<UnityEngine.Object>> LoadAsync(string key, Type type, CancellationToken ct = default)
        {
            if (type == null) throw new ArgumentNullException(nameof(type));
            if (!typeof(UnityEngine.Object).IsAssignableFrom(type))
                throw new ArgumentException($"Type {type.FullName} is not a UnityEngine.Object.", nameof(type));

            var entry = await AcquireAsync(key, type, GetStarter(type), ct);
            return new AssetHandle<UnityEngine.Object>(ResultOf(entry, type), () => ReleaseRef(entry));
        }

        /// <summary>
        /// 加载成功后取结果并核对类型。按 object 加载的（类型定义在热更程序集里，见 HasOnlyUnresolvedType）结果可能不是要的类型，
        /// 这时先把刚占的引用放掉再抛异常，不漏引用。
        /// </summary>
        UnityEngine.Object ResultOf(Entry entry, Type type)
        {
            var result = entry.Handle.Result as UnityEngine.Object;
            if (result != null && type.IsInstanceOfType(result)) return result;

            // 先把实际类型和消息拼好再放引用：这是最后一个引用时 ReleaseRef 会把操作句柄销毁，之后读 Result 会抛 invalid handle。
            string actual = result == null ? "null" : "a " + result.GetType().Name;
            ReleaseRef(entry);
            throw new InvalidOperationException($"Asset '{entry.Key}' is {actual}, not a {type.Name}.");
        }

        public async UniTask<IReadOnlyList<AssetLocation>> ResolveLabelAsync(string label, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(label)) throw new ArgumentException("Label is null or empty.", nameof(label));

            // 不存在的 label 返回空列表（状态 Succeeded），不会抛 InvalidKeyException。
            var op = Addressables.LoadResourceLocationsAsync(label);
            try
            {
                await WaitAsync(op, null, ct);
                ThrowIfFailed(op, $"Failed to resolve label '{label}'");
                var locations = op.Result;
                var result = new List<AssetLocation>();
                if (locations == null) return result;

                var seen = new HashSet<AssetLocation>();
                foreach (var location in locations)
                {
                    var type = location.ResourceType;
                    // 类型记成 System.Object 的：类型定义在热更程序集里（见 HasOnlyUnresolvedType），按 UnityEngine.Object 加载。
                    if (type == typeof(object)) type = typeof(UnityEngine.Object);
                    if (type == null || !typeof(UnityEngine.Object).IsAssignableFrom(type)) continue; // 场景（SceneInstance）等
                    var item = new AssetLocation(location.PrimaryKey, type);
                    if (seen.Add(item)) result.Add(item);
                }
                return result;
            }
            finally
            {
                ReleaseWhenDone(op);
            }
        }

        public AssetScope CreateScope(string name) => new AssetScope(this, name);

        public async UniTask<SceneLocation> ResolveSceneAsync(string key, string labelPrefix, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(key)) throw new ArgumentException("Scene key is null or empty.", nameof(key));

            // 不存在的 key 返回空列表，不抛异常、不打日志。key 是 label 时找到的是 label 下的场景，PrimaryKey 对不上，不算。
            var op = Addressables.LoadResourceLocationsAsync(key, typeof(SceneInstance));
            bool found = false;
            try
            {
                await WaitAsync(op, null, ct);
                ThrowIfFailed(op, $"Failed to resolve scene '{key}'");
                if (op.Result != null)
                    foreach (var location in op.Result)
                        found |= location.PrimaryKey == key;
            }
            finally
            {
                ReleaseWhenDone(op);
            }
            if (!found) return null;

            // 反查场景文件上的 label：catalog 里没有"资源 → label"的表，只能遍历 key 找出 labelPrefix 开头、位置里含这个场景的。
            // Fast Mode 的 locator（AddressableAssetSettingsLocator）和打包模式的 catalog 的 Keys 都包含 label。
            var labels = new List<string>();
            if (!string.IsNullOrEmpty(labelPrefix))
            {
                foreach (var locator in Addressables.ResourceLocators)
                {
                    foreach (var k in locator.Keys)
                    {
                        if (!(k is string label) || !label.StartsWith(labelPrefix, StringComparison.Ordinal) || labels.Contains(label)) continue;
                        if (!locator.Locate(label, typeof(SceneInstance), out var locations)) continue;
                        foreach (var location in locations)
                        {
                            if (location.PrimaryKey != key) continue;
                            labels.Add(label);
                            break;
                        }
                    }
                }
                labels.Sort(StringComparer.Ordinal);
            }
            return new SceneLocation(key, labels);
        }

        /// <summary>
        /// 场景依赖集合里要整包校验的远程/索引字节总数（不读文件、不哈希）。场景装载开始时用它给进度定分母，
        /// 这样多个 bundle 的校验进度按整批累计，不会第一个完成就到 100%/被钉在 90%。
        /// </summary>
        async UniTask<long> ComputeSceneVerificationTotalAsync(string key)
        {
            var op = Addressables.LoadResourceLocationsAsync(key, typeof(SceneInstance));
            try
            {
                await WaitAsync(op, null, default);
                if (op.Status != AsyncOperationStatus.Succeeded || op.Result == null) return 0;
                foreach (var location in op.Result)
                    if (location.PrimaryKey == key) return PlannedVerificationTotal(location);
                return 0;
            }
            catch (Exception)
            {
                return 0; // 场景找不到/查询失败：LoadSceneAsync 自己会抛原来的错误，不在这里改变语义。
            }
            finally
            {
                ReleaseWhenDone(op);
            }
        }

        public async UniTask<Scene> LoadSceneAsync(string key, IProgress<float> progress = null)
        {
            if (string.IsNullOrEmpty(key)) throw new ArgumentException("Scene key is null or empty.", nameof(key));

            // 这一批 provider 的整包校验进度按场景依赖集合的签名索引总字节累计；校验每帧只读一块，进度条据此继续走。
            // 只查位置/索引 bytes，不读文件、不做哈希；查不到（Editor/Fast Mode、没有索引）时总字节为 0，进度只用 PercentComplete。
            VerifiedContentCache.BeginVerificationBatch(await ComputeSceneVerificationTotalAsync(key));
            // 句柄由 Addressables 跟踪：这个场景之后被卸载时（下一次 Single 加载），AddressablesImpl.OnSceneUnloaded 会释放它。
            var op = Addressables.LoadSceneAsync(key, LoadSceneMode.Single);
            Action<AsyncOperationHandle> report = null;
            if (progress != null)
            {
                // 校验是场景装载的一部分，但最后 10% 留给场景激活/集成，避免校验完成就显示 100% 后停住。
                report = h => progress.Report(Mathf.Max(h.PercentComplete, VerifiedContentCache.CurrentVerificationFraction * 0.9f));
            }
            await WaitAsync(op, report, default);
            if (op.Status == AsyncOperationStatus.Succeeded)
            {
                progress?.Report(1f);
                return op.Result.Scene;
            }

            var inner = op.OperationException;
            if (op.IsValid()) Addressables.Release(op); // 失败的句柄要释放，否则已加载的依赖 bundle 留在内存里
            throw new InvalidOperationException(inner != null ? $"Failed to load scene '{key}': {inner.Message}" : $"Failed to load scene '{key}'.", inner);
        }

        public UniTask<StagedCatalog> StageVerifiedCatalogAsync(byte[] catalogBytes, string catalogUrl, string catalogHash,
            string catalogSha256, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (catalogBytes == null || catalogBytes.Length == 0)
                throw new ArgumentException("The verified catalog bytes are empty.", nameof(catalogBytes));
            if (string.IsNullOrEmpty(catalogUrl))
                throw new ArgumentException("The verified catalog URL is empty.", nameof(catalogUrl));
            if (string.IsNullOrEmpty(catalogSha256))
                throw new ArgumentException("The verified catalog SHA-256 is empty.", nameof(catalogSha256));

            // 这里只解析已经验签/核对过摘要的字节；不再 fetch，也不接受调用方没验过的内容。
            _catalogParses++;
            ContentCatalogData data;
            try
            {
                data = JsonUtility.FromJson<ContentCatalogData>(Encoding.UTF8.GetString(catalogBytes));
            }
            catch (Exception e)
            {
                throw new InvalidOperationException($"The verified catalog JSON could not be parsed: {e.Message}", e);
            }
            if (data == null)
                throw new InvalidOperationException("The verified catalog JSON parsed to null.");
            ct.ThrowIfCancellationRequested();

            IResourceLocator locator = data.CreateLocator();
            // 手动 locator 必须带 local hash + 远程 catalog location，保留 CanUpdateContent/RemoteCatalogUrl/备份能力。
            IResourceLocation catalogLocation = Addressables.CreateCatalogLocationWithHashDependencies<ContentCatalogProvider>(catalogUrl);
            Addressables.AddResourceLocator(locator, string.IsNullOrEmpty(catalogHash) ? null : catalogHash, catalogLocation);
            _catalogRegisters++;

            var staged = new StagedCatalog(catalogHash, catalogSha256, catalogUrl);
            _staged.Add(staged, new Staged
            {
                Locator = locator, CatalogLocation = catalogLocation, Public = staged, Registered = true,
            });
            var info = Addressables.GetLocatorInfo(locator);
            GameLog.Info($"[Assets] Staged verified catalog {Short(catalogSha256)} (hash {(string.IsNullOrEmpty(catalogHash) ? "none" : catalogHash)}, " +
                         $"url {catalogUrl}, can update {info != null && info.CanUpdateContent}); the active catalog is unchanged.");
            return UniTask.FromResult(staged);
        }

        public void ActivateStagedCatalog(StagedCatalog staged)
        {
            if (staged == null) throw new ArgumentNullException(nameof(staged));
            if (!_staged.TryGetValue(staged, out var entry))
                throw new InvalidOperationException("The staged verified catalog is no longer available (it was removed).");
            if (entry.Active) return;
            if (!_startupCaptured) CaptureStartupLocators();

            // 移除启动 content locator（快照保留供回滚），已验证 locator 已经在列表里；DynamicResourceLocator 保持恰好一个。
            if (_startupLocator != null)
            {
                Addressables.RemoveResourceLocator(_startupLocator.Locator);
                GameLog.Info($"[Assets] Removed the startup content catalog locator '{_startupLocator.Locator.LocatorId}' (kept for rollback).");
            }
            if (_activeVerified != null && _activeVerified != entry)
            {
                Addressables.RemoveResourceLocator(_activeVerified.Locator);
                _activeVerified.Registered = false;
                _activeVerified.Active = false;
            }
            // 回滚（RestoreStartupCatalog）会把已验证 locator 从列表里摘掉；再次激活时必须重新注册。
            if (!entry.Registered)
            {
                Addressables.AddResourceLocator(entry.Locator, string.IsNullOrEmpty(entry.Public.LocalHash) ? null : entry.Public.LocalHash,
                    entry.CatalogLocation);
                entry.Registered = true;
                _catalogRegisters++;
                GameLog.Info($"[Assets] Re-registered the verified catalog locator {Short(entry.Public.LocalHash)} after rollback.");
            }
            entry.Active = true;
            _activeVerified = entry;
            EnsureSingleDynamicLocator();
            GameLog.Info($"[Assets] Activated verified catalog {Short(staged.CatalogSha256)} (hash {(string.IsNullOrEmpty(staged.LocalHash) ? "none" : staged.LocalHash)}).");
        }

        public bool RestoreStartupCatalog()
        {
            bool changed = false;
            if (_activeVerified != null)
            {
                Addressables.RemoveResourceLocator(_activeVerified.Locator);
                _activeVerified.Registered = false;
                _activeVerified.Active = false;
                _activeVerified = null;
                changed = true;
            }
            // 激活在“移除启动 locator”之后失败时 _activeVerified 还没置上；只要启动快照不在列表里就补回去。
            if (_startupLocator != null && !ContainsLocator(_startupLocator.Locator))
            {
                Addressables.AddResourceLocator(_startupLocator.Locator, _startupLocator.LocalHash, _startupLocator.CatalogLocation);
                changed = true;
                GameLog.Info($"[Assets] Restored the startup content catalog locator '{_startupLocator.Locator.LocatorId}' " +
                             $"(local hash {(string.IsNullOrEmpty(_startupLocator.LocalHash) ? "none" : _startupLocator.LocalHash)}).");
            }
            EnsureSingleDynamicLocator();
            return changed;
        }

        /// <summary>
        /// 启动时从持久化 active 索引恢复旧版本后，把当前已验证 locator 重新快照为回滚目标：
        /// 之后激活新目录失败/回退时恢复的是这个已验证旧版本，而不是安装包基线。
        /// </summary>
        public void MarkActiveAsStartup()
        {
            CaptureStartupLocators();
            GameLog.Info($"[Assets] The startup rollback target is now the verified catalog " +
                         $"{(_activeVerified?.Public?.LocalHash ?? "none")} (restored at startup).");
        }

        static bool ContainsLocator(IResourceLocator target)
        {
            foreach (var locator in Addressables.ResourceLocators)
                if (ReferenceEquals(locator, target)) return true;
            return false;
        }

        public string ActiveVerifiedCatalogHash => _activeVerified?.Public?.LocalHash;

        public (long Parses, long Registers) CatalogRegistrationCounts => (_catalogParses, _catalogRegisters);

        /// <summary>
        /// 证据/诊断：列出当前 locator 组成，并选一个 key 记录它实际解析到的 locator/provider/URL/hash。
        /// 用 locator 引用区分启动 content locator 与已验证 locator，即使两份 catalog 字节相同也能看出激活/回滚是否换了来源。
        /// 只读；不注册/移除 locator。
        /// </summary>
        public LocatorSnapshot CaptureLocatorSnapshot()
        {
            var snapshot = new LocatorSnapshot();
            var locators = new List<IResourceLocator>();
            foreach (var locator in Addressables.ResourceLocators)
            {
                if (locator == null) continue;
                locators.Add(locator);
                if (string.Equals(locator.LocatorId, "DynamicResourceLocator", StringComparison.Ordinal))
                    snapshot.DynamicCount++;
                if (_startupLocator != null && ReferenceEquals(locator, _startupLocator.Locator))
                {
                    snapshot.StartupContentPresent = true;
                    snapshot.StartupContentId = locator.LocatorId;
                }
                if (_activeVerified != null && ReferenceEquals(locator, _activeVerified.Locator))
                {
                    snapshot.ActiveVerifiedPresent = true;
                    snapshot.ActiveVerifiedId = locator.LocatorId;
                }
            }
            snapshot.LocatorCount = locators.Count;

            // 优先用已验证 locator 的 key（激活后仍可解析），其次是启动 content locator；都没有时退回列表里第一个能解析的。
            IResourceLocator keyLocator = _activeVerified != null ? _activeVerified.Locator : _startupLocator?.Locator;
            snapshot.ProbeKey = PickProbeKey(keyLocator);
            if (snapshot.ProbeKey == null)
            {
                foreach (var locator in locators)
                {
                    snapshot.ProbeKey = PickProbeKey(locator);
                    if (snapshot.ProbeKey != null) break;
                }
            }
            if (snapshot.ProbeKey == null) return snapshot;

            foreach (var locator in locators)
            {
                if (!locator.Locate(snapshot.ProbeKey, typeof(object), out var locations) || locations == null || locations.Count == 0)
                    continue;
                var location = locations[0];
                snapshot.Resolved = true;
                snapshot.ResolvedLocator = locator.LocatorId;
                snapshot.ResolvedFromStartup = _startupLocator != null && ReferenceEquals(locator, _startupLocator.Locator);
                snapshot.ResolvedFromActiveVerified = _activeVerified != null && ReferenceEquals(locator, _activeVerified.Locator);
                snapshot.ResolvedProvider = location.ProviderId;
                snapshot.ResolvedUrl = Addressables.ResourceManager.TransformInternalId(location);
                snapshot.ResolvedHash = (location.Data as AssetBundleRequestOptions)?.Hash;
                break;
            }
            return snapshot;
        }

        /// <summary>在 locator 的 key 里找一个按 object 能解析出位置的字符串 key（证据探针用；找不到返回 null）。</summary>
        static string PickProbeKey(IResourceLocator locator)
        {
            if (locator == null) return null;
            foreach (var key in locator.Keys)
            {
                if (!(key is string text) || string.IsNullOrEmpty(text)) continue;
                if (!locator.Locate(text, typeof(object), out var locations) || locations == null || locations.Count == 0) continue;
                return text;
            }
            return null;
        }

        /// <summary>DynamicResourceLocator 恰好一个；为了顺序移除过就在已验证 locator 之后加回。</summary>
        void EnsureSingleDynamicLocator()
        {
            var dynamics = new List<IResourceLocator>();
            foreach (var locator in Addressables.ResourceLocators)
                if (locator != null && string.Equals(locator.LocatorId, "DynamicResourceLocator", StringComparison.Ordinal))
                    dynamics.Add(locator);
            for (int i = 1; i < dynamics.Count; i++) Addressables.RemoveResourceLocator(dynamics[i]);
            if (dynamics.Count == 0)
            {
                if (_dynamicLocator == null) _dynamicLocator = new DynamicResourceLocatorAdapter();
                Addressables.AddResourceLocator(_dynamicLocator);
                GameLog.Info("[Assets] Re-added the dynamic resource locator after the verified locator.");
            }
        }

        /// <summary>
        /// 只在需要时给回滚补一个空动态 locator（正常初始化一定有真的 DynamicResourceLocator，不会走到这里）。
        /// 不做任何查找，只保证列表里的动态 locator 数量是一。
        /// </summary>
        sealed class DynamicResourceLocatorAdapter : IResourceLocator
        {
            public string LocatorId => "DynamicResourceLocator";
            public IEnumerable<object> Keys => Array.Empty<object>();

            public bool Locate(object key, Type type, out IList<IResourceLocation> locations)
            {
                locations = null;
                return false;
            }
        }

        public void RemoveStagedCatalog(StagedCatalog staged)
        {
            if (staged == null) return;
            if (!_staged.TryGetValue(staged, out var entry)) return;
            if (entry.Active)
            {
                GameLog.Info($"[Assets] The verified catalog {Short(staged.LocalHash)} is active; keeping its locator.");
                return;
            }
            _staged.Remove(staged);
            try
            {
                Addressables.RemoveResourceLocator(entry.Locator);
                entry.Registered = false;
            }
            catch (Exception e)
            {
                GameLog.Warn($"[Assets] Could not remove the staged catalog locator: {e.Message}");
            }
            GameLog.Info($"[Assets] Removed the staged verified catalog ({(string.IsNullOrEmpty(staged.LocalHash) ? "no local hash" : staged.LocalHash)}).");
        }

        static string Short(string hash) => string.IsNullOrEmpty(hash) ? "-" : hash.Length <= 12 ? hash : hash.Substring(0, 12);

        /// <summary>
        /// Unity 的 `Caching`/`CleanBundleCache` 不参与远程路径；远程 bundle 的旧版本由已验证缓存的
        /// `CleanupForPlan`（三档 + active/pending）清理。保留这个入口给旧调用方，不再动 Unity 缓存。
        /// </summary>
        public UniTask CleanBundleCacheAsync() => UniTask.CompletedTask;

        public async UniTask<long> GetDownloadSizeAsync(IReadOnlyCollection<string> keysOrLabels, CancellationToken ct = default)
        {
            // 新一次大小查询先清掉上一批的累计进度：LocateAsync 期间还没有任何真实校验，
            // Loading 的大小查询段不能读到上一批留下的旧进度（否则会凭空前进）。
            VerifiedContentCache.BeginVerificationBatch(0);
            var locations = await LocateAsync(keysOrLabels, ct);
            if (locations.Count == 0) return 0;

            // 按已验证缓存的实际文件 + 签名索引 bytes 算，不读 Unity Caching；依赖展开成 bundle locations 后按位置去重。
            var bundles = new Dictionary<string, IResourceLocation>(StringComparer.Ordinal);
            foreach (var location in locations) CollectBundleLocations(location, bundles);
            // 这批大小查询要校验的总字节：进度按整批累计，避免第一个文件完成就饱和。
            var batch = VerifiedContentCache.BeginVerificationBatch(PlannedVerificationBytes(bundles.Values));
            long total = 0;
            foreach (var bundle in bundles.Values) total += await RemainingBytesAsync(bundle, ct, NoOpProgress, batch);
            return total;
        }

        public async UniTask DownloadAsync(IReadOnlyCollection<string> keysOrLabels, IProgress<DownloadProgress> progress = null, CancellationToken ct = default)
        {
            var locations = await LocateAsync(keysOrLabels, ct);
            if (locations.Count == 0)
            {
                progress?.Report(new DownloadProgress(0, 0));
                return;
            }

            var op = Addressables.DownloadDependenciesAsync(locations, false);
            try
            {
                Action<AsyncOperationHandle> report = null;
                if (progress != null)
                    report = h =>
                    {
                        var status = h.GetDownloadStatus();
                        progress.Report(new DownloadProgress(status.DownloadedBytes, status.TotalBytes));
                    };
                await WaitAsync(op, report, ct);
                if (op.Status != AsyncOperationStatus.Succeeded)
                    throw ToDownloadException(op.OperationException, $"Failed to download {Describe(keysOrLabels)}");
                if (progress != null)
                {
                    long total = op.GetDownloadStatus().TotalBytes;
                    progress.Report(new DownloadProgress(total, total));
                }
            }
            finally
            {
                ReleaseWhenDone(op); // 取消时下载还在进行（Addressables 的下载停不下来），等它结束再释放
            }
        }

        public async UniTask<long> GetBundleDownloadSizeAsync(IReadOnlyCollection<string> bundleFiles, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var bundles = SelectRemoteBundles(bundleFiles);
            var batch = VerifiedContentCache.CreateVerificationBatch(PlannedVerificationBytes(bundles));
            long total = 0;
            foreach (var location in bundles) total += await RemainingBytesAsync(location, ct, NoOpProgress, batch);
            return total;
        }

        public async UniTask DownloadBundlesAsync(IReadOnlyCollection<string> bundleFiles, IProgress<DownloadProgress> progress = null, CancellationToken ct = default)
        {
            var bundles = SelectRemoteBundles(bundleFiles);
            var batch = VerifiedContentCache.CreateVerificationBatch(PlannedVerificationBytes(bundles));
            var pending = new List<(IResourceLocation Location, long Size)>();
            foreach (var location in bundles)
            {
                long size = await RemainingBytesAsync(location, ct, NoOpProgress, batch);
                if (size > 0) pending.Add((location, size));
            }
            await DownloadPendingAsync(pending, progress, ct, "the patch bundles");
        }

        /// <summary>
        /// 从 catalog 当前的资源包里按文件名挑出清单里的远程包。清单和目录对不上（找不到、或者找到的是进包的包）时抛异常：
        /// 这是构建/上传错配，不能当成“没有补丁”。同名包在旧目录和暂存目录里都有时取遍历到的那个（未变的包已缓存，不会重新下）。
        /// </summary>
        static List<IResourceLocation> SelectRemoteBundles(IReadOnlyCollection<string> bundleFiles)
        {
            if (bundleFiles == null) throw new ArgumentNullException(nameof(bundleFiles));
            var wanted = new HashSet<string>(bundleFiles, StringComparer.OrdinalIgnoreCase);
            var found = new Dictionary<string, IResourceLocation>(StringComparer.OrdinalIgnoreCase);
            foreach (var bundle in BundleLocations())
            {
                string name = System.IO.Path.GetFileName(bundle.Id);
                if (!wanted.Contains(name)) continue;
                if (!bundle.Remote)
                    throw new InvalidOperationException($"Patch bundle '{name}' is in the installation package; the patch manifest should list remote bundles only.");
                if (!found.ContainsKey(name)) found.Add(name, bundle.Location);
            }

            var result = new List<IResourceLocation>(bundleFiles.Count);
            foreach (string file in bundleFiles)
            {
                if (string.IsNullOrEmpty(file)) continue;
                if (!found.TryGetValue(file, out var location))
                    throw new InvalidOperationException($"Patch bundle '{file}' is not in the catalog.");
                result.Add(location);
            }
            return result;
        }

        public string RemoteCatalogUrl
        {
            get
            {
                foreach (var locator in Addressables.ResourceLocators)
                {
                    // 不看 CanUpdateContent：WebGL 上远程 catalog 不存本地，更新之后 LocalHash 为空，它就变成 false，但地址还在。
                    // catalog 位置的两个依赖：[0] 远程 .hash，[1] 本地缓存的 .hash（Addressables 1.22.3 的布局）。
                    var catalog = Addressables.GetLocatorInfo(locator)?.CatalogLocation;
                    if (catalog == null) continue;
                    if (catalog.HasDependencies && catalog.Dependencies.Count == 2)
                        return Addressables.ResourceManager.TransformInternalId(catalog.Dependencies[0]);

                    // 有依赖但不是预期的 2 个：报实际数量（这个属性会被轮询，只报一次）。没有依赖的本地目录不报，属于正常情况。
                    if (catalog.HasDependencies && !_catalogDependencyWarned)
                    {
                        _catalogDependencyWarned = true;
                        int count = catalog.Dependencies.Count;
                        GameLog.Warn($"[Assets] The remote catalog location has {count} {(count == 1 ? "dependency" : "dependencies")}; expected 2 (the remote .hash and the local cached .hash). The remote catalog URL is unavailable.");
                    }
                }
                return null;
            }
        }

        public string RemoteCatalogJsonUrl
        {
            get
            {
                // 远程 catalog 的位置是 .json；RemoteCatalogUrl 给的是它依赖的 .hash（Addressables 内部把 .json 换成 .hash）。
                return HashToJsonUrl(RemoteCatalogUrl);
            }
        }

        /// <summary>
        /// 把远程 catalog 的 .hash 地址换成 .json 地址：只替换路径末尾的 .hash，? 后的查询串和 # 后的片段原样保留。
        /// 直接 EndsWith(".hash") 会把带 CDN 签名参数的地址误判成没有远程 catalog。
        /// </summary>
        static string HashToJsonUrl(string hashUrl)
        {
            if (string.IsNullOrEmpty(hashUrl)) return null;

            // 路径在 ? 或 # 之前结束；两者都有时取靠前的那个。
            int end = hashUrl.Length;
            int query = hashUrl.IndexOf('?');
            int fragment = hashUrl.IndexOf('#');
            if (query >= 0 && (fragment < 0 || query < fragment)) end = query;
            else if (fragment >= 0) end = fragment;

            const string suffix = ".hash";
            if (end < suffix.Length ||
                string.Compare(hashUrl, end - suffix.Length, suffix, 0, suffix.Length, StringComparison.OrdinalIgnoreCase) != 0)
                return null;
            return hashUrl.Substring(0, end - suffix.Length) + ".json" + hashUrl.Substring(end);
        }

        /// <summary>catalog 位置的依赖数量诊断（正常是 2：[0] 远程 .hash、[1] 本地缓存 .hash）。</summary>
        string DescribeCatalogDependencies()
        {
            foreach (var locator in Addressables.ResourceLocators)
            {
                var catalog = Addressables.GetLocatorInfo(locator)?.CatalogLocation;
                if (catalog == null) continue;
                return DescribeDependencyCount(catalog.HasDependencies ? catalog.Dependencies.Count : 0);
            }
            return "there is no catalog location (the catalog check must have run first)";
        }

        /// <summary>把实际依赖数量写进诊断（纯函数，定向检查用）。</summary>
        static string DescribeDependencyCount(int count) =>
            $"the catalog location has {count} {(count == 1 ? "dependency" : "dependencies")} (expected 2: the remote .hash and the local cached .hash)";

        public (int InPackage, int Remote) CountBundles()
        {
            int inPackage = 0, remote = 0;
            foreach (var bundle in BundleLocations())
            {
                if (bundle.Remote) remote++;
                else inPackage++;
            }
            return (inPackage, remote);
        }

        /// <summary>
        /// catalog 里的全部资源包（按地址去重）。资源包的位置按包名登记在 catalog 里；内置/安装包前缀（本构建的
        /// RuntimePath/StreamingAssets 等，见 <see cref="VerifiedContentRuntime.ClassifyLocation"/>）进包，其余按远程算。
        /// </summary>
        static List<(IResourceLocation Location, string Id, bool Remote)> BundleLocations()
        {
            var result = new List<(IResourceLocation, string, bool)>();
            var seen = new HashSet<string>();
            foreach (var locator in Addressables.ResourceLocators)
            foreach (var key in locator.Keys)
            {
                if (!locator.Locate(key, typeof(IAssetBundleResource), out var locations)) continue;
                foreach (var location in locations)
                {
                    string id = Addressables.ResourceManager.TransformInternalId(location);
                    if (seen.Add(id))
                    {
                        // 和 provider/构建检查用同一个分类：不以“路径里出现 StreamingAssets”判内置。
                        bool builtin = VerifiedContentRuntime.ClassifyLocation(location.InternalId, id) == VerifiedLocationKind.Builtin;
                        result.Add((location, id, !builtin));
                    }
                }
            }
            return result;
        }

        /// <summary>大小查询不显示进度时传给校验的占位回调；非 null，使批次仍按真实已读字节累计（但界面不显示）。</summary>
        static readonly Action<float> NoOpProgress = _ => { };

        /// <summary>
        /// 这个 bundle 在签名索引里记录的字节数（远程 + 有索引才算；不需要读文件/哈希）。
        /// 用来给一批校验计划总字节，让多 bundle 进度按整批累计而不是每个文件各自到 100%。
        /// </summary>
        static long PlannedVerificationBytes(IResourceLocation location)
        {
            try
            {
                string transformed;
                try
                {
                    transformed = Addressables.ResourceManager.TransformInternalId(location);
                }
                catch (Exception)
                {
                    transformed = location?.InternalId;
                }
                if (VerifiedContentRuntime.ClassifyLocation(location?.InternalId, transformed) != VerifiedLocationKind.Remote)
                    return 0;
                if (!VerifiedContentRuntime.HasVerifiedIndex) return 0;
                string fileName = VerifiedContentRuntime.BundleFileName(location, transformed);
                if (string.IsNullOrEmpty(fileName) || !VerifiedContentRuntime.TryGetBundle(fileName, out ContentFileRef entry))
                    return 0;
                return entry.Bytes;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        static long PlannedVerificationBytes(IEnumerable<IResourceLocation> bundleLocations)
        {
            long total = 0;
            foreach (var location in bundleLocations) total += PlannedVerificationBytes(location);
            return total;
        }

        static long PlannedVerificationTotal(IResourceLocation root)
        {
            if (root == null) return 0;
            var bundles = new Dictionary<string, IResourceLocation>(StringComparer.Ordinal);
            CollectBundleLocations(root, bundles);
            return PlannedVerificationBytes(bundles.Values);
        }

        /// <summary>
        /// 跨帧增量版的剩余大小查询：这个包还要下载多少字节。远程 location 按签名索引 bytes 算，
        /// 缓存里已有且长度/SHA-256 一致的是 0；内置/安装包 location 是 0。没有签名索引/缺条目时抛异常
        /// （fail closed，不能把“不知道”报成 0）。校验每帧让出，完整 SHA-256 仍算。
        /// batch 非 null 时进度记在该操作自己的批次上，不填 Loading 的当前批。
        /// </summary>
        async UniTask<long> RemainingBytesAsync(IResourceLocation location, CancellationToken ct, Action<float> onProgress = null,
            VerifiedContentCache.VerificationBatch batch = null)
        {
            string transformed;
            try
            {
                transformed = Addressables.ResourceManager.TransformInternalId(location);
            }
            catch (Exception)
            {
                transformed = location?.InternalId;
            }
            var kind = VerifiedContentRuntime.ClassifyLocation(location?.InternalId, transformed);
            if (kind != VerifiedLocationKind.Remote) return 0;
            if (!VerifiedContentRuntime.HasVerifiedIndex)
            {
#if UNITY_EDITOR
                return 0; // Editor 不强制签名（开发例外）。
#else
                throw new InvalidOperationException(
                    $"Remote bundle '{transformed}' has no verified signed content index; the download size cannot be computed (fail closed).");
#endif
            }
            string fileName = VerifiedContentRuntime.BundleFileName(location, transformed);
            if (string.IsNullOrEmpty(fileName) || !VerifiedContentRuntime.TryGetBundle(fileName, out ContentFileRef entry))
                throw new InvalidOperationException(
                    $"Remote bundle '{fileName ?? transformed}' has no bundle/code entry in the verified signed index (fail closed).");
            return await VerifiedContentRuntime.IsCachedAndVerifiedAsync(VerifiedContentCache.Shared, entry.Sha256, entry.Bytes, onProgress, ct, batch)
                ? 0
                : entry.Bytes;
        }

        /// <summary>把 location 的依赖树展开成 bundle locations（按 InternalId 去重），don't 把资产 location 当包。</summary>
        static void CollectBundleLocations(IResourceLocation location, Dictionary<string, IResourceLocation> found)
        {
            if (location == null) return;
            string key = location.InternalId ?? "";
            if (!found.ContainsKey(key) &&
                (location.Data is AssetBundleRequestOptions || location.ResourceType == typeof(IAssetBundleResource)))
                found.Add(key, location);
            if (!location.HasDependencies) return;
            foreach (var dependency in location.Dependencies)
                CollectBundleLocations(dependency, found);
        }

        public async UniTask<long> GetRemoteRemainingSizeAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var remote = new List<IResourceLocation>();
            foreach (var bundle in BundleLocations())
                if (bundle.Remote) remote.Add(bundle.Location);
            var batch = VerifiedContentCache.CreateVerificationBatch(PlannedVerificationBytes(remote));
            long total = 0;
            foreach (var location in remote) total += await RemainingBytesAsync(location, ct, NoOpProgress, batch);
            return total;
        }

        public async UniTask DownloadAllRemoteAsync(IProgress<DownloadProgress> progress = null, CancellationToken ct = default)
        {
            var remote = new List<IResourceLocation>();
            foreach (var bundle in BundleLocations())
                if (bundle.Remote) remote.Add(bundle.Location);
            var batch = VerifiedContentCache.CreateVerificationBatch(PlannedVerificationBytes(remote));
            var pending = new List<(IResourceLocation Location, long Size)>();
            foreach (var location in remote)
            {
                long size = await RemainingBytesAsync(location, ct, NoOpProgress, batch);
                if (size > 0) pending.Add((location, size));
            }
            await DownloadPendingAsync(pending, progress, ct, "remote content");
        }

        /// <summary>
        /// 分批下载这些包（加载资源包 = 下载到缓存 + 读包头，和 DownloadDependenciesAsync 内部一样）。每批最多 max(1, DownloadAllBatchBundles) 个
        /// （配成 0 或负数时也至少装一个，避免空批原地打转）、DownloadAllBatchBytes 字节；ct 在一批下完之后生效（Addressables 的下载开始后停不下来）。全部下载和补丁下载共用。
        /// </summary>
        async UniTask DownloadPendingAsync(List<(IResourceLocation Location, long Size)> pending, IProgress<DownloadProgress> progress,
            CancellationToken ct, string what)
        {
            long total = 0;
            foreach (var p in pending) total += p.Size;
            long done = 0;
            progress?.Report(new DownloadProgress(0, total));

            int next = 0;
            while (next < pending.Count)
            {
                ct.ThrowIfCancellationRequested();
                var batch = new List<IResourceLocation>();
                next = TakeBatch(pending, next, DownloadAllBatchBundles, DownloadAllBatchBytes, batch, out long batchBytes);

                var op = Addressables.ResourceManager.ProvideResources<IAssetBundleResource>(batch);
                try
                {
                    long before = done, cap = batchBytes;
                    Action<AsyncOperationHandle> report = null;
                    if (progress != null)
                        report = h => progress.Report(new DownloadProgress(before + Math.Min(h.GetDownloadStatus().DownloadedBytes, cap), total));
                    // 一批开始以后不响应取消：Addressables 的下载停不下来（半途不等它也会下完），等这一批结束。
                    await WaitAsync(op, report, CancellationToken.None);
                    if (op.Status != AsyncOperationStatus.Succeeded)
                        throw ToDownloadException(op.OperationException, $"Failed to download {what}");
                }
                finally
                {
                    if (op.IsValid()) Addressables.Release(op);
                }
                done += batchBytes;
                progress?.Report(new DownloadProgress(done, total));
            }
        }

        /// <summary>
        /// 从 pending 的 next 开始装一批，返回下一项的下标。每批最多 max(1, configuredBundles) 个包（配成 0 或负数时也至少装一个，
        /// 否则空批会让调用方的循环原地打转）、maxBytes 字节；第一项不管多大都装，保证每次调用都有进展。
        /// </summary>
        static int TakeBatch(List<(IResourceLocation Location, long Size)> pending, int next, int configuredBundles, long maxBytes,
            List<IResourceLocation> batch, out long batchBytes)
        {
            int limit = Math.Max(1, configuredBundles);
            batchBytes = 0;
            while (next < pending.Count && batch.Count < limit && (batch.Count == 0 || batchBytes + pending[next].Size <= maxBytes))
            {
                batch.Add(pending[next].Location);
                batchBytes += pending[next].Size;
                next++;
            }
            return next;
        }

        public string RemoteContentSignature
        {
            get
            {
                var names = new List<string>();
                foreach (var bundle in BundleLocations())
                    if (bundle.Remote) names.Add(System.IO.Path.GetFileName(bundle.Id));
                if (names.Count == 0) return "";
                names.Sort(StringComparer.Ordinal);
                return UnityEngine.Hash128.Compute(string.Join("\n", names)).ToString();
            }
        }

        public UniTask<DownloadCacheClearResult> ClearDownloadCacheAsync()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            GameLog.Info("[Assets] ClearDownloadCache: not available on WebGL (the browser manages its cache).");
            return UniTask.FromResult(DownloadCacheClearResult.NotAvailable);
#else
            // 开发者显式清缓存 = 删已验证缓存里所有非 active/pending 的文件（含上一版/基线），active 引用跳过。
            VerifiedContentCache cache = VerifiedContentCache.Shared;
            VerifiedCacheCleanupResult cleanup = cache.ClearAllNonActive(VerifiedContentRuntime.PendingCacheHashes);
            var result = new DownloadCacheClearResult(cleanup.DeletedCount, cleanup.SkippedActiveCount,
                cleanup.FailedHashes.Count, cleanup.Performed);
            GameLog.Info($"[Assets] ClearDownloadCache: cleared {result.Cleared}, {result.InUse} in use, " +
                         $"{result.Failed} failed (verified cache; previous/baseline included, active/pending kept).");
            WriteCacheStateSnapshot(cache);
            return UniTask.FromResult(result);
#endif
        }

        /// <summary>派生 cache-state 的 best-effort 更新：只给诊断，写失败不影响功能。</summary>
        static void WriteCacheStateSnapshot(VerifiedContentCache cache)
        {
            try
            {
                string path = VerifiedContentCacheStateStore.PathFor();
                if (!VerifiedContentCacheStateStore.TryRead(path, out VerifiedCacheState state, out _))
                    state = new VerifiedCacheState();
                state.active.Clear();
                foreach (string hash in cache.ActiveHashes()) state.active.Add(hash);
                VerifiedContentCacheStateStore.Write(path, state);
            }
            catch (Exception e)
            {
                GameLog.Warn($"[Assets] Could not update the derived cache state: {e.Message}");
            }
        }

        /// <summary>
        /// 查出这些 key / label 的所有资源位置（任意类型），不存在的忽略。场景只在直接传它的 key 时才算：
        /// label 可以打在几个场景上（表示"这些场景要用它"），按 label 下载不应该把这些场景都下载了。
        /// </summary>
        static async UniTask<List<IResourceLocation>> LocateAsync(IReadOnlyCollection<string> keys, CancellationToken ct)
        {
            if (keys == null) throw new ArgumentNullException(nameof(keys));
            var result = new List<IResourceLocation>();
            if (keys.Count == 0) return result;

            var op = Addressables.LoadResourceLocationsAsync(keys, Addressables.MergeMode.Union);
            try
            {
                await WaitAsync(op, null, ct);
                ThrowIfFailed(op, $"Failed to resolve {Describe(keys)}");
                if (op.Result == null) return result;
                var requested = new HashSet<string>(keys);
                foreach (var location in op.Result) // 复制出来：句柄释放后结果列表可能被回收
                {
                    if (location.ResourceType == typeof(SceneInstance) && !requested.Contains(location.PrimaryKey)) continue;
                    result.Add(location);
                }
                return result;
            }
            finally
            {
                ReleaseWhenDone(op);
            }
        }

        /// <summary>
        /// 从 Addressables 的异常链里找出出错的网络请求（RemoteProviderException.WebRequestResult），按它分类。
        /// DownloadDependenciesAsync 失败时，原始的 RemoteProviderException 包在一两层 OperationException 里面。
        /// </summary>
        static AssetDownloadException ToDownloadException(Exception exception, string message)
        {
            for (var e = exception; e != null; e = e.InnerException)
            {
                if (e is RemoteProviderException remote && remote.WebRequestResult != null)
                {
                    var r = remote.WebRequestResult;
                    string result = r.Result.ToString();
                    var kind = DownloadErrorClassifier.Classify(result, r.ResponseCode, r.Error, r.ShouldRetryDownloadError());
                    return new AssetDownloadException($"{message}: {r.Error} ({result}, HTTP {r.ResponseCode}, {r.Url})",
                        kind, r.Url, r.ResponseCode, result, r.Error, exception);
                }
            }
            return new AssetDownloadException($"{message}: {exception?.Message ?? "unknown error"}", DownloadErrorKind.Content, null, 0, null, exception?.Message, exception);
        }

        static string Describe(IReadOnlyCollection<string> keys) => $"[{string.Join(", ", keys)}]";

        public IReadOnlyList<AssetInfo> Snapshot()
        {
            var list = new List<AssetInfo>(_entries.Count);
            foreach (var e in _entries.Values)
                list.Add(new AssetInfo(e.Key, e.Type, e.RefCount));
            return list;
        }

        async UniTask<Entry> AcquireAsync(string key, Type type, Func<string, AsyncOperationHandle> start, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(key)) throw new ArgumentException("Asset key is null or empty.", nameof(key));
            ct.ThrowIfCancellationRequested();

            var id = (key, type);
            if (!_entries.TryGetValue(id, out var entry))
            {
                entry = new Entry
                {
                    Key = key,
                    Type = type,
                    Handle = start(key),
                };
                _entries.Add(id, entry);
            }

            // 先占引用再等待，这样等待期间其他调用方释放也不会误卸载。
            entry.RefCount++;
            try
            {
                await WaitAsync(entry.Handle, null, ct);
                if (!entry.Handle.IsValid() || entry.Handle.Status != AsyncOperationStatus.Succeeded)
                    throw new InvalidOperationException(DescribeFailure(entry, key, type), entry.Handle.IsValid() ? entry.Handle.OperationException : null);
            }
            catch
            {
                // 失败的条目引用归零后会从表里移除，下次加载同一个 key 会向 Addressables 发起全新的加载（所以重试是真的重试）。
                ReleaseRef(entry);
                throw;
            }
            return entry;
        }

        /// <summary>
        /// 等待 Addressables 操作完成。不用 UniTask 的 handle.ToUniTask(cancellationToken)：它被取消后不会把挂在操作上的完成回调摘掉，
        /// 而它的等待对象会回到对象池给下一次 ToUniTask 复用，之后那个遗留回调一触发，就会把一个不相干的等待提前"完成"
        /// （实测：加载结束前 await 就返回，状态 None）。这里取消时尽量摘掉回调；经非泛型的 Completed 包装后不一定摘得掉
        /// （Addressables 1.22.3 的已知行为），晚到的完成回调无害：completion 已经按取消结束，TrySetResult 会被忽略。
        /// poll 不为 null 时改为逐帧查询，每帧调用一次（读下载进度）。
        /// </summary>
        static async UniTask WaitAsync(AsyncOperationHandle handle, Action<AsyncOperationHandle> poll, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (handle.IsDone) return;

            if (poll != null)
            {
                while (!handle.IsDone)
                {
                    poll(handle);
                    await UniTask.Yield(PlayerLoopTiming.Update, ct);
                }
                return;
            }

            var completion = new UniTaskCompletionSource();
            Action<AsyncOperationHandle> onCompleted = _ => completion.TrySetResult();
            handle.Completed += onCompleted;
            try
            {
                using (ct.CanBeCanceled ? ct.Register(() => completion.TrySetCanceled(ct)) : default)
                    await completion.Task;
            }
            finally
            {
                if (handle.IsValid()) handle.Completed -= onCompleted;
            }
        }

        static void ThrowIfFailed(AsyncOperationHandle handle, string message)
        {
            if (handle.Status == AsyncOperationStatus.Succeeded) return;
            var inner = handle.OperationException;
            throw new InvalidOperationException(inner != null ? $"{message}: {inner.Message}" : $"{message} (status {handle.Status}).", inner);
        }

        static string DescribeFailure(Entry entry, string key, Type type)
        {
            var handle = entry.Handle;
            if (!handle.IsValid()) return $"Failed to load asset '{key}' ({type.Name}): the operation handle is no longer valid.";
            return $"Failed to load asset '{key}' ({type.Name}): status {handle.Status}, done {handle.IsDone}, refCount {entry.RefCount}" +
                   (handle.OperationException != null ? $", {handle.OperationException.GetType().Name}: {handle.OperationException.Message}" : ", no exception");
        }

        static AsyncOperationHandle StartLoad<T>(string key) where T : UnityEngine.Object =>
            HasOnlyUnresolvedType(key, typeof(T)) ? Addressables.LoadAssetAsync<object>(key) : Addressables.LoadAssetAsync<T>(key);

        /// <summary>
        /// 这个 key 按 type 找不到、但有类型记成 System.Object 的位置：资源的类型定义在热更程序集里（ScriptableObject 等），
        /// catalog 在加载热更代码之前就读了，那时认不出这个类型。这时按 object 加载，结果再由调用方按 T 转（类型不对照样转换失败）。
        /// </summary>
        static bool HasOnlyUnresolvedType(string key, Type type)
        {
            bool unresolved = false;
            foreach (var locator in Addressables.ResourceLocators)
            {
                if (locator.Locate(key, type, out _)) return false;
                if (!locator.Locate(key, typeof(object), out var all)) continue;
                foreach (var location in all)
                    if (location.ResourceType == typeof(object)) unresolved = true;
            }
            return unresolved;
        }

        static Func<string, AsyncOperationHandle> GetStarter(Type type)
        {
            if (!Starters.TryGetValue(type, out var starter))
            {
                var method = StartLoadMethod.MakeGenericMethod(type);
                starter = (Func<string, AsyncOperationHandle>)Delegate.CreateDelegate(typeof(Func<string, AsyncOperationHandle>), method);
                Starters.Add(type, starter);
            }
            return starter;
        }

        void ReleaseRef(Entry entry)
        {
            if (--entry.RefCount > 0) return;
            _entries.Remove((entry.Key, entry.Type));
            ReleaseWhenDone(entry.Handle); // 加载中途取消时句柄还在运行
        }

        /// <summary>
        /// 释放句柄；操作还在进行时等它结束再释放。Addressables 的操作开始后停不下来，运行中就释放会把引用数减到 0、
        /// 当场销毁并重置这个操作（provider 完成时回调到的是已经销毁的操作：ProvideHandle 的版本号只在完成时变），
        /// 同一个资源再加载还会另起一次加载。推迟到完成再释放，期间别人再加载同一个资源时 Addressables 命中的是同一个操作。
        /// </summary>
        static void ReleaseWhenDone(AsyncOperationHandle handle)
        {
            if (!handle.IsValid()) return;
            if (handle.IsDone) Addressables.Release(handle);
            else handle.Completed += h => { if (h.IsValid()) Addressables.Release(h); };
        }
    }
}
