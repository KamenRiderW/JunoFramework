using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;

[assembly: InternalsVisibleTo("JunoFramework.Tests.Framework")]

namespace JunoFramework.Core.Assets
{
    /// <summary>
    /// 已验证缓存的一次失败分类：调用方按类决定重下、报存储错误还是程序错误。
    /// </summary>
    public enum VerifiedCacheFailure
    {
        None,

        /// <summary>sha256 不是 64 位小写十六进制；只在调用方写错时出现。</summary>
        InvalidHash,

        /// <summary>有效缓存文件不存在；只有临时 `.part` 文件时也算不存在。</summary>
        Missing,

        /// <summary>文件长度和签名索引记录的不一致。</summary>
        LengthMismatch,

        /// <summary>文件内容和文件名（完整 SHA-256）不一致。</summary>
        HashMismatch,

        /// <summary>读写磁盘失败（权限、空间、文件被占用等）。</summary>
        IoError,

        /// <summary>写入被取消（下载取消/中断路径）。</summary>
        Cancelled,

        /// <summary>对已经结束（提交或放弃）的写入句柄再提交。</summary>
        WriteNotActive,
    }

    /// <summary>
    /// 已验证缓存操作的结果：成功时 <see cref="Path"/> 是 `files/&lt;sha256&gt;`，失败时 <see cref="Failure"/> 是分类。
    /// </summary>
    public readonly struct VerifiedCacheResult
    {
        VerifiedCacheResult(bool ok, string path, VerifiedCacheFailure failure, string message, bool existed)
        {
            Ok = ok;
            Path = path;
            Failure = failure;
            Message = message;
            Existed = existed;
        }

        public bool Ok { get; }

        /// <summary>有效缓存文件的完整路径；失败时为 null。</summary>
        public string Path { get; }

        public VerifiedCacheFailure Failure { get; }

        /// <summary>给日志/证据看的细节；不面向玩家。</summary>
        public string Message { get; }

        /// <summary>提交时目标文件已经存在且校验通过（内容寻址下等价于同一份内容已经缓存）。</summary>
        public bool Existed { get; }

        public static VerifiedCacheResult Success(string path, bool existed = false) =>
            new VerifiedCacheResult(true, path, VerifiedCacheFailure.None, null, existed);

        public static VerifiedCacheResult Error(VerifiedCacheFailure failure, string message) =>
            new VerifiedCacheResult(false, null, failure, message, false);

        public override string ToString() =>
            Ok ? $"ok {Path}{(Existed ? " (already cached)" : "")}" : $"{Failure}: {Message}";
    }

    /// <summary>
    /// 清理结果状态：自动/计划清理只有在有可信计划时才执行；null/空计划一律不清理（fail closed）。
    /// </summary>
    public enum VerifiedCacheCleanupStatus
    {
        /// <summary>没有可执行的计划（null/空保留集合）：一个文件都没删，不能当成“已清空缓存”。</summary>
        NoPlan,

        /// <summary>清理已执行（按计划或开发者显式清缓存）；结果看 Deleted/SkippedActive/Kept/Failed。</summary>
        Completed,
    }

    /// <summary>
    /// 自动清理/显式清缓存的结果：只删未引用且不在保留集合里的有效缓存文件；`.part` 由临时文件清理单独负责。
    /// </summary>
    public sealed class VerifiedCacheCleanupResult
    {
        VerifiedCacheCleanupResult(VerifiedCacheCleanupStatus status, IReadOnlyList<string> deletedHashes,
            IReadOnlyList<string> skippedActiveHashes, IReadOnlyList<string> keptHashes, IReadOnlyList<string> failedHashes,
            string message)
        {
            Status = status;
            DeletedHashes = deletedHashes;
            SkippedActiveHashes = skippedActiveHashes;
            KeptHashes = keptHashes;
            FailedHashes = failedHashes;
            Message = message;
        }

        /// <summary>执行状态；<see cref="VerifiedCacheCleanupStatus.NoPlan"/> 表示没有计划、没有删除任何文件。</summary>
        public VerifiedCacheCleanupStatus Status { get; }

        /// <summary>清理是否真的执行了（false = 无计划/未清理；和“删了 0 个文件”是两件事）。</summary>
        public bool Performed => Status == VerifiedCacheCleanupStatus.Completed;

        /// <summary>状态细节（例如计划为空的原因）；已执行时为 null。</summary>
        public string Message { get; }

        /// <summary>实际删掉的有效缓存 sha256（排序）。</summary>
        public IReadOnlyList<string> DeletedHashes { get; }

        /// <summary>因为仍被引用而跳过的 sha256（排序）。</summary>
        public IReadOnlyList<string> SkippedActiveHashes { get; }

        /// <summary>因为调用方给了保留集合而留下的 sha256（排序）。</summary>
        public IReadOnlyList<string> KeptHashes { get; }

        /// <summary>删除失败的 sha256（排序）；调用方按存储错误处理。</summary>
        public IReadOnlyList<string> FailedHashes { get; }

        public int DeletedCount => DeletedHashes.Count;
        public int SkippedActiveCount => SkippedActiveHashes.Count;

        /// <summary>清理已执行的结果。</summary>
        public static VerifiedCacheCleanupResult Completed(IReadOnlyList<string> deletedHashes,
            IReadOnlyList<string> skippedActiveHashes, IReadOnlyList<string> keptHashes, IReadOnlyList<string> failedHashes) =>
            new VerifiedCacheCleanupResult(VerifiedCacheCleanupStatus.Completed, deletedHashes, skippedActiveHashes,
                keptHashes, failedHashes, null);

