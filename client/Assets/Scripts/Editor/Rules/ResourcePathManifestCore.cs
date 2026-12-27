using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace JunoFramework.EditorTools
{
    /// <summary>稳定资源路径清单的纯规则核心：schema、规范化哈希、生成和四维漂移校验，不依赖 UnityEditor/Addressables。</summary>
    public static class ResourcePathManifestCore
    {
        public const int SchemaVersion = 1;

        /// <summary>expected 文件本身的 schema；只表示本校验器认识的文件格式，组数/条目数不写死。</summary>
        const int ExpectedSchemaVersion = 3;

        public const string CodeManifest = "EXPD-MANIFEST";
        public const string CodeExpected = "EXPD-EXPECTED";
        public const string CodeKeys = "EXPD-KEYS";
        public const string CodeLabels = "EXPD-LABELS";
        public const string CodeGroup = "EXPD-GROUP";

        /// <summary>一个 Addressables 条目参与组哈希的投影：address、guid 和排序后的 label。</summary>
        public sealed class GroupEntryView
        {
            public string Address;
            public string Guid;
            public List<string> Labels = new List<string>();
        }

        /// <summary>一个分组参与组哈希的 schema 投影：只保留语义字段，不用 raw group asset 字节。</summary>
        public sealed class GroupSchemaView
        {
            public bool HasBundled;
            public bool IncludeInBuild;
            public bool BundleModePackTogether;
            public bool HasContentUpdate;
            public bool StaticContent;
            public bool HasPlayerData;
        }

        /// <summary>live Addressables 的一个分组：排序条目、schema 语义投影和它贡献的 AssetKeys 常量数。</summary>
        public sealed class GroupView
        {
            public string Name;
            public List<GroupEntryView> Entries = new List<GroupEntryView>();
            public GroupSchemaView Schema = new GroupSchemaView();
            public int KeyCount;
        }

        /// <summary>一个内容根和它的注册表/expected 路径。</summary>
        public sealed class ContentRootView
        {
            public string Root;
            public string SourceManifest;
            public string KnownMissing;
            public string Generated;
        }

        /// <summary>live 的 addressables-expected.json；Error 非空表示读不出来。</summary>
        public sealed class ExpectedView
        {
            public string Path;
            public JObject Json;
            public string Error;
            public int SchemaVersion;
            public List<string> Scope = new List<string>();
            public Dictionary<string, int> Entries = new Dictionary<string, int>(StringComparer.Ordinal);
            public Dictionary<string, bool> IncludeInBuild = new Dictionary<string, bool>(StringComparer.Ordinal);
            public Dictionary<string, bool> PackTogether = new Dictionary<string, bool>(StringComparer.Ordinal);
            public int TotalEntries;
            public List<string> Prefixes = new List<string>();
        }

        /// <summary>一个注册表文件（known-missing/generated）：路径、文件哈希、统计（knownMissing 用）和读错误。</summary>
        public sealed class RegistryView
        {
            public string Path;
            public string Sha256;
            public JObject Counts;
            public string Error;
        }

        /// <summary>一次 live 采集的全部输入；生成和校验都只读它。</summary>
        public sealed class LiveSnapshot
        {
            public List<GroupView> Groups = new List<GroupView>();
            public List<ContentRootView> ContentRoots = new List<ContentRootView>();
            public ExpectedView Expected;
            public string AssetKeysPath;
            public string AssetKeysSha256;
            public string AssetLabelsPath;
            public string AssetLabelsSha256;
            public RegistryView KnownMissing;
            public RegistryView Generated;
            public List<string> Problems = new List<string>();
        }

        /// <summary>一条漂移问题：前缀是四维之一，消息带可直接定位的路径/组名。</summary>
        public sealed class ManifestProblem
        {
            public string Code;
            public string Message;

            public override string ToString() => $"{Code}: {Message}";
        }

        // ---- 哈希 ----

        /// <summary>UTF-8 文本的 SHA-256（小写十六进制）。</summary>
        public static string Sha256Text(string text)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(new UTF8Encoding(false).GetBytes(text ?? ""));
                var builder = new StringBuilder(hash.Length * 2);
                foreach (byte value in hash) builder.Append(value.ToString("x2"));
                return builder.ToString();
            }
        }

        /// <summary>文件字节的 SHA-256；文件不存在时返回 null。</summary>
        public static string Sha256File(string path)
        {
            if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) return null;
            using (SHA256 sha = SHA256.Create())
            using (System.IO.FileStream stream = System.IO.File.OpenRead(path))
            {
                byte[] hash = sha.ComputeHash(stream);
                var builder = new StringBuilder(hash.Length * 2);
                foreach (byte value in hash) builder.Append(value.ToString("x2"));
                return builder.ToString();
            }
        }

        /// <summary>规范化 JSON：递归排序对象键和数组元素，紧凑输出；用于哈希，不用于写文件。</summary>
        public static string CanonicalJson(JToken token) =>
            CanonicalToken(token).ToString(Formatting.None);

        /// <summary>规范化 JSON 的 SHA-256。</summary>
        public static string CanonicalHash(JToken token) => Sha256Text(CanonicalJson(token));

        /// <summary>写清单用的 JSON：递归排序对象键、保留数组顺序、缩进输出、LF 换行。</summary>
        public static string ToFileJson(JObject manifest) =>
            SortObjectKeys(manifest).ToString(Formatting.Indented).Replace("\r\n", "\n").Replace("\r", "\n");

        static JToken CanonicalToken(JToken token)
        {
            if (token is JObject obj)
            {
                var result = new JObject();
                foreach (JProperty property in obj.Properties().OrderBy(p => p.Name, StringComparer.Ordinal))
                    result[property.Name] = CanonicalToken(property.Value);
                return result;
            }
            if (token is JArray array)
                return new JArray(array.Select(CanonicalToken)
                    .OrderBy(item => item.ToString(Formatting.None), StringComparer.Ordinal));
            return token?.DeepClone() ?? JValue.CreateNull();
        }

        static JToken SortObjectKeys(JToken token)
        {
            if (token is JObject obj)
            {
                var result = new JObject();
                foreach (JProperty property in obj.Properties().OrderBy(p => p.Name, StringComparer.Ordinal))
                    result[property.Name] = SortObjectKeys(property.Value);
                return result;
            }
            if (token is JArray array)
                return new JArray(array.Select(SortObjectKeys));
            return token?.DeepClone() ?? JValue.CreateNull();
        }

        // ---- expected 规范化投影 ----

        /// <summary>
        /// expected 的规范化投影：只保留断言契约（schemaVersion/assertionScope/moduleClosure/groups/totals），
        /// 排除 generatedAtUtc、codeCommit、recordedBuilds、derivation、source、notes 和 group 的 raw asset 哈希/bundle 计数。
        /// 这样 Addressables 重序列化或补构建证据不会造成假漂移，组/条目/schema 变化仍会改变哈希。
        /// </summary>
        public static JObject ExpectedProjection(JObject expected)
        {
            var root = new JObject
            {
                ["schemaVersion"] = Child(expected, "schemaVersion"),
                ["assertionScope"] = Child(expected, "assertionScope"),
                ["moduleClosure"] = Child(expected, "moduleClosure"),
            };
            var groups = new JObject();
            if (expected?["groups"] is JObject sourceGroups)
            {
                foreach (JProperty property in sourceGroups.Properties().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    JToken group = property.Value;
                    groups[property.Name] = new JObject
                    {
                        ["entries"] = Child(group, "entries"),
                        ["entriesByCategory"] = Child(group, "entriesByCategory"),
                        ["sceneKeys"] = Child(group, "sceneKeys"),
                        ["labels"] = Child(group, "labels"),
                        ["schema"] = new JObject
                        {
                            ["includeInBuild"] = Child(Child(group, "schema"), "includeInBuild"),
                            ["bundleModePackTogether"] = Child(Child(group, "schema"), "bundleModePackTogether"),
                        },
                    };
                }
            }
            root["groups"] = groups;
            root["totals"] = Child(expected, "totals");
            return root;
        }

        /// <summary>expected 的规范化哈希（排除易变字段后的投影）。</summary>
        public static string ExpectedCanonicalSha256(JObject expected) => CanonicalHash(ExpectedProjection(expected));

        static JToken Child(JToken token, string name) => token?[name]?.DeepClone() ?? JValue.CreateNull();

        // ---- 组规范化投影 ----

        /// <summary>
        /// 组哈希投影：组名 + 排序后的条目（address/guid/labels）+ schema 语义字段。
        /// 不包含 raw group asset 字节、schema 资源路径和 bundle 计数，Addressables 重序列化不会变。
        /// </summary>
        public static JObject GroupProjection(GroupView group)
        {
            var entries = new JArray(group.Entries
                .OrderBy(entry => entry.Address ?? "", StringComparer.Ordinal)
                .ThenBy(entry => entry.Guid ?? "", StringComparer.Ordinal)
                .ThenBy(entry => string.Join("\n", entry.Labels ?? new List<string>()), StringComparer.Ordinal)
                .Select(entry => new JObject
                {
                    ["address"] = entry.Address ?? "",
                    ["guid"] = entry.Guid ?? "",
                    ["labels"] = new JArray((entry.Labels ?? new List<string>())
                        .Where(label => !string.IsNullOrEmpty(label))
                        .Distinct(StringComparer.Ordinal)
                        .OrderBy(label => label, StringComparer.Ordinal)),
                }));
            var schema = new JObject
            {
                ["bundledAsset"] = group.Schema != null && group.Schema.HasBundled
                    ? new JObject
                    {
                        ["includeInBuild"] = group.Schema.IncludeInBuild,
                        ["bundleModePackTogether"] = group.Schema.BundleModePackTogether,
                    }
                    : JValue.CreateNull(),
                ["contentUpdate"] = group.Schema != null && group.Schema.HasContentUpdate
                    ? new JObject { ["staticContent"] = group.Schema.StaticContent }
                    : JValue.CreateNull(),
                ["playerData"] = group.Schema != null && group.Schema.HasPlayerData,
            };
            return new JObject
            {
                ["name"] = group.Name ?? "",
                ["entries"] = entries,
                ["schema"] = schema,
            };
        }

        public static string GroupCanonicalSha256(GroupView group) => CanonicalHash(GroupProjection(group));

        /// <summary>从 known-missing 注册表统计条目数、bucket 和 kind；键排序输出。</summary>
        public static JObject RegistryCounts(JObject registry)
        {
            var byBucket = new SortedDictionary<string, int>(StringComparer.Ordinal);
            var byKind = new SortedDictionary<string, int>(StringComparer.Ordinal);
            var entries = registry?["entries"] as JArray ?? new JArray();
            foreach (JToken entry in entries)
            {
                string bucket = (string)entry?["bucket"] ?? "";
                string kind = (string)entry?["kind"] ?? "";
                byBucket[bucket] = byBucket.TryGetValue(bucket, out int bucketCount) ? bucketCount + 1 : 1;
                byKind[kind] = byKind.TryGetValue(kind, out int kindCount) ? kindCount + 1 : 1;
            }
            return new JObject
            {
                ["entries"] = entries.Count,
                ["byBucket"] = SortedObject(byBucket),
                ["byKind"] = SortedObject(byKind),
            };
        }

        static JObject SortedObject(SortedDictionary<string, int> values)
        {
            var result = new JObject();
            foreach (KeyValuePair<string, int> pair in values) result[pair.Key] = pair.Value;
            return result;
        }

        // ---- 生成 ----

        /// <summary>
        /// 生成清单 JSON（schemaVersion 1，无时间戳、无签名）。errors 非空时调用方不应写文件。
        /// 框架-only 副本也生成 groups 段；contentRoots/expected/knownMissing/generated 可以为空。
        /// 清单只能绑定一个内容根；live 有多个内容根时写入 CONTENT-ROOT-MULTI 错误，不按第一个根猜。
        /// </summary>
        public static JObject BuildManifest(LiveSnapshot snapshot, List<string> errors)
        {
            errors = errors ?? new List<string>();
            if (snapshot == null)
            {
                errors.Add("没有 live 快照");
                return null;
            }
            foreach (ManifestProblem problem in ContentRootSelectionProblems(snapshot))
                errors.Add(problem.ToString());
            foreach (string problem in snapshot.Problems ?? new List<string>())
                errors.Add(problem);
            if (snapshot.Expected != null && !string.IsNullOrEmpty(snapshot.Expected.Error))
                errors.Add(snapshot.Expected.Error);
            if (snapshot.KnownMissing != null && !string.IsNullOrEmpty(snapshot.KnownMissing.Error))
                errors.Add(snapshot.KnownMissing.Error);
            if (snapshot.Generated != null && !string.IsNullOrEmpty(snapshot.Generated.Error))
                errors.Add(snapshot.Generated.Error);
            if (string.IsNullOrEmpty(snapshot.AssetKeysSha256))
                errors.Add($"读不到 AssetKeys 常量文件：{snapshot.AssetKeysPath ?? "（没有给路径）"}");
            if (string.IsNullOrEmpty(snapshot.AssetLabelsSha256))
                errors.Add($"读不到 AssetLabels 常量文件：{snapshot.AssetLabelsPath ?? "（没有给路径）"}");

            var root = new JObject { ["schemaVersion"] = SchemaVersion };
            var contentRoots = new JArray();
            foreach (ContentRootView contentRoot in (snapshot.ContentRoots ?? new List<ContentRootView>())
                         .OrderBy(value => value.Root ?? "", StringComparer.Ordinal))
            {
                contentRoots.Add(new JObject
                {
                    ["root"] = contentRoot.Root ?? "",
                    ["sourceManifest"] = contentRoot.SourceManifest ?? "",
                    ["knownMissing"] = contentRoot.KnownMissing ?? "",
                    ["generated"] = contentRoot.Generated ?? "",
                });
            }
            root["contentRoots"] = contentRoots;

            var groups = new JArray();
            foreach (GroupView group in (snapshot.Groups ?? new List<GroupView>())
                         .OrderBy(value => value.Name ?? "", StringComparer.Ordinal))
            {
                groups.Add(new JObject
                {
                    ["name"] = group.Name ?? "",
                    ["entryCount"] = group.Entries?.Count ?? 0,
                    ["keyCount"] = group.KeyCount,
                    ["canonicalGroupSha256"] = GroupCanonicalSha256(group),
                });
            }
            root["groups"] = groups;

            root["expected"] = snapshot.Expected == null || !string.IsNullOrEmpty(snapshot.Expected.Error)
                ? JValue.CreateNull()
                : new JObject
                {
                    ["path"] = snapshot.Expected.Path ?? "",
                    ["canonicalSha256"] = ExpectedCanonicalSha256(snapshot.Expected.Json),
                };
            root["keys"] = new JObject
            {
                ["assetKeysSha256"] = NullIfEmpty(snapshot.AssetKeysSha256),
                ["assetLabelsSha256"] = NullIfEmpty(snapshot.AssetLabelsSha256),
            };
            root["knownMissing"] = RegistryJson(snapshot.KnownMissing);
            root["generated"] = RegistryJson(snapshot.Generated);
            return root;
        }

        static JValue NullIfEmpty(string value) =>
            string.IsNullOrEmpty(value) ? JValue.CreateNull() : new JValue(value);

        static JToken RegistryJson(RegistryView registry)
        {
            if (registry == null) return JValue.CreateNull();
            var json = new JObject
            {
                ["path"] = registry.Path ?? "",
                ["sha256"] = NullIfEmpty(registry.Sha256),
            };
            if (registry.Counts != null) json["counts"] = registry.Counts.DeepClone();
            return json;
        }

        // ---- 校验 ----

        /// <summary>
        /// 内容根选择的显式约束：schemaVersion 1 的清单只有一组 expected/knownMissing/generated 字段，
        /// 只能绑定一个内容根。live 有多个内容根时不按排序后的第一个根猜，返回 CONTENT-ROOT-MULTI 让生成/校验明确失败。
        /// </summary>
        public static List<ManifestProblem> ContentRootSelectionProblems(LiveSnapshot snapshot)
        {
            var problems = new List<ManifestProblem>();
            if (snapshot == null) return problems;
            List<string> roots = (snapshot.ContentRoots ?? new List<ContentRootView>())
                .Where(view => view != null && !string.IsNullOrEmpty(view.Root))
                .Select(view => view.Root)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(root => root, StringComparer.Ordinal)
                .ToList();
            if (roots.Count > 1)
                Add(problems, CodeManifest,
                    $"CONTENT-ROOT-MULTI: live 有 {roots.Count} 个内容根（{string.Join(", ", roots)}）；" +
                    $"schemaVersion {SchemaVersion} 的清单只能绑定一个内容根（expected/knownMissing/generated 是单根字段），" +
                    "请只保留一个内容根，或先升级清单 schemaVersion 并同步文档");
            return problems;
        }

        /// <summary>
        /// 比对清单和 live，返回四维漂移问题。先记录采集问题（例如 Addressables 设置缺失），
        /// 再处理内容根选择；确实没有任何 Addressables 分组且没有采集/选择问题时整段 N/A（返回空）；
        /// 有分组但清单缺失一律 EXPD-MANIFEST 红。
        /// </summary>
        public static List<ManifestProblem> Validate(JObject manifest, LiveSnapshot snapshot)
        {
            var problems = new List<ManifestProblem>();
            if (snapshot == null)
            {
                Add(problems, CodeManifest, "没有 live 快照，无法校验清单");
                return problems;
            }
            List<ManifestProblem> selection = ContentRootSelectionProblems(snapshot);
            problems.AddRange(selection);
            foreach (string problem in snapshot.Problems ?? new List<string>())
                Add(problems, CodeManifest, problem);
            if (selection.Count > 0)
            {
                // 内容根不唯一时 expected/注册表没有可靠来源，停在这里，不拿第一个根的旧清单继续比对。
                return problems;
            }
            if (snapshot.Groups == null || snapshot.Groups.Count == 0)
            {
                // 无任何 Addressables 组：整段 N/A；但上面的采集问题已经先记录，不能被 0 组掩盖。
                return problems;
            }
            if (!string.IsNullOrEmpty(snapshot.KnownMissing?.Error))
                Add(problems, CodeManifest, snapshot.KnownMissing.Error);
            if (!string.IsNullOrEmpty(snapshot.Generated?.Error))
                Add(problems, CodeManifest, snapshot.Generated.Error);
            if (manifest == null)
            {
                Add(problems, CodeManifest,
                    $"稳定资源路径清单缺失（live 有 {snapshot.Groups.Count} 个 Addressables 分组）：先运行生成菜单");
                return problems;
            }
            int? schemaVersion = manifest.Value<int?>("schemaVersion");
            if (schemaVersion != SchemaVersion)
            {
                Add(problems, CodeManifest, $"清单 schemaVersion 是 {schemaVersion?.ToString() ?? "null"}，只认识 {SchemaVersion}");
                return problems;
            }

            ValidateGroups(manifest, snapshot, problems);
            ValidateExpected(manifest, snapshot, problems);
            ValidateKeys(manifest, snapshot, problems);
            ValidateContentRoots(manifest, snapshot, problems);
            ValidateSection(manifest, snapshot, "knownMissing",
                RegistryJson(snapshot.KnownMissing), problems,
                "knownMissing", snapshot.KnownMissing?.Path);
            ValidateSection(manifest, snapshot, "generated",
                RegistryJson(snapshot.Generated), problems,
                "generated", snapshot.Generated?.Path);
            return problems;
        }

        static void ValidateGroups(JObject manifest, LiveSnapshot snapshot, List<ManifestProblem> problems)
        {
            var recorded = new Dictionary<string, JObject>(StringComparer.Ordinal);
            var recordedOrder = new List<string>();
            if (manifest["groups"] is JArray groups)
            {
                foreach (JToken token in groups)
                {
                    string name = (string)token?["name"];
                    if (string.IsNullOrEmpty(name))
                    {
                        Add(problems, CodeManifest, "清单 groups 里有条目没有 name");
                        continue;
                    }
                    if (recorded.ContainsKey(name))
                    {
                        Add(problems, CodeGroup, $"清单里分组 {name} 重复");
                        continue;
                    }
                    recorded[name] = token as JObject;
                    recordedOrder.Add(name);
                }
            }
            else
            {
                Add(problems, CodeManifest, "清单没有 groups 段");
                return;
            }

            var live = snapshot.Groups
                .Where(group => group != null && !string.IsNullOrEmpty(group.Name))
                .GroupBy(group => group.Name, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            foreach (GroupView group in live.Values.OrderBy(value => value.Name, StringComparer.Ordinal))
            {
                if (!recorded.TryGetValue(group.Name, out JObject entry) || entry == null)
                {
                    Add(problems, CodeGroup, $"live 分组 {group.Name} 不在清单里");
                    continue;
                }
                int liveEntries = group.Entries?.Count ?? 0;
                int liveKeys = group.KeyCount;
                string liveHash = GroupCanonicalSha256(group);
                int? entryCount = entry.Value<int?>("entryCount");
                int? keyCount = entry.Value<int?>("keyCount");
                string hash = (string)entry["canonicalGroupSha256"];
                if (entryCount != liveEntries)
                    Add(problems, CodeGroup,
                        $"分组 {group.Name} 的 entryCount {entryCount?.ToString() ?? "null"} ≠ live {liveEntries}");
                if (keyCount != liveKeys)
                    Add(problems, CodeGroup,
                        $"分组 {group.Name} 的 keyCount {keyCount?.ToString() ?? "null"} ≠ live {liveKeys}");
                if (!string.Equals(hash, liveHash, StringComparison.Ordinal))
                    Add(problems, CodeGroup,
                        $"分组 {group.Name} 的 canonicalGroupSha256 {Short(hash)} ≠ live {Short(liveHash)}");
            }
            foreach (string name in recordedOrder.OrderBy(value => value, StringComparer.Ordinal))
            {
                if (!live.ContainsKey(name))
                    Add(problems, CodeGroup, $"清单分组 {name} 在 live Addressables 里不存在");
            }
        }

        static void ValidateExpected(JObject manifest, LiveSnapshot snapshot, List<ManifestProblem> problems)
        {
            JToken recordedSection = Section(manifest, "expected");
            ExpectedView expected = snapshot.Expected;
            if (expected == null)
            {
                if (recordedSection != null)
                    Add(problems, CodeManifest, "清单记录了 expected 段，但 live 没有 addressables-expected.json（内容根已移除？）");
                return;
            }
            if (!string.IsNullOrEmpty(expected.Error))
            {
                Add(problems, CodeExpected, expected.Error);
                return;
            }

            // expected 自身的契约：schemaVersion 3，assertionScope 非空且与 groups 一一对应，
            // totals.entries 等于各组条目之和；组数和条目数不写死，由 expected 自身和 live 推导。
            if (expected.SchemaVersion != ExpectedSchemaVersion)
                Add(problems, CodeExpected,
                    $"expected schemaVersion 是 {expected.SchemaVersion}，本校验器只认识 {ExpectedSchemaVersion}");
            if (expected.Scope.Count == 0)
                Add(problems, CodeExpected, "expected assertionScope 为空，无法推导闭包契约");
            List<string> groupsOutsideScope = expected.Entries.Keys
                .Where(name => !expected.Scope.Contains(name))
                .OrderBy(name => name, StringComparer.Ordinal).ToList();
            if (groupsOutsideScope.Count > 0)
                Add(problems, CodeExpected,
                    $"expected groups 里有 assertionScope 之外的组：{string.Join(", ", groupsOutsideScope)}");
            int expectedSum = expected.Entries.Values.Sum();
            if (expectedSum != expected.TotalEntries)
                Add(problems, CodeExpected,
                    $"expected 各组条目之和 {expectedSum} ≠ totals.entries {expected.TotalEntries}");

            var liveGroups = snapshot.Groups
                .Where(group => group != null && !string.IsNullOrEmpty(group.Name))
                .GroupBy(group => group.Name, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            int liveScopeEntries = 0;
            foreach (string name in expected.Scope.OrderBy(value => value, StringComparer.Ordinal))
            {
                if (!liveGroups.TryGetValue(name, out GroupView live))
                {
                    Add(problems, CodeExpected, $"expected 分组 {name} 在 live Addressables 里不存在");
                    continue;
                }
                liveScopeEntries += live.Entries?.Count ?? 0;
                if (!expected.Entries.TryGetValue(name, out int expectedEntries))
                {
                    Add(problems, CodeExpected, $"expected 分组 {name} 没有 entries 记录");
                    continue;
                }
                if ((live.Entries?.Count ?? 0) != expectedEntries)
                    Add(problems, CodeExpected,
                        $"live 分组 {name} 条目数 {live.Entries?.Count ?? 0} ≠ expected {expectedEntries}");
                if (live.Schema == null || !live.Schema.HasBundled)
                    Add(problems, CodeExpected, $"live 分组 {name} 缺 BundledAssetGroupSchema");
                else
                {
                    if (expected.IncludeInBuild.TryGetValue(name, out bool include) &&
                        live.Schema.IncludeInBuild != include)
                        Add(problems, CodeExpected,
                            $"live 分组 {name} IncludeInBuild {live.Schema.IncludeInBuild} ≠ expected {include}");
                    if (expected.PackTogether.TryGetValue(name, out bool pack) &&
                        live.Schema.BundleModePackTogether != pack)
                        Add(problems, CodeExpected,
                            $"live 分组 {name} BundleMode=PackTogether {live.Schema.BundleModePackTogether} ≠ expected {pack}");
                }
                if (live.Schema == null || !live.Schema.HasContentUpdate || live.Schema.StaticContent)
                    Add(problems, CodeExpected, $"live 分组 {name} 缺 ContentUpdateGroupSchema 或 StaticContent=true");
            }
            if (liveScopeEntries != expected.TotalEntries)
                Add(problems, CodeExpected,
                    $"live assertionScope 条目总数 {liveScopeEntries} ≠ expected totals {expected.TotalEntries}");
            var strays = liveGroups.Keys
                .Where(name => !expected.Scope.Contains(name) &&
                               expected.Prefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)))
                .OrderBy(name => name, StringComparer.Ordinal).ToList();
            if (strays.Count > 0)
                Add(problems, CodeExpected, $"闭包前缀下出现 expected 之外的组：{string.Join(", ", strays)}");

            string liveHash = ExpectedCanonicalSha256(expected.Json);
            if (!(recordedSection is JObject recorded))
            {
                Add(problems, CodeManifest, "清单没有 expected 段，但 live 有 addressables-expected.json");
                return;
            }
            if (!string.Equals((string)recorded["path"], expected.Path, StringComparison.Ordinal))
                Add(problems, CodeManifest,
                    $"清单 expected.path {recorded["path"]} ≠ live {expected.Path}");
            if (!string.Equals((string)recorded["canonicalSha256"], liveHash, StringComparison.Ordinal))
                Add(problems, CodeExpected,
                    $"expected 规范化哈希变了（清单 {Short((string)recorded["canonicalSha256"])} ≠ live {Short(liveHash)}）；重新生成清单");
        }

        static void ValidateKeys(JObject manifest, LiveSnapshot snapshot, List<ManifestProblem> problems)
        {
            JObject keys = manifest["keys"] as JObject;
            if (keys == null)
            {
                Add(problems, CodeManifest, "清单没有 keys 段");
                return;
            }
            if (string.IsNullOrEmpty(snapshot.AssetKeysSha256))
                Add(problems, CodeKeys, $"读不到 AssetKeys 文件：{snapshot.AssetKeysPath ?? "（没有给路径）"}");
            else if (!string.Equals((string)keys["assetKeysSha256"], snapshot.AssetKeysSha256, StringComparison.Ordinal))
                Add(problems, CodeKeys,
                    $"AssetKeys 文件哈希变了（清单 {Short((string)keys["assetKeysSha256"])} ≠ live {Short(snapshot.AssetKeysSha256)}）");
            if (string.IsNullOrEmpty(snapshot.AssetLabelsSha256))
                Add(problems, CodeLabels, $"读不到 AssetLabels 文件：{snapshot.AssetLabelsPath ?? "（没有给路径）"}");
            else if (!string.Equals((string)keys["assetLabelsSha256"], snapshot.AssetLabelsSha256, StringComparison.Ordinal))
                Add(problems, CodeLabels,
                    $"AssetLabels 文件哈希变了（清单 {Short((string)keys["assetLabelsSha256"])} ≠ live {Short(snapshot.AssetLabelsSha256)}）");
        }

        static void ValidateContentRoots(JObject manifest, LiveSnapshot snapshot, List<ManifestProblem> problems)
        {
            var live = new JArray();
            foreach (ContentRootView root in (snapshot.ContentRoots ?? new List<ContentRootView>())
                         .OrderBy(value => value.Root ?? "", StringComparer.Ordinal))
            {
                live.Add(new JObject
                {
                    ["root"] = root.Root ?? "",
                    ["sourceManifest"] = root.SourceManifest ?? "",
                    ["knownMissing"] = root.KnownMissing ?? "",
                    ["generated"] = root.Generated ?? "",
                });
            }
            JToken recorded = Section(manifest, "contentRoots") ?? new JArray();
            if (CanonicalJson(recorded) != CanonicalJson(live))
                Add(problems, CodeManifest,
                    $"contentRoots 和 live 不一致（清单 {DescribeContentRoots(recorded)}；live {DescribeContentRoots(live)}）");
        }

        static string DescribeContentRoots(JToken token)
        {
            if (!(token is JArray array) || array.Count == 0) return "无内容根";
            return string.Join(", ", array.Select(item => (string)item?["root"] ?? "?")
                .OrderBy(value => value, StringComparer.Ordinal));
        }

        static void ValidateSection(JObject manifest, LiveSnapshot snapshot, string name, JToken live,
            List<ManifestProblem> problems, string label, string path)
        {
            JToken recorded = Section(manifest, name);
            // 生成时没有注册表写的是 JSON null；和"没有这一段"按同一种情况比。
            if (live != null && live.Type == JTokenType.Null) live = null;
            if (recorded == null && live == null) return;
            if (recorded == null || live == null)
            {
                Add(problems, CodeManifest,
                    $"{label} 段和 live 不一致（清单 {(recorded == null ? "无" : "有")}，live {(live == null ? "无" : "有")}" +
                    (string.IsNullOrEmpty(path) ? "" : $"；{path}") + "）");
                return;
            }
            if (CanonicalJson(recorded) != CanonicalJson(live))
                Add(problems, CodeManifest, $"{label} 段和 live 不一致（{path ?? "?"}）；文件变了或清单过期");
        }

        static JToken Section(JObject manifest, string name)
        {
            JToken token = manifest?[name];
            return token == null || token.Type == JTokenType.Null ? null : token;
        }

        static string Short(string hash) =>
            string.IsNullOrEmpty(hash) ? "null" : hash.Length <= 16 ? hash : hash.Substring(0, 16) + "…";

        static void Add(List<ManifestProblem> problems, string code, string message) =>
            problems.Add(new ManifestProblem { Code = code, Message = message });
    }
}
