using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;

namespace JunoFramework.Core.Assets
{
    /// <summary>
    /// 资源管理的接口：业务代码只经它加载、下载资源和场景；这个文件里还有资源、场景的位置信息。
    /// 业务代码只依赖此接口，不直接使用 Addressables，便于日后替换底层方案。
    /// </summary>
    public interface IAssetManager
    {
        UniTask InitializeAsync(CancellationToken ct = default);

        /// <summary>加载资源，返回引用计数句柄。调用方必须 Dispose 句柄以释放。</summary>
        UniTask<AssetHandle<T>> LoadAsync<T>(string key, CancellationToken ct = default) where T : UnityEngine.Object;

        /// <summary>
        /// 从暂存目录（StageVerifiedCatalogAsync 的句柄）按 key 加载资源，**不解析到当前目录的同名资源**：热更新流程在激活之前
        /// 用它读代码清单、补充元数据和热更 DLL，保证读到的都是新目录里的那份（见 `docs/modules/assets-and-hot-update.md`）。
        /// 句柄单独计引用，不和当前目录的同名资源共用；调用方必须 Dispose。暂存目录已经卸掉、或者 key 不在暂存目录里时抛异常。
        /// 仅限主线程。
        /// </summary>
        UniTask<AssetHandle<T>> LoadAsync<T>(StagedCatalog staged, string key, CancellationToken ct = default) where T : UnityEngine.Object;

        /// <summary>
        /// 按运行时类型加载（预加载用）。和 LoadAsync&lt;T&gt;(key) 共用同一条引用计数：
        /// 用这里加载 (key, typeof(GameObject)) 之后，LoadAsync&lt;GameObject&gt;(key) 会直接命中。type 必须是 UnityEngine.Object 的子类。
        /// </summary>
        UniTask<AssetHandle<UnityEngine.Object>> LoadAsync(string key, Type type, CancellationToken ct = default);

        /// <summary>
        /// 查出 label 下的所有资源（key + 类型），不加载。同一个资源在 catalog 里每种类型一条（例如 Sprite 贴图有 Texture2D 和 Sprite 两条），
        /// 这里全部返回；只返回 UnityEngine.Object 类型的资源，场景不包含在内。label 不存在或为空时返回空列表。
        /// </summary>
        UniTask<IReadOnlyList<AssetLocation>> ResolveLabelAsync(string label, CancellationToken ct = default);

        /// <summary>创建作用域，作用域 Dispose 时自动释放其名下所有句柄。</summary>
        AssetScope CreateScope(string name);

        /// <summary>
        /// 暂存一份**已经验签、摘要校验通过**的 catalog 字节：解析 `ContentCatalogData`、`CreateLocator`、
        /// `CreateCatalogLocationWithHashDependencies&lt;ContentCatalogProvider&gt;` + `AddResourceLocator(locator, catalogHash, catalogLocation)`，
        /// 加进 locator 列表但**不换当前目录**。调用方必须先完成验签/绑定/摘要校验；这里只做解析和注册，不再 fetch。
        /// catalogUrl 是已验证 catalog 的地址（用来生成 locator 的远程 .hash 依赖），catalogHash 是索引里的 Addressables `.hash` token，
        /// catalogSha256 是已验证 catalog JSON 精确字节的 SHA-256（调用方已核对）。解析失败抛异常且不注册 locator。
        /// 返回的句柄只用于激活/卸载；生产路径不清空 locator 列表。
        /// </summary>
        UniTask<StagedCatalog> StageVerifiedCatalogAsync(byte[] catalogBytes, string catalogUrl, string catalogHash, string catalogSha256,
            CancellationToken ct = default);

        /// <summary>
        /// 激活暂存目录：快照启动时的 content catalog locator，移除它，保留恰好一个已验证 locator；`DynamicResourceLocator`
        /// 保持恰好一个。激活只切 locator 列表，不 fetch、不清 bundle 缓存。开始后不能取消。失败抛异常（调用方按失败处理）。
        /// </summary>
        void ActivateStagedCatalog(StagedCatalog staged);

        /// <summary>
        /// 回滚到启动时的 locator：移除已验证 locator，用初始化时的快照（LocalHash + CatalogLocation）重新注册；
        /// `DynamicResourceLocator` 保持恰好一个。没有激活过时返回 false。生产路径不清空 locator 列表。
        /// </summary>
        bool RestoreStartupCatalog();

        /// <summary>
        /// 把当前已验证 locator 记为这次启动的回滚目标：启动时从持久化 active 索引恢复旧版本后调用，
        /// 之后激活新目录失败时 <see cref="RestoreStartupCatalog"/> 恢复的是这个已验证旧版本，而不是安装包基线。
        /// 没有已验证 locator 时退化为重新快照当前 locator；只改快照，不动 locator 列表。
        /// </summary>
        void MarkActiveAsStartup();

