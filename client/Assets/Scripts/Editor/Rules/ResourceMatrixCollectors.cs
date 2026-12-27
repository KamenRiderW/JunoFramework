using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 资源完备矩阵的采集边界。把原始事实（Addressables 分组/条目、内容根的 import-list/generated 文本、
    /// 文本文件里的 GUID 引用、expected 文本、默认材质扫描结果）映射成 <see cref="MatrixInput"/>。
    /// 生产扫描器只负责从 Unity/文件系统读出原始事实，分类和映射只在这里做；测试注入合成原始数据，
    /// 走的是和生产的同一条映射，不用手工构造 <see cref="MatrixInput"/> 里的分类结果。
    /// </summary>
    public static class ResourceMatrixCollectors
    {
        static readonly Regex GuidRegex = new Regex(@"guid:\s*([0-9a-fA-F]{32})", RegexOptions.Compiled);
        static readonly Regex IncludedCountRegex = new Regex(@"files:\s*(\d+)\s+included", RegexOptions.Compiled);

        /// <summary>generated-files.json 允许的生成类型；未登记的类型会让内容根报 GENERATED-KIND。</summary>
        public static readonly HashSet<string> GeneratedKinds = new HashSet<string>(StringComparer.Ordinal)
        {
            "allowed-extra", "authored", "converted", "generated",
        };

        /// <summary>一个 Addressables 分组的原始事实：名字、真实条目数、schema 是否存在。</summary>
        public sealed class RawAddressablesGroup
        {
            public string Name;
            public int EntryCount;
            public bool HasBundledSchema;
            public bool HasContentUpdateSchema;
        }

        /// <summary>一个 Addressables 条目的原始事实；是否可解析由 assetExists 回调判断。</summary>
        public sealed class RawAddressablesEntry
        {
            public string Group;
            public string Guid;
            public string Address;
            public string AssetPath;
            public List<string> Labels = new List<string>();
        }

        /// <summary>一次 Addressables 采集的原始事实。</summary>
        public sealed class RawAddressables
        {
            public List<RawAddressablesGroup> Groups = new List<RawAddressablesGroup>();
            public List<RawAddressablesEntry> Entries = new List<RawAddressablesEntry>();
            public List<string> Labels = new List<string>();
            public List<string> Problems = new List<string>();
        }

        /// <summary>一个内容根的原始事实：目录里的相对路径、import-list/generated 文本（null 表示文件缺失）。</summary>
        public sealed class RawContentRoot
        {
            public string Root;
            public bool Present;
            public List<string> Files = new List<string>();
            public string ImportListPath;
            public string ImportListText;
            public string GeneratedPath;
            public string GeneratedText;
            public List<string> Problems = new List<string>();
        }

        /// <summary>内容根映射的声明计数（生产扫描器用来累加覆盖分母）。</summary>
        public sealed class ContentRootMap
        {
            public int Files;
            public int Include;
            public int Generated;
        }

        /// <summary>一个被扫描的文本文件的相对路径和原文；GUID 引用从原文里提取。</summary>
        public sealed class RawTextFile
        {
            public string RelativePath;
            public string Text;
        }

        /// <summary>一个 expected 文件：Exists=false 表示缺失；Error 非空表示存在但读不出。</summary>
        public sealed class RawExpectedFile
        {
            public string Path;
            public bool Exists;
            public string Text;
            public string Error;
        }

        // ---- Addressables ----

        /// <summary>
        /// 把 Addressables 原始条目映射成组/条目输入：伪条目和 Test/BuiltIn/生成文件由核心继续分类，
        /// 这里只负责“路径在工程里是否存在”这一层事实。
        /// </summary>
        public static void ApplyAddressables(RawAddressables raw, Func<string, bool> assetExists, MatrixInput input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            raw ??= new RawAddressables();
            foreach (string problem in raw.Problems ?? new List<string>())
                if (!string.IsNullOrEmpty(problem)) input.Problems.Add(problem);

            int rawDeclared = 0;
            int emptyDeclared = 0;
            int testDeclared = 0;
            foreach (RawAddressablesGroup group in (raw.Groups ?? new List<RawAddressablesGroup>())
                         .Where(value => value != null)
                         .OrderBy(value => value.Name, StringComparer.Ordinal))
            {
                string name = group.Name ?? "";
                bool test = name == AssetConventions.TestGroup;
                rawDeclared += group.EntryCount;
                if (group.EntryCount == 0) emptyDeclared++;
                if (test) testDeclared += group.EntryCount;
                input.Groups.Add(new MatrixGroupInput
                {
                    Name = name,
                    EntryCount = group.EntryCount,
                    IsBuiltIn = name == AssetConventions.BuiltInGroup,
                    IsTest = test,
                    HasBundledSchema = group.HasBundledSchema,
                    HasContentUpdateSchema = group.HasContentUpdateSchema,
                });
            }

            foreach (RawAddressablesEntry entry in (raw.Entries ?? new List<RawAddressablesEntry>())
                         .Where(value => value != null)
                         .OrderBy(value => value.Group, StringComparer.Ordinal)
                         .ThenBy(value => value.Address, StringComparer.Ordinal)
                         .ThenBy(value => value.Guid, StringComparer.Ordinal))
            {
                string group = entry.Group ?? "";
                string guid = entry.Guid ?? "";
                string address = entry.Address ?? "";
                string assetPath = entry.AssetPath ?? "";
                bool builtIn = IsBuiltInGroup(input, group);
                bool pseudo = guid == "EditorSceneList" || guid == "Resources" ||
                              (builtIn && (address == "EditorSceneList" || address == "Resources"));
                bool resolves = pseudo || (!string.IsNullOrEmpty(assetPath) && assetExists != null && assetExists(assetPath));
                input.Entries.Add(new MatrixEntryInput
                {
                    Group = group,
                    Guid = guid,
                    Address = address,
                    AssetPath = assetPath,
                    Resolves = resolves,
                    IsPseudo = pseudo,
                    Labels = (entry.Labels ?? new List<string>())
                        .Where(label => !string.IsNullOrEmpty(label))
                        .OrderBy(label => label, StringComparer.Ordinal).ToList(),
                });
            }

            input.Labels = (raw.Labels ?? new List<string>())
                .Where(label => !string.IsNullOrEmpty(label))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(label => label, StringComparer.Ordinal).ToList();
            input.Coverage.Groups = raw.Groups?.Count ?? 0;
            input.Coverage.RawEntries = rawDeclared;
            input.Coverage.AssetEntries = input.Entries.Count(entry => !entry.IsPseudo);
            input.Coverage.PseudoEntries = input.Entries.Count(entry => entry.IsPseudo);
            input.Coverage.EmptyGroups = emptyDeclared;
            input.Coverage.TestEntries = testDeclared;
        }

        static bool IsBuiltInGroup(MatrixInput input, string group) =>
            input.Groups.Any(value => value.Name == group && value.IsBuiltIn) ||
            group == AssetConventions.BuiltInGroup;

        // ---- 内容根 ----

        /// <summary>
        /// 把内容根的原始文件清单和 import-list/generated 原文映射成文件输入：登记、import-excluded、
        /// 生成类型和缺失登记都按同一套规则解释；目录不存在时明确写 CONTENT-ROOT-MISSING。
        /// </summary>
        public static ContentRootMap ApplyContentRoot(RawContentRoot raw, MatrixInput input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            var map = new ContentRootMap();
            if (raw == null) return map;

            string root = raw.Root ?? "";
            var content = new MatrixContentRootInput { Root = root, Present = raw.Present };
            content.Problems.AddRange((raw.Problems ?? new List<string>()).Where(problem => !string.IsNullOrEmpty(problem)));
            input.ContentRoots.Add(content);
            if (!raw.Present)
            {
                input.Problems.Add($"CONTENT-ROOT-MISSING: {root}");
                return map;
            }

            var includePaths = new HashSet<string>(StringComparer.Ordinal);
            var excludedPaths = new HashSet<string>(StringComparer.Ordinal);
            var generatedKinds = new Dictionary<string, string>(StringComparer.Ordinal);
            ParseImportList(raw.ImportListPath ?? root + "/import-list.md", raw.ImportListText,
                includePaths, excludedPaths, content.Problems);
            ParseGenerated(raw.GeneratedPath ?? root + "/generated-files.json", raw.GeneratedText, root,
                generatedKinds, content.Problems);

            var present = new HashSet<string>(StringComparer.Ordinal);
            foreach (string relativeValue in (raw.Files ?? new List<string>())
                         .Where(value => !string.IsNullOrEmpty(value))
                         .Select(NormalizeRelative)
                         .Where(value => value.Length > 0 && !value.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                         .Distinct(StringComparer.Ordinal)
                         .OrderBy(value => value, StringComparer.Ordinal))
            {
                present.Add(relativeValue);
                generatedKinds.TryGetValue(relativeValue, out string generatedKind);
                content.Files.Add(new MatrixContentFileInput
                {
                    Root = root,
                    Path = root + "/" + relativeValue,
                    RelativePath = relativeValue,
                    InImportList = includePaths.Contains(relativeValue),
                    ImportExcluded = !includePaths.Contains(relativeValue) && excludedPaths.Contains(relativeValue),
                    GeneratedKind = generatedKind,
                });
            }
            foreach (string registered in includePaths.Concat(generatedKinds.Keys)
                         .Where(path => !present.Contains(path))
                         .OrderBy(path => path, StringComparer.Ordinal))
            {
                content.MissingRegistered.Add($"{root}/{registered}");
            }

            map.Files = includePaths.Union(generatedKinds.Keys, StringComparer.Ordinal).Count();
            map.Include = includePaths.Count;
            map.Generated = generatedKinds.Count;
            return map;
        }

        /// <summary>
        /// 解析 import-list 文本：include=no 且有 dest_path 的文件进 excluded；include=yes 进 included；
        /// 头部 included 数和表里行数不一致、缺 dest_path、重复登记都写成问题。
        /// </summary>
        public static void ParseImportList(string path, string text, HashSet<string> included,
            HashSet<string> excluded, List<string> problems)
        {
            if (text == null) return;
            int? declared = null;
            foreach (string line in text.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n'))
            {
                var match = IncludedCountRegex.Match(line);
                if (match.Success) declared = int.Parse(match.Groups[1].Value);
                if (!line.StartsWith("|", StringComparison.Ordinal)) continue;
                var columns = line.Split('|');
                if (columns.Length < 11) continue;
                string source = columns[1].Trim();
                if (source.Length == 0 || source == "source_path" ||
                    source.StartsWith("---", StringComparison.Ordinal)) continue;
                string include = columns[6].Trim();
                string destination = columns[9].Trim().Replace('\\', '/').TrimStart('/');
                if (include == "no")
                {
                    // include=no 的文件如果仍出现在内容根里，主状态是 excluded/import-excluded。
                    if (destination.Length > 0) excluded.Add(destination);
                    continue;
                }
                if (include != "yes") continue;
                if (destination.Length == 0)
                {
                    problems.Add($"IMPORT-LIST-DEST: {source} 是 include=yes 但没有 dest_path");
                    continue;
                }
                if (!included.Add(destination))
                    problems.Add($"IMPORT-LIST-DUPLICATE: {destination}");
            }
            if (declared.HasValue && declared.Value != included.Count)
                problems.Add($"IMPORT-LIST-COUNT: 头部声明 {declared.Value} 个 included，表里 {included.Count} 个");
        }

        /// <summary>解析 generated-files.json 文本：contentRoot 必须等于当前根、kind 必须在白名单、路径不能重复。</summary>
        public static void ParseGenerated(string path, string text, string root,
            Dictionary<string, string> generated, List<string> problems)
        {
            if (text == null) return;
            try
            {
                var json = Newtonsoft.Json.Linq.JObject.Parse(text);
                string declaredRoot = (string)json["contentRoot"];
                if (!string.IsNullOrEmpty(declaredRoot) &&
                    !string.Equals((declaredRoot ?? "").Replace('\\', '/').TrimEnd('/'), root, StringComparison.Ordinal))
                {
                    problems.Add($"GENERATED-ROOT: {path} 的 contentRoot 是 {declaredRoot}，不等于 {root}");
                }
                foreach (var entry in json["entries"] as Newtonsoft.Json.Linq.JArray ??
                                         new Newtonsoft.Json.Linq.JArray())
                {
                    string relative = ((string)entry["path"] ?? "")
                        .Replace('\\', '/').TrimStart('/');
                    string kind = (string)entry["kind"] ?? "";
                    if (relative.Length == 0)
                    {
                        problems.Add($"GENERATED-PATH: {path} 有一条没有 path");
                        continue;
                    }
                    if (!GeneratedKinds.Contains(kind))
                        problems.Add($"GENERATED-KIND: {relative} 的 kind '{kind}' 不认识");
                    if (generated.ContainsKey(relative))
                        problems.Add($"GENERATED-DUPLICATE: {relative}");
                    else generated[relative] = kind;
                }
            }
            catch (Exception e)
            {
                problems.Add($"GENERATED-READ: {path}: {e.Message}");
            }
        }

        static string NormalizeRelative(string value) =>
            (value ?? "").Replace('\\', '/').TrimStart('/').TrimEnd('/');

        // ---- 未解析 GUID ----

        /// <summary>
        /// 从原始文本文件里提取 GUID 引用，并用 resolveGuid 判断能否解析到工程路径。
        /// 解析不到（或解析到 Library/Resources 的内置伪 GUID）的进入未解析集合，交给注册表分类。
        /// </summary>
        public static void ApplyUnresolved(IReadOnlyList<RawTextFile> files, Func<string, string> resolveGuid,
            MatrixInput input, IReadOnlyList<string> readProblems = null)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            foreach (string problem in readProblems ?? Array.Empty<string>())
                if (!string.IsNullOrEmpty(problem)) input.Problems.Add(problem);

            var occurrences = new Dictionary<string, Occurrence>(StringComparer.Ordinal);
            var ordered = (files ?? Array.Empty<RawTextFile>())
                .Where(file => file != null)
                .OrderBy(file => file.RelativePath, StringComparer.Ordinal)
                .ToList();
            foreach (RawTextFile file in ordered)
            {
                string relative = file.RelativePath ?? "";
                string text = (file.Text ?? "").Replace("\r\n", "\n").Replace("\r", "\n");
                foreach (string line in text.Split('\n'))
                {
                    var matches = GuidRegex.Matches(line);
                    if (matches.Count == 0) continue;
                    bool script = line.IndexOf("m_Script", StringComparison.Ordinal) >= 0;
                    foreach (Match match in matches)
                    {
                        string guid = match.Groups[1].Value.ToLowerInvariant();
                        if (!occurrences.TryGetValue(guid, out Occurrence occurrence))
                        {
                            occurrence = new Occurrence();
                            occurrences[guid] = occurrence;
                        }
                        if (script) occurrence.Script = true;
                        else occurrence.Asset = true;
                        occurrence.Files.Add(relative);
                    }
                }
            }

            foreach (var pair in occurrences.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                string resolvedPath = resolveGuid?.Invoke(pair.Key) ?? "";
                if (IsProjectPath(resolvedPath)) continue;
                input.Unresolved.Add(new MatrixUnresolvedInput
                {
                    Guid = pair.Key,
                    ScriptContext = pair.Value.Script,
                    AssetContext = pair.Value.Asset,
                    ReferencedBy = pair.Value.Files.OrderBy(file => file, StringComparer.Ordinal).ToList(),
                });
            }
            input.Meta.TextFiles = ordered.Count;
            input.Meta.ReferencedGuids = occurrences.Count;
            input.Coverage.UnresolvedGuids = input.Unresolved.Count;
        }

        /// <summary>GUID 解析到的路径是否真的是工程里的资产（内置伪 GUID 解析到 Library/Resources 不算）。</summary>
        public static bool IsProjectPath(string path) =>
            !string.IsNullOrEmpty(path) &&
            (path.StartsWith("Assets/", StringComparison.Ordinal) ||
             path.StartsWith("Packages/", StringComparison.Ordinal));

        sealed class Occurrence
        {
            public bool Script;
            public bool Asset;
            public readonly HashSet<string> Files = new HashSet<string>(StringComparer.Ordinal);
        }

        // ---- expected ----

        /// <summary>
        /// 解析 addressables-expected.json 原文并与 live 组条目数对齐；缺失/读不出/解析失败都进 expected 问题，
        /// 由核心统一映射成 expected-drift 红。四维通道也在这里补齐，矩阵报告因此不再只暗示 expected 一维。
        /// </summary>
        public static void ApplyExpected(IReadOnlyList<RawExpectedFile> files, MatrixInput input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            var expected = new MatrixExpectedInput();
            foreach (RawExpectedFile raw in (files ?? Array.Empty<RawExpectedFile>())
                         .Where(file => file != null)
                         .OrderBy(file => file.Path, StringComparer.Ordinal))
            {
                if (!raw.Exists)
                {
                    expected.Problems.Add($"EXPECTED-MISSING: {raw.Path}");
                    continue;
                }
                expected.Present = true;
                if (!string.IsNullOrEmpty(raw.Error))
                {
                    expected.Problems.Add(raw.Error);
                    continue;
                }
                try
                {
                    var json = Newtonsoft.Json.Linq.JObject.Parse(raw.Text ?? "");
                    int schema = (int?)json["schemaVersion"] ?? 0;
                    if (schema < 1)
                        expected.Problems.Add($"EXPECTED-SCHEMA: {raw.Path} schemaVersion={schema}");
                    var scope = json["assertionScope"] as Newtonsoft.Json.Linq.JArray ??
                                new Newtonsoft.Json.Linq.JArray();
                    expected.GroupCount += scope.Count;
                    expected.TotalEntries += (int?)json["totals"]?["entries"] ?? 0;
                    var groups = json["groups"] as Newtonsoft.Json.Linq.JObject;
                    foreach (var nameToken in scope)
                    {
                        string name = (string)nameToken ?? "";
                        var group = groups?[name] as Newtonsoft.Json.Linq.JObject;
                        if (group == null)
                        {
                            expected.Problems.Add($"EXPECTED-GROUP-MISSING: {name}");
                            continue;
                        }
                        expected.Groups.Add(new MatrixExpectedGroup
                        {
                            Name = name,
                            Entries = (int?)group["entries"] ?? 0,
                        });
                    }
                }
                catch (Exception e)
                {
                    expected.Problems.Add($"EXPECTED-READ: {raw.Path}: {e.Message}");
                }
            }
            foreach (var group in input.Groups)
                expected.LiveEntries[group.Name] = group.EntryCount;
            AddDefaultExpectedChannels(expected);
            input.Expected = expected;
            input.Coverage.ExpectedGroups = expected.GroupCount;
            input.Coverage.ExpectedEntries = expected.TotalEntries;
        }

        /// <summary>expected 的四维漂移通道；矩阵自己只跑 expected 声明，其余三维由稳定资源路径清单检查负责。</summary>
        public static void AddDefaultExpectedChannels(MatrixExpectedInput expected)
        {
            if (expected == null || expected.Channels.Count > 0) return;
            expected.Channels.Add(new MatrixExpectedChannel
            {
                Name = "expected", Code = ResourcePathManifestCore.CodeExpected, Status = "matrix",
            });
            expected.Channels.Add(new MatrixExpectedChannel
            {
                Name = "AssetKeys", Code = ResourcePathManifestCore.CodeKeys, Status = "not-run",
            });
            expected.Channels.Add(new MatrixExpectedChannel
            {
                Name = "AssetLabels", Code = ResourcePathManifestCore.CodeLabels, Status = "not-run",
            });
            expected.Channels.Add(new MatrixExpectedChannel
            {
                Name = "JunoFrameworkResourcePaths", Code = ResourcePathManifestCore.CodeManifest, Status = "not-run",
            });
        }

        // ---- 场景集 / 默认材质 ----

        /// <summary>按序数排序合并多个场景来源（Build Settings、Addressables 场景组、内容根场景）。</summary>
        public static List<string> MergeSceneSet(params IEnumerable<string>[] sources)
        {
            var scenes = new SortedSet<string>(StringComparer.Ordinal);
            foreach (IEnumerable<string> source in sources ?? Array.Empty<IEnumerable<string>>())
                foreach (string path in source ?? Array.Empty<string>())
                    if (!string.IsNullOrEmpty(path)) scenes.Add(path);
            return scenes.ToList();
        }

        /// <summary>
        /// 默认材质扫描结果映射成 finding + 问题：打开场景失败写 SCENE-NOT-OPENED，扫描整体失败标 not-run，
        /// 其余按 NonNullDefault 派生红/fail、null 槽只报告。生产和测试共用这一条映射。
        /// </summary>
        public static void ApplyDefaultMaterial(DefaultMaterialRules.ScanResult scan, MatrixInput input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            if (scan == null)
            {
                input.Findings.Add(new MatrixFindingInput
                {
                    Kind = MatrixFindingKind.DefaultMaterial,
                    Red = false,
                    Status = "not-run",
                    Summary = "默认材质检查没有结果",
                    Items = new List<string>(),
                });
                return;
            }
            foreach (string failure in scan.Failures ?? new List<string>())
                input.Problems.Add($"SCENE-NOT-OPENED: {failure}");
            if (!string.IsNullOrEmpty(scan.Failure))
            {
                input.Findings.Add(new MatrixFindingInput
                {
                    Kind = MatrixFindingKind.DefaultMaterial,
                    Red = false,
                    Status = "not-run",
                    Summary = "默认材质检查没跑成：" + scan.Failure,
                    Items = new List<string>(),
                });
                return;
            }
            input.Findings.AddRange(BuildDefaultMaterialFindings(scan));
        }

        /// <summary>NonNullDefault>0 派生红/fail；null 槽只报告；两条 finding 都保留，便于报告区分。</summary>
        public static List<MatrixFindingInput> BuildDefaultMaterialFindings(DefaultMaterialRules.ScanResult scan)
        {
            bool red = scan.NonNullDefault > 0;
            return new List<MatrixFindingInput>
            {
                new MatrixFindingInput
                {
                    Kind = MatrixFindingKind.DefaultMaterial,
                    Red = red,
                    Status = red ? "fail" : "pass",
                    Summary = $"非空默认 Lit 槽 {scan.NonNullDefault}（红）；null 材质槽 {scan.NullSlots}（只报告）",
                    Items = scan.DefaultItems,
                },
                new MatrixFindingInput
                {
                    Kind = MatrixFindingKind.DefaultMaterial,
                    Red = false,
                    Status = "report",
                    Summary = $"null 材质槽 {scan.NullSlots}（只报告）",
                    Items = scan.NullItems,
                },
            };
        }
    }
}
