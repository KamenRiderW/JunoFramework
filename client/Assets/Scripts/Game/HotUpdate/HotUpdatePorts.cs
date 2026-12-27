using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using static JunoFramework.Game.Async.Delay;

namespace JunoFramework.Game.HotUpdate
{
    /// <summary>启动前读完 guard 之后的去向。见 `docs/modules/assets-and-hot-update.md`。</summary>
    public enum HotUpdateStartup
    {
        /// <summary>应用版本没变、没有 pending：正常启动。</summary>
        Normal,

        /// <summary>上次 pending 没成功、有备份：初始化前恢复好了，这次再试新补丁。</summary>
        Restored,

        /// <summary>上次 pending 没成功、没有备份：初始化前删了运行时目录缓存，回到安装包基线再试新补丁。</summary>
        BaselineFallback,

        /// <summary>同一份内容已经连续失败到阈值：不再试它，跑上一个可用版本。</summary>
        Quarantined,

        /// <summary>该回退却回退不了（没有备份、删运行时目录缓存也失败）：初始化后只给"重试"。</summary>
        RetryOnly,
    }

    /// <summary>一次启动的热更新结果。</summary>
    public enum HotUpdateOutcome
    {
        /// <summary>没有远程目录、目录检查没完成（离线）或者没有补丁：按原流程继续。</summary>
        Continue,

        /// <summary>清单为空：没有补丁，不弹窗、不计数。</summary>
        NoPatch,

        /// <summary>清单和目录都已经验证过：不弹窗、不重新下载。</summary>
        Verified,

        /// <summary>补丁已经下完（或本来就在缓存里），调用方可以暂存目录、验证代码了。</summary>
        ReadyToStage,

        /// <summary>玩家选了"用旧版本继续"或者这份内容被隔离：跑上一个可用版本，不加载新代码。</summary>
        ContinueOldVersion,

        /// <summary>玩家关闭窗口/按返回键退出应用，或者流程中止。</summary>
        Quit,

        /// <summary>没有可回退的版本，只能重试（调用方显示重启/重试提示）。</summary>
        RetryOnly,
    }

    /// <summary>一次读到的补丁清单（PatchManifestLoader 的结果，测试可以给假数据）。</summary>
    public readonly struct HotUpdateManifest
    {
        public readonly PatchManifestStatus Status;
        public readonly PatchManifest Manifest;
        public readonly string Detail;

        public HotUpdateManifest(PatchManifestStatus status, PatchManifest manifest, string detail)
        {
            Status = status;
            Manifest = manifest;
            Detail = detail;
        }

        public static HotUpdateManifest Ok(PatchManifest manifest) =>
            new HotUpdateManifest(PatchManifestStatus.Ok, manifest, manifest != null ? manifest.Describe() : "");

        public static HotUpdateManifest Failed(string detail) =>
            new HotUpdateManifest(PatchManifestStatus.Failed, null, detail);

        public static HotUpdateManifest NoRemote() =>
            new HotUpdateManifest(PatchManifestStatus.NoRemote, null, "no remote catalog");
    }

    /// <summary>一次启动的热更新结果，带清单和说明（日志、测试用）。</summary>
    public sealed class HotUpdateResult
    {
        public HotUpdateResult(HotUpdateOutcome outcome, PatchManifest manifest, string detail)
        {
            Outcome = outcome;
            Manifest = manifest;
            Detail = detail;
        }

        public HotUpdateOutcome Outcome { get; }
        public PatchManifest Manifest { get; }
        public string Detail { get; }

        public override string ToString() => $"{Outcome}: {Detail}";
    }

    /// <summary>激活暂存目录的结果（见 `docs/modules/assets-and-hot-update.md`）。</summary>
    public enum HotUpdateActivation
    {
        /// <summary>激活成功；或者根本不需要激活（当前目录就是目标）。</summary>
        Activated,

        /// <summary>激活之前就失败了（远程 hash 变了、取不到目录）：当前目录没动，可以当场回退到上一个可用版本。</summary>
        NotActivated,