        /// <summary>已经激活的已验证 catalog；没有时为 null/空。给日志、状态和激活后核对用。</summary>
        string ActiveVerifiedCatalogHash { get; }

        /// <summary>
        /// 诊断/证据：当前 locator 列表的组成（启动 content locator / 已验证 locator / Dynamic 数量）和一个可解析 key
        /// 的来源（locator id、provider、URL、bundle hash）。只读，不注册/移除 locator；正常游戏逻辑不依赖它。
        /// </summary>
        LocatorSnapshot CaptureLocatorSnapshot();

        /// <summary>当前进程解析过的 `ContentCatalogData` 次数和成功注册的已验证 locator 次数（诊断/证据用，拒绝路径应为 0）。</summary>
        (long Parses, long Registers) CatalogRegistrationCounts { get; }

        /// <summary>
        /// 清掉新 catalog 不再引用的旧 bundle 缓存，以及当前 catalog 里同名 bundle 的旧版本（保留当前版本）——组设置是“旧版本不自动清”，
        /// 热更新要先下载、加载代码、激活、进第一个场景，回退时要用旧 bundle，所以清理推迟到这里。清理失败只打警告，不抛异常；WebGL 没有
        /// Caching API，跳过。手动 verified locator 的活动目录清理属缓存层；Bootstrap 在已验证 locator 激活时跳过它（避免
        /// CleanBundleCache 通过 CatalogLocation 再取一次 catalog/.hash，违反约定）。原生上会先等缓存就绪，最多
        /// CacheReadyTimeoutSeconds（Bootstrap 按 SystemSettings 覆盖，默认 5 秒）。
        /// </summary>
        UniTask CleanBundleCacheAsync();

        /// <summary>
        /// 查场景：key 是不是一个场景的 key（label 不算），以及场景文件上打了哪些以 labelPrefix 开头的 label（例如 "Preload_"；
        /// null 或空串表示不查 label）。key 不存在或不是场景时返回 null。不加载、不下载。
        /// </summary>
        UniTask<SceneLocation> ResolveSceneAsync(string key, string labelPrefix, CancellationToken ct = default);

        /// <summary>
        /// 加载场景，整场景切换（LoadSceneMode.Single）：当前的场景全部卸载（DontDestroyOnLoad 的物体除外）。
        /// 旧场景如果也是这样加载的，它的句柄在卸载时由 Addressables 自动释放（bundle 随之卸载），不用手动释放。
        /// 进度 0–1 报告到 progress。开始后不能取消（Addressables 的场景加载不支持取消）。失败抛 InvalidOperationException，原场景还在。
        /// </summary>
        UniTask<UnityEngine.SceneManagement.Scene> LoadSceneAsync(string key, IProgress<float> progress = null);

        /// <summary>
        /// 这些 key / label 还需要下载多少字节（所有依赖合在一起、去重，已缓存的不算），0 表示无需下载。不存在的 key / label 忽略。
        /// 按 label 展开时不含场景：label 可以打在几个场景上（表示"这些场景要用它"），场景只在直接传它的 key 时才算进来。
        /// 注意：没有 bundle 缓存的平台上，远程 bundle 即使下载过也按全量计算（Addressables 的 ComputeSize，WebGL 上实测如此）。
        /// </summary>
        UniTask<long> GetDownloadSizeAsync(IReadOnlyCollection<string> keysOrLabels, CancellationToken ct = default);

        /// <summary>
        /// 把这些 key / label 的远程依赖下载到本地缓存（不加载进内存），进度按字节报告。不存在的 key / label 忽略；
        /// 按 label 展开时不含场景（同 GetDownloadSizeAsync）。失败抛 AssetDownloadException（带失败类别和出错请求的信息）。
        /// </summary>
        UniTask DownloadAsync(IReadOnlyCollection<string> keysOrLabels, IProgress<DownloadProgress> progress = null, CancellationToken ct = default);

        /// <summary>
        /// 补丁清单里的这些 bundle 文件还要下载多少字节（热更新流程调整）：按文件名在 catalog 的远程资源包里找，
        /// 只算这些包本身，不展开依赖；已经缓存的算 0，WebGL 没有缓存 API，总是报全量。清单和目录对不上（文件名找不到、
        /// 或者找到的是进包的那个）时抛 InvalidOperationException。
        /// </summary>
        UniTask<long> GetBundleDownloadSizeAsync(IReadOnlyCollection<string> bundleFiles, CancellationToken ct = default);

