using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using JunoFramework.Core.Assets;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
using UnityEngine;
using UnityEngine.ResourceManagement.ResourceProviders;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// SIGN-PROVIDER 构建检查正反例（不注册到工具面板/smoke）：built catalog 断言 + 分组/模板接线。
    /// - 合成 location：远程必须 verified、本地默认/verified pass-through、未知/TEMP provider 必须失败；
    ///   远程 URL 路径里含 `/StreamingAssets/` 仍按远程，只有本构建 StreamingAssets 根下的路径才是内置；
    /// - 真实 built catalog（`JUNOFRAMEWORK_PROVIDER_CATALOG` 或远程构建产物目录里最新的
    ///   catalog_*.json）：原样通过；把一条远程 location 反向注入默认 provider 后必须失败；
    /// - 项目当前状态：Remote 模板/远程组 = VerifiedAssetBundleProvider 且 ForceUniqueProvider=false，本地模板/组 = 默认 provider。
    /// 证据日志写 TestOutput/verified-provider-cache/provider-check-test.log。
    /// </summary>
    public static class ContentSigningProviderCheckTest
    {
        const string Tag = "[ContentSigningProviderCheckTest]";
        const string EvidenceFolder = "TestOutput/verified-provider-cache";

        static readonly List<string> Lines = new List<string>();
        static int _pass;
        static int _fail;

        public static string Run()
        {
            Lines.Clear();
            _pass = 0;
            _fail = 0;
            try
            {
                SyntheticLocations();
                ProjectFixtureWiring();
                BuiltCatalogSnapshot();
            }
            catch (Exception e)
            {
                Check(false, "测试本身抛异常：" + e);
            }
            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            Lines.Add(summary);
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
            try
            {
                Directory.CreateDirectory(EvidenceFolder);
                File.WriteAllText(Path.Combine(EvidenceFolder, "provider-check-test.log"), string.Join("\n", Lines) + "\n",
                    new UTF8Encoding(false));
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: writing the evidence log failed: {e.Message}");
            }
            return summary;
        }

        static void SyntheticLocations()
        {
            Lines.Add($"{Tag} -- SyntheticLocations");
            string verified = typeof(VerifiedAssetBundleProvider).FullName;
            string def = typeof(AssetBundleProvider).FullName;
            string remote = "https://cdn.example/bundle_a.bundle";
            string local = VerifiedContentRuntime.RuntimePathToken + "\\StandaloneWindows64\\code_assets_all.bundle";
            // 远程 URL 的路径里带 /StreamingAssets/ 不是“内置”的证据：只有本构建的 StreamingAssets 根才算。
            string evilRemote = "https://host/whatever/StreamingAssets/evil.bundle";
            string builtinExpanded = Application.streamingAssetsPath + "/aa/StandaloneWindows64/builtin.bundle";

            var good = new List<ContentSigningBuild.ProviderLocation>
            {
                new ContentSigningBuild.ProviderLocation(remote, verified),
                new ContentSigningBuild.ProviderLocation(local, def),
            };
            Check(ContentSigningBuild.CheckProviderSnapshot(good, out string goodProblem),
                "远程=verified、本地=默认 provider：通过" + (goodProblem != null ? "：" + goodProblem : ""));

            var passThrough = new List<ContentSigningBuild.ProviderLocation>
            {
                new ContentSigningBuild.ProviderLocation(remote, verified),
                new ContentSigningBuild.ProviderLocation(local, verified),
            };
            Check(ContentSigningBuild.CheckProviderSnapshot(passThrough, out _), "本地 location 用 verified provider 的 pass-through：通过");

            var builtinStreamingAssets = new List<ContentSigningBuild.ProviderLocation>
            {
                new ContentSigningBuild.ProviderLocation(remote, verified),
                new ContentSigningBuild.ProviderLocation(local, def),
                new ContentSigningBuild.ProviderLocation(builtinExpanded, def),
            };
            Check(ContentSigningBuild.CheckProviderSnapshot(builtinStreamingAssets, out string builtinProblem),
                "本构建 StreamingAssets 展开路径=默认 provider：内置 pass-through 通过" +
                (builtinProblem != null ? "：" + builtinProblem : ""));

            var evilRemoteDefault = new List<ContentSigningBuild.ProviderLocation>
            {
                new ContentSigningBuild.ProviderLocation(remote, verified),
                new ContentSigningBuild.ProviderLocation(evilRemote, def),
                new ContentSigningBuild.ProviderLocation(local, def),
            };
            Check(!ContentSigningBuild.CheckProviderSnapshot(evilRemoteDefault, out string evilDefaultProblem)
                  && evilDefaultProblem.Contains("远程 bundle 的 provider"),
                "远程 URL 含 /StreamingAssets/ + 默认 provider：必须按远程失败");

            var evilRemoteVerified = new List<ContentSigningBuild.ProviderLocation>
            {
                new ContentSigningBuild.ProviderLocation(remote, verified),
                new ContentSigningBuild.ProviderLocation(evilRemote, verified),
                new ContentSigningBuild.ProviderLocation(local, def),
            };
            Check(ContentSigningBuild.CheckProviderSnapshot(evilRemoteVerified, out string evilVerifiedProblem),
                "远程 URL 含 /StreamingAssets/ + verified provider：按远程通过" +
                (evilVerifiedProblem != null ? "：" + evilVerifiedProblem : ""));

            var injected = new List<ContentSigningBuild.ProviderLocation>
            {
                new ContentSigningBuild.ProviderLocation(remote, def),
                new ContentSigningBuild.ProviderLocation(local, def),
            };
            Check(!ContentSigningBuild.CheckProviderSnapshot(injected, out string injectedProblem)
                  && injectedProblem.Contains("远程 bundle 的 provider"),
                "反向注入：远程 location 用默认 provider 必须失败");

            var temp = new List<ContentSigningBuild.ProviderLocation>
            {
                new ContentSigningBuild.ProviderLocation(remote, "JunoFramework.Core.Assets.P0PatchBundleProvider"),
                new ContentSigningBuild.ProviderLocation(local, def),
            };
            Check(!ContentSigningBuild.CheckProviderSnapshot(temp, out string tempProblem)
                  && tempProblem.Contains("TEMP provider"), "P0-11 的 TEMP provider 必须失败（生产实现替换）");

            var unknown = new List<ContentSigningBuild.ProviderLocation>
            {
                new ContentSigningBuild.ProviderLocation("ftp://example/b.bundle", verified),
                new ContentSigningBuild.ProviderLocation(local, def),
            };
            Check(!ContentSigningBuild.CheckProviderSnapshot(unknown, out string unknownProblem)
                  && unknownProblem.Contains("无法判断"), "未知 location：fail closed");

            var noLocal = new List<ContentSigningBuild.ProviderLocation>
            {
                new ContentSigningBuild.ProviderLocation(remote, verified),
            };
            Check(!ContentSigningBuild.CheckProviderSnapshot(noLocal, out string noLocalProblem)
                  && noLocalProblem.Contains("没有安装包内 bundle"), "catalog 没有安装包内 bundle：SIGN-CATALOG 失败");
        }

        static void ProjectFixtureWiring()
        {
            Lines.Add($"{Tag} -- ProjectFixtureWiring");
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
            {
                Check(false, "找不到 Addressables 设置");
                return;
            }
            var groups = settings.groups.Where(g => g != null && g.GetSchema<BundledAssetGroupSchema>() != null).ToList();
            int remoteGroups = 0, localGroups = 0;
            var wrong = new List<string>();
            foreach (var group in groups)
            {
                bool local = AssetConventions.IsLocalGroup(group.Name);
                var schema = group.GetSchema<BundledAssetGroupSchema>();
                Type expected = RemoteContentSetup.ExpectedProviderType(local);
                if (schema.AssetBundleProviderType.Value != expected)
                    wrong.Add($"{group.Name}: provider={schema.AssetBundleProviderType.Value?.Name ?? "null"} expected={expected.Name}");
                if (schema.ForceUniqueProvider) wrong.Add($"{group.Name}: ForceUniqueProvider=true");
                if (local) localGroups++; else remoteGroups++;
            }
            Check(wrong.Count == 0 && remoteGroups > 0 && localGroups > 0,
                $"分组接线：远程 {remoteGroups} 组=verified、本地 {localGroups} 组=默认，ForceUniqueProvider=false" +
                (wrong.Count > 0 ? "；问题：" + string.Join("；", wrong) : ""));

            var remoteTemplate = settings.GroupTemplateObjects.OfType<AddressableAssetGroupTemplate>()
                .FirstOrDefault(t => t != null && t.Name == AssetConventions.RemoteTemplate);
            var localTemplate = settings.GroupTemplateObjects.OfType<AddressableAssetGroupTemplate>()
                .FirstOrDefault(t => t != null && t.Name == AssetConventions.LocalTemplate);
            var remoteSchema = remoteTemplate?.GetSchemaByType(typeof(BundledAssetGroupSchema)) as BundledAssetGroupSchema;
            var localSchema = localTemplate?.GetSchemaByType(typeof(BundledAssetGroupSchema)) as BundledAssetGroupSchema;
            Check(remoteSchema != null && remoteSchema.AssetBundleProviderType.Value == typeof(VerifiedAssetBundleProvider)
                  && !remoteSchema.ForceUniqueProvider,
                "Remote 模板：VerifiedAssetBundleProvider、ForceUniqueProvider=false（Patch_* 从这里继承）");
            Check(localSchema != null && localSchema.AssetBundleProviderType.Value == typeof(AssetBundleProvider)
                  && !localSchema.ForceUniqueProvider, "Local 模板：默认 AssetBundleProvider（pass-through）");
            Check(settings.DisableCatalogUpdateOnStartup, "SIGN-CATALOG：DisableCatalogUpdateOnStartup=true");
        }

        static void BuiltCatalogSnapshot()
        {
            Lines.Add($"{Tag} -- BuiltCatalogSnapshot");
            string path = Environment.GetEnvironmentVariable("JUNOFRAMEWORK_PROVIDER_CATALOG");
            if (string.IsNullOrEmpty(path))
                path = FindLatestCatalog();
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                Lines.Add($"{Tag} SKIP: no built catalog found; build content first or set JUNOFRAMEWORK_PROVIDER_CATALOG.");
                return;
            }
            Lines.Add($"{Tag} INFO: built catalog {path}");
            if (!ContentSigningBuild.TryReadProviderSnapshot(path, out List<ContentSigningBuild.ProviderLocation> locations,
                    out string readProblem))
            {
                Check(false, "读取 built catalog：" + readProblem);
                return;
            }
            var summary = ContentSigningBuild.Summarize(locations);
            Lines.Add($"{Tag} INFO: remote={summary.Remote} (verified {summary.RemoteVerified}), local={summary.Local} " +
                      $"(default {summary.LocalDefault}, verified pass-through {summary.LocalVerified}), unknown={summary.Unknown}, " +
                      $"providers=[{string.Join(", ", summary.ProviderIds)}]");
            Check(ContentSigningBuild.CheckProviderSnapshot(locations, out string problem),
                "真实 built catalog：SIGN-PROVIDER/SIGN-CATALOG 通过" + (problem != null ? "：" + problem : ""));

            int firstRemote = locations.FindIndex(location =>
                VerifiedContentRuntime.ClassifyLocation(location.InternalId, location.InternalId) == VerifiedLocationKind.Remote);
            if (firstRemote >= 0)
            {
                var injected = new List<ContentSigningBuild.ProviderLocation>(locations);
                injected[firstRemote] = new ContentSigningBuild.ProviderLocation(injected[firstRemote].InternalId,
                    typeof(AssetBundleProvider).FullName);
                Check(!ContentSigningBuild.CheckProviderSnapshot(injected, out string injectedProblem)
                      && injectedProblem.Contains("远程 bundle 的 provider"),
                    $"反向注入真实 catalog 的一条远程 location → SIGN-PROVIDER 失败（{injected[firstRemote].InternalId}）");
            }
            else
            {
                Lines.Add($"{Tag} INFO: this catalog has no remote bundle locations (Standalone build); injection case covered by synthetic locations.");
            }
        }

        static string FindLatestCatalog()
        {
            string productionRoot = AssetConventions.ProductionRemoteBuildPath.Replace("[BuildTarget]", "").TrimEnd('/');
            string remoteParent = Path.GetDirectoryName(productionRoot) ?? productionRoot;
            var roots = new List<string> { productionRoot, Path.Combine(remoteParent, "Release").Replace('\\', '/') };
            var files = new List<string>();
            foreach (string root in roots)
            {
                string full = BuildPaths.Resolve(root);
                if (Directory.Exists(full)) files.AddRange(Directory.GetFiles(full, "catalog_*.json", SearchOption.AllDirectories));
            }
            return files.OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        }

        static void Check(bool ok, string message)
        {
            Lines.Add((ok ? "PASS " : "FAIL ") + message);
            if (ok) _pass++;
            else _fail++;
        }
    }
}