        /// <summary>激活已经发起但失败、或激活后活动目录不对：当前目录可能已经换了，只能重启，靠 guard 在下一次启动恢复。</summary>
        Failed,
    }

    /// <summary>失败窗的选择（按钮：重试 / 用旧版本继续）。</summary>
    public enum HotUpdateFailureChoice
    {
        Retry,
        OldVersion,
        Quit,
    }

    /// <summary>
    /// 热更新流程要的界面：通知窗、失败窗、磁盘不足、切手机流量、下载进度。
    /// 真实实现是 HotUpdatePrompts（LoadingScreen + 随包文字）；测试用记录调用的替身。
    /// 只做显示和等玩家选择，不知道补丁和状态。
    /// </summary>
    public interface IHotUpdatePrompts
    {
        /// <summary>
        /// 通知窗：显示要下载多少字节，只有一个确定。estimated 为 true 时另外说明是估算（WebGL）。
        /// mobileData 为 true 时写明当前使用手机流量。返回 true = 玩家点了确定；false = 返回键/退出。
        /// </summary>
        UniTask<bool> ShowNoticeAsync(long bytes, bool estimated, bool mobileData, CancellationToken ct);

        /// <summary>失败窗：原因（玩家看得懂的那句）+ 重试 / 用旧版本继续（canContinueWithOldVersion 为 false 时只有重试）。</summary>
        UniTask<HotUpdateFailureChoice> ShowFailureAsync(string reason, bool canContinueWithOldVersion, CancellationToken ct);

        /// <summary>磁盘空间不足：只有重试。返回 true = 重试（再查一次），false = 退出。</summary>
        UniTask<bool> ShowStorageFullAsync(CancellationToken ct);

        /// <summary>下载中切到手机流量：继续用手机流量 / 不用流量。返回 true = 继续。</summary>
        UniTask<bool> ShowMobileDataAsync(long remainingBytes, CancellationToken ct);

        /// <summary>等返回键（退出应用）；不弹窗，下载阶段用。ct 取消时返回 false。</summary>
        UniTask<bool> WaitBackAsync(CancellationToken ct);

        /// <summary>下载进度（0–1 由调用方换算；这里只管显示百分比和阶段文字）。</summary>
        void ReportProgress(DownloadProgress progress);
    }

    /// <summary>
    /// 运行时内容目录的备份/恢复/删除。见 `docs/modules/assets-and-hot-update.md`。真实实现是 HotUpdateCatalogStorage
    /// （`persistentDataPath/JunoFrameworkContent/active-catalog` 的已验证 catalog 字节 + meta，备份在 `JunoFrameworkHotUpdate/catalog-backup`；
    /// 不再是 Addressables 的 `com.unity.addressables` 运行时目录缓存）；测试用替身。WebGL 没有运行时目录缓存，只能备份成"安装包基线"标记。
    /// </summary>
    public interface IHotUpdateCatalogStorage
    {
        /// <summary>这个平台有运行时目录缓存（WebGL 没有）。</summary>
        bool SupportsRuntimeCatalog { get; }

        /// <summary>本机现在有运行时目录缓存（原生）。</summary>
        bool RuntimeCatalogExists { get; }

        /// <summary>本机当前活动目录的 hash（Addressables `.hash` token）；没有时为 null。</summary>
        string CurrentRuntimeCatalogHash { get; }

        /// <summary>
        /// 读已验证活动 catalog 原始字节（不在这里校验；调用方必须按签名索引重算 SHA-256）。没有活动目录或元数据 SHA 不符时返回 false。
        /// WebGL 没有持久 store，返回 false。
        /// </summary>
        bool TryReadActiveCatalog(out byte[] bytes, out string sha256, out string catalogHash);

        /// <summary>激活之前原子写已验证活动 catalog；没有持久 store 的平台上返回 false，签名源每次启动重新 fetch/验签。</summary>
        UniTask<bool> WriteActiveCatalogAsync(byte[] catalogBytes, string catalogSha256, string catalogHash, long sequence,
            string payloadHash, string keyId, CancellationToken ct);

