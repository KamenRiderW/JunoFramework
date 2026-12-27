using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using JunoFramework.Core.Assets.Signing;
using JunoFramework.Game.HotUpdate;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 代码清单 entries 与 SIGN-CODE 的正反例。
    /// kind 由 assemblies/metadata 列表决定（不按 Code/Aot 前缀猜）、空/旧清单/重复/缺失/多余 entry 失败、
    /// 真实字节的长度/SHA 核对、builtin 例外、远程 Code bundle 的签名索引覆盖、构建检查 SIGN-CODE 的现场分支。
    /// 不注册进 smoke（用反射调用）；raw 写 TestOutput/content-protection/06。
    /// </summary>
    public static class CodeSigningEntriesCheckTest
    {
        const string Tag = "[CodeSigningEntriesTest]";
        const string EvidenceFolder = "TestOutput/content-protection/06";

        static readonly List<string> Lines = new List<string>();
        static int _pass;
        static int _fail;

        public static string Run()
        {
            Lines.Clear();
            _pass = _fail = 0;
            try
            {
                EntriesFromLists();
                EntryNegatives();
                ByteChecks();
                BuiltinException();
                RemoteIndexCoverage();
                LiveSignCodeCheck();
                WriteEvidence();
            }
            catch (Exception e)
            {
                Check(false, "测试本身抛异常：" + e);
            }
            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
            return summary;
        }

        // ---- 生成：kind 由清单列表决定 ----

        static void EntriesFromLists()
        {
            var manifest = Manifest(
                assemblies: new[] { "JunoFramework.Game.Hot", "JunoFramework.Gameplay" },
                metadata: new[] { "mscorlib", "System" },
                out Dictionary<string, byte[]> bytes);

            Check(CodeManifest.TryMapEntries(manifest, out var entries, out string problem),
                "完整清单：entries 与 assemblies/metadata 一一对应" + Describe(problem));
            Check(entries != null && entries.Count == 4, "完整清单：4 条 entry");
            Check(entries != null && entries[CodeManifest.MetadataKey("mscorlib")].kind == CodeManifest.KindMetadata &&
                  entries[CodeManifest.MetadataKey("System")].kind == CodeManifest.KindMetadata &&
                  entries[CodeManifest.AssemblyKey("JunoFramework.Game.Hot")].kind == CodeManifest.KindAssembly &&
                  entries[CodeManifest.AssemblyKey("JunoFramework.Gameplay")].kind == CodeManifest.KindAssembly,
                "完整清单：metadata 列表 → kind=metadata，assemblies 列表 → kind=assembly");
            Check(manifest.entries.All(entry => entry.bytes == bytes[entry.key].LongLength &&
                                               entry.sha256 == CodeManifest.Sha256Hex(bytes[entry.key])),
                "完整清单：bytes/sha256 和真实字节一致");
            Check(entries != null &&
                  entries[CodeManifest.AssemblyKey("JunoFramework.Game.Hot")].sha256 ==
                  CodeManifest.Sha256Hex(bytes[CodeManifest.AssemblyKey("JunoFramework.Game.Hot")]),
                "完整清单：SHA-256 是 64 位小写十六进制");

            // kind：不能按 Code/Aot 前缀猜。这个 key 看起来像元数据（Code/Aot...），但清单把它列在 assemblies 里，kind 必须是 assembly。
            var lookalike = Manifest(assemblies: new[] { "Aot.Looks.Like.Metadata" }, metadata: new string[0], out _);
            Check(lookalike.entries.Single().key == "Code/AotLooksLikeMetadata" &&
                  lookalike.entries.Single().kind == CodeManifest.KindAssembly &&
                  CodeManifest.TryMapEntries(lookalike, out _, out problem),
                "kind 来源：Code/Aot 开头的 key 列在 assemblies 里时是 assembly，不是按前缀猜成 metadata");
            lookalike.entries[0].kind = CodeManifest.KindMetadata;
            Check(!CodeManifest.TryMapEntries(lookalike, out _, out problem) && problem.Contains("kind"),
                "kind 反例：key 前缀像 metadata、列表是 assemblies、entry 写 metadata → 拒绝");
        }

        // ---- 空/旧/重复/缺失/多余/非法字段 ----

        static void EntryNegatives()
        {
            var complete = Manifest(new[] { "Hot.A" }, new[] { "mscorlib" }, out _);

            var empty = Manifest(new[] { "Hot.A" }, new[] { "mscorlib" }, out _);
            empty.entries = new CodeManifest.Entry[0];
            ExpectRejected(empty, "空 entries（非 builtin）", "no per-file entries");

            var nullEntries = Manifest(new[] { "Hot.A" }, new[] { "mscorlib" }, out _);
            nullEntries.entries = null;
            ExpectRejected(nullEntries, "entries=null（旧清单）", "no per-file entries");

            // 旧的无 entries 清单（真实 JSON 形状）：JsonUtility 解析后没有 entries 字段。
            var oldManifest = JsonUtility.FromJson<CodeManifest>(
                "{\"builtin\":false,\"assemblies\":[\"Hot.A\"],\"metadata\":[],\"note\":\"old\"}");
            ExpectRejected(oldManifest, "旧的无 entries 清单 JSON", "no per-file entries");

            var duplicate = Manifest(new[] { "Hot.A" }, new string[0], out _);
            duplicate.entries = new[] { duplicate.entries[0], duplicate.entries[0] };
            ExpectRejected(duplicate, "重复 key", "repeats the entry key");

            var missing = Manifest(new[] { "Hot.A", "Hot.B" }, new[] { "mscorlib" }, out _);
            missing.entries = missing.entries.Where(entry => !entry.key.EndsWith("HotB", StringComparison.Ordinal)).ToArray();
            ExpectRejected(missing, "缺一条 key", "missing entries");

            var extra = Manifest(new[] { "Hot.A" }, new string[0], out _);
            extra.entries = extra.entries.Concat(new[]
            {
                new CodeManifest.Entry { key = "Code/NotListed", kind = CodeManifest.KindAssembly, bytes = 1, sha256 = new string('a', 64) },
            }).ToArray();
            ExpectRejected(extra, "多余 entry", "not listed in assemblies/metadata");

            var wrongKind = Manifest(new[] { "Hot.A" }, new[] { "mscorlib" }, out _);
            wrongKind.entries[0].kind = CodeManifest.KindAssembly;
            ExpectRejected(wrongKind, "metadata entry 写成 assembly", "kind");

            var zeroBytes = Manifest(new[] { "Hot.A" }, new string[0], out _);
            zeroBytes.entries[0].bytes = 0;
            ExpectRejected(zeroBytes, "bytes=0", "non-positive");

            var badSha = Manifest(new[] { "Hot.A" }, new string[0], out _);
            badSha.entries[0].sha256 = badSha.entries[0].sha256.ToUpperInvariant();
            ExpectRejected(badSha, "sha256 大写", "sha256");

            var shortSha = Manifest(new[] { "Hot.A" }, new string[0], out _);
            shortSha.entries[0].sha256 = "abc";
            ExpectRejected(shortSha, "sha256 长度不对", "sha256");

            var duplicateList = Manifest(new[] { "Hot.A", "Hot.A" }, new string[0], out _);
            Check(!CodeManifest.TryMapEntries(duplicateList, out _, out string problem) && problem.Contains("repeats"),
                "清单反例：assemblies 列表里重复名字 → 重复 key" + Describe(problem));

            var emptyName = Manifest(new[] { "" }, new string[0], out _);
            Check(!CodeManifest.TryMapEntries(emptyName, out _, out problem) && problem.Contains("empty"),
                "清单反例：空程序集名" + Describe(problem));

            var bothListsEmpty = Manifest(new string[0], new string[0], out _);
            Check(!CodeManifest.TryMapEntries(bothListsEmpty, out _, out problem) && problem.Contains("at least one"),
                "清单反例：非 builtin 但 assemblies/metadata 都是空" + Describe(problem));
        }

        // ---- 实际字节核对（CodeLoader 在 pending/Assembly.Load 之前调用） ----

        static void ByteChecks()
        {
            var manifest = Manifest(new[] { "Hot.A", "Hot.B" }, new[] { "mscorlib" }, out Dictionary<string, byte[]> bytes);
            CodeManifest.TryMapEntries(manifest, out var entries, out _);
            var keys = manifest.metadata.Select(CodeManifest.MetadataKey)
                .Concat(manifest.assemblies.Select(CodeManifest.AssemblyKey)).ToList();
            var contents = keys.Select(key => bytes[key]).ToList();

            Check(TryVerify(entries, keys, contents, out string problem), "字节核对：全部长度/SHA 一致通过" + Describe(problem));

            var tampered = contents.Select(value => (byte[])value.Clone()).ToList();
            tampered[0][0] ^= 0xFF;
            Check(!TryVerify(entries, keys, tampered, out problem) && problem.Contains("sha256"),
                "字节反例：改 1 字节 → SHA 不符" + Describe(problem));

            var truncated = contents.Select(value => (byte[])value.Clone()).ToList();
            truncated[1] = truncated[1].Take(truncated[1].Length - 1).ToArray();
            Check(!TryVerify(entries, keys, truncated, out problem) && problem.Contains("bytes"),
                "字节反例：少 1 字节 → 长度不符" + Describe(problem));

            var missingKey = new List<string> { CodeManifest.AssemblyKey("Hot.Missing") };
            var missingContents = new List<byte[]> { new byte[] { 1 } };
            Check(!TryVerify(entries, missingKey, missingContents, out problem) && problem.Contains("no entry"),
                "字节反例：读取的 key 不在 entries 里 → 拒绝" + Describe(problem));

            Check(!CodeManifest.TryVerifyBytes(entries, keys, contents.Take(2).ToList(), out problem) &&
                  problem.Contains("do not match"),
                "字节反例：读取结果数量和 key 数量不一致 → 拒绝" + Describe(problem));
        }

        static bool TryVerify(Dictionary<string, CodeManifest.Entry> entries, IReadOnlyList<string> keys,
            IReadOnlyList<byte[]> contents, out string problem)
        {
            try
            {
                CodeLoader.VerifyEntryBytes(entries, keys, contents);
            }
            catch (InvalidOperationException e)
            {
                problem = e.Message;
                return false;
            }
            problem = null;
            return true;
        }

        // ---- builtin 例外 ----

        static void BuiltinException()
        {
            var builtin = new CodeManifest
            {
                builtin = true,
                assemblies = new[] { "JunoFramework.Game.Hot" },
                metadata = new string[0],
                entries = new CodeManifest.Entry[0],
            };
            Check(CodeManifest.TryMapEntries(builtin, out var entries, out string problem) && entries.Count == 0,
                "builtin（代码随包）：没有 entries 也合法，CodeLoader 不从 Code 分组读 DLL（随包例外）" + Describe(problem));
            Check(!CodeManifest.TryBuildExpectedEntries(builtin, out var expected, out problem) == false &&
                  expected.Count == 0,
                "builtin：预期 entry 集合为空");
        }

        // ---- 远程 Code bundle 的签名索引覆盖（SIGN-CODE；远程代码路径复用） ----

        static void RemoteIndexCoverage()
        {
            Check(CodeBuild.IsRemoteCodeBundleName("patch_code_assets_all_1234.bundle") &&
                  CodeBuild.IsRemoteCodeBundleName("code_assets_all.bundle") &&
                  CodeBuild.IsRemoteCodeBundleName("code-something.bundle") &&
                  !CodeBuild.IsRemoteCodeBundleName("patch_scene_main.bundle") &&
                  !CodeBuild.IsRemoteCodeBundleName("code_assets_all.bundle.hash"),
                "SIGN-CODE：Code bundle 文件名规则和 content_sign.py 一致（code_/code-/patch_code_）");

            var index = ParseIndex(IndexJson("code", includeCode: true));
            Check(index != null, "SIGN-CODE：测试索引解析通过");
            if (index == null) return;
            Check(CodeBuild.CheckRemoteCodeIndexCoverage(index, new[] { "code_patch.bundle" }, out string problem),
                "SIGN-CODE：远程 Code bundle 在索引 files[] 里 kind=code" + Describe(problem));
            Check(!CodeBuild.CheckRemoteCodeIndexCoverage(index, new[] { "patch_scene_main.bundle" }, out problem) &&
                  problem.Contains("没有远程 Code bundle"),
                "SIGN-CODE 反例：索引里没有这个 Code bundle" + Describe(problem));
            Check(!CodeBuild.CheckRemoteCodeIndexCoverage(index, new[] { "bundle_a.bundle" }, out problem) &&
                  problem.Contains("应为 code"),
                "SIGN-CODE 反例：索引条目的 kind 不是 code" + Describe(problem));

            var wrongKind = ParseIndex(IndexJson("bundle", includeCode: true));
            Check(wrongKind != null &&
                  !CodeBuild.CheckRemoteCodeIndexCoverage(wrongKind, new[] { "code_patch.bundle" }, out problem) &&
                  problem.Contains("应为 code"),
                "SIGN-CODE 反例：Code bundle 在索引里被标成 bundle" + Describe(problem));

            var withoutCode = ParseIndex(IndexJson("code", includeCode: false));
            Check(withoutCode != null &&
                  !CodeBuild.CheckRemoteCodeIndexCoverage(withoutCode, new[] { "code_patch.bundle" }, out problem),
                "SIGN-CODE 反例：索引 files[] 漏掉 Code bundle" + Describe(problem));
            Check(!CodeBuild.CheckRemoteCodeIndexCoverage(null, new[] { "code_patch.bundle" }, out problem),
                "SIGN-CODE 反例：没有索引 → 失败" + Describe(problem));
        }

        static ContentIndex ParseIndex(string json)
        {
            if (!ContentIndex.TryParse(Encoding.UTF8.GetBytes(json), out ContentIndex index, out string error))
            {
                Check(false, "测试索引构造失败：" + error);
                return null;
            }
            return index;
        }

        /// <summary>一份最小的代码索引（只用于解析/覆盖断言；sha256 不和真实字节绑定）。</summary>
        static string IndexJson(string codeKind, bool includeCode)
        {
            const string catalogSha = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
            const string appSha = "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd";
            const string manifestSha = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
            const string bundleSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            const string codeSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
            var files = new List<string>
            {
                "{\"file\":\"app_version.json\",\"kind\":\"version\",\"bytes\":124,\"sha256\":\"" + appSha + "\"}",
                "{\"file\":\"bundle_a.bundle\",\"kind\":\"bundle\",\"bytes\":126,\"sha256\":\"" + bundleSha + "\"}",
                "{\"file\":\"catalog_0.1.0.json\",\"kind\":\"catalog\",\"bytes\":123,\"sha256\":\"" + catalogSha + "\"}",
            };
            if (includeCode)
                files.Add("{\"file\":\"code_patch.bundle\",\"kind\":\"" + codeKind + "\",\"bytes\":127,\"sha256\":\"" + codeSha + "\"}");
            files.Add("{\"file\":\"patch_manifest.json\",\"kind\":\"manifest\",\"bytes\":125,\"sha256\":\"" + manifestSha + "\"}");
            files.Sort(StringComparer.Ordinal);
            var sb = new StringBuilder();
            sb.Append("{\"schemaVersion\":1,\"algorithm\":\"RSA-2048-SHA-256-PKCS1v15\",");
            sb.Append("\"product\":\"online-android\",\"channel\":\"online-android\",\"platform\":\"Android\",");
            sb.Append("\"distribution\":\"Mobile\",\"installBaseline\":\"0.1.0\",\"contentGeneration\":1,");
            sb.Append("\"sequence\":1,\"keyId\":\"test-key-1\",\"minimumLoaderVersion\":\"0.1.0\",");
            sb.Append("\"catalog\":{\"file\":\"catalog_0.1.0.json\",\"bytes\":123,\"sha256\":\"" + catalogSha + "\"},");
            sb.Append("\"catalogHash\":\"0123456789abcdef0123456789abcdef\",");
            sb.Append("\"appVersion\":{\"file\":\"app_version.json\",\"bytes\":124,\"sha256\":\"" + appSha + "\"},");
            sb.Append("\"patchManifest\":{\"file\":\"patch_manifest.json\",\"bytes\":125,\"sha256\":\"" + manifestSha + "\"},");
            sb.Append("\"files\":[" + string.Join(",", files) + "]}");
            return sb.ToString();
        }

        // ---- 构建检查 SIGN-CODE 的现场分支 ----

        static void LiveSignCodeCheck()
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
            {
                Check(false, "SIGN-CODE 现场检查需要 Addressables 设置");
                return;
            }
            var facts = BuildTargetFacts.FromActive(BuildTarget.Android);
            var plan = new BuildPlan
            {
                PlanKind = BuildPlan.ProductKind,
                Product = new BuildPlanProduct
                {
                    Id = "online-android",
                    Platform = "Android",
                    ScriptingBackend = "IL2CPP",
                    Distribution = "Mobile",
                    Update = BuildPlanScope.UpdateCodeAndResources,
                    ContentGeneration = 1,
                    MinimumLoaderVersion = "0.1.0",
                },
            };
            var context = new BuildCheckContext(BuildCheckEntry.Build, "SIGN-CODE 测试", BuildTarget.Android, true, false, true)
            {
                Settings = settings,
                BuildPlan = plan,
            };
            var outcome = CodeBuild.CheckSignCode(context);
            Check(outcome.Ok && outcome.Report != null && outcome.Report.Contains("SIGN-CODE") &&
                  outcome.Report.Contains("随包") && outcome.Report.Contains("随包例外"),
                "SIGN-CODE 现场：CodeAndResources 的 Code 组随包 → 通过且明确 builtin/in-package 例外（" +
                (outcome.Problem ?? outcome.Report) + "）");
            Check(outcome.Report != null && outcome.Report.Contains("entries"),
                "SIGN-CODE 现场：报告说明 entries（存档已有则核对，第一次构建则准备代码时生成）");

            plan.Product.Update = BuildPlanScope.UpdateNone;
            var builtinContext = new BuildCheckContext(BuildCheckEntry.Build, "SIGN-CODE 测试", BuildTarget.Android, true, false, true)
            {
                Settings = settings,
                BuildPlan = plan,
            };
            var builtin = CodeBuild.CheckSignCode(builtinContext);
            Check(builtin.Ok && builtin.Report != null && builtin.Report.Contains("builtin"),
                "SIGN-CODE 现场：update=None → builtin 明确例外（" + (builtin.Problem ?? builtin.Report) + "）");

            // 旧入口（没有产品计划）按平台事实：当前平台如果是 IL2CPP，应走代码热更分支。
            var legacy = new BuildCheckContext(BuildCheckEntry.Build, "SIGN-CODE 测试", BuildTarget.Android, true, false, true)
            {
                Settings = settings,
                TargetFacts = facts,
            };
            var legacyOutcome = CodeBuild.CheckSignCode(legacy);
            Check(legacyOutcome.Ok && legacyOutcome.Report != null && legacyOutcome.Report.Contains("SIGN-CODE"),
                "SIGN-CODE 现场：旧入口（平台事实 " + facts.ScriptingBackend + "）通过（" +
                (legacyOutcome.Problem ?? legacyOutcome.Report) + "）");
        }

        // ---- 辅助 ----

        static CodeManifest Manifest(string[] assemblies, string[] metadata, out Dictionary<string, byte[]> bytes)
        {
            bytes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var entries = new List<CodeManifest.Entry>();
            int index = 0;
            foreach (string name in metadata)
            {
                string key = CodeManifest.MetadataKey(name);
                byte[] value = Encoding.UTF8.GetBytes($"metadata:{name}:{index++}");
                bytes[key] = value;
                entries.Add(new CodeManifest.Entry
                {
                    key = key,
                    kind = CodeManifest.KindMetadata,
                    bytes = value.LongLength,
                    sha256 = CodeManifest.Sha256Hex(value),
                });
            }
            foreach (string name in assemblies)
            {
                string key = CodeManifest.AssemblyKey(name);
                byte[] value = Encoding.UTF8.GetBytes($"assembly:{name}:{index++}");
                bytes[key] = value;
                entries.Add(new CodeManifest.Entry
                {
                    key = key,
                    kind = CodeManifest.KindAssembly,
                    bytes = value.LongLength,
                    sha256 = CodeManifest.Sha256Hex(value),
                });
            }
            return new CodeManifest
            {
                builtin = false,
                assemblies = assemblies,
                metadata = metadata,
                entries = entries.ToArray(),
            };
        }

        static void ExpectRejected(CodeManifest manifest, string what, string keyword)
        {
            bool ok = !CodeManifest.TryMapEntries(manifest, out _, out string problem);
            Check(ok && problem != null && problem.Contains(keyword),
                $"entries 反例：{what}（期望拒绝含 '{keyword}'）" + Describe(problem));
        }

        static string Describe(string problem) => string.IsNullOrEmpty(problem) ? "" : $"（{problem}）";

        static void Check(bool ok, string what)
        {
            if (ok)
            {
                _pass++;
                Lines.Add($"{Tag} PASS: {what}");
            }
            else
            {
                _fail++;
                Lines.Add($"{Tag} FAIL: {what}");
            }
        }

        // ---- 构建证据用的公开钩子（execute_code / 测试调用；生产路径不会设置这些钩子） ----

        /// <summary>下一次构建把生成的清单和 Code 分组文件复制到目录（entries 重算证据）。</summary>
        public static void CaptureNextGenerated(string directory)
        {
            Directory.CreateDirectory(directory);
            CodeBuild.GeneratedForTest = (manifest, files) =>
            {
                File.WriteAllText(Path.Combine(directory, "Manifest.json"), JsonUtility.ToJson(manifest, true));
                var lines = new List<string>();
                foreach (var file in files)
                {
                    string name = file.Key.Replace('/', '_');
                    File.WriteAllBytes(Path.Combine(directory, name + ".bytes"), file.Bytes);
                    lines.Add(file.Key + "\t" + file.Path + "\t" + file.Bytes.LongLength);
                }
                File.WriteAllLines(Path.Combine(directory, "files.txt"), lines);
                CodeBuild.GeneratedForTest = null;
            };
        }

        /// <summary>下一次构建把第一条 entry 的期望 SHA 改成全 0（坏 entry 夹具：清单坏了，DLL 字节没变）。</summary>
        public static void UseBadEntryFixture()
        {
            CodeBuild.FileBytesForTest = null;
            CodeBuild.ManifestForTest = manifest =>
            {
                if (manifest.entries != null && manifest.entries.Length > 0)
                    manifest.entries[0].sha256 = new string('0', 64);
            };
        }

        /// <summary>下一次构建生成旧的无 entries 清单（旧清单拒绝夹具）。</summary>
        public static void UseOldManifestFixture()
        {
            CodeBuild.FileBytesForTest = null;
            CodeBuild.ManifestForTest = manifest => manifest.entries = new CodeManifest.Entry[0];
        }

        /// <summary>下一次构建把第一条补充元数据的字节换成无效映像（坏元数据夹具：entries 按坏字节生成，运行时 SHA 能过、LoadMetadata 失败）。</summary>
        public static void UseBadMetadataFixture()
        {
            CodeBuild.ManifestForTest = null;
            bool corrupted = false;
            CodeBuild.FileBytesForTest = (key, bytes) =>
            {
                if (corrupted || !key.StartsWith(JunoFramework.Game.FrameworkKeys.CodePrefix + "Aot", StringComparison.Ordinal))
                    return bytes;
                corrupted = true;
                var bad = new byte[Math.Max(64, bytes.Length)];
                for (int i = 0; i < bad.Length; i++) bad[i] = 0xFF;
                return bad;
            };
        }

        /// <summary>清掉所有构建夹具/证据钩子（构建结束后必须调）。</summary>
        public static void ClearBuildFixtures()
        {
            CodeBuild.GeneratedForTest = null;
            CodeBuild.ManifestForTest = null;
            CodeBuild.FileBytesForTest = null;
        }

        static void WriteEvidence()
        {
            try
            {
                string folder = Path.Combine(Directory.GetCurrentDirectory(), EvidenceFolder);
                Directory.CreateDirectory(folder);
                Lines.Add($"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL");
                File.WriteAllLines(Path.Combine(folder, "editor-test.log"), Lines, new UTF8Encoding(false));
            }
            catch (Exception e)
            {
                Debug.LogWarning($"{Tag} 写证据日志失败：{e.Message}");
            }
        }
    }
}