        /// <summary>
        /// 按文件名下载补丁清单里的这些远程资源包（不展开依赖）：热更新补丁下载的唯一入口，大小和进度按包算。
        /// 分批下载（和全部下载共用每批的包数、字节数），ct 在一批下完之后才生效；失败抛 AssetDownloadException，
        /// 已经下完的留在缓存里，再调一次只下剩下的。不改变 DownloadAllRemoteAsync 的“全部远程”语义。
        /// </summary>
        UniTask DownloadBundlesAsync(IReadOnlyCollection<string> bundleFiles, IProgress<DownloadProgress> progress = null, CancellationToken ct = default);

        /// <summary>当前使用的远程 catalog 地址（.hash 文件的 URL）；没有远程 catalog 或还没初始化时为 null。给开发者面板显示。</summary>
        string RemoteCatalogUrl { get; }

        /// <summary>远程 catalog 的 .json 地址（由 RemoteCatalogUrl 的 .hash 换成 .json）；没有远程 catalog 时为 null。</summary>
        string RemoteCatalogJsonUrl { get; }

        /// <summary>卸掉暂存目录（移除 locator）；没暂存过、已经卸掉或已经激活时什么都不做。不碰当前目录和缓存。</summary>
        void RemoveStagedCatalog(StagedCatalog staged);

        /// <summary>
        /// 当前 catalog 里的资源包：在安装包里的和远程的各几个（第 13 项）。给开发者面板、冒烟测试汇总显示，确认手上是哪种分发方式的包。
        /// 没有资源包（Editor 的 Use Asset Database）或还没初始化时都是 0。
        /// </summary>
        (int InPackage, int Remote) CountBundles();

        /// <summary>
        /// 全部远程内容里本机还没缓存的一共多少字节（"全部下载"）：按 catalog 里所有远程资源包算，已经缓存的不算。
        /// 没有缓存 API 的平台（WebGL）总是报全量（Addressables 不知道浏览器缓存了什么），调用方自己决定要不要用。没有远程内容时是 0。
        /// </summary>
        UniTask<long> GetRemoteRemainingSizeAsync(CancellationToken ct = default);

        /// <summary>
        /// 把全部远程内容里还没缓存的资源包下载到本地缓存（下完就从内存里卸掉）。分批下载（每批最多 8 个包、8 MB），
        /// ct 在一批下完之后才生效（Addressables 的下载开始后停不下来），取消时抛 OperationCanceledException；进度按字节。
        /// 失败抛 AssetDownloadException（带失败类别），已经下完的留在缓存里，再调一次只下剩下的。
        /// </summary>
        UniTask DownloadAllRemoteAsync(IProgress<DownloadProgress> progress = null, CancellationToken ct = default);

        /// <summary>
        /// 全部远程资源包的"版本"：包的文件名（带内容 hash）排序后算的 hash。热更、发新版本换了远程内容就会变；没有远程内容时是空字符串。
        /// "全部下载"用它记住玩家对哪一份内容点过 Later。
        /// </summary>
        string RemoteContentSignature { get; }

        /// <summary>
        /// 开发者显式清缓存（测"首次下载"）：删除已验证缓存里所有非 active/pending 的文件（含上一版/基线），
        /// 异步返回结果。正在使用的 bundle 跳过、不删；不支持持久缓存的平台（WebGL 由浏览器管理）返回未执行。
        /// 自动清理不走这里（用 guard + 已验证索引的计划）。
        /// </summary>
        UniTask<DownloadCacheClearResult> ClearDownloadCacheAsync();

        /// <summary>当前已加载资源快照，供调试窗口使用。</summary>
        IReadOnlyList<AssetInfo> Snapshot();
    }

    /// <summary>开发者显式清缓存的结果：删掉/跳过的文件数，以及这次是否真的执行（WebGL/无持久缓存为 false）。</summary>
    public readonly struct DownloadCacheClearResult
    {
        public DownloadCacheClearResult(int cleared, int inUse, int failed, bool performed)
        {
            Cleared = cleared;
            InUse = inUse;
            Failed = failed;
            Performed = performed;
        }

        /// <summary>删掉的有效缓存文件数。</summary>
        public int Cleared { get; }

        /// <summary>因为仍被打开/引用而跳过的文件数。</summary>
        public int InUse { get; }

        /// <summary>删除失败的文件数。</summary>
        public int Failed { get; }

        /// <summary>这次是否真的执行了清理（false = 平台不支持/未初始化）。</summary>
        public bool Performed { get; }

        public static DownloadCacheClearResult NotAvailable => new DownloadCacheClearResult(0, 0, 0, false);
    }

    public readonly struct AssetInfo
    {
        public readonly string Key;
        public readonly Type Type;
        public readonly int RefCount;

        public AssetInfo(string key, Type type, int refCount)
        {
            Key = key;
            Type = type;
            RefCount = refCount;
        }
    }

