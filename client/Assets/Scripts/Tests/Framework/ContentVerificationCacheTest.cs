using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using UnityEngine;
using UnityEngine.ResourceManagement.ResourceProviders;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 已验证缓存和 provider 骨架的测试：内容寻址提交、坏 SHA/长度/中断不提交、`.part` 不可见、引用保护/清理语义、默认共享实例。
    /// 这不是冒烟套件的一组（不注册到 TestSuiteRegistry），所以现有 smoke 计数不变；Editor 里直接调 <see cref="Run"/>。
    /// 临时目录放在系统 temp（仓库外），清单写进自己的 TestOutput/green/standalone/ 后删除。
    /// </summary>
    public static class ContentVerificationCacheTest
    {
        const string Tag = "[ContentVerificationTest]";
        const string EvidenceFolder = "TestOutput/green/standalone";

        static readonly List<string> Lines = new List<string>();
        static int _pass;
        static int _fail;
        static string _tempRoot;

        /// <summary>跑全部缓存/provider 检查；返回汇总行，raw 在 TestOutput/green/standalone/editor-test.log。</summary>
        public static string Run()
        {
            Lines.Clear();
            _pass = 0;
            _fail = 0;
            _tempRoot = Path.Combine(Path.GetTempPath(), "JunoFramework-ContentProtection", "ticket-29-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(_tempRoot);
                Lines.Add($"{Tag} INFO: temp root <system-temp>/JunoFramework-ContentProtection/{Path.GetFileName(_tempRoot)} (outside the repository)");
                RunAll();
            }
            catch (Exception e)
            {
                Check(false, "测试本身抛异常：" + e);
            }
            finally
            {
                try
                {
                    WriteTempInventory();
                }
                catch (Exception e)
                {
                    Lines.Add($"{Tag} INFO: temp inventory failed: {e.Message}");
                }
                try
                {
                    if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, true);
                    Lines.Add($"{Tag} INFO: temp root <system-temp>/JunoFramework-ContentProtection/{Path.GetFileName(_tempRoot)} deleted after the inventory");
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
                string root = EvidenceRoot();
                Directory.CreateDirectory(root);
                File.WriteAllText(Path.Combine(root, "editor-test.log"), string.Join("\n", Lines) + "\n",
                    new UTF8Encoding(false));
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: 写 {EvidenceFolder}/editor-test.log 失败：{e.Message}");
            }
            return summary;
        }

        static void RunAll()
        {
            CacheLayoutAndGoodCommit();
            BadHashAndLengthNotCommitted();
            PartFilesAreInvisible();
            InterruptedAndCancelledWrites();
            ReferenceProtection();
            CleanupBoundaries();
            ProviderSkeletonBoundary();
            SharedDefaultCache();
            IncrementalVerification();
            MultiBundleProgress();
            OverlappingBatchesAreIsolated();
        }

        // ---------------------------------------------------------------- good commit / content addressing

        static void CacheLayoutAndGoodCommit()
        {
            VerifiedContentCache cache = NewCache("good");
            byte[] content = Utf8("verified-bundle-content-01");
            string sha = Sha256Hex(content);
            long length = content.Length;

            Check(Path.GetFileName(cache.RootPath) == VerifiedContentCache.RootFolderName &&
                  Path.GetFileName(cache.FilesDirectory) == VerifiedContentCache.FilesFolderName &&
                  Path.GetFileName(cache.FilesDirectory) == "files",
                "缓存布局：<persistentDataPath>/JunoFrameworkContent/files");

            VerifiedCacheResult put = cache.PutBytes(sha, length, content);
            Check(put.Ok && put.Path == cache.CommittedPath(sha), "好文件：Put 后提交成功（ok " + Rel(put.Path) + "）");
            Check(cache.Contains(sha) && File.Exists(put.Path), "好文件：有效缓存可见");
            Check(Path.GetFileName(put.Path) == sha, "内容寻址：文件名为完整 SHA-256");
            Check(File.ReadAllBytes(put.Path).Length == length && Sha256Hex(File.ReadAllBytes(put.Path)) == sha,
                "好文件：缓存字节和 SHA-256 与内容一致");

            VerifiedCacheResult get = cache.Get(sha, length);
            Check(get.Ok && get.Path == put.Path && get.Existed,
                "好文件：Get 校验长度/SHA 通过（ok " + Rel(get.Path) + "）");

            VerifiedCacheResult again = cache.PutBytes(sha, length, content);
            Check(again.Ok && again.Existed, "重复 Put：目标已存在且有效时幂等成功（already cached）");

            // 装载前重算不符就删除（不能把坏文件留在缓存里反复命中）。
            VerifiedCacheResult wrongLength = cache.Get(sha, length + 1);
            Check(!wrongLength.Ok && wrongLength.Failure == VerifiedCacheFailure.LengthMismatch && !File.Exists(put.Path),
                "缓存长度不符：Get 拒绝并删除文件（" + wrongLength + "）");

            cache.PutBytes(sha, length, content);
            byte[] tampered = (byte[])content.Clone();
            tampered[0] ^= 0x01;
            File.WriteAllBytes(cache.CommittedPath(sha), tampered);
            VerifiedCacheResult wrongHash = cache.Get(sha, length);
            Check(!wrongHash.Ok && wrongHash.Failure == VerifiedCacheFailure.HashMismatch &&
                  !File.Exists(cache.CommittedPath(sha)),
                "缓存内容被改（同长度）：Get 拒绝并删除文件（" + wrongHash + "）");

            // 来源文件复制路径。
            cache.PutBytes(sha, length, content);
            string source = Path.Combine(_tempRoot, "source-bundle.bin");
            File.WriteAllBytes(source, content);
            VerifiedContentCache cache2 = NewCache("good-copy");
            VerifiedCacheResult putFile = cache2.PutFile(sha, length, source);
            Check(putFile.Ok && File.Exists(putFile.Path) && File.Exists(source) &&
                  Sha256Hex(File.ReadAllBytes(putFile.Path)) == sha,
                "PutFile：从仓库外来源文件复制并提交");

            ExpectThrows<ArgumentException>(() => cache.Get("ABC", 1), "非法 sha（大写/短）：Get 抛 ArgumentException");
            ExpectThrows<ArgumentException>(() => cache.CommittedPath("../../evil"),
                "非法 sha（路径穿越）：CommittedPath 抛 ArgumentException");
            Check(!VerifiedContentCache.IsValidSha256(new string('a', 63)) &&
                  !VerifiedContentCache.IsValidSha256(new string('A', 64)) &&
                  VerifiedContentCache.IsValidSha256(new string('a', 64)),
                "sha256 规则：63 位/大写拒绝，64 位小写接受");
        }

        // ---------------------------------------------------------------- bad hash / bad length / .part

        static void BadHashAndLengthNotCommitted()
        {
            VerifiedContentCache cache = NewCache("bad");
            byte[] content = Utf8("bad-bundle-content-02");
            string actualSha = Sha256Hex(content);
            string wrongSha = new string('0', 64);

            VerifiedCacheResult badHash = cache.PutBytes(wrongSha, content.Length, content);
            Check(!badHash.Ok && badHash.Failure == VerifiedCacheFailure.HashMismatch,
                "坏 SHA：Put 拒绝（" + badHash + "）");
            Check(!cache.Contains(wrongSha) && !File.Exists(cache.CommittedPath(wrongSha)),
                "坏 SHA：没有留下有效缓存");
            Check(PartFiles(cache).Count == 0, "坏 SHA：没有留下 .part 临时文件");

            VerifiedCacheResult tooLong = cache.PutBytes(actualSha, content.Length + 1, content);
            Check(!tooLong.Ok && tooLong.Failure == VerifiedCacheFailure.LengthMismatch,
                "坏长度（多 1）：Put 拒绝（" + tooLong + "）");
            Check(!cache.Contains(actualSha) && PartFiles(cache).Count == 0, "坏长度：不提交、不留 .part");

            VerifiedCacheResult tooShort = cache.PutBytes(actualSha, content.Length - 1, content);
            Check(!tooShort.Ok && tooShort.Failure == VerifiedCacheFailure.LengthMismatch,
                "坏长度（少 1）：Put 拒绝（" + tooShort + "）");
            Check(!cache.Contains(actualSha) && PartFiles(cache).Count == 0, "坏长度：有效缓存和 .part 都没有");

            VerifiedCacheResult missingSource = cache.PutFile(actualSha, content.Length,
                Path.Combine(_tempRoot, "no-such-source.bin"));
            Check(!missingSource.Ok && missingSource.Failure == VerifiedCacheFailure.IoError,
                "来源文件不存在：PutFile 返回 IoError（" + missingSource + "）");

            // 直接写临时文件、内容不完整就提交：长度不符，必须删除临时文件且不产生有效缓存。
            VerifiedCacheWrite partial = cache.BeginWrite(actualSha);
            Check(PartFiles(cache).Count == 1 && partial.TempPath.EndsWith(".part", StringComparison.Ordinal) &&
                  Path.GetFileName(partial.TempPath).StartsWith(actualSha + ".", StringComparison.Ordinal),
                "临时文件名：<sha256>.<guid>.part");
            partial.Stream.Write(content, 0, content.Length / 2);
            VerifiedCacheResult partialCommit = cache.Commit(partial, content.Length);
            Check(!partialCommit.Ok && partialCommit.Failure == VerifiedCacheFailure.LengthMismatch,
                "写入中断后提交：长度不符拒绝（" + partialCommit + "）");
            Check(!File.Exists(partial.TempPath) && !cache.Contains(actualSha) && PartFiles(cache).Count == 0,
                "写入中断后提交：临时文件删除、没有有效缓存");
            Check(cache.Commit(partial, content.Length).Failure == VerifiedCacheFailure.WriteNotActive,
                "已结束的写入句柄：再次 Commit 返回 WriteNotActive");
        }

        static void PartFilesAreInvisible()
        {
            VerifiedContentCache cache = NewCache("part");
            byte[] committed = Utf8("committed-bundle-03");
            string committedSha = Sha256Hex(committed);
            cache.PutBytes(committedSha, committed.Length, committed);

            byte[] onlyPart = Utf8("part-only-bundle-03");
            string partOnlySha = Sha256Hex(onlyPart);
            string orphan = Path.Combine(cache.FilesDirectory, partOnlySha + "." + Guid.NewGuid().ToString("N") + ".part");
            File.WriteAllBytes(orphan, onlyPart);
            Check(File.Exists(orphan), ".part 存在（模拟下载中/中断留下的临时文件）");
            Check(!cache.Contains(partOnlySha), ".part 不参与 Contains/查找");
            VerifiedCacheResult partGet = cache.Get(partOnlySha, onlyPart.Length);
            Check(!partGet.Ok && partGet.Failure == VerifiedCacheFailure.Missing,
                ".part 不参与 Get/解析（" + partGet + "）");

            string sameNamePart = Path.Combine(cache.FilesDirectory, partOnlySha + VerifiedContentCache.PartSuffix);
            File.WriteAllBytes(sameNamePart, onlyPart);
            Check(!cache.Contains(partOnlySha) && !cache.Get(partOnlySha, onlyPart.Length).Ok,
                "只有 `<sha>.part` 时仍不算有效缓存");

            VerifiedCacheTempCleanupResult tempCleanup = cache.CleanupTemporaryFiles();
            Check(tempCleanup.DeletedPaths.Count == 2 && !File.Exists(orphan) && !File.Exists(sameNamePart),
                "临时文件清理：删除所有不在写入中的 .part（" + tempCleanup.DeletedCount + " 个）");
            Check(cache.Contains(committedSha) && cache.Get(committedSha, committed.Length).Ok,
                "临时文件清理不删有效缓存");
        }

        // ---------------------------------------------------------------- interruption / cancellation

        static void InterruptedAndCancelledWrites()
        {
            VerifiedContentCache cache = NewCache("interrupted");
            byte[] content = Utf8("interrupted-bundle-04");
            string sha = Sha256Hex(content);

            var failing = new FailingStream(content, failAfterBytes: 4);
            VerifiedCacheResult io = cache.PutStream(sha, content.Length, failing);
            Check(!io.Ok && io.Failure == VerifiedCacheFailure.IoError,
                "写入抛异常（中断）：返回 IoError（" + io + "）");
            Check(!cache.Contains(sha) && PartFiles(cache).Count == 0, "写入抛异常：不提交、不留 .part");

            using (var cts = new CancellationTokenSource())
            {
                var cancelling = new CancelOnReadStream(content, cts);
                VerifiedCacheResult cancelled = cache.PutStream(sha, content.Length, cancelling, cts.Token);
                Check(!cancelled.Ok && cancelled.Failure == VerifiedCacheFailure.Cancelled,
                    "写入取消：返回 Cancelled（" + cancelled + "）");
                Check(!cache.Contains(sha) && PartFiles(cache).Count == 0, "写入取消：不提交、不留 .part");
            }

            // 模拟进程被杀：写了一半的 .part 留在磁盘上，下次启动清理只删它，不碰有效文件。
            byte[] valid = Utf8("valid-bundle-after-interrupt-04");
            string validSha = Sha256Hex(valid);
            cache.PutBytes(validSha, valid.Length, valid);
            string killed = Path.Combine(cache.FilesDirectory, sha + "." + Guid.NewGuid().ToString("N") + ".part");
            File.WriteAllBytes(killed, content);
            VerifiedCacheTempCleanupResult cleanup = cache.CleanupTemporaryFiles();
            Check(cleanup.DeletedPaths.Count == 1 && !File.Exists(killed), "杀进程场景：清理删除遗留 .part");
            Check(cache.Contains(validSha) && cache.Get(validSha, valid.Length).Ok,
                "杀进程场景：有效缓存没有被清理掉");

            using (VerifiedCacheWrite active = cache.BeginWrite(sha))
            {
                active.Stream.Write(content, 0, 2);
                VerifiedCacheTempCleanupResult whileWriting = cache.CleanupTemporaryFiles();
                Check(whileWriting.SkippedActivePaths.Count == 1 && File.Exists(active.TempPath),
                    "清理遇到正在写入的 .part：跳过，不打断写入");
                Check(whileWriting.DeletedPaths.Count == 0, "清理遇到正在写入的 .part：没有误删别的文件");
            }
            Check(PartFiles(cache).Count == 0, "写入句柄 Dispose（未提交）：临时文件被删除");
        }

        // ---------------------------------------------------------------- references / cleanup

        static void ReferenceProtection()
        {
            VerifiedContentCache cache = NewCache("refs");
            string a = Put(cache, "bundle-a-05");
            string b = Put(cache, "bundle-b-05");
            string c = Put(cache, "bundle-c-05");

            Check(cache.Claim(a) && cache.ReferenceCount(a) == 1, "Claim：有效文件引用计数 1");
            Check(cache.Claim(a) && cache.ReferenceCount(a) == 2, "重复 Claim：引用计数累加为 2");
            Check(cache.ActiveHashes().Count == 1 && cache.ActiveHashes()[0] == a, "活动引用快照包含 A");

            VerifiedCacheCleanupResult first = cache.CleanupForPlan(new[] { b });
            Check(first.Performed && first.Status == VerifiedCacheCleanupStatus.Completed,
                "有计划的 CleanupForPlan：返回已执行（Completed）");
            Check(first.SkippedActiveHashes.Count == 1 && first.SkippedActiveHashes[0] == a,
                "持有引用时 CleanupForPlan 跳过 A（不删活动文件）");
            Check(first.KeptHashes.Count == 1 && first.KeptHashes[0] == b && cache.Contains(b),
                "CleanupForPlan 保留集合里的 B");
            Check(first.DeletedHashes.Count == 1 && first.DeletedHashes[0] == c && !cache.Contains(c),
                "CleanupForPlan 删除未引用、未保留的 C");
            Check(cache.Contains(a) && cache.Get(a, Utf8("bundle-a-05").Length).Ok,
                "CleanupForPlan 后 A 仍有效（活动文件未被删）");

            Check(cache.Release(a) == 1 && cache.ReferenceCount(a) == 1, "Release：2 → 1，仍为活动引用");

            // 计划不可信/为空时 fail closed，绝不能像显式清缓存那样删除 previous/baseline。
            VerifiedCacheCleanupResult noPlanNull = cache.CleanupForPlan(null);
            Check(noPlanNull.Status == VerifiedCacheCleanupStatus.NoPlan && !noPlanNull.Performed &&
                  noPlanNull.DeletedCount == 0 && noPlanNull.Message != null &&
                  cache.Contains(a) && cache.Contains(b),
                "空计划（null）：一个文件都不删，返回 NoPlan（计划不可信时不清理）");
            VerifiedCacheCleanupResult noPlanEmpty = cache.CleanupForPlan(Array.Empty<string>());
            Check(noPlanEmpty.Status == VerifiedCacheCleanupStatus.NoPlan && !noPlanEmpty.Performed &&
                  noPlanEmpty.DeletedCount == 0 && cache.Contains(a) && cache.Contains(b),
                "空计划（空集合）：一个文件都不删，返回 NoPlan（不能当成清空缓存）");

            VerifiedCacheCleanupResult cleared = cache.ClearAllNonActive();
            Check(cleared.Performed && cleared.Status == VerifiedCacheCleanupStatus.Completed,
                "显式清缓存 ClearAllNonActive：返回已执行（Completed）");
            Check(cleared.SkippedActiveHashes.Count == 1 && cleared.SkippedActiveHashes[0] == a,
                "仍持有引用时显式清缓存：A 跳过");
            Check(cleared.DeletedHashes.Count == 1 && cleared.DeletedHashes[0] == b && !cache.Contains(b),
                "显式清缓存 ClearAllNonActive：删除未引用的 B");

            Check(cache.Release(a) == 0 && cache.ReferenceCount(a) == 0, "Release：1 → 0");
            Check(cache.Release(a) == 0, "Release 未引用/重复：返回 0，不为负");
            Check(cache.Release(b) == 0, "Release 从未 Claim 的文件：返回 0");
            Check(!cache.Claim(c), "Claim 不存在的文件：返回 false");

            VerifiedCacheCleanupResult third = cache.ClearAllNonActive();
            Check(third.Performed && third.DeletedHashes.Count == 1 && third.DeletedHashes[0] == a && !cache.Contains(a),
                "Release 后可清理：A 被删除");

            string d = Put(cache, "bundle-d-05");
            cache.Claim(d);
            VerifiedCacheCleanupResult fourth = cache.ClearAllNonActive();
            Check(fourth.SkippedActiveHashes.Count == 1 && fourth.SkippedActiveHashes[0] == d && cache.Contains(d),
                "显式清缓存不删活动文件（含 previous/baseline 语义的调用方保留集合由约定决定）");
            cache.Release(d);
            Check(cache.ClearAllNonActive().DeletedCount == 1,
                "Release 后显式清缓存删除最后一份");

            ExpectThrows<ArgumentException>(() => cache.CleanupForPlan(new[] { "../not-a-hash" }),
                "清理保留集合里的非法 sha：抛 ArgumentException（不静默删错东西）");
        }

        static void CleanupBoundaries()
        {
            VerifiedContentCache cache = NewCache("boundaries");
            string valid = Put(cache, "valid-bundle-06");
            Directory.CreateDirectory(cache.FilesDirectory);
            File.WriteAllText(Path.Combine(cache.FilesDirectory, "notes.txt"), "not a cache file");
            File.WriteAllText(Path.Combine(cache.FilesDirectory, new string('A', 64) + ".bundle"), "uppercase name");
            File.WriteAllText(Path.Combine(cache.FilesDirectory, new string('a', 63)), "short name");
            string part = Path.Combine(cache.FilesDirectory, valid + "." + Guid.NewGuid().ToString("N") + ".part");
            File.WriteAllText(part, "part");

            VerifiedCacheCleanupResult cleanup = cache.ClearAllNonActive();
            Check(cleanup.Performed && cleanup.DeletedCount == 1 && !cache.Contains(valid),
                "有效缓存清理：显式清缓存删除未引用文件");
            Check(File.Exists(Path.Combine(cache.FilesDirectory, "notes.txt")) &&
                  File.Exists(Path.Combine(cache.FilesDirectory, new string('A', 64) + ".bundle")) &&
                  File.Exists(Path.Combine(cache.FilesDirectory, new string('a', 63))),
                "有效缓存清理：不碰未知文件名/非 64 位小写名字");
            Check(File.Exists(part), "有效缓存清理：不碰 .part（由临时文件清理负责）");

            VerifiedCacheTempCleanupResult temp = cache.CleanupTemporaryFiles();
            Check(temp.DeletedCount == 1 && !File.Exists(part), "临时文件清理：删除 .part");
            Check(File.Exists(Path.Combine(cache.FilesDirectory, "notes.txt")), "临时文件清理：不碰其它文件");
        }

        // ---------------------------------------------------------------- provider skeleton

        static void ProviderSkeletonBoundary()
        {
            VerifiedContentCache cache = NewCache("provider");
            var provider = new VerifiedAssetBundleProvider(cache);
            Check(provider.ProviderId == typeof(VerifiedAssetBundleProvider).FullName &&
                  provider.ProviderId == "JunoFramework.Core.Assets.VerifiedAssetBundleProvider",
                "provider id：类型全名 JunoFramework.Core.Assets.VerifiedAssetBundleProvider");
            Check(typeof(ResourceProviderBase).IsAssignableFrom(typeof(VerifiedAssetBundleProvider)),
                "provider 骨架：继承 ResourceProviderBase（后续票可接到组上）");

            byte[] bundle = Utf8("fake-bundle-bytes-07");
            string sha = Sha256Hex(bundle);
            cache.PutBytes(sha, bundle.Length, bundle);

            VerifiedBundleHandle handle = provider.ProvideBundle(sha, bundle.Length);
            Check(handle.Ok && handle.Path == cache.CommittedPath(sha) && handle.Bytes == bundle.Length,
                "provider Provide：缓存命中返回已验证路径（" + Rel(handle.Path) + "）");
            Check(handle.IsClaimActive && cache.ReferenceCount(sha) == 1, "provider Provide：登记一次活动引用");
            provider.ReleaseBundle(handle);
            Check(!handle.IsClaimActive && cache.ReferenceCount(sha) == 0, "provider Release：注销引用");
            provider.ReleaseBundle(handle);
            Check(cache.ReferenceCount(sha) == 0, "provider Release 重复调用：引用计数不为负");

            VerifiedBundleHandle second = provider.ProvideBundle(sha, bundle.Length);
            provider.Release(null, second);
            Check(cache.ReferenceCount(sha) == 0, "provider 的 Addressables Release 入口：认出句柄并注销引用");

            string uncachedSha = Sha256Hex(Utf8("uncached-bundle-07"));
            VerifiedBundleHandle uncached = provider.ProvideBundle(uncachedSha, 10);
            Check(!uncached.Ok && uncached.Failure == VerifiedCacheFailure.Missing &&
                  uncached.Error != null && uncached.Error.Contains("does not contain this bundle"),
                "provider 未命中：fail closed，不下载、不退回默认 provider");
            Check(cache.ReferenceCount(uncachedSha) == 0 && !cache.Contains(uncachedSha),
                "provider 未命中：没有引用、没有伪造缓存文件");

            cache.PutBytes(sha, bundle.Length, bundle);
            byte[] tampered = (byte[])bundle.Clone();
            tampered[0] ^= 0x01;
            File.WriteAllBytes(cache.CommittedPath(sha), tampered);
            VerifiedBundleHandle corrupted = provider.ProvideBundle(sha, bundle.Length);
            Check(!corrupted.Ok && corrupted.Failure == VerifiedCacheFailure.HashMismatch &&
                  !cache.Contains(sha),
                "provider 缓存被改：拒绝并删除，不装载");
            Check(cache.ReferenceCount(sha) == 0, "provider 拒绝坏缓存：没有引用");

            VerifiedBundleHandle invalid = provider.ProvideBundle("NOT-A-SHA", 1);
            Check(!invalid.Ok && invalid.Failure == VerifiedCacheFailure.InvalidHash,
                "provider 非法 sha：返回失败，不抛异常");

            byte[] onlyPart = Utf8("provider-part-only-07");
            string onlyPartSha = Sha256Hex(onlyPart);
            Directory.CreateDirectory(cache.FilesDirectory);
            File.WriteAllBytes(Path.Combine(cache.FilesDirectory, onlyPartSha + "." + Guid.NewGuid().ToString("N") + ".part"),
                onlyPart);
            VerifiedBundleHandle partOnly = provider.ProvideBundle(onlyPartSha, onlyPart.Length);
            Check(!partOnly.Ok && partOnly.Failure == VerifiedCacheFailure.Missing,
                "provider 只看到 .part：按未命中处理（fail closed）");

            cache.PutBytes(sha, bundle.Length, bundle);
            using (VerifiedBundleHandle disposed = provider.ProvideBundle(sha, bundle.Length))
            {
                Check(cache.ReferenceCount(sha) == 1, "provider 句柄 using：引用安装");
            }
            Check(cache.ReferenceCount(sha) == 0, "provider 句柄 Dispose：引用注销");
        }

        // ---------------------------------------------------------------- shared default cache / multiple providers

        static void SharedDefaultCache()
        {
            // 默认构造共享进程级实例；这里只断言引用和路径，不对真实 persistentDataPath 写任何文件。
            VerifiedContentCache shared = VerifiedContentCache.Shared;
            Check(ReferenceEquals(shared, VerifiedContentCache.Shared), "共享默认实例：Shared 重复读取是同一实例");
            Check(string.Equals(shared.RootPath,
                    Path.Combine(Application.persistentDataPath, VerifiedContentCache.RootFolderName),
                    StringComparison.Ordinal),
                "共享默认实例：根目录是 persistentDataPath/JunoFrameworkContent（测试不写真实目录）");

            var defaultA = new VerifiedAssetBundleProvider();
            var defaultB = new VerifiedAssetBundleProvider();
            Check(ReferenceEquals(defaultA.Cache, defaultB.Cache) && ReferenceEquals(defaultA.Cache, shared),
                "两个默认 provider：Cache 是同一个进程级共享实例（不各自 new 引用表）");

            VerifiedContentCache custom = NewCache("shared-provider");
            var injected = new VerifiedAssetBundleProvider(custom);
            Check(ReferenceEquals(injected.Cache, custom) && !ReferenceEquals(injected.Cache, shared),
                "显式注入 cache：provider 用注入实例，不落到共享默认实例");

            string a = Put(custom, "bundle-shared-a-08");
            string b = Put(custom, "bundle-shared-b-08");
            long aBytes = Utf8("bundle-shared-a-08").Length;
            var openProvider = new VerifiedAssetBundleProvider(custom);
            var cleanupProvider = new VerifiedAssetBundleProvider(custom);
            VerifiedBundleHandle open = openProvider.ProvideBundle(a, aBytes);
            Check(open.Ok && ReferenceEquals(openProvider.Cache, cleanupProvider.Cache) &&
                  cleanupProvider.Cache.ReferenceCount(a) == 1,
                "两个 provider 注入同一 cache：一个 Claim 后另一个能看到活动引用");

            VerifiedCacheCleanupResult plan = cleanupProvider.Cache.CleanupForPlan(new[] { b });
            Check(plan.Performed && plan.DeletedCount == 0 && plan.SkippedActiveCount == 1 &&
                  plan.SkippedActiveHashes[0] == a && custom.Contains(a) && custom.Contains(b),
                "另一个 provider 的清理计划：跳过共享的活动文件，保留集合内的文件不删");

            openProvider.ReleaseBundle(open);
            Check(!open.IsClaimActive && custom.ReferenceCount(a) == 0,
                "共享 cache：任一 provider Release 后活动引用清零");
        }

        // ---------------------------------------------------------------- helpers

        static VerifiedContentCache NewCache(string name)
        {
            var cache = new VerifiedContentCache(Path.Combine(_tempRoot, name));
            Lines.Add($"{Tag} INFO: cache root {Rel(cache.RootPath)}");
            return cache;
        }

        static string Put(VerifiedContentCache cache, string text)
        {
            byte[] bytes = Utf8(text);
            string sha = Sha256Hex(bytes);
            VerifiedCacheResult result = cache.PutBytes(sha, bytes.Length, bytes);
            if (!result.Ok) throw new InvalidOperationException("Put failed: " + result);
            return sha;
        }

        // ---------------------------------------------------------------- cross-frame incremental verification (T16 D)

        static void IncrementalVerification()
        {
            VerifiedContentCache.ResetVerificationProgress();
            byte[] content = Utf8("incremental-verified-bundle-content-01/0123456789/ABCDEFGHIJKLMNOPQRSTUVWXYZ");
            string sha = Sha256Hex(content);

            // 纯函数：分块喂字节，结果必须等于整包 SHA；半包不能被当成通过。
            var hasher = new IncrementalSha256();
            var byteProgress = new List<long>();
            for (int i = 0; i < content.Length; i += 3)
            {
                int count = Math.Min(3, content.Length - i);
                hasher.Append(content, i, count);
                byteProgress.Add(hasher.BytesAppended);
            }
            string incremental = hasher.Finish();
            hasher.Dispose();
            Check(incremental == sha, "增量 SHA-256：分块结果与整包 SHA-256 一致");
            Check(IsNonDecreasing(byteProgress) && byteProgress.Count > 0 && byteProgress[byteProgress.Count - 1] == content.Length,
                "增量 SHA-256：字节进度单调、最后等于完整长度");

            var partial = new IncrementalSha256();
            partial.Append(content, 0, content.Length / 2);
            string partialHash = partial.Finish();
            partial.Dispose();
            Check(partialHash != sha, "未完成：只喂半包时 hash 不等于目标（不能当成通过）");

            // WebGL 内存校验同一实现（小块同步完成）：分块结果一致、进度到 1。
            var memorySamples = new List<float>();
            string memoryHash = VerifiedContentCache.ComputeBytesSha256Async(content, CancellationToken.None, p => memorySamples.Add(p))
                .GetAwaiter().GetResult();
            Check(memoryHash == sha && memorySamples.Count > 0 && memorySamples[memorySamples.Count - 1] == 1f,
                "WebGL/内存增量 hash：分块结果与整包一致、进度到 1");

            VerifiedContentCache cache = NewCache("incremental");
            VerifiedCacheResult put = cache.PutBytes(sha, content.Length, content);
            Check(put.Ok, "增量校验：先把好文件放进缓存");

            // 正确文件：分块（3 字节）同步驱动，结果通过。
            var samples = new List<float>();
            var batch = VerifiedContentCache.BeginVerificationBatch(content.Length);
            VerifiedCacheResult good = cache.GetCoreForTest(sha, content.Length, 3, p => samples.Add(p), default, batch)
                .GetAwaiter().GetResult();
            Check(good.Ok && samples.Count > 1 && IsNonDecreasing(samples) && samples[samples.Count - 1] == 1f,
                "增量 Get：好文件按块通过，进度单调到 1");
            Check(batch.Fraction == 1f,
                "增量 Get：provider 实时进度累计到 1（场景装载进度桥用）");

            // 同长度内容被改：必须 HashMismatch 并删除（坏 hash 必须红）。
            byte[] tampered = (byte[])content.Clone();
            tampered[0] ^= 0x01;
            File.WriteAllBytes(cache.CommittedPath(sha), tampered);
            // 带进度回调（provider 会把它借给 DownloadStatus）：即使进度读到 1，坏 hash 仍必须返回失败并删除，
            // 不能因为“看起来下载完/进度满”就跳过校验或误当缓存命中。
            VerifiedCacheResult badHash = cache.GetCoreForTest(sha, content.Length, 3, _ => { })
                .GetAwaiter().GetResult();
            Check(badHash.Failure == VerifiedCacheFailure.HashMismatch && !File.Exists(cache.CommittedPath(sha)),
                "增量 Get：坏 hash 带进度也拒绝并删除缓存文件（" + badHash + "）");

            // 长度不符：拒绝并删除。
            cache.PutBytes(sha, content.Length, content);
            VerifiedCacheResult badLength = cache.GetCoreForTest(sha, content.Length + 1, 3)
                .GetAwaiter().GetResult();
            Check(badLength.Failure == VerifiedCacheFailure.LengthMismatch && !File.Exists(cache.CommittedPath(sha)),
                "增量 Get：长度不符拒绝并删除缓存文件（" + badLength + "）");

            // 取消：在读到一部分后取消，必须抛 OperationCanceledException，缓存文件保留（不能按坏文件删）。
            cache.PutBytes(sha, content.Length, content);
            string canceledPath = cache.CommittedPath(sha);
            using (var cts = new CancellationTokenSource())
            {
                bool canceled = false;
                try
                {
                    cache.GetCoreForTest(sha, content.Length, 3, p =>
                    {
                        if (p >= 0.3f) cts.Cancel();
                    }, cts.Token).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    canceled = true;
                }
                Check(canceled && File.Exists(canceledPath), "增量 Get：中途取消抛取消且不删除缓存文件");
            }

            // 重复调用：每次都做完整校验（D 方案不靠 stamp 跳过装载前校验），结果幂等。
            cache.PutBytes(sha, content.Length, content);
            VerifiedCacheResult again1 = cache.GetCoreForTest(sha, content.Length, 3).GetAwaiter().GetResult();
            VerifiedCacheResult again2 = cache.GetCoreForTest(sha, content.Length, 3).GetAwaiter().GetResult();
            Check(again1.Ok && again2.Ok && File.Exists(cache.CommittedPath(sha)),
                "增量 Get：重复调用两次都通过，缓存文件保持");

            // 大小查询的异步边界：小文件（小于一块）同步完成；第一次建立 stamp，第二次复用 stamp 不再哈希。
            VerifiedContentRuntime.Reset();
            VerifiedContentCache sizeCache = NewCache("incremental-size");
            sizeCache.PutBytes(sha, content.Length, content);
            bool verified = VerifiedContentRuntime.IsCachedAndVerifiedAsync(sizeCache, sha, content.Length)
                .GetAwaiter().GetResult();
            bool verifiedAgain = VerifiedContentRuntime.IsCachedAndVerifiedAsync(sizeCache, sha, content.Length)
                .GetAwaiter().GetResult();
            Check(verified && verifiedAgain, "大小查询异步边界：首次校验、第二次 stamp 命中，都返回已验证");
        }

        static void MultiBundleProgress()
        {
            // 三个 bundle（40/30/30 字节）一批：第一个完成后不能到 90%/100%，要按整批总量累计。
            var samples = new List<float>();
            VerifiedContentCache.BeginVerificationBatch(100);

            VerifiedContentCache.BeginVerificationProgress(40);
            VerifiedContentCache.ReportVerificationProgress(20);
            samples.Add(VerifiedContentCache.CurrentVerificationFraction);
            VerifiedContentCache.ReportVerificationProgress(40);
            samples.Add(VerifiedContentCache.CurrentVerificationFraction);
            VerifiedContentCache.EndVerificationProgress();
            samples.Add(VerifiedContentCache.CurrentVerificationFraction);
            Check(Math.Abs(VerifiedContentCache.CurrentVerificationFraction - 0.4f) < 0.0001f,
                "多 bundle 进度：第一个 40/100 完成后是 40%，不是 90%/100%");

            VerifiedContentCache.BeginVerificationProgress(30);
            VerifiedContentCache.ReportVerificationProgress(15);
            samples.Add(VerifiedContentCache.CurrentVerificationFraction);
            VerifiedContentCache.ReportVerificationProgress(30);
            samples.Add(VerifiedContentCache.CurrentVerificationFraction);
            VerifiedContentCache.EndVerificationProgress();
            samples.Add(VerifiedContentCache.CurrentVerificationFraction);
            Check(Math.Abs(VerifiedContentCache.CurrentVerificationFraction - 0.7f) < 0.0001f,
                "多 bundle 进度：第二个 30/100 完成后累计 70%");

            VerifiedContentCache.BeginVerificationProgress(30);
            VerifiedContentCache.ReportVerificationProgress(30);
            VerifiedContentCache.EndVerificationProgress();
            samples.Add(VerifiedContentCache.CurrentVerificationFraction);
            Check(Math.Abs(VerifiedContentCache.CurrentVerificationFraction - 1f) < 0.0001f,
                "多 bundle 进度：最后一个 30/100 完成后才 100%");
            Check(IsNonDecreasing(samples), "多 bundle 进度：所有样本单调不减");
        }

        static void OverlappingBatchesAreIsolated()
        {
            // FullDownload 等并发操作使用自己的批次，不得填进 Loading 当前显示的场景批次。
            VerifiedContentCache.BeginVerificationBatch(100);
            VerifiedContentCache.VerificationBatch other = VerifiedContentCache.CreateVerificationBatch(200);
            VerifiedContentCache.BeginVerificationProgress(200, other);
            VerifiedContentCache.ReportVerificationProgress(200, other);
            VerifiedContentCache.EndVerificationProgress(other);
            Check(Math.Abs(other.Fraction - 1f) < 0.0001f, "重叠批次：其他操作自己的批次到 1");
            Check(VerifiedContentCache.CurrentVerificationFraction == 0f,
                "重叠批次：其他操作的 200 字节不填进当前显示批（场景）");
            VerifiedContentCache.BeginVerificationProgress(40);
            VerifiedContentCache.ReportVerificationProgress(40);
            VerifiedContentCache.EndVerificationProgress();
            Check(Math.Abs(VerifiedContentCache.CurrentVerificationFraction - 0.4f) < 0.0001f,
                "重叠批次：当前显示批只按自己的 40/100 前进");
        }

        static bool IsNonDecreasing(List<float> values)
        {
            for (int i = 1; i < values.Count; i++)
                if (values[i] < values[i - 1]) return false;
            return true;
        }

        static bool IsNonDecreasing(List<long> values)
        {
            for (int i = 1; i < values.Count; i++)
                if (values[i] < values[i - 1]) return false;
            return true;
        }

        static List<string> PartFiles(VerifiedContentCache cache)
        {
            var files = new List<string>();
            if (Directory.Exists(cache.FilesDirectory))
                files.AddRange(Directory.GetFiles(cache.FilesDirectory, "*" + VerifiedContentCache.PartSuffix));
            files.Sort(StringComparer.Ordinal);
            return files;
        }

        static byte[] Utf8(string text) => new UTF8Encoding(false).GetBytes(text);

        static string Sha256Hex(byte[] bytes)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes);
                var text = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) text.Append(b.ToString("x2"));
                return text.ToString();
            }
        }

        static void ExpectThrows<T>(Action action, string label) where T : Exception
        {
            try
            {
                action();
                Check(false, label + "：没有抛异常");
            }
            catch (T)
            {
                Check(true, label);
            }
            catch (Exception e)
            {
                Check(false, label + "：抛了 " + e.GetType().Name);
            }
        }

        static void Check(bool ok, string message)
        {
            if (ok) _pass++;
            else _fail++;
            string line = $"{Tag} {(ok ? "PASS" : "FAIL")}: {message}";
            Lines.Add(line);
            if (ok) Debug.Log(line);
            else Debug.LogError(line);
        }

        static string EvidenceRoot()
        {
            string projectRoot = Path.GetDirectoryName(Application.dataPath);
            if (string.IsNullOrEmpty(projectRoot)) projectRoot = Directory.GetCurrentDirectory();
            return Path.Combine(projectRoot, EvidenceFolder.Replace('/', Path.DirectorySeparatorChar));
        }

        static string Rel(string path)
        {
            if (string.IsNullOrEmpty(path)) return "<null>";
            if (!string.IsNullOrEmpty(_tempRoot) && path.StartsWith(_tempRoot, StringComparison.OrdinalIgnoreCase))
            {
                string rel = path.Substring(_tempRoot.Length).TrimStart(Path.DirectorySeparatorChar, '/');
                return rel.Length == 0 ? "." : rel.Replace('\\', '/');
            }
            return path.Replace('\\', '/');
        }

        static void WriteTempInventory()
        {
            string root = EvidenceRoot();
            Directory.CreateDirectory(root);
            var lines = new List<string>
            {
                "tempRoot=JunoFramework-ContentProtection/ticket-29-<guid> (outside the repository)",
                "note=temporary files were deleted after this inventory; only this list and editor-test.log are kept",
            };
            if (Directory.Exists(_tempRoot))
            {
                var files = new List<string>(Directory.GetFiles(_tempRoot, "*", SearchOption.AllDirectories));
                files.Sort(StringComparer.Ordinal);
                foreach (string file in files)
                {
                    byte[] bytes = File.ReadAllBytes(file);
                    lines.Add($"{Rel(file)}|bytes={bytes.Length}|sha256={Sha256Hex(bytes)}");
                }
            }
            File.WriteAllText(Path.Combine(root, "temp-inventory.txt"), string.Join("\n", lines) + "\n",
                new UTF8Encoding(false));
        }

        /// <summary>读到一半抛 IOException 的流（模拟下载/写盘中段异常）。</summary>
        sealed class FailingStream : Stream
        {
            readonly byte[] _data;
            readonly int _failAfterBytes;
            int _position;

            public FailingStream(byte[] data, int failAfterBytes)
            {
                _data = data;
                _failAfterBytes = failAfterBytes;
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_position >= _failAfterBytes) throw new IOException("simulated write interruption");
                int read = Math.Min(count, Math.Min(_data.Length, _failAfterBytes) - _position);
                if (read <= 0) throw new IOException("simulated write interruption");
                Array.Copy(_data, _position, buffer, offset, read);
                _position += read;
                return read;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => _data.Length;
            public override long Position { get => _position; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        /// <summary>第一次读取时取消 token 的流（模拟取消后不再继续写）。</summary>
        sealed class CancelOnReadStream : Stream
        {
            readonly byte[] _data;
            readonly CancellationTokenSource _cts;
            int _position;

            public CancelOnReadStream(byte[] data, CancellationTokenSource cts)
            {
                _data = data;
                _cts = cts;
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_position >= _data.Length) return 0;
                _cts.Cancel();
                int read = Math.Min(count, _data.Length - _position);
                Array.Copy(_data, _position, buffer, offset, read);
                _position += read;
                return read;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => _data.Length;
            public override long Position { get => _position; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
