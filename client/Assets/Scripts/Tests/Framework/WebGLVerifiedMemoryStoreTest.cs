using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using JunoFramework.Core.Assets;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// WebGL 内存 bundle store 的直接测试。
    /// 用真实 AssetBundle 证明按 SHA 去重、引用计数和最后一个引用释放时卸载；不注册 TestSuiteRegistry（smoke 计数不变）。
    /// 证据日志：TestOutput/verified-memory-store/provider-memory-test.log。
    /// </summary>
    public static class WebGLVerifiedMemoryStoreTest
    {
        const string Tag = "[WebGLVerifiedMemoryStoreTest]";
        const string EvidenceFolder = "TestOutput/verified-memory-store";

        public static string Run()
        {
            int pass = 0, fail = 0;
            var lines = new List<string>();
            void Check(bool ok, string message)
            {
                lines.Add((ok ? "PASS " : "FAIL ") + message);
                if (ok) pass++; else fail++;
            }

            string fixture = FindTwoLoadableBundles(out byte[] bytes, out byte[] secondBytes);
            bool skipped = fixture == null || secondBytes == null;
            if (!skipped) Check(true, "found two real AssetBundles");
            else lines.Add($"{Tag} SKIPPED: 没有真实 AssetBundle 夹具，跳过内存 store 用例（可把两个 .bundle 放到 TestOutput/verified-memory-store/fixtures 后重跑）");
            if (fixture != null && secondBytes != null)
            {
                string sha = Sha256Hex(bytes);
                var store = new VerifiedMemoryBundleStore();
                Check(!store.TryClaim(sha, out _), "missing SHA does not claim");

                AssetBundle first = AssetBundle.LoadFromMemory(bytes);
                Check(first != null, "LoadFromMemory returned a bundle");
                bool inserted = store.PutOrClaim(sha, first, out AssetBundle ownedFirst);
                Check(inserted && ReferenceEquals(ownedFirst, first) && store.Count == 1, "first put owns the bundle (store=1)");

                // 第二个 bundle 的内容不同（同一 store 键只是测试去重/引用计数语义；生产里同 SHA 必然是同一份字节）。
                AssetBundle second = AssetBundle.LoadFromMemory(secondBytes);
                Check(second != null, "second real bundle loaded for the dedup branch");
                bool insertedAgain = store.PutOrClaim(sha, second, out AssetBundle ownedSecond);
                Check(!insertedAgain && ReferenceEquals(ownedSecond, first) && store.Count == 1,
                    "same store key dedups: the second bundle is unloaded and the first is reused");
                Check(second == null, "the extra bundle was unloaded by PutOrClaim");

                Check(store.TryClaim(sha, out AssetBundle claimed) && ReferenceEquals(claimed, first), "TryClaim adds a reference");
                Check(store.ActiveHashes().Count == 1 && store.ActiveHashes()[0] == sha, "one active SHA");

                store.Release(sha); // the claim from TryClaim
                Check(store.Count == 1, "release of an extra claim keeps the bundle");
                store.Release(sha); // the first PutOrClaim
                Check(store.Count == 1, "release of the second reference keeps the bundle");
                store.Release(sha); // the dedup PutOrClaim
                Check(store.Count == 0 && store.Unloads == 1, "last release unloads and removes (unloads=1)");
                Check(first == null, "the first bundle is unloaded (Unity fake-null)");

                AssetBundle third = AssetBundle.LoadFromMemory(bytes);
                store.PutOrClaim(sha, third, out _);
                store.Clear();
                Check(store.Count == 0 && third == null && store.Unloads == 2, "Clear unloads the remaining bundle");
            }

            string summary = skipped
                ? $"{Tag} SKIPPED: 缺少真实 AssetBundle 夹具（{pass} PASS, {fail} FAIL）"
                : $"{Tag} {(fail == 0 ? "ALL OK" : "HAS FAILURES")}: {pass} PASS, {fail} FAIL";
            lines.Add(summary);
            if (skipped || fail == 0) Debug.Log(summary); else Debug.LogError(summary);
            try
            {
                string root = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
                string dir = Path.Combine(root, EvidenceFolder);
                Directory.CreateDirectory(dir);
                File.WriteAllLines(Path.Combine(dir, "provider-memory-test.log"), lines, new UTF8Encoding(false));
            }
            catch (Exception e)
            {
                Debug.LogWarning($"{Tag} could not write evidence log: {e.Message}");
            }
            return summary;
        }

        /// <summary>在 TestOutput/verified-memory-store/fixtures 里按文件大小找两个能被 <see cref="AssetBundle.LoadFromMemory"/> 装载的真实 bundle（小包优先）；没有就返回 null（调用方明示跳过）。</summary>
        static string FindTwoLoadableBundles(out byte[] first, out byte[] second)
        {
            first = null;
            second = null;
            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string root = Path.Combine(projectRoot, "TestOutput", "verified-memory-store", "fixtures");
            if (!Directory.Exists(root)) return null;
            var files = Directory.GetFiles(root, "*.bundle");
            Array.Sort(files, (a, b) => new FileInfo(a).Length.CompareTo(new FileInfo(b).Length));
            string firstPath = null;
            foreach (string path in files)
            {
                byte[] data;
                try { data = File.ReadAllBytes(path); }
                catch (Exception) { continue; }
                AssetBundle probe = AssetBundle.LoadFromMemory(data);
                if (probe == null) continue;
                probe.Unload(true);
                if (firstPath == null)
                {
                    firstPath = path;
                    first = data;
                }
                else
                {
                    second = data;
                    break;
                }
            }
            return firstPath;
        }

        static string Sha256Hex(byte[] bytes)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes ?? Array.Empty<byte>());
                var text = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) text.Append(b.ToString("x2"));
                return text.ToString();
            }
        }
    }
}