    /// <summary>
    /// 一份暂存的内容目录：已经加进 Addressables 的 locator 列表，但还不是当前目录。测试可以只给 LocalHash 造假句柄；
    /// 真实实现（StageVerifiedCatalogAsync）另外带已验证 catalog 的 SHA-256 和地址。用完必须交给 IAssetManager.RemoveStagedCatalog
    /// （激活之后它归管理器所有，Remove 是空操作）。
    /// </summary>
    public sealed class StagedCatalog
    {
        /// <param name="localHash">暂存目录的本地 hash（Addressables `.hash` token）；WebGL 没有运行时目录缓存，可能为空。</param>
        public StagedCatalog(string localHash) : this(localHash, null, null)
        {
        }

        /// <param name="localHash">已验证 catalog 的 Addressables `.hash` token。</param>
        /// <param name="catalogSha256">已验证 catalog JSON 精确字节的 SHA-256；测试假句柄为 null。</param>
        /// <param name="catalogUrl">已验证 catalog 的地址（locator 的远程 .hash 依赖由它生成）。</param>
        public StagedCatalog(string localHash, string catalogSha256, string catalogUrl)
        {
            LocalHash = localHash;
            CatalogSha256 = catalogSha256;
            CatalogUrl = catalogUrl;
        }

        /// <summary>
        /// 暂存目录的本地 hash（原生上等于远程 catalog 的 .hash）。WebGL 没有运行时目录缓存，为空，调用方不能靠它验证。
        /// </summary>
        public string LocalHash { get; }

        /// <summary>已验证 catalog JSON 字节的 SHA-256（真实句柄非空，测试假句柄为空）。</summary>
        public string CatalogSha256 { get; }

        /// <summary>已验证 catalog 的地址（真实句柄非空，测试假句柄为空）。</summary>
        public string CatalogUrl { get; }

        /// <summary>是不是由 StageVerifiedCatalogAsync 建出来的（带已验证字节的 SHA-256）。</summary>
        public bool IsVerified => !string.IsNullOrEmpty(CatalogSha256);

        public override string ToString() => string.IsNullOrEmpty(LocalHash) ? "staged catalog (no local hash)" : $"staged catalog {LocalHash}";
    }

    /// <summary>
    /// locator 列表快照（证据/诊断用）：列表组成 + 一个 key 实际解析到的 locator/provider/URL/hash。
    /// `ResolvedFromStartup`/`ResolvedFromActiveVerified` 用 locator 引用判断，即使内置与签名 catalog 内容相同也能区分来源。
    /// </summary>
    public sealed class LocatorSnapshot
    {
        public string ProbeKey;
        public int LocatorCount;
        public int DynamicCount;
        public bool StartupContentPresent;
        public string StartupContentId;
        public bool ActiveVerifiedPresent;
        public string ActiveVerifiedId;
        public bool Resolved;
        public string ResolvedLocator;
        public bool ResolvedFromStartup;
        public bool ResolvedFromActiveVerified;
        public string ResolvedProvider;
        public string ResolvedUrl;
        public string ResolvedHash;

        public override string ToString() =>
            $"key={ProbeKey ?? "none"} locators={LocatorCount} dynamic={DynamicCount} " +
            $"startupContent={(StartupContentPresent ? StartupContentId ?? "present" : "none")} " +
            $"activeVerified={(ActiveVerifiedPresent ? ActiveVerifiedId ?? "present" : "none")} " +
            $"resolved={(Resolved ? ResolvedLocator ?? "present" : "none")}" +
            $"{(ResolvedFromStartup ? "(startup)" : ResolvedFromActiveVerified ? "(active-verified)" : "")} " +
            $"provider={ResolvedProvider ?? "none"} url={ResolvedUrl ?? "none"} hash={ResolvedHash ?? "none"}";
    }

    /// <summary>一个可加载的资源：key + 类型。</summary>
    public readonly struct AssetLocation : IEquatable<AssetLocation>
    {
        public readonly string Key;
        public readonly Type Type;

        public AssetLocation(string key, Type type)
        {
            Key = key;
            Type = type;
        }

        public bool Equals(AssetLocation other) => Key == other.Key && Type == other.Type;
        public override bool Equals(object obj) => obj is AssetLocation other && Equals(other);
        public override int GetHashCode() => ((Key?.GetHashCode() ?? 0) * 397) ^ (Type?.GetHashCode() ?? 0);
        public override string ToString() => $"{Key} ({Type?.Name})";
    }

    /// <summary>ResolveSceneAsync 的结果：场景的 key 和场景文件上打的 label（按名字排序）。</summary>
    public sealed class SceneLocation
    {
        public SceneLocation(string key, IReadOnlyList<string> labels)
        {
            Key = key;
            Labels = labels ?? Array.Empty<string>();
        }

        public string Key { get; }
        public IReadOnlyList<string> Labels { get; }

        public override string ToString() => $"{Key} [{string.Join(", ", Labels)}]";
    }
}
