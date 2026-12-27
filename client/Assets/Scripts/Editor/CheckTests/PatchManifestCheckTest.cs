using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using JunoFramework.Game.HotUpdate;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 正反例：补丁清单的格式、确定性、diff 来源和一致性检查。
    /// 热更新流程调整（docs/modules/assets-and-hot-update.md）。菜单 JunoFramework/自检工具/正反例：补丁清单，
    /// 结果看 [PatchManifestCheckTest] 日志（最后一行是 PASS / FAIL 数）。
    /// 例子都在 Temp/JunoFramework/PatchManifestCheckTest/ 下用临时 catalog 和假的 bundle 文件建，不碰真实内容、不留改动；
    /// 最后一例在项目自己的远程产物文件夹上跑一致性检查（还没有清单时只提示先做完整构建，不算失败）。
    /// </summary>
    public static class PatchManifestCheckTest
    {
        const string Tag = "[PatchManifestCheckTest]";
        const string WorkFolder = "Temp/JunoFramework/PatchManifestCheckTest";
        static int _pass, _fail;

        public static void Run()
        {
            _pass = _fail = 0;
            try
            {
                HashCases();
                ParseAndValidateCases();
                DiffCases();
                WriteAndVerifyCases();
                UrlAndPlatformCases();
                ProjectCase();
            }
            finally
            {
                if (Directory.Exists(WorkFolder)) Directory.Delete(WorkFolder, true);
            }
            Finish();
        }

        /// <summary>contentHash 要确定性：包的顺序不影响，version / platform / 大小变了要变。</summary>
        static void HashCases()
        {
            var a = Bundle("a.bundle", 10, false);
            var b = Bundle("b.bundle", 20, true);
            string ab = PatchManifest.ComputeContentHash("1.0.0", "Android", new[] { a, b });
            Check(ab == PatchManifest.ComputeContentHash("1.0.0", "Android", new[] { b, a }), "contentHash 和包里列出的顺序无关");
            Check(ab.Length == 64 && ab.All(c => "0123456789abcdef".IndexOf(c) >= 0), "contentHash 是小写的 SHA-256");
            Check(ab != PatchManifest.ComputeContentHash("1.0.1", "Android", new[] { a, b }), "version 变了 contentHash 变");
            Check(ab != PatchManifest.ComputeContentHash("1.0.0", "WebGL", new[] { a, b }), "platform 变了 contentHash 变");
            Check(ab != PatchManifest.ComputeContentHash("1.0.0", "Android", new[] { Bundle("a.bundle", 11, false), b }), "字节数变了 contentHash 变");
            var empty = PatchManifest.ComputeContentHash("1.0.0", "Android", Array.Empty<PatchManifest.PatchBundle>());
            Check(empty.Length == 64 && empty != ab, "空清单也有确定性的 contentHash（和空列表以外都不一样）");
        }

        /// <summary>读得回来，字段、重名、负数和 contentHash 不对都要拒绝。</summary>
        static void ParseAndValidateCases()
        {
            var manifest = PatchManifestBuild.Create("1.0.0", "Android", "abc123",
                new[] { Bundle("patch_code_b.bundle", 20, true), Bundle("a.bundle", 10, false) });
            string json = JsonUtility.ToJson(manifest, true);
            var parsed = PatchManifest.Parse(json, out string problem);
            Check(parsed != null && problem == null && parsed.bundles.Length == 2 && parsed.bundles[0].file == "a.bundle",
                "清单读得回来，包按文件名排序");
            Check(parsed.Validate("1.0.0", "Android", "ABC123", out problem), "catalogHash 不分大小写");
            Check(!parsed.Validate("1.0.1", "Android", "abc123", out problem) && problem.Contains("version"), $"version 不等于安装包版本时拒绝：{problem}");
            Check(!parsed.Validate("1.0.0", "WebGL", "abc123", out problem) && problem.Contains("platform"), $"platform 对不上时拒绝：{problem}");
            Check(!parsed.Validate("1.0.0", "Android", "other", out problem) && problem.Contains("catalogHash"), $"catalogHash 对不上时拒绝：{problem}");

            var badSchema = PatchManifestBuild.Create("1.0.0", "Android", "abc123", new[] { Bundle("a.bundle", 10, false) });
            badSchema.schema = 2;
            Check(!badSchema.Validate("1.0.0", "Android", "abc123", out problem) && problem.Contains("schema"), $"schema 不对时拒绝：{problem}");

            var tampered = PatchManifestBuild.Create("1.0.0", "Android", "abc123", new[] { Bundle("a.bundle", 10, false) });
            tampered.bundles[0].bytes = 11;
            Check(!tampered.Validate("1.0.0", "Android", "abc123", out problem) && problem.Contains("contentHash"), $"改了字节数、contentHash 对不上时拒绝：{problem}");

            var duplicate = PatchManifestBuild.Create("1.0.0", "Android", "abc123", new[] { Bundle("a.bundle", 10, false), Bundle("a.bundle", 10, false) });
            Check(!duplicate.Validate("1.0.0", "Android", "abc123", out problem) && problem.Contains("more than once"), $"同一个包写两遍时拒绝：{problem}");

            var negative = PatchManifestBuild.Create("1.0.0", "Android", "abc123", new[] { Bundle("a.bundle", -1, false) });
            Check(!negative.Validate("1.0.0", "Android", "abc123", out problem) && problem.Contains("negative"), $"字节数是负数时拒绝：{problem}");

            var wrongCode = PatchManifestBuild.Create("1.0.0", "Android", "abc123", new[] { Bundle("patch_code_a.bundle", 10, true) });
            wrongCode.bundles[0].code = false;
            wrongCode.contentHash = PatchManifest.ComputeContentHash(wrongCode.version, wrongCode.platform, wrongCode.bundles);
            Check(!wrongCode.Validate("1.0.0", "Android", "abc123", out problem) && problem.Contains("code flag"), $"代码标记和包名对不上时拒绝：{problem}");
            Check(PatchManifest.CodeBundlePrefix == (AssetConventions.PatchGroupPrefix + AssetConventions.CodeGroup).ToLowerInvariant() + "_",
                "代码包前缀和 Patch_Code 分组名一致");

            Check(PatchManifest.Parse("{ not json", out problem) == null && problem != null, $"格式坏的清单读不了：{problem}");
            Check(PatchManifest.Parse("", out problem) == null && problem != null, "空清单读不了");
        }

        /// <summary>diff 的来源：新目录的远程包 − 发版存档，按文件名；本地包、没变的包不算，Patch_Code 标成代码。</summary>
        static void DiffCases()
        {
            string folder = WorkFolder + "/remote";
            Directory.CreateDirectory(folder);
            WriteBundle(folder, "common_assets_all_1111.bundle", 100);
            WriteBundle(folder, "ui_assets_all_2222.bundle", 200);
            WriteBundle(folder, "patch_code_assets_all_3333.bundle", 300);
            string catalog = WorkFolder + "/catalog.json";
            File.WriteAllText(catalog,
                "{\"m_InternalIds\":[" +
                "\"http://example.test/common_assets_all_1111.bundle\"," +
                "\"https://cdn.test/sub/ui_assets_all_2222.bundle\"," +
                "\"http://example.test/patch_code_assets_all_3333.bundle\"," +
                "\"{UnityEngine.AddressableAssets.Addressables.RuntimePath}/Windows/code_assets_all.bundle\"]}");

            var (names, problem) = PatchManifestBuild.ReadRemoteBundleNames(catalog);
            Check(names != null && problem == null && names.Count == 3 && !names.Contains("code_assets_all.bundle"),
                $"只算 http(s) 的远程包，本地包不算（{problem ?? names?.Count.ToString()}）");
            var (remote, resolveProblem) = PatchManifestBuild.ResolveBundles(names, folder);
            Check(remote != null && resolveProblem == null && remote.All(b => b.bytes > 0), "远程包都有字节数、按文件名列出");
            Check(remote != null && remote.Single(b => b.code).file == "patch_code_assets_all_3333.bundle", "Patch_Code 的包标成代码，别的不是");

            var release = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ui_assets_all_2222.bundle", "gone.bundle" };
            var changedNames = PatchManifestBuild.SelectNewNames(names, release);
            Check(changedNames.SequenceEqual(new[] { "common_assets_all_1111.bundle", "patch_code_assets_all_3333.bundle" }),
                "diff = 新目录远程包 − 发版存档，按文件名");

            // 没变的包（ui_...）不在这次产物文件夹里也不影响 diff：先做减法，再只给要进清单的包找大小。
            File.Delete(Path.Combine(folder, "ui_assets_all_2222.bundle"));
            var (changed, changedProblem) = PatchManifestBuild.ResolveBundles(changedNames, folder);
            Check(changed != null && changedProblem == null && changed.Count == 2,
                $"没变的包不在产物文件夹里也能算 diff（{changedProblem}）");
            Check(changed.Single(b => b.code).file == "patch_code_assets_all_3333.bundle", "diff 里的代码包还标着代码");

            var full = PatchManifestBuild.Create("1.0.0", "Android", "abc123", Array.Empty<PatchManifest.PatchBundle>());
            Check(full.bundles.Length == 0, "完整构建写空清单");

            var manifest = PatchManifestBuild.Create("1.0.0", "Android", "abc123", changed);
            var problems = PatchManifestBuild.Compare(manifest, changed, "abc123", "1.0.0", "Android");
            Check(problems.Count == 0, $"清单和 diff 一致{(problems.Count > 0 ? "：" + string.Join("；", problems) : "")}");

            var missing = PatchManifestBuild.Create("1.0.0", "Android", "abc123", changed.Skip(1));
            Check(PatchManifestBuild.Compare(missing, changed, "abc123", "1.0.0", "Android").Any(p => p.Contains("漏了")), "清单漏了包时检查报出来");

            var extra = PatchManifestBuild.Create("1.0.0", "Android", "abc123",
                changed.Concat(new[] { Bundle("extra.bundle", 1, false) }));
            Check(PatchManifestBuild.Compare(extra, changed, "abc123", "1.0.0", "Android").Any(p => p.Contains("多写了")), "清单多写了包时检查报出来");

            var wrongSize = PatchManifestBuild.Create("1.0.0", "Android", "abc123", changed);
            wrongSize.bundles[0].bytes += 1;
            wrongSize.contentHash = PatchManifest.ComputeContentHash(wrongSize.version, wrongSize.platform, wrongSize.bundles);
            Check(PatchManifestBuild.Compare(wrongSize, changed, "abc123", "1.0.0", "Android").Any(p => p.Contains("大小不对")), "大小和文件对不上时检查报出来");

            Check(PatchManifestBuild.Compare(manifest, changed, "other", "1.0.0", "Android").Any(p => p.Contains("catalogHash")), "catalogHash 对不上时检查报出来");
        }

        /// <summary>清单先写临时文件再 rename，覆盖第二次也读得回来；没有留下 .tmp。</summary>
        static void WriteAndVerifyCases()
        {
            string folder = WorkFolder + "/write";
            Directory.CreateDirectory(folder);
            string path = PatchManifestBuild.ManifestPathFor(folder);
            var first = PatchManifestBuild.Create("1.0.0", "Android", "abc123", new[] { Bundle("a.bundle", 10, false) });
            var second = PatchManifestBuild.Create("1.0.0", "Android", "abc123", Array.Empty<PatchManifest.PatchBundle>());
            PatchManifestBuild.WriteAtomic(path, first);
            PatchManifestBuild.WriteAtomic(path, second);
            var read = PatchManifest.Parse(File.ReadAllText(path), out string problem);
            Check(File.Exists(path) && !File.Exists(path + ".tmp") && read != null && read.bundles.Length == 0,
                $"清单原子写、覆盖后是最新的一份，没有留下临时文件（{problem}）");
        }

        static void UrlAndPlatformCases()
        {
            Check(PatchManifest.UrlFor("http://127.0.0.1:59338/catalog_0.1.0.hash") == "http://127.0.0.1:59338/patch_manifest.json",
                "清单和 catalog 在同一个文件夹");
            Check(PatchManifest.UrlFor(null) == null && PatchManifest.UrlFor("") == null, "没有远程 catalog 时没有清单地址");
            Check(PatchManifest.PlatformNameFor(RuntimePlatform.WindowsEditor) == "StandaloneWindows64", "编辑器按 Windows 构建平台算");
            Check(PatchManifest.PlatformNameFor(RuntimePlatform.Android) == "Android", "安卓平台名");
            Check(PatchManifest.PlatformNameFor(RuntimePlatform.WebGLPlayer) == "WebGL", "WebGL 平台名");
            Check(PatchManifest.PlatformNameFor(RuntimePlatform.IPhonePlayer) == "iOS", "iOS 平台名");
            Check(PatchManifest.FileName == "patch_manifest.json" && PatchManifest.CurrentSchema == 1, "文件名和 schema 固定");
        }

        /// <summary>项目自己的远程产物文件夹：有清单时和产物比，还没有时提示先做完整构建（不算失败）。</summary>
        static void ProjectCase()
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
            {
                Check(false, "找不到 Addressables 设置");
                return;
            }
            string target = EditorUserBuildSettings.activeBuildTarget.ToString();
            string profile = settings.profileSettings.GetProfileName(settings.activeProfileId);
            // 没有产品 scope 的独立检查按当前平台在线产品解析分发（ProductDefaults，fail-closed）。
            if (!ProductDefaults.TryOnlineDistributionFor(EditorUserBuildSettings.activeBuildTarget,
                    out var distribution, out string distributionProblem))
            {
                Check(false, $"按在线产品解析分发失败：{distributionProblem}");
                return;
            }
            string archive = AddressablesBuild.ArchivePath(target, profile,
                distribution, settings.PlayerBuildVersion);
            string remote = AppUpdateSettings.RemoteBuildFolder(settings);
            string manifest = PatchManifestBuild.ManifestPathFor(remote);
            if (!File.Exists(manifest))
            {
                string catalog = Path.Combine(remote, "catalog_" + settings.PlayerBuildVersion + ".json");
                if (File.Exists(catalog))
                {
                    Check(false, $"远程产物里有 {catalog} 但没有补丁清单 {manifest}（构建漏写了清单）");
                }
                else
                {
                    Debug.Log($"{Tag} SKIP: 项目的远程产物文件夹里还没有补丁清单（{manifest}），先做一次完整构建再点这个检查。");
                }
                return;
            }
            var problems = PatchManifestBuild.Verify(settings, archive, out string summary);
            Check(problems.Count == 0,
                $"项目里的补丁清单和产物一致（{summary}）{(problems.Count > 0 ? "：" + string.Join("；", problems) : "")}");
        }

        static PatchManifest.PatchBundle Bundle(string file, long bytes, bool code) =>
            new PatchManifest.PatchBundle { file = file, bytes = bytes, code = code };

        static void WriteBundle(string folder, string name, int bytes) =>
            File.WriteAllBytes(Path.Combine(folder, name), new byte[bytes]);

        static void Finish()
        {
            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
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
