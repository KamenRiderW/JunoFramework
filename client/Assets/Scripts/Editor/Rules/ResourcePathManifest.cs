using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 生成和校验稳定资源路径清单（内容根、分组、key、哈希）；只由显式菜单写，检查只读。
    /// 清单是 ProjectSettings/JunoFrameworkResourcePaths.json（逻辑名 resource-path-manifest），字段包括内容根、
    /// Addressables 组/条目/key 计数、规范化组哈希、expected 哈希、AssetKeys/AssetLabels 哈希、known-missing/generated 路径和哈希。
    /// 生成用 temp+rename；检查不写文件，清单缺失且 live 有分组时按 expected-drift 红，没有分组时 N/A。
    /// </summary>
    public static class ResourcePathManifest
    {
        public const string Tag = "[ResourcePathManifest]";
        public const string ManifestPath = "ProjectSettings/JunoFrameworkResourcePaths.json";

        const string ExpectedFileName = "addressables-expected.json";
        const string KnownMissingFileName = "known-missing.json";
        const string GeneratedFileName = "generated-files.json";

        /// <summary>生成菜单：采集 live 后原子写清单；写失败明确报错，不留半成品。</summary>
        public static void GenerateMenu()
        {
            try
            {
                ResourcePathManifestCore.LiveSnapshot snapshot = Collect();
                var errors = new List<string>();
                JObject manifest = ResourcePathManifestCore.BuildManifest(snapshot, errors);
                if (errors.Count > 0 || manifest == null)
                {
                    Debug.LogError($"{Tag} 没有生成稳定资源路径清单：\n- " + string.Join("\n- ", errors));
                    return;
                }

                string path = ManifestFullPath;
                Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
                string temp = path + ".tmp";
                File.WriteAllText(temp, ResourcePathManifestCore.ToFileJson(manifest) + "\n", new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
                Debug.Log($"{Tag} 已生成稳定资源路径清单：{ManifestPath}（{snapshot.Groups.Count} 个分组，" +
                          $"{snapshot.Groups.Sum(group => group.KeyCount)} 个 key；sha256 {ResourcePathManifestCore.Sha256File(path)}）");
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} 生成稳定资源路径清单失败：{e}");
            }
        }

        /// <summary>检查菜单：读取并校验清单后只打印结论；四维漂移按 EXPD-* 前缀逐条报红，N/A 只表示没有分组且没有采集问题。</summary>
        public static void CheckMenu()
        {
            try
            {
                ResourcePathManifestCore.LiveSnapshot snapshot = Collect();
                List<ResourcePathManifestCore.ManifestProblem> problems = LoadAndValidate(snapshot);
                string expectedText = snapshot.Expected == null
                    ? "expected N/A"
                    : $"expected {snapshot.Expected.Scope.Count} 组 / {snapshot.Expected.TotalEntries} 条";
                string knownMissingText = snapshot.KnownMissing?.Counts == null
                    ? "knownMissing N/A"
                    : $"knownMissing {snapshot.KnownMissing.Counts.Value<int?>("entries")} 条";
                if (problems.Count == 0)
                {
                    string verdict = snapshot.Groups.Count == 0
                        ? "N/A（没有 Addressables 分组）"
                        : $"PASS（{snapshot.Groups.Count} 个分组，{snapshot.Groups.Sum(group => group.KeyCount)} 个 key；" +
                          $"{expectedText}；{knownMissingText}；sha256 {ResourcePathManifestCore.Sha256File(ManifestFullPath)}）";
                    Debug.Log($"{Tag} 稳定资源路径清单：{verdict}");
                    return;
                }
                Debug.LogError($"{Tag} 稳定资源路径清单：FAIL（{problems.Count} 条）\n- " +
                               string.Join("\n- ", problems.Select(problem => problem.ToString())));
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} 检查稳定资源路径清单失败：{e}");
            }
        }

        /// <summary>
        /// 只读读取并校验清单：清单缺失/读不出/JSON 坏都转成 EXPD-MANIFEST 问题，再交给
        /// <see cref="ResourcePathManifestCore.Validate"/>；不生成、不写文件。菜单和 preflight 共用这一条路径。
        /// </summary>
        public static List<ResourcePathManifestCore.ManifestProblem> LoadAndValidate(
            ResourcePathManifestCore.LiveSnapshot snapshot)
        {
            string path = ManifestFullPath;
            JObject manifest = null;
            if (File.Exists(path))
            {
                try
                {
                    manifest = JObject.Parse(File.ReadAllText(path, Encoding.UTF8));
                }
                catch (Exception e)
                {
                    return new List<ResourcePathManifestCore.ManifestProblem>
                    {
                        new ResourcePathManifestCore.ManifestProblem
                        {
                            Code = ResourcePathManifestCore.CodeManifest,
                            Message = $"清单读不出来：{ManifestPath}: {e.Message}",
                        },
                    };
                }
            }
            return ResourcePathManifestCore.Validate(manifest, snapshot);
        }

        /// <summary>采集 live 输入：所有 Addressables 组、内容根、expected、AssetKeys/AssetLabels 和注册表；只读。</summary>
        public static ResourcePathManifestCore.LiveSnapshot Collect()
        {
            var snapshot = new ResourcePathManifestCore.LiveSnapshot();
            AddressableAssetSettings settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
            {
                snapshot.Problems.Add($"ADDRESSABLES-SETTINGS-MISSING: 找不到 Addressables 设置（{ManifestPath} 不能按 0 组冒充）");
            }
            else
            {
                SortedDictionary<string, string> keyOwners = AssetKeysGenerator.CollectKeyOwners(settings);
                var keyCounts = keyOwners.Values
                    .GroupBy(name => name, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
                foreach (AddressableAssetGroup group in settings.groups
                             .Where(value => value != null)
                             .OrderBy(value => value.name, StringComparer.Ordinal))
                {
                    var view = new ResourcePathManifestCore.GroupView
                    {
                        Name = group.name,
                        KeyCount = keyCounts.TryGetValue(group.name, out int count) ? count : 0,
                        Schema = ReadSchema(group),
                    };
                    foreach (AddressableAssetEntry entry in group.entries ??
                                 (ICollection<AddressableAssetEntry>)Array.Empty<AddressableAssetEntry>())
                    {
                        if (entry == null) continue;
                        view.Entries.Add(new ResourcePathManifestCore.GroupEntryView
                        {
                            Address = entry.address ?? "",
                            Guid = entry.guid ?? "",
                            Labels = (entry.labels ?? new HashSet<string>())
                                .Where(label => !string.IsNullOrEmpty(label))
                                .OrderBy(label => label, StringComparer.Ordinal).ToList(),
                        });
                    }
                    snapshot.Groups.Add(view);
                }
            }

            snapshot.AssetKeysPath = AssetKeysGenerator.OutputPath;
            snapshot.AssetKeysSha256 = ResourcePathManifestCore.Sha256File(AssetKeysGenerator.OutputPath);
            snapshot.AssetLabelsPath = AssetKeysGenerator.LabelsOutputPath;
            snapshot.AssetLabelsSha256 = ResourcePathManifestCore.Sha256File(AssetKeysGenerator.LabelsOutputPath);

            var contentRoots = SourceManifests.All
                .OrderBy(manifest => manifest.Root, StringComparer.Ordinal).ToList();
            var contentRootViews = new List<ResourcePathManifestCore.ContentRootView>();
            foreach (SourceManifests.Manifest manifest in contentRoots)
            {
                string root = NormalizePath(manifest.Root).TrimEnd('/');
                contentRootViews.Add(new ResourcePathManifestCore.ContentRootView
                {
                    Root = root,
                    SourceManifest = manifest.Path,
                    KnownMissing = ArtifactPath(root, KnownMissingFileName),
                    Generated = ArtifactPath(root, GeneratedFileName),
                });
            }
            snapshot.ContentRoots.AddRange(contentRootViews);
            // schemaVersion 1 只能绑定一个内容根：多根时不按第一个根读 expected/注册表，交由 Core 明确拒绝。
            if (contentRootViews.Count == 1)
            {
                ResourcePathManifestCore.ContentRootView view = contentRootViews[0];
                string expectedPath = ArtifactPath(view.Root, ExpectedFileName);
                if (File.Exists(FullPath(expectedPath))) snapshot.Expected = ReadExpected(expectedPath);
                if (File.Exists(FullPath(view.KnownMissing)))
                    snapshot.KnownMissing = ReadKnownMissing(view.KnownMissing);
                if (File.Exists(FullPath(view.Generated)))
                    snapshot.Generated = ReadGenerated(view.Generated);
            }
            foreach (string problem in SourceManifests.Problems) snapshot.Problems.Add(problem);
            return snapshot;
        }

        static ResourcePathManifestCore.GroupSchemaView ReadSchema(AddressableAssetGroup group)
        {
            var schema = new ResourcePathManifestCore.GroupSchemaView();
            BundledAssetGroupSchema bundled = group.GetSchema<BundledAssetGroupSchema>();
            if (bundled != null)
            {
                schema.HasBundled = true;
                schema.IncludeInBuild = bundled.IncludeInBuild;
                schema.BundleModePackTogether =
                    bundled.BundleMode == BundledAssetGroupSchema.BundlePackingMode.PackTogether;
            }
            ContentUpdateGroupSchema update = group.GetSchema<ContentUpdateGroupSchema>();
            if (update != null)
            {
                schema.HasContentUpdate = true;
                schema.StaticContent = update.StaticContent;
            }
            schema.HasPlayerData = group.GetSchema<PlayerDataGroupSchema>() != null;
            return schema;
        }

        static ResourcePathManifestCore.ExpectedView ReadExpected(string path)
        {
            var view = new ResourcePathManifestCore.ExpectedView { Path = path };
            try
            {
                JObject json = JObject.Parse(File.ReadAllText(FullPath(path), Encoding.UTF8));
                view.Json = json;
                view.SchemaVersion = json.Value<int?>("schemaVersion") ?? 0;
                var scope = json["assertionScope"] as JArray;
                if (scope == null || scope.Count == 0)
                {
                    view.Error = $"expected assertionScope 为空或缺失：{path}";
                    return view;
                }
                foreach (JToken token in scope)
                {
                    string name = (string)token;
                    if (string.IsNullOrEmpty(name)) view.Error = $"expected assertionScope 有空的组名：{path}";
                    else if (!view.Scope.Contains(name)) view.Scope.Add(name);
                    else view.Error = $"expected assertionScope 组名重复：{name}";
                }
                var groups = json["groups"] as JObject;
                foreach (string name in view.Scope)
                {
                    if (!(groups?[name] is JObject group))
                    {
                        view.Error = $"expected groups 缺少组 {name}：{path}";
                        view.Entries[name] = 0;
                        continue;
                    }
                    view.Entries[name] = group.Value<int?>("entries") ?? 0;
                    var schema = group["schema"] as JObject;
                    view.IncludeInBuild[name] = schema?.Value<bool?>("includeInBuild") ?? false;
                    view.PackTogether[name] = schema?.Value<bool?>("bundleModePackTogether") ?? false;
                }
                view.TotalEntries = json["totals"]?.Value<int?>("entries") ?? 0;
                var module = json["moduleClosure"] as JObject;
                foreach (JToken prefix in module?["closureGroupPrefixes"] as JArray ?? new JArray())
                {
                    string value = (string)prefix;
                    if (!string.IsNullOrEmpty(value)) view.Prefixes.Add(value);
                }
            }
            catch (Exception e)
            {
                view.Error = $"expected 读不出来：{path}: {e.Message}";
            }
            return view;
        }

        static ResourcePathManifestCore.RegistryView ReadKnownMissing(string path)
        {
            var view = new ResourcePathManifestCore.RegistryView
            {
                Path = path,
                Sha256 = ResourcePathManifestCore.Sha256File(FullPath(path)),
            };
            try
            {
                view.Counts = ResourcePathManifestCore.RegistryCounts(
                    JObject.Parse(File.ReadAllText(FullPath(path), Encoding.UTF8)));
            }
            catch (Exception e)
            {
                view.Error = $"known-missing 读不出来：{path}: {e.Message}";
            }
            return view;
        }

        static ResourcePathManifestCore.RegistryView ReadGenerated(string path) => new ResourcePathManifestCore.RegistryView
        {
            Path = path,
            Sha256 = ResourcePathManifestCore.Sha256File(FullPath(path)),
        };

        /// <summary>清单的绝对路径（生成/校验和证据用）。</summary>
        public static string ManifestFullPath => FullPath(ManifestPath);

        static string ArtifactPath(string root, string name) =>
            NormalizePath(Path.Combine("ArtSource", Path.GetFileName(root), name));

        static string FullPath(string projectRelative) =>
            Path.GetFullPath(Path.Combine(Application.dataPath, "..", projectRelative));

        static string NormalizePath(string path) =>
            string.IsNullOrEmpty(path) ? "" : path.Replace('\\', '/');
    }
}
