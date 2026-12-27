using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 正反例：完整构建的存档收尾事务、出包前清 PlayerDataCache。
    /// 构建事务和 PlayerDataCache 的检查。结果看 [BuildTransactionCheckTest] 日志（最后一行是 PASS / FAIL 数）。
    /// 存档换入在 Temp/ 下的临时文件夹里做（旧存档 → .previous，临时存档 → 正式文件夹），
    /// 检查成功时换得干净、失败时旧存档原样保留、旧存档挪回失败时不会把原异常盖掉；
    /// 清缓存在 Temp/ 下模拟 Library/PlayerDataCache/&lt;平台&gt;，检查四个平台的映射、真的删掉、失败时中止并给出原因。不碰项目真实存档和缓存。
    /// </summary>
    public static class BuildTransactionCheckTest
    {
        const string Tag = "[BuildTransactionCheckTest]";
        static int _pass, _fail;

        public static void Run()
        {
            _pass = _fail = 0;
            string root = "Temp/JunoFramework/BuildTransactionCheckTest";
            try
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
                Directory.CreateDirectory(root);
                SwapSucceeds(root);
                SwapFailsWithoutTouchingOld(root);
                SwapRestoresOldWhenStagingMoveFails(root);
                SwapReportsPreviousWhenRestoreFails(root);
                SwapFirstBuild(root);
                RepointArchiveAfterSwap(root);
                PlayerDataCache(root);
            }
            finally
            {
                PlayerBuild.BeforeClearPlayerDataCacheForTest = null;
                PlayerBuild.PlayerDataCacheRootForTest = null;
                try
                {
                    if (Directory.Exists(root)) Directory.Delete(root, true);
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"{Tag} 测试收尾没删掉 {root}：{e.Message}");
                }
            }

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        /// <summary>正常换入：旧文件夹挪成 .previous，临时文件夹挪进来，最后 .previous 删掉。</summary>
        static void SwapSucceeds(string root)
        {
            string target = Path.Combine(root, "swap-ok", "0.1.0");
            string staging = target + ".staging";
            string previous = target + ".previous";
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "addressables_content_state.bin"), "old");
            Directory.CreateDirectory(staging);
            File.WriteAllText(Path.Combine(staging, "addressables_content_state.bin"), "new");

            AddressablesBuild.SwapFolders(target, staging, previous);

            Check(File.Exists(Path.Combine(target, "addressables_content_state.bin")) &&
                  File.ReadAllText(Path.Combine(target, "addressables_content_state.bin")) == "new",
                "换入成功：正式文件夹里是新存档");
            Check(!Directory.Exists(staging) && !Directory.Exists(previous), "换入成功：临时文件夹和 .previous 都清掉了");
        }

        /// <summary>换入前就失败（.previous 被一个文件占着）：旧存档原样、临时存档还在、抛的是文件系统异常。</summary>
        static void SwapFailsWithoutTouchingOld(string root)
        {
            string target = Path.Combine(root, "swap-fail-first", "0.1.0");
            string staging = target + ".staging";
            string previous = target + ".previous";
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "addressables_content_state.bin"), "old");
            Directory.CreateDirectory(staging);
            File.WriteAllText(Path.Combine(staging, "addressables_content_state.bin"), "new");
            Directory.CreateDirectory(Path.GetDirectoryName(previous));
            File.WriteAllText(previous, "occupied");

            bool failed = false;
            try
            {
                AddressablesBuild.SwapFolders(target, staging, previous);
            }
            catch (IOException)
            {
                failed = true;
            }

            Check(failed, "换入前失败（.previous 被占）时抛文件系统异常，原异常没有被别的异常盖掉");
            Check(File.Exists(Path.Combine(target, "addressables_content_state.bin")) &&
                  File.ReadAllText(Path.Combine(target, "addressables_content_state.bin")) == "old",
                "换入前失败时旧存档原样保留");
            Check(File.Exists(Path.Combine(staging, "addressables_content_state.bin")), "换入前失败时临时存档还在（调用方可以决定删不删）");
        }

        /// <summary>旧文件夹已经挪走、临时文件夹却挪不进来：把旧文件夹挪回原名，不能只剩一个 .previous。</summary>
        static void SwapRestoresOldWhenStagingMoveFails(string root)
        {
            string target = Path.Combine(root, "swap-fail-second", "0.1.0");
            string staging = target + ".staging";
            string previous = target + ".previous";
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "addressables_content_state.bin"), "old");
            Directory.CreateDirectory(staging);
            File.WriteAllText(Path.Combine(staging, "addressables_content_state.bin"), "new");

            bool failed = false;
            AddressablesBuild.BeforeSwapInForTest = _ => throw new IOException("模拟临时文件夹换入失败");
            try
            {
                AddressablesBuild.SwapFolders(target, staging, previous);
            }
            catch (IOException e) when (e.Message == "模拟临时文件夹换入失败")
            {
                failed = true;
            }
            finally
            {
                AddressablesBuild.BeforeSwapInForTest = null;
            }

            Check(failed, "临时文件夹挪不进来时抛出的还是原始异常");
            Check(File.Exists(Path.Combine(target, "addressables_content_state.bin")) &&
                  File.ReadAllText(Path.Combine(target, "addressables_content_state.bin")) == "old",
                "临时文件夹挪不进来时旧存档挪回了原名");
            Check(!Directory.Exists(previous), "临时文件夹挪不进来时没有留下 .previous");
            Check(File.Exists(Path.Combine(staging, "addressables_content_state.bin")), "临时文件夹挪不进来时临时存档还在");
        }

        /// <summary>旧存档挪回也失败时：异常里写明旧存档在 .previous，不能让人把它删了；旧存档内容不能丢。</summary>
        static void SwapReportsPreviousWhenRestoreFails(string root)
        {
            string target = Path.Combine(root, "swap-fail-restore", "0.1.0");
            string staging = target + ".staging";
            string previous = target + ".previous";
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "addressables_content_state.bin"), "old");
            Directory.CreateDirectory(staging);
            File.WriteAllText(Path.Combine(staging, "addressables_content_state.bin"), "new");

            string message = null;
            AddressablesBuild.BeforeSwapInForTest = dir =>
            {
                File.WriteAllText(dir, "occupied"); // 换入失败后这个文件挡住旧存档挪回
                throw new IOException("模拟换入失败");
            };
            try
            {
                AddressablesBuild.SwapFolders(target, staging, previous);
            }
            catch (IOException e)
            {
                message = e.Message;
            }
            finally
            {
                AddressablesBuild.BeforeSwapInForTest = null;
            }

            Check(message != null && message.Contains("旧存档挪回也失败") && message.Contains(previous) && message.Contains("不要删它"),
                $"旧存档挪回失败时异常里写明旧存档在 .previous：{message}");
            Check(File.Exists(Path.Combine(previous, "addressables_content_state.bin")) &&
                  File.ReadAllText(Path.Combine(previous, "addressables_content_state.bin")) == "old",
                "旧存档挪回失败时旧存档还在 .previous，内容没丢");

            // 正式位置空着、旧存档只在 .previous 时，下次构建不能把它当过期备份删掉。
            Directory.CreateDirectory(staging);
            File.WriteAllText(Path.Combine(staging, "addressables_content_state.bin"), "newer");
            bool refused = false;
            string refusal = null;
            try
            {
                AddressablesBuild.SwapFolders(target, staging, previous);
            }
            catch (IOException e)
            {
                refusal = e.Message;
                refused = e.Message.Contains(previous) && e.Message.Contains("不要删它");
            }
            Check(refused, $"正式位置没存档、旧存档只在 .previous 时拒绝再次换入并说明位置：{refusal}");
            Check(File.Exists(Path.Combine(previous, "addressables_content_state.bin")), "拒绝再次换入时 .previous 里的旧存档没被删");
        }

        /// <summary>第一次构建（没有旧存档）：直接换入，不需要 .previous。</summary>
        static void SwapFirstBuild(string root)
        {
            string target = Path.Combine(root, "swap-first", "0.1.0");
            string staging = target + ".staging";
            string previous = target + ".previous";
            Directory.CreateDirectory(staging);
            File.WriteAllText(Path.Combine(staging, "addressables_content_state.bin"), "new");

            AddressablesBuild.SwapFolders(target, staging, previous);

            Check(File.Exists(Path.Combine(target, "addressables_content_state.bin")), "第一次构建（没有旧存档）时直接换入");
            Check(!Directory.Exists(previous), "第一次构建时没有 .previous");
        }

        /// <summary>
        /// M1 回归：Archive 把代码存档记成 &lt;临时根&gt;/Code，换入后必须重指向 &lt;正式根&gt;/Code；
        /// 否则 IL2CPP 出包的 ArchiveStripped 会把 stripped-aot.zip 写到已经改名的临时目录，误报“存档收尾失败”。
        /// </summary>
        static void RepointArchiveAfterSwap(string root)
        {
            string staging = Path.Combine(root, "repoint", "0.1.0.staging");
            string archive = Path.Combine(root, "repoint", "0.1.0");
            string stagingCode = Path.Combine(staging, CodeBuild.ArchiveFolder);
            string archiveCode = Path.Combine(archive, CodeBuild.ArchiveFolder);
            Check(CodeBuild.RepointedArchiveDir(stagingCode, staging, archive) == archiveCode,
                "换入后重指向：Archive 记的临时 Code 目录换成正式 Code 目录（M1）");
            Check(CodeBuild.RepointedArchiveDir(stagingCode, stagingCode, archive) == archiveCode,
                "换入后重指向：调用方直接传临时 Code 目录也认");
            string unrelated = Path.Combine(root, "other", CodeBuild.ArchiveFolder);
            Check(CodeBuild.RepointedArchiveDir(unrelated, staging, archive) == unrelated,
                "换入后重指向：对不上的代码目录原样返回");
        }

        /// <summary>清 PlayerDataCache：平台映射对、真删掉；被占用时中止并给出文件夹和原因，不往外抛异常。</summary>
        static void PlayerDataCache(string root)
        {
            string cacheRoot = Path.Combine(root, "PlayerDataCache");
            PlayerBuild.PlayerDataCacheRootForTest = cacheRoot;
            try
            {
                foreach (var (target, platform) in new[]
                         {
                             (BuildTarget.StandaloneWindows64, "Win64"),
                             (BuildTarget.WebGL, "WebGL"),
                             (BuildTarget.Android, "Android"),
                             (BuildTarget.iOS, "iOS"),
                         })
                {
                    string folder = Path.Combine(cacheRoot, platform);
                    Directory.CreateDirectory(Path.Combine(folder, "Data"));
                    File.WriteAllText(Path.Combine(folder, "Data", "sharedassets0.assets"), "stale");
                    Check(PlayerBuild.ClearPlayerDataCache(target, out string problem), $"{target} 清 PlayerDataCache（{platform}）成功{(problem != null ? "：" + problem : "")}");
                    Check(!Directory.Exists(folder), $"{target} 的 PlayerDataCache/{platform}/ 已经删掉");
                }

                Check(!PlayerBuild.ClearPlayerDataCache(BuildTarget.StandaloneOSX, out string unknown) && unknown != null && unknown.Contains("不知道"),
                    "没有平台映射时中止并说明要补映射");

                string win64 = Path.Combine(cacheRoot, "Win64");
                Directory.CreateDirectory(Path.Combine(win64, "Data"));
                File.WriteAllText(Path.Combine(win64, "Data", "sharedassets0.assets"), "stale");
                PlayerBuild.BeforeClearPlayerDataCacheForTest = _ => throw new IOException("模拟缓存文件被占用");
                bool cleared = true;
                string failProblem = null;
                try
                {
                    cleared = PlayerBuild.ClearPlayerDataCache(BuildTarget.StandaloneWindows64, out failProblem);
                }
                catch (Exception e)
                {
                    Check(false, $"清缓存失败时不应该往外抛异常，实际抛了 {e.GetType().Name}: {e.Message}");
                }
                PlayerBuild.BeforeClearPlayerDataCacheForTest = null;
                Check(!cleared && failProblem != null && failProblem.Contains("模拟缓存文件被占用") && failProblem.Contains("Win64") && failProblem.Contains("中止"),
                    $"清缓存失败时中止、错误里带文件夹和原因：{failProblem}");
                Check(File.Exists(Path.Combine(win64, "Data", "sharedassets0.assets")), "清缓存失败时缓存原样保留（没有删一半）");
            }
            finally
            {
                PlayerBuild.BeforeClearPlayerDataCacheForTest = null;
                PlayerBuild.PlayerDataCacheRootForTest = null;
            }
        }

        static void Check(bool ok, string message)
        {
            if (ok)
            {
                _pass++;
                Debug.Log($"{Tag} PASS: {message}");
            }
            else
            {
                _fail++;
                Debug.LogError($"{Tag} FAIL: {message}");
            }
        }
    }
}