        /// <summary>
        /// 备份当前运行时目录。catalogHash 为 null 表示当前是安装包基线（没有运行时目录），只写一个"基线"标记。
        /// 返回是否成功。
        /// </summary>
        UniTask<bool> BackupAsync(string catalogHash, CancellationToken ct);

        /// <summary>在 Addressables 初始化之前恢复备份；备份是"基线"时删掉运行时目录缓存。返回是否成功。</summary>
        UniTask<bool> RestoreAsync(HotUpdateGuard.BackupInfo backup, CancellationToken ct);

        /// <summary>删掉备份（应用版本变化、guard 文件损坏时）。返回是否成功（删完确认不存在）。</summary>
        UniTask<bool> DeleteBackupAsync(CancellationToken ct);

        /// <summary>删掉运行时目录缓存，回到安装包基线。返回是否成功（删完确认不存在）。</summary>
        UniTask<bool> DeleteRuntimeCatalogAsync(CancellationToken ct);
    }

    /// <summary>热更新流程的参数（真实启动用默认值；测试替换时间、网络、磁盘和退出）。</summary>
    public sealed class HotUpdateFlowOptions
    {
        /// <summary>安装包版本；和状态文件里的不同就清运行时目录缓存、备份、guard、已验证。</summary>
        public string AppVersion = UnityEngine.Application.version;

        /// <summary>
        /// 构建身份里的初始签名 key id：guard 没有 currentKeyId 时用它初始化；应用版本变化重置后也回到它。
        /// 没有签名身份的构建（Editor/update=None）为空。
        /// </summary>
        public string InitialKeyId = "";

        /// <summary>是否在下载前检查磁盘空间（WebGL 不检查）。</summary>
        public bool CheckDiskSpace = true;

        /// <summary>补丁大小是不是估算（WebGL 的 SizeToDownload 总是全量）。</summary>
        public bool EstimatedSize = false;

        /// <summary>当前是不是手机流量。WebGL 不识别网络类型，恒为 false。</summary>
        public Func<bool> IsOnCarrierData = () =>
#if UNITY_WEBGL && !UNITY_EDITOR
            false;
#else
            UnityEngine.Application.internetReachability == UnityEngine.NetworkReachability.ReachableViaCarrierDataNetwork;
#endif

        /// <summary>persistentDataPath 所在盘的剩余字节；负数 = 不知道/不检查。</summary>
        public Func<long> FreeDiskBytes = DefaultFreeDiskBytes;

        /// <summary>取远程 catalog 的 .hash 内容（激活前再核一次）；取不到抛异常。默认走 PatchManifestLoader 的取文件（带 cache-busting）。</summary>
        public Func<string, CancellationToken, UniTask<string>> FetchCatalogHash = DefaultFetchCatalogHash;

        static UniTask<string> DefaultFetchCatalogHash(string url, CancellationToken ct) =>
            string.IsNullOrEmpty(url) ? UniTask.FromResult<string>(null) : PatchManifestLoader.Fetch(url, ct);

        /// <summary>网络失败自动重试的间隔（秒），个数就是自动重试的次数。</summary>
        public System.Collections.Generic.IReadOnlyList<float> NetworkRetryDelays = SystemSettings.Current.DownloadRetryDelays;

        /// <summary>下载中多久看一次是不是切到了手机流量（秒）。</summary>
        public float MobileDataCheckSeconds = SystemSettings.Current.MobileDataCheckSeconds;

        /// <summary>等待重试间隔；测试可以换成立即完成。</summary>
        public Func<float, CancellationToken, UniTask> Delay = DefaultDelay;

        static UniTask DefaultDelay(float seconds, CancellationToken ct) => DelayOrNextFrame(seconds, ct);

        static long DefaultFreeDiskBytes()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            return -1;
#else
            try
            {
                string root = System.IO.Path.GetPathRoot(UnityEngine.Application.persistentDataPath);
                if (string.IsNullOrEmpty(root)) return -1;
                return new System.IO.DriveInfo(root).AvailableFreeSpace;
            }
            catch (Exception)
            {
                return -1;
            }
#endif
        }
    }
}