        /// <summary>没有可执行计划的结果：四个集合都为空，调用方必须能从 <see cref="Status"/> 看出没清理。</summary>
        public static VerifiedCacheCleanupResult NoPlan(string message) =>
            new VerifiedCacheCleanupResult(VerifiedCacheCleanupStatus.NoPlan, Array.Empty<string>(),
                Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), message);
    }

    /// <summary>
    /// 临时 `.part` 文件的清理结果；正在写入的文件会跳过（即使清理被误调，也不打断进行中的下载）。
    /// </summary>
    public sealed class VerifiedCacheTempCleanupResult
    {
        public VerifiedCacheTempCleanupResult(IReadOnlyList<string> deletedPaths, IReadOnlyList<string> skippedActivePaths,
            IReadOnlyList<string> failedPaths)
        {
            DeletedPaths = deletedPaths;
            SkippedActivePaths = skippedActivePaths;
            FailedPaths = failedPaths;
        }

        /// <summary>删掉的临时文件完整路径（排序）。</summary>
        public IReadOnlyList<string> DeletedPaths { get; }

        /// <summary>正在写入、因此跳过的临时文件完整路径（排序）。</summary>
        public IReadOnlyList<string> SkippedActivePaths { get; }

        /// <summary>删除失败的临时文件完整路径（排序）。</summary>
        public IReadOnlyList<string> FailedPaths { get; }

        public int DeletedCount => DeletedPaths.Count;
    }

    /// <summary>
    /// 一次下载写入的句柄：临时文件名是 `&lt;sha256&gt;.&lt;guid&gt;.part`，只有 <see cref="VerifiedContentCache.Commit"/>
    /// 校验长度和 SHA-256 通过后才变成有效缓存。没提交就 Dispose 会删掉临时文件，不留下半个缓存。
    /// </summary>
    public sealed class VerifiedCacheWrite : IDisposable
    {
        readonly VerifiedContentCache _owner;
        FileStream _stream;
        bool _finished;

        internal VerifiedCacheWrite(VerifiedContentCache owner, string sha256, string tempPath, FileStream stream)
        {
            _owner = owner;
            Sha256 = sha256;
            TempPath = tempPath;
            _stream = stream;
        }

        /// <summary>这次写入的内容地址（完整小写 SHA-256）。</summary>
        public string Sha256 { get; }

        /// <summary>唯一临时文件 `files/&lt;sha256&gt;.&lt;guid&gt;.part` 的完整路径。</summary>
        public string TempPath { get; }

        /// <summary>写下载内容的流；只在提交/放弃之前可用。</summary>
        public Stream Stream => _stream ?? throw new ObjectDisposedException(nameof(VerifiedCacheWrite));

        internal VerifiedContentCache Owner => _owner;

        internal bool IsFinished => _finished;

        internal FileStream TakeStreamForCommit()
        {
            FileStream stream = _stream;
            _stream = null;
            return stream;
        }

        internal void MarkFinished()
        {
            _finished = true;
            _stream?.Dispose();
            _stream = null;
        }

        public void Dispose()
        {
            if (!_finished) _owner.Abort(this);
        }
    }

    /// <summary>
    /// 已验证缓存：按完整 SHA-256 内容寻址，先写唯一 `.part`、校验后原子改名；一个根目录一个实例。
    /// 路径是 `Application.persistentDataPath/JunoFrameworkContent/files/&lt;sha256&gt;`；`.part` 永远不参与查找。
    /// 引用集合（Claim/Release）保护活动文件，清理只删未引用文件；运行时引用是权威，这里不写 cache-state。
    /// **一个根目录在进程内只应有一个实例**：引用表和写入中 `.part` 集合都是实例字段，多实例会让一个实例的清理
    /// 看不到另一个实例已 Claim 的文件/正在写的临时文件。默认入口是 <see cref="Shared"/>（persistentDataPath/JunoFrameworkContent）；
    /// 不同根目录必须显式构造并注入；同根目录的 Bootstrap/下载/清理/provider 共享同一实例，不得再 new 独立 cache。
    /// 仅限主线程使用（和资源管理器一致，兼容 WebGL 的单线程限制）。
    /// </summary>
    public sealed class VerifiedContentCache
    {
        /// <summary>缓存根目录名（persistentDataPath/JunoFrameworkContent）。</summary>
        public const string RootFolderName = "JunoFrameworkContent";

        /// <summary>有效缓存文件所在子目录名。</summary>
        public const string FilesFolderName = "files";

        /// <summary>下载临时文件后缀；任何查找/清理有效文件的地方都不认它。</summary>
        public const string PartSuffix = ".part";

        /// <summary>完整 SHA-256 小写十六进制文本的长度。</summary>
        public const int HashHexLength = 64;

        static readonly Lazy<VerifiedContentCache> SharedInstance =
            new Lazy<VerifiedContentCache>(() => new VerifiedContentCache(), LazyThreadSafetyMode.ExecutionAndPublication);

        /// <summary>
        /// 进程级共享默认实例（根目录 `Application.persistentDataPath/JunoFrameworkContent`）：默认构造的
        /// <see cref="VerifiedAssetBundleProvider"/> 用它；同进程所有默认消费者共享同一份引用表和写入中集合。
        /// Lazy 本身线程安全；single-flight/并发编排仍由调用侧实现。
        /// </summary>
        public static VerifiedContentCache Shared => SharedInstance.Value;

        /// <summary>增量校验每帧最多读多少字节（1 MB）；测试把 <see cref="VerificationChunkBytes"/> 改小驱动分块。</summary>
        public const int DefaultVerificationChunkBytes = 1 << 20;

        internal static int VerificationChunkBytes = DefaultVerificationChunkBytes;

        static readonly Queue<VerificationWaiter> VerificationWaiters = new Queue<VerificationWaiter>();
        static bool _verificationBusy;
        static VerificationBatch _currentBatch; // 当前显示批（场景装载/当前大小查询）；其他操作用自己的批次，不共享

        sealed class VerificationWaiter
        {
            public readonly UniTaskCompletionSource Source = new UniTaskCompletionSource();
            public bool Granted;
        }

        /// <summary>
        /// 一次操作的校验批次（场景、大小查询、全部下载各自持有）。静态 <see cref="_currentBatch"/> 只给场景装载/当前大小查询的显示用；
        /// 其他操作用 <see cref="CreateVerificationBatch"/> 拿自己的批次，避免把自己的校验字节记进别人的进度。
        /// 仅主线程。
        /// </summary>
        public sealed class VerificationBatch
        {
            internal VerificationBatch(long totalBytes)
            {
                TotalBytes = Math.Max(0, totalBytes);
            }

            internal long TotalBytes;
            internal long CompletedBytes;
            internal long CurrentTotal;
            internal long CurrentRead;

            /// <summary>这一批的累计进度（0–1，按真实已读字节，只增不减）。</summary>
            public float Fraction { get; private set; }

            internal void Begin(long fileBytes)
            {
                CurrentTotal = Math.Max(0, fileBytes);
                CurrentRead = 0;
                if (TotalBytes <= 0) TotalBytes = CurrentTotal;
                Update();
            }

            internal void Report(long readBytes)
            {
                CurrentRead = Math.Max(0, Math.Min(readBytes, CurrentTotal));
                Update();
            }

            internal void End()
            {
                CompletedBytes += Math.Max(0, CurrentRead);
                CurrentTotal = 0;
                CurrentRead = 0;
                Update();
            }

            void Update()
            {
                long total = TotalBytes;
                if (total <= 0) total = CompletedBytes + CurrentTotal;
                if (total <= 0) return;
                float fraction = (float)((CompletedBytes + CurrentRead) / (double)total);
                if (fraction > Fraction) Fraction = Mathf.Clamp01(fraction);
            }
        }

        /// <summary>
        /// 当前显示批的累计进度（0–1，按真实字节）：分子是已完成文件的已校验字节 + 当前文件已读字节，
        /// 分母是 <see cref="BeginVerificationBatch"/> 给的整批计划总字节。第一个 bundle 完成只前进自己的占比；
        /// 场景装载把它和 Addressables 的 PercentComplete 取较大值（最多 90%），最后 10% 留给场景激活。
        /// 其他并发操作使用自己的批次，不计入这里。取消/失败只计已读字节，不把没校验的字节算成完成。
        /// </summary>
        public static float CurrentVerificationFraction => _currentBatch != null ? _currentBatch.Fraction : 0f;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetIncrementalVerificationState()
        {
            VerificationWaiters.Clear();
            _verificationBusy = false;
            ResetVerificationProgress();
        }

        /// <summary>清掉当前显示批的累计进度（没有计划总量时用；场景/大小查询应调用 BeginVerificationBatch）。</summary>
        public static void ResetVerificationProgress()
        {
            _currentBatch = null;
        }

        /// <summary>
        /// 开始当前显示批（场景装载/当前大小查询）并返回它，必须在第一个 GetAsync 之前调用；
        /// 总字节按签名索引 bytes 算（不需要读取/哈希文件）。其他不和 Loading 共享显示的操作不要调用，
        /// 改用 <see cref="CreateVerificationBatch"/>，否则会互相填满进度。
        /// </summary>
        internal static VerificationBatch BeginVerificationBatch(long totalBytes)
        {
            _currentBatch = new VerificationBatch(totalBytes);
            return _currentBatch;
        }

        /// <summary>给不和 Loading 共享显示的其他操作创建独立批次（例如“全部下载”的尺寸查询）。</summary>
        internal static VerificationBatch CreateVerificationBatch(long totalBytes) => new VerificationBatch(totalBytes);

        internal static void BeginVerificationProgress(long fileBytes, VerificationBatch batch = null)
        {
            (batch ?? _currentBatch)?.Begin(fileBytes);
        }

        internal static void ReportVerificationProgress(long readBytes, VerificationBatch batch = null)
        {
            (batch ?? _currentBatch)?.Report(readBytes);
        }

        internal static void EndVerificationProgress(VerificationBatch batch = null)
        {
            (batch ?? _currentBatch)?.End();
        }

        /// <summary>
        /// 串行化整包校验：同一时间一个文件在算，多 bundle 并发请求排队；每帧只读一块（默认 1 MB）再让帧。
        /// 等待者取消时从队列里被跳过；已经拿到资格后才取消的会释放给下一个。
        /// </summary>
        static async UniTask AcquireVerificationGateAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!_verificationBusy)
            {
                _verificationBusy = true;
                return;
            }

            var waiter = new VerificationWaiter();
            VerificationWaiters.Enqueue(waiter);
            try
            {
                using (ct.CanBeCanceled ? ct.Register(() => waiter.Source.TrySetCanceled(ct)) : default)
                    await waiter.Source.Task;
            }
            catch (OperationCanceledException)
            {
                if (waiter.Granted) ReleaseVerificationGate();
                throw;
            }
        }

        static void ReleaseVerificationGate()
        {
            while (VerificationWaiters.Count > 0)
            {
                VerificationWaiter next = VerificationWaiters.Dequeue();
                next.Granted = true;
                if (next.Source.TrySetResult()) return;
                next.Granted = false;
            }
            _verificationBusy = false;
        }

        // 测试缝：同步测试用 CompletedTask 驱动分块校验；生产走真实让帧。测试程序集通过 InternalsVisibleTo 访问。
        internal UniTask<VerifiedCacheResult> GetCoreForTest(string sha256, long expectedBytes, int chunkBytes,
            Action<float> onProgress = null, CancellationToken ct = default, VerificationBatch batch = null) =>
            GetCoreAsync(sha256, expectedBytes, chunkBytes, onProgress, ct, _ => UniTask.CompletedTask, batch);

        readonly Dictionary<string, int> _references = new Dictionary<string, int>(StringComparer.Ordinal);
        readonly HashSet<string> _inflightParts = new HashSet<string>(StringComparer.Ordinal);

        /// <param name="persistentDataPath">null/空 = Application.persistentDataPath；测试可以指定临时目录。</param>
        public VerifiedContentCache(string persistentDataPath = null)
        {
            string root = string.IsNullOrEmpty(persistentDataPath) ? Application.persistentDataPath : persistentDataPath;
            if (string.IsNullOrEmpty(root))
                throw new InvalidOperationException("persistentDataPath is not available; cannot create the verified content cache.");
            RootPath = Path.Combine(root, RootFolderName);
            FilesDirectory = Path.Combine(RootPath, FilesFolderName);
        }

        /// <summary>缓存根目录（包含 `files/`）。</summary>
        public string RootPath { get; }

        /// <summary>有效缓存文件目录 `&lt;根&gt;/files`。</summary>
        public string FilesDirectory { get; }

        /// <summary>完整 SHA-256 必须是 64 位小写十六进制（和签名索引/发布端一致）。</summary>
        public static bool IsValidSha256(string value)
        {
            if (value == null || value.Length != HashHexLength) return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            }
            return true;
        }

        /// <summary>校验 sha256，不合法时抛 ArgumentException；防止把可疑名字带进文件系统。</summary>
        public static string RequireSha256(string sha256)
        {
            if (!IsValidSha256(sha256))
                throw new ArgumentException("sha256 must be 64 lowercase hex characters.", nameof(sha256));
            return sha256;
        }

        /// <summary>有效缓存文件的路径（不管存在不存在）；只接受合法的完整 SHA-256。</summary>
        public string CommittedPath(string sha256) => Path.Combine(FilesDirectory, RequireSha256(sha256));

        /// <summary>有效缓存文件存在时返回 true；不校验内容，装载前必须用 <see cref="Get"/> 再校验。</summary>
        public bool Contains(string sha256) => File.Exists(CommittedPath(sha256));

        /// <summary>
        /// 取已验证缓存：文件必须存在、长度等于 expectedBytes、内容 SHA-256 等于文件名；任一项不符就删除该文件
        /// （缓存命中在装载前再算一次，不符删除/重下）并返回失败。只有 `.part` 时返回 <see cref="VerifiedCacheFailure.Missing"/>。
        /// </summary>
        public VerifiedCacheResult Get(string sha256, long expectedBytes)
        {
            if (expectedBytes < 0) throw new ArgumentOutOfRangeException(nameof(expectedBytes));
            string path = CommittedPath(sha256);
            if (!File.Exists(path))
                return VerifiedCacheResult.Error(VerifiedCacheFailure.Missing, "no committed cache file");

            try
            {
                long length = new FileInfo(path).Length;
                if (length != expectedBytes)
                {
                    DeleteFileBestEffort(path);
                    return VerifiedCacheResult.Error(VerifiedCacheFailure.LengthMismatch,
                        $"cached bytes {length} != expected {expectedBytes}");
                }

                string actual = ComputeSha256(path);
                if (!string.Equals(actual, sha256, StringComparison.Ordinal))
                {
                    DeleteFileBestEffort(path);
                    return VerifiedCacheResult.Error(VerifiedCacheFailure.HashMismatch,
                        $"cached sha256 {actual} != {sha256}");
                }

                return VerifiedCacheResult.Success(path, existed: true);
            }
            catch (Exception e)
            {
                return VerifiedCacheResult.Error(VerifiedCacheFailure.IoError, e.Message);
            }
        }

        /// <summary>
        /// 跨帧增量版的 <see cref="Get"/>：长度先查，内容每帧最多读 <see cref="VerificationChunkBytes"/> 字节再让出一帧，
        /// SHA-256 仍是完整校验（不跳过、不信任缓存文件名）。多个请求串行（<see cref="AcquireVerificationGateAsync"/>）；
        /// 取消/IO 失败不删除缓存文件，长度或哈希不符仍按约定删除。
        /// onProgress（0–1，按真实字节）只给 provider 装载用，让 Loading 进度条在校验期间继续走；下载大小查询传 null。
        /// </summary>
        public UniTask<VerifiedCacheResult> GetAsync(string sha256, long expectedBytes, Action<float> onProgress = null, CancellationToken ct = default,
            VerificationBatch batch = null)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            // WebGL 没有持久已验证 store；内存下载校验走 provider 的 ComputeBytesSha256Async。
            return UniTask.FromResult(VerifiedCacheResult.Error(VerifiedCacheFailure.Missing,
                "WebGL has no persistent verified cache; content is verified in memory by the provider."));
#else
            return GetCoreAsync(sha256, expectedBytes, VerificationChunkBytes, onProgress, ct, DefaultVerificationYield, batch);
#endif
        }

        static UniTask DefaultVerificationYield(CancellationToken ct) => UniTask.Yield(PlayerLoopTiming.Update, ct);

        internal async UniTask<VerifiedCacheResult> GetCoreAsync(string sha256, long expectedBytes, int chunkBytes,
            Action<float> onProgress, CancellationToken ct, Func<CancellationToken, UniTask> yield, VerificationBatch batch = null)
        {
            if (expectedBytes < 0) throw new ArgumentOutOfRangeException(nameof(expectedBytes));
            if (chunkBytes <= 0) throw new ArgumentOutOfRangeException(nameof(chunkBytes));
            string path = CommittedPath(sha256);
            if (!File.Exists(path))
                return VerifiedCacheResult.Error(VerifiedCacheFailure.Missing, "no committed cache file");

            // 调用时捕获目标批次：之后别人换掉 _currentBatch 也不会把这批字节记到新批上。
            VerificationBatch target = batch ?? _currentBatch;
            bool gate = false;
            bool report = onProgress != null;
            bool progressBegun = false;
            try
            {
                long length = new FileInfo(path).Length;
                if (length != expectedBytes)
                {
                    DeleteFileBestEffort(path);
                    return VerifiedCacheResult.Error(VerifiedCacheFailure.LengthMismatch,
                        $"cached bytes {length} != expected {expectedBytes}");
                }

                ct.ThrowIfCancellationRequested();
                await AcquireVerificationGateAsync(ct);
                gate = true;
                if (report)
                {
                    BeginVerificationProgress(expectedBytes, target);
                    progressBegun = target != null;
                }

                string actual = await HashFileInChunksAsync(path, chunkBytes, ct, yield, read =>
                {
                    if (!report) return;
                    ReportVerificationProgress(read, target);
                    onProgress(expectedBytes == 0 ? 1f : Mathf.Clamp01((float)((double)read / expectedBytes)));
                });

                if (!string.Equals(actual, sha256, StringComparison.Ordinal))
                {
                    DeleteFileBestEffort(path);
                    return VerifiedCacheResult.Error(VerifiedCacheFailure.HashMismatch,
                        $"cached sha256 {actual} != {sha256}");
                }

                return VerifiedCacheResult.Success(path, existed: true);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                return VerifiedCacheResult.Error(VerifiedCacheFailure.IoError, e.Message);
            }
            finally
            {
                if (progressBegun) EndVerificationProgress(target);
                if (gate) ReleaseVerificationGate();
            }
        }

        /// <summary>按块读文件并增量算 SHA-256；每块之后调用 <paramref name="yield"/>（生产是让到下一帧，测试是 CompletedTask）。</summary>
        static async UniTask<string> HashFileInChunksAsync(string path, int chunkBytes, CancellationToken ct,
            Func<CancellationToken, UniTask> yield, Action<long> onRead)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var hasher = new IncrementalSha256())
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkBytes);
                try
                {
                    long readTotal = 0;
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        int read = stream.Read(buffer, 0, chunkBytes);
                        if (read <= 0) break;
                        hasher.Append(buffer, 0, read);
                        readTotal += read;
                        onRead?.Invoke(readTotal);
                        if (stream.Position < stream.Length) await yield(ct);
                    }
                    return hasher.Finish();
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
        }

        /// <summary>
        /// WebGL 内存校验用：把下载到内存的字节按块算 SHA-256，每块让一帧（没有后台线程）。
        /// 和磁盘校验共用串行 gate，多个 bundle 并发时排队；onProgress 非空时更新场景装载用的累计进度。
        /// </summary>
        internal static async UniTask<string> ComputeBytesSha256Async(byte[] bytes, CancellationToken ct, Action<float> onProgress = null,
            VerificationBatch batch = null)
        {
            if (bytes == null) throw new ArgumentNullException(nameof(bytes));
            VerificationBatch target = batch ?? _currentBatch;
            bool gate = false;
            bool report = onProgress != null;
            bool progressBegun = false;
            try
            {
                await AcquireVerificationGateAsync(ct);
                gate = true;
                if (report)
                {
                    BeginVerificationProgress(bytes.Length, target);
                    progressBegun = target != null;
                }
                using (var hasher = new IncrementalSha256())
                {
                    int chunk = VerificationChunkBytes;
                    for (int offset = 0; offset < bytes.Length; offset += chunk)
                    {
                        ct.ThrowIfCancellationRequested();
                        int count = Math.Min(chunk, bytes.Length - offset);
                        hasher.Append(bytes, offset, count);
                        int read = offset + count;
                        if (report)
                        {
                            ReportVerificationProgress(read, target);
                            onProgress(bytes.Length == 0 ? 1f : Mathf.Clamp01((float)read / bytes.Length));
                        }
                        if (read < bytes.Length) await DefaultVerificationYield(ct);
                    }
                    return hasher.Finish();
                }
            }
            finally
            {
                if (progressBegun) EndVerificationProgress(target);
                if (gate) ReleaseVerificationGate();
            }
        }

        /// <summary>
        /// 开始一次下载写入：创建唯一临时文件 `files/&lt;sha256&gt;.&lt;guid&gt;.part`，调用方把内容写进 <see cref="VerifiedCacheWrite.Stream"/>，
        /// 然后交给 <see cref="Commit"/>。没提交就 Dispose 会删掉临时文件。
        /// </summary>
        public VerifiedCacheWrite BeginWrite(string sha256)
        {
            RequireSha256(sha256);
            Directory.CreateDirectory(FilesDirectory);
            string tempPath = Path.Combine(FilesDirectory, sha256 + "." + Guid.NewGuid().ToString("N") + PartSuffix);
            FileStream stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            _inflightParts.Add(tempPath);
            return new VerifiedCacheWrite(this, sha256, tempPath, stream);
        }

        /// <summary>
        /// 提交一次写入：关闭临时文件，核对长度和 SHA-256，通过后原子 `File.Move` 到 `files/&lt;sha256&gt;`。
        /// 失败或中断时删除临时文件、不提交；目标已存在且校验通过时丢弃临时文件并视为成功（<see cref="VerifiedCacheResult.Existed"/>）。
        /// </summary>
        public VerifiedCacheResult Commit(VerifiedCacheWrite write, long expectedBytes)
        {
            if (write == null) throw new ArgumentNullException(nameof(write));
            if (!ReferenceEquals(write.Owner, this))
                throw new ArgumentException("The write belongs to a different cache.", nameof(write));
            if (expectedBytes < 0) throw new ArgumentOutOfRangeException(nameof(expectedBytes));
            if (write.IsFinished)
                return VerifiedCacheResult.Error(VerifiedCacheFailure.WriteNotActive, "the write already finished");

            string tempPath = write.TempPath;
            try
            {
                FileStream stream = write.TakeStreamForCommit();
                stream?.Flush();
                stream?.Dispose();

                if (!File.Exists(tempPath))
                {
                    write.MarkFinished();
                    _inflightParts.Remove(tempPath);
                    return VerifiedCacheResult.Error(VerifiedCacheFailure.IoError, "the temporary file disappeared before commit");
                }

                long length = new FileInfo(tempPath).Length;
                if (length != expectedBytes)
                    return AbortAfterFailure(write, VerifiedCacheFailure.LengthMismatch,
                        $"downloaded bytes {length} != expected {expectedBytes}");

                string actual = ComputeSha256(tempPath);
                if (!string.Equals(actual, write.Sha256, StringComparison.Ordinal))
                    return AbortAfterFailure(write, VerifiedCacheFailure.HashMismatch,
                        $"downloaded sha256 {actual} != {write.Sha256}");

                string destination = CommittedPath(write.Sha256);
                bool existed = false;
                if (File.Exists(destination))
                {
                    VerifiedCacheResult existing = Get(write.Sha256, expectedBytes);
                    if (existing.Ok)
                    {
                        existed = true;
                        DeleteFileBestEffort(tempPath);
                        write.MarkFinished();
                        _inflightParts.Remove(tempPath);
                        return VerifiedCacheResult.Success(destination, existed: true);
                    }
                    // Get 已按失败分类删除坏文件；如果删不掉，下面的 Move 会失败并把错误交给调用方。
                }

                File.Move(tempPath, destination);
                write.MarkFinished();
                _inflightParts.Remove(tempPath);
                return VerifiedCacheResult.Success(destination, existed);
            }
            catch (Exception e)
            {
                return AbortAfterFailure(write, VerifiedCacheFailure.IoError, e.Message);
            }
        }

        /// <summary>
        /// 跨帧增量版的 <see cref="Commit"/>：下载文件按块校验 SHA-256（每帧最多 <see cref="VerificationChunkBytes"/> 字节），
        /// 规则、失败清理和“目标已存在且有效时视为成功”同 Commit；下载路径用它，避免大文件下载完后的整包校验卡住 Loading。
        /// 取消时删掉这次下载的临时文件（未验证的内容不能留下），缓存里已有的有效文件不动。
        /// </summary>
        public async UniTask<VerifiedCacheResult> CommitAsync(VerifiedCacheWrite write, long expectedBytes, CancellationToken ct = default)
        {
            if (write == null) throw new ArgumentNullException(nameof(write));
            if (!ReferenceEquals(write.Owner, this))
                throw new ArgumentException("The write belongs to a different cache.", nameof(write));
            if (expectedBytes < 0) throw new ArgumentOutOfRangeException(nameof(expectedBytes));
            if (write.IsFinished)
                return VerifiedCacheResult.Error(VerifiedCacheFailure.WriteNotActive, "the write already finished");

            string tempPath = write.TempPath;
            bool gate = false;
            try
            {
                ct.ThrowIfCancellationRequested();
                FileStream stream = write.TakeStreamForCommit();
                stream?.Flush();
                stream?.Dispose();

                if (!File.Exists(tempPath))
                {
                    write.MarkFinished();
                    _inflightParts.Remove(tempPath);
                    return VerifiedCacheResult.Error(VerifiedCacheFailure.IoError, "the temporary file disappeared before commit");
                }

                long length = new FileInfo(tempPath).Length;
                if (length != expectedBytes)
                    return AbortAfterFailure(write, VerifiedCacheFailure.LengthMismatch,
                        $"downloaded bytes {length} != expected {expectedBytes}");

                string destination = CommittedPath(write.Sha256);
                if (File.Exists(destination))
                {
                    // GetAsync 自己拿/放校验资格，这里还没拿，直接调用不会重入。
                    VerifiedCacheResult existing = await GetAsync(write.Sha256, expectedBytes, null, ct);
                    if (existing.Ok)
                    {
                        DeleteFileBestEffort(tempPath);
                        write.MarkFinished();
                        _inflightParts.Remove(tempPath);
                        return VerifiedCacheResult.Success(destination, existed: true);
                    }
                    // GetAsync 已按失败分类删除坏文件；如果删不掉，下面的 Move 会失败并把错误交给调用方。
                }

                await AcquireVerificationGateAsync(ct);
                gate = true;
                string actual = await HashFileInChunksAsync(tempPath, VerificationChunkBytes, ct, DefaultVerificationYield, null);
                if (!string.Equals(actual, write.Sha256, StringComparison.Ordinal))
                    return AbortAfterFailure(write, VerifiedCacheFailure.HashMismatch,
                        $"downloaded sha256 {actual} != {write.Sha256}");

                File.Move(tempPath, destination);
                write.MarkFinished();
                _inflightParts.Remove(tempPath);
                return VerifiedCacheResult.Success(destination, false);
            }
            catch (OperationCanceledException)
            {
                Abort(write);
                throw;
            }
            catch (Exception e)
            {
                return AbortAfterFailure(write, VerifiedCacheFailure.IoError, e.Message);
            }
            finally
            {
                if (gate) ReleaseVerificationGate();
            }
        }

        /// <summary>把内存字节写入缓存（测试和小的清单/目录文件用）；规则同 <see cref="PutStream"/>。</summary>
        public VerifiedCacheResult PutBytes(string sha256, long expectedBytes, byte[] content)
        {
            if (content == null) throw new ArgumentNullException(nameof(content));
            using (var source = new MemoryStream(content, false))
            {
                return PutStream(sha256, expectedBytes, source, CancellationToken.None);
            }
        }

        /// <summary>把本地文件复制进缓存；来源文件打不开或读取失败时返回 <see cref="VerifiedCacheFailure.IoError"/>。</summary>
        public VerifiedCacheResult PutFile(string sha256, long expectedBytes, string sourcePath)
        {
            if (string.IsNullOrEmpty(sourcePath)) throw new ArgumentException("sourcePath is null or empty.", nameof(sourcePath));
            try
            {
                using (var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    return PutStream(sha256, expectedBytes, source, CancellationToken.None);
                }
            }
            catch (OperationCanceledException)
            {
                return VerifiedCacheResult.Error(VerifiedCacheFailure.Cancelled, "write cancelled");
            }
            catch (Exception e)
            {
                return VerifiedCacheResult.Error(VerifiedCacheFailure.IoError, e.Message);
            }
        }

        /// <summary>
        /// 从流写缓存：先写 `.part`，每读一块检查一次取消；取消或读写出错都删掉临时文件，不提交。
        /// 成功等价于 <see cref="Commit"/> 通过。
        /// </summary>
        public VerifiedCacheResult PutStream(string sha256, long expectedBytes, Stream source, CancellationToken ct = default)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (expectedBytes < 0) throw new ArgumentOutOfRangeException(nameof(expectedBytes));
            RequireSha256(sha256);

            VerifiedCacheWrite write = null;
            try
            {
                write = BeginWrite(sha256);
                byte[] buffer = new byte[81920];
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    int read = source.Read(buffer, 0, buffer.Length);
                    if (read <= 0) break;
                    write.Stream.Write(buffer, 0, read);
                }

                return Commit(write, expectedBytes);
            }
            catch (OperationCanceledException)
            {
                if (write != null) Abort(write);
                return VerifiedCacheResult.Error(VerifiedCacheFailure.Cancelled, "write cancelled");
            }
            catch (Exception e)
            {
                if (write != null) Abort(write);
                return VerifiedCacheResult.Error(VerifiedCacheFailure.IoError, e.Message);
            }
        }

        /// <summary>
        /// 给一个有效缓存文件记一次运行时引用（活动文件不会被清理删掉；P0-7 已证文件锁不提供保护）。
        /// 文件不存在时返回 false；重复调用按引用计数累加，每次 Release 减一，减不到 0 以下。
        /// </summary>
        public bool Claim(string sha256)
        {
            string path = CommittedPath(sha256);
            if (!File.Exists(path)) return false;
            _references.TryGetValue(sha256, out int count);
            _references[sha256] = count + 1;
            return true;
        }

        /// <summary>注销一次引用；返回剩余引用数（没引用过或已经全部注销时返回 0，不会为负）。</summary>
        public int Release(string sha256)
        {
            RequireSha256(sha256);
            if (!_references.TryGetValue(sha256, out int count) || count <= 0) return 0;
            count--;
            if (count <= 0)
            {
                _references.Remove(sha256);
                return 0;
            }
            _references[sha256] = count;
            return count;
        }

        /// <summary>当前引用数；0 表示没有活动引用。</summary>
        public int ReferenceCount(string sha256)
        {
            RequireSha256(sha256);
            return _references.TryGetValue(sha256, out int count) ? count : 0;
        }

        /// <summary>当前所有活动引用的 sha256（排序快照，给日志/证据看）。</summary>
        public IReadOnlyList<string> ActiveHashes()
        {
            var active = new List<string>(_references.Count);
            foreach (KeyValuePair<string, int> pair in _references)
                if (pair.Value > 0) active.Add(pair.Key);
            active.Sort(StringComparer.Ordinal);
            return active;
        }

        /// <summary>
        /// 按清理计划删除未引用且不在保留集合里的有效缓存文件：保留集合由调用方从 guard + 已验证索引重建。
        /// **null/空保留集合 = 计划不可用**：一个文件都不删，返回 <see cref="VerifiedCacheCleanupStatus.NoPlan"/>（fail closed），
        /// 绝不把“计划为空”当成“清空缓存”。开发者显式清缓存必须用 <see cref="ClearAllNonActive"/>。
        /// 只认文件名正好是 64 位小写十六进制的文件；`.part`、未知文件一概不碰。持有引用时跳过。
        /// </summary>
        public VerifiedCacheCleanupResult CleanupForPlan(IReadOnlyCollection<string> keepHashes)
        {
            if (keepHashes == null || keepHashes.Count == 0)
                return VerifiedCacheCleanupResult.NoPlan(
                    "the cleanup plan is empty or unavailable; nothing was deleted (never clean from an empty/corrupt plan)");

            var keep = new HashSet<string>(StringComparer.Ordinal);
            foreach (string hash in keepHashes)
                keep.Add(RequireSha256(hash));
            return CleanupCore(keep);
        }

        /// <summary>
        /// 开发者显式清缓存（`ClearDownloadCache` 语义，不是自动清理）：删除所有未引用的有效缓存文件，
        /// 包括上一版/基线；active 引用仍然跳过。只应由用户显式操作触发；自动清理路径必须用 <see cref="CleanupForPlan"/>。
        /// </summary>
        public VerifiedCacheCleanupResult ClearAllNonActive()
        {
            return CleanupCore(new HashSet<string>(StringComparer.Ordinal));
        }

        /// <summary>
        /// 开发者显式清缓存，但保留调用方给的引用集合（pending）：删除所有未引用且不在 keepHashes 里的有效缓存，
        /// 包括上一版/基线；active 引用仍然跳过。自动清理仍必须用 <see cref="CleanupForPlan"/>。
        /// </summary>
        public VerifiedCacheCleanupResult ClearAllNonActive(IReadOnlyCollection<string> keepHashes)
        {
            var keep = new HashSet<string>(StringComparer.Ordinal);
            if (keepHashes != null)
                foreach (string hash in keepHashes)
                    if (!string.IsNullOrEmpty(hash)) keep.Add(RequireSha256(hash));
            return CleanupCore(keep);
        }

        VerifiedCacheCleanupResult CleanupCore(HashSet<string> keep)
        {
            var deleted = new List<string>();
            var skipped = new List<string>();
            var kept = new List<string>();
            var failed = new List<string>();

            if (Directory.Exists(FilesDirectory))
            {
                foreach (string path in Directory.GetFiles(FilesDirectory))
                {
                    string name = Path.GetFileName(path);
                    if (!IsValidSha256(name)) continue; // .part 和未知文件不归有效缓存清理管
                    if (keep.Contains(name))
                    {
                        kept.Add(name);
                        continue;
                    }
                    if (ReferenceCount(name) > 0)
                    {
                        skipped.Add(name);
                        continue;
                    }
                    try
                    {
                        File.Delete(path);
                        deleted.Add(name);
                    }
                    catch (Exception)
                    {
                        failed.Add(name);
                    }
                }
            }

            deleted.Sort(StringComparer.Ordinal);
            skipped.Sort(StringComparer.Ordinal);
            kept.Sort(StringComparer.Ordinal);
            failed.Sort(StringComparer.Ordinal);
            return VerifiedCacheCleanupResult.Completed(deleted, skipped, kept, failed);
        }

        /// <summary>
        /// 删除所有不在写入中的 `.part` 临时文件（中断/杀进程留下的）；有效缓存文件、正在写入的临时文件都不动。
        /// 规定清理不与下载/激活并发，这个跳过只是误调用时的保护。
        /// </summary>
        public VerifiedCacheTempCleanupResult CleanupTemporaryFiles()
        {
            var deleted = new List<string>();
            var skipped = new List<string>();
            var failed = new List<string>();

            if (Directory.Exists(FilesDirectory))
            {
                foreach (string path in Directory.GetFiles(FilesDirectory, "*" + PartSuffix))
                {
                    if (_inflightParts.Contains(path))
                    {
                        skipped.Add(path);
                        continue;
                    }
                    try
                    {
                        File.Delete(path);
                        deleted.Add(path);
                    }
                    catch (Exception)
                    {
                        failed.Add(path);
                    }
                }
            }

            deleted.Sort(StringComparer.Ordinal);
            skipped.Sort(StringComparer.Ordinal);
            failed.Sort(StringComparer.Ordinal);
            return new VerifiedCacheTempCleanupResult(deleted, skipped, failed);
        }

        /// <summary>放弃一次写入：关闭并删除临时文件；已经结束的句柄什么都不做。</summary>
        public void Abort(VerifiedCacheWrite write)
        {
            if (write == null) throw new ArgumentNullException(nameof(write));
            if (!ReferenceEquals(write.Owner, this))
                throw new ArgumentException("The write belongs to a different cache.", nameof(write));
            if (write.IsFinished) return;
            string tempPath = write.TempPath;
            try
            {
                FileStream stream = write.TakeStreamForCommit();
                stream?.Dispose();
            }
            catch (Exception)
            {
                // 关闭失败也要继续删临时文件；删除失败留给下一次 CleanupTemporaryFiles。
            }
            DeleteFileBestEffort(tempPath);
            write.MarkFinished();
            _inflightParts.Remove(tempPath);
        }

        VerifiedCacheResult AbortAfterFailure(VerifiedCacheWrite write, VerifiedCacheFailure failure, string message)
        {
            Abort(write);
            return VerifiedCacheResult.Error(failure, message);
        }

        static string ComputeSha256(string path)
        {
            using (var sha = SHA256.Create())
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                byte[] hash = sha.ComputeHash(stream);
                var text = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) text.Append(b.ToString("x2"));
                return text.ToString();
            }
        }

        static void DeleteFileBestEffort(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception)
            {
                // 下一次 Get/CleanupTemporaryFiles 会再试；这里不把清理失败当成提交失败。
            }
        }
    }

    /// <summary>
    /// 增量 SHA-256：按块喂字节，最后取十六进制。只做哈希、不碰文件/Unity 对象，分帧校验和测试正反例都直接用它。
    /// 一次性对象：Finish 之后不能再 Append；用完 Dispose。
    /// </summary>
    internal sealed class IncrementalSha256 : IDisposable
    {
        readonly SHA256 _sha = SHA256.Create();
        long _bytes;

        /// <summary>已经喂进去的字节数（测试用来断言进度单调）。</summary>
        public long BytesAppended => _bytes;

        public void Append(byte[] buffer, int offset, int count)
        {
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            if (offset < 0 || count < 0 || offset + count > buffer.Length)
                throw new ArgumentOutOfRangeException(nameof(count), "offset/count outside the buffer.");
            if (count == 0) return;
            _sha.TransformBlock(buffer, offset, count, null, 0);
            _bytes += count;
        }

        /// <summary>结束并返回小写十六进制 SHA-256；只能调用一次。</summary>
        public string Finish()
        {
            _sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            byte[] hash = _sha.Hash;
            var text = new StringBuilder((hash?.Length ?? 0) * 2);
            if (hash != null)
                foreach (byte b in hash) text.Append(b.ToString("x2"));
            return text.ToString();
        }

        public void Dispose() => _sha.Dispose();
    }
}
