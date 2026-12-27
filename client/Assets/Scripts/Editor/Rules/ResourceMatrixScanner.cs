using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
using UnityEngine;
using UnityEngine.SceneManagement;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 资源完备矩阵的 Editor 扫描器。只读收集 Addressables/内容根/注册表/expected/引用图/未解析 GUID/默认材质/重复候选和规则核心，交给 <see cref="ResourceMatrixCore"/> 分类并写报告。
    /// 不重导入、不跑 BundleDuplicateCheck、不调用会写 Library/开场景的 UiAssetRules/AudioRules；只写 TestOutput/4c-a/matrix/。
    /// </summary>
    public static class ResourceMatrixScanner
    {
        public const string ReportFolder = "TestOutput/4c-a/matrix";
        public const string Tag = "[ResourceMatrix]";

        /// <summary>报告目录覆盖（重跑不覆盖冻结证据时用）；null/空保持默认 ReportFolder。</summary>
        public static string ReportFolderOverride { get; private set; }

        public static string ActiveReportFolder =>
            string.IsNullOrEmpty(ReportFolderOverride) ? ReportFolder : ReportFolderOverride;

        /// <summary>在 using 作用域内设置报告目录覆盖；Dispose 时恢复进入前的值（没有外层作用域时就是 null）。</summary>
        public static IDisposable UseReportFolder(string folder)
        {
            string previous = ReportFolderOverride;
            ReportFolderOverride = string.IsNullOrEmpty(folder) ? null : folder;
            return EvidenceOutputScope.Restore(() => ReportFolderOverride = previous);
        }

        /// <summary>清空报告目录覆盖；返回是否清掉了值。</summary>
        public static bool ResetReportFolderOverride()
        {
            bool had = !string.IsNullOrEmpty(ReportFolderOverride);
            ReportFolderOverride = null;
            return had;
        }

        /// <summary>一次扫描的内存结果；CheckTest 用它断言当前内容，不重复跑。</summary>
        public sealed class ScanResult
        {
            public MatrixInput Input;
            public MatrixReport Report;
            public DefaultMaterialRules.ScanResult DefaultMaterials;
            public List<string> SceneSet = new List<string>();
            public string ActiveSceneBefore;
            public string ActiveSceneAfter;
            public int SceneCountBefore;
            public int SceneCountAfter;
            public double DurationSeconds;
        }

        static readonly HashSet<string> TextExtensions = new HashSet<string>(StringComparer.Ordinal)
        {
            ".unity", ".prefab", ".mat", ".asset", ".controller", ".overridecontroller",
            ".anim", ".playable", ".mixer", ".guiskin", ".spriteatlas",
            ".physicmaterial", ".physicsmaterial2d", ".lighting", ".lightingsettings",
            ".rendertexture", ".shadervariants", ".terrainlayer", ".brush", ".preset",
            ".json", ".txt", ".shader", ".compute", ".hlsl", ".cginc", ".inputactions",
            ".asmdef", ".asmref",
        };
        /// <summary>只扫描、不写报告；会打开显式场景集并在 finally 里关掉、恢复活动场景。</summary>
        public static ScanResult Scan()
        {
            var watch = Stopwatch.StartNew();
            var input = new MatrixInput();
            var result = new ScanResult
            {
                Input = input,
                ActiveSceneBefore = ActiveScenePath(),
                SceneCountBefore = SceneManager.sceneCount,
            };
            input.Problems.AddRange(SourceManifests.All.Count == 0
                ? (IEnumerable<string>)Array.Empty<string>()
                : SourceManifests.Problems);

            AddressableAssetSettings settings = AddressableAssetSettingsDefaultObject.Settings;
            CollectAddressables(settings, input);
            CollectContentRoots(input);
            CollectRegistry(input);
            CollectExpected(input);
            CollectReferenceGraph(input);
            CollectUnresolved(input);
            CollectSceneSet(input, result);
            CollectDefaultMaterial(input, result);
            CollectImportError(input);
            CollectBudget(input);
            CollectDuplicateCandidates(input, settings);
            CollectValidators(input, settings);

            result.Report = ResourceMatrixCore.Build(input);
            result.ActiveSceneAfter = ActiveScenePath();
            result.SceneCountAfter = SceneManager.sceneCount;
            watch.Stop();
            result.DurationSeconds = watch.Elapsed.TotalSeconds;
            return result;
        }

        /// <summary>菜单入口：矩阵 + 稳定资源路径清单合成检查（与 preflight/Release 的 spec 同一底层检查）；
        /// 有红/问题/校验器失败/清单漂移时用红字，但不会抛到菜单外。</summary>
        public static void CheckMenu()
        {
            try
            {
                ResourceMatrixPreflightCheck.Run();
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} 资源完备矩阵没跑成：{e}");
            }
        }

        /// <summary>扫描并写 TestOutput/4c-a/matrix/ 下的 JSON/Markdown/日志；返回确定性报告对象。</summary>
        public static MatrixReport Run()
        {
            ScanResult scan = Scan();
            MatrixReport report = WriteReports(scan);
            string summary = SummaryLine(report);
            if (report.Pass) Debug.Log($"{Tag} 资源完备矩阵 PASS：{summary}");
            else Debug.LogError($"{Tag} 资源完备矩阵 FAIL：{summary}");
            Debug.Log($"{Tag} 状态：{StateLine(report)}；发现：{FindingLine(report)}；报告 {ActiveReportFolder}/resource-matrix.md" +
                      $"（JSON {ActiveReportFolder}/resource-matrix.json）");
            return report;
        }

        /// <summary>把一次扫描写到 TestOutput/4c-a/matrix/ 下的 JSON/Markdown/日志；不打印判定，供合成检查复用同一次扫描。</summary>
        public static MatrixReport WriteReports(ScanResult scan)
        {
            MatrixReport report = scan.Report;
            string folder = ActiveReportFolder;
            Directory.CreateDirectory(folder);
            string jsonPath = folder + "/resource-matrix.json";
            string markdownPath = folder + "/resource-matrix.md";
            string logPath = folder + "/resource-matrix.log";

            File.WriteAllText(jsonPath, Normalize(report.ToJson()) + "\n", new UTF8Encoding(false));
            File.WriteAllText(markdownPath, Normalize(report.ToMarkdown()), new UTF8Encoding(false));
            File.WriteAllText(logPath, BuildLog(scan, jsonPath, markdownPath), new UTF8Encoding(true));
            return report;
        }

        /// <summary>读 Addressables 设置，把原始组/条目交给 <see cref="ResourceMatrixCollectors.ApplyAddressables"/>。</summary>
        static void CollectAddressables(AddressableAssetSettings settings, MatrixInput input)
        {
            if (settings == null)
            {
                input.Problems.Add("ADDRESSABLES-SETTINGS-MISSING: 找不到 Addressables 设置");
                return;
            }

            var raw = new ResourceMatrixCollectors.RawAddressables();
            foreach (var group in settings.groups
                         .Where(group => group != null)
                         .OrderBy(group => group.name, StringComparer.Ordinal))
            {
                var entries = (group.entries ??
                               (ICollection<AddressableAssetEntry>)Array.Empty<AddressableAssetEntry>())
                    .Where(entry => entry != null)
                    .OrderBy(entry => entry.address, StringComparer.Ordinal)
                    .ThenBy(entry => entry.guid, StringComparer.Ordinal)
                    .ToList();
                raw.Groups.Add(new ResourceMatrixCollectors.RawAddressablesGroup
                {
                    Name = group.name,
                    EntryCount = group.entries?.Count ?? 0,
                    HasBundledSchema = group.GetSchema<BundledAssetGroupSchema>() != null,
                    HasContentUpdateSchema = group.GetSchema<ContentUpdateGroupSchema>() != null,
                });
                foreach (var entry in entries)
                {
                    string assetPath = "";
                    try
                    {
                        assetPath = entry.AssetPath ?? "";
                    }
                    catch (Exception e)
                    {
                        raw.Problems.Add($"ADDRESSABLES-ASSET-PATH: {group.name}/{entry.address}: {e.Message}");
                    }
                    raw.Entries.Add(new ResourceMatrixCollectors.RawAddressablesEntry
                    {
                        Group = group.name,
                        Guid = entry.guid ?? "",
                        Address = entry.address ?? "",
                        AssetPath = assetPath,
                        Labels = entry.labels == null
                            ? new List<string>()
                            : entry.labels.Where(label => !string.IsNullOrEmpty(label))
                                .OrderBy(label => label, StringComparer.Ordinal).ToList(),
                    });
                }
            }
            raw.Labels = settings.GetLabels() ?? new List<string>();
            ResourceMatrixCollectors.ApplyAddressables(raw,
                path => AssetDatabase.IsValidFolder(path) ||
                        AssetDatabase.GetMainAssetTypeAtPath(path) != null,
                input);
        }

        /// <summary>读内容根目录和 import-list/generated 原文，把原始事实交给 <see cref="ResourceMatrixCollectors.ApplyContentRoot"/>。</summary>
        static void CollectContentRoots(MatrixInput input)
        {
            int declaredFiles = 0;
            int declaredInclude = 0;
            int declaredGenerated = 0;
            foreach (var manifest in SourceManifests.All
                         .OrderBy(value => value.Root, StringComparer.Ordinal))
            {
                string root = NormalizePath(manifest.Root).TrimEnd('/');
                string fullRoot = FullPath(root);
                var raw = new ResourceMatrixCollectors.RawContentRoot
                {
                    Root = root,
                    Present = Directory.Exists(fullRoot),
                    ImportListPath = ArtifactPath(root, "import-list.md"),
                    GeneratedPath = ArtifactPath(root, "generated-files.json"),
                };
                if (raw.Present)
                {
                    if (File.Exists(raw.ImportListPath))
                    {
                        try
                        {
                            raw.ImportListText = File.ReadAllText(raw.ImportListPath, Encoding.UTF8);
                        }
                        catch (Exception e)
                        {
                            raw.Problems.Add($"IMPORT-LIST-READ: {raw.ImportListPath}: {e.Message}");
                        }
                    }
                    if (File.Exists(raw.GeneratedPath))
                    {
                        try
                        {
                            raw.GeneratedText = File.ReadAllText(raw.GeneratedPath, Encoding.UTF8);
                        }
                        catch (Exception e)
                        {
                            raw.Problems.Add($"GENERATED-READ: {raw.GeneratedPath}: {e.Message}");
                        }
                    }
                    foreach (string file in Directory.EnumerateFiles(fullRoot, "*", SearchOption.AllDirectories))
                    {
                        if (file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
                        string relative = NormalizePath(file.Substring(fullRoot.Length)).TrimStart('/');
                        if (!string.IsNullOrEmpty(relative)) raw.Files.Add(relative);
                    }
                }

                var map = ResourceMatrixCollectors.ApplyContentRoot(raw, input);
                declaredFiles += map.Files;
                declaredInclude += map.Include;
                declaredGenerated += map.Generated;
            }

            input.Coverage.ContentFiles = declaredFiles;
            input.Coverage.ContentInclude = declaredInclude;
            input.Coverage.ContentGenerated = declaredGenerated;
        }

        static void CollectRegistry(MatrixInput input)
        {
            var roots = input.ContentRoots.Where(root => root.Present)
                .OrderBy(root => root.Root, StringComparer.Ordinal).ToList();
            if (roots.Count == 0) return;
            var registry = new MatrixRegistryInput();
            foreach (var root in roots)
            {
                string path = ArtifactPath(root.Root, "known-missing.json");
                if (!File.Exists(path))
                {
                    registry.Problems.Add($"REGISTRY-MISSING: {path}");
                    continue;
                }
                registry.Present = true;
                try
                {
                    var json = JObject.Parse(File.ReadAllText(path, Encoding.UTF8));
                    int schema = json["schemaVersion"]?.Value<int>() ?? 0;
                    if (schema != 1)
                        registry.Problems.Add($"REGISTRY-SCHEMA: {path} schemaVersion={schema}，期望 1");
                    foreach (var entry in json["entries"] as JArray ?? new JArray())
                    {
                        var contexts = entry["contexts"] as JObject;
                        var ledger = entry["ledger"] as JObject;
                        registry.Entries.Add(new MatrixRegistryEntry
                        {
                            Guid = (entry["guid"]?.Value<string>() ?? "").ToLowerInvariant(),
                            Kind = entry["kind"]?.Value<string>() ?? "",
                            Bucket = entry["bucket"]?.Value<string>() ?? "",
                            Owner = entry["owner"]?.Value<string>() ?? "",
                            Trigger = entry["trigger"]?.Value<string>() ?? "",
                            Reason = entry["reason"]?.Value<string>() ?? "",
                            LedgerFile = ledger?["file"]?.Value<string>() ?? "",
                            LedgerRow = ledger?["row"]?.Value<int>() ?? 0,
                            ScriptContext = contexts?["script"]?.Value<bool>() ?? false,
                            AssetContext = contexts?["asset"]?.Value<bool>() ?? false,
                        });
                    }
                }
                catch (Exception e)
                {
                    registry.Problems.Add($"REGISTRY-READ: {path}: {e.Message}");
                }
            }
            input.Registry = registry;
        }

        /// <summary>读内容根下的 expected 原文，交给 <see cref="ResourceMatrixCollectors.ApplyExpected"/> 解析并与 live 对齐。</summary>
        static void CollectExpected(MatrixInput input)
        {
            var files = new List<ResourceMatrixCollectors.RawExpectedFile>();
            var roots = input.ContentRoots.Where(root => root.Present)
                .OrderBy(root => root.Root, StringComparer.Ordinal).ToList();
            foreach (var root in roots)
            {
                string path = ArtifactPath(root.Root, "addressables-expected.json");
                var raw = new ResourceMatrixCollectors.RawExpectedFile
                {
                    Path = path,
                    Exists = File.Exists(path),
                };
                if (raw.Exists)
                {
                    try
                    {
                        raw.Text = File.ReadAllText(path, Encoding.UTF8);
                    }
                    catch (Exception e)
                    {
                        raw.Error = $"EXPECTED-READ: {path}: {e.Message}";
                    }
                }
                files.Add(raw);
            }
            ResourceMatrixCollectors.ApplyExpected(files, input);
        }

        static void CollectReferenceGraph(MatrixInput input)
        {
            var content = new Dictionary<string, MatrixContentFileInput>(StringComparer.Ordinal);
            foreach (var root in input.ContentRoots.Where(root => root.Present))
            foreach (var file in root.Files)
                content[file.Path] = file;

            var roots = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var entry in input.Entries.Where(entry => !entry.IsPseudo && entry.Resolves))
            {
                if (string.IsNullOrEmpty(entry.AssetPath)) continue;
                roots.Add(entry.AssetPath);
                if (content.TryGetValue(entry.AssetPath, out var file))
                {
                    file.ExplicitEntry = true;
                    file.Reachable = true;
                }
            }
            foreach (var scene in EditorBuildSettings.scenes.Where(scene => scene.enabled))
                roots.Add(scene.path);
            foreach (var manifest in SourceManifests.All)
            {
                string root = NormalizePath(manifest.Root).TrimEnd('/');
                foreach (string path in FindAssets("t:Scene", root)) roots.Add(path);
                foreach (string path in FindAssets("t:Prefab", root)) roots.Add(path);
            }

            var watch = Stopwatch.StartNew();
            foreach (string root in roots)
            {
                if (content.TryGetValue(root, out var rootFile)) rootFile.Reachable = true;
                string[] dependencies;
                try
                {
                    dependencies = AssetDatabase.GetDependencies(root, true);
                }
                catch (Exception e)
                {
                    input.Problems.Add($"DEPENDENCY-FAILED: {root}: {e.Message}");
                    continue;
                }
                bool sourceIsSceneOrPrefab = IsSceneOrPrefab(root);
                foreach (string dependency in dependencies)
                {
                    string path = NormalizePath(dependency);
                    if (!content.TryGetValue(path, out var file)) continue;
                    file.Reachable = true;
                    if (sourceIsSceneOrPrefab && !string.Equals(path, root, StringComparison.Ordinal))
                        file.Sources.Add(root);
                }
                if (watch.Elapsed.TotalSeconds > 240)
                {
                    input.Problems.Add($"DEPENDENCY-TIMEOUT: 引用图超过 240 秒，停在 {root}；其余内容按未引用处理");
                    break;
                }
            }

            input.Meta.DependencyRoots = roots.Count;
            input.Meta.NonExplicitReachableContent = input.ContentRoots
                .Where(root => root.Present)
                .SelectMany(root => root.Files)
                .Count(file => file.Reachable && !file.ExplicitEntry);
        }

        /// <summary>读内容根里的文本文件原文，交给 <see cref="ResourceMatrixCollectors.ApplyUnresolved"/> 提取 GUID。</summary>
        static void CollectUnresolved(MatrixInput input)
        {
            var files = new List<ResourceMatrixCollectors.RawTextFile>();
            var readProblems = new List<string>();
            foreach (var root in input.ContentRoots.Where(root => root.Present))
            {
                string fullRoot = FullPath(root.Root);
                foreach (string path in Directory.EnumerateFiles(fullRoot, "*", SearchOption.AllDirectories)
                             .OrderBy(path => path, StringComparer.Ordinal))
                {
                    string extension = Path.GetExtension(path).ToLowerInvariant();
                    if (!TextExtensions.Contains(extension)) continue;
                    string relative = NormalizePath(path.Substring(fullRoot.Length)).TrimStart('/');
                    try
                    {
                        files.Add(new ResourceMatrixCollectors.RawTextFile
                        {
                            RelativePath = relative,
                            Text = File.ReadAllText(path, Encoding.UTF8),
                        });
                    }
                    catch (Exception e)
                    {
                        readProblems.Add($"TEXT-READ: {relative}: {e.Message}");
                    }
                }
            }

            // Unity 内置伪 GUID 解析到 Library/… 或 Resources/unity_builtin_extra 这类非工程路径；
            // 采集层把它们记为“工程里解析不到”，再由注册表的 built-in 桶排除。
            ResourceMatrixCollectors.ApplyUnresolved(files, AssetDatabase.GUIDToAssetPath, input, readProblems);
        }

        static void CollectSceneSet(MatrixInput input, ScanResult result)
        {
            var buildScenes = EditorBuildSettings.scenes.Where(scene => scene.enabled)
                .Select(scene => scene.path).ToList();
            var addressableScenes = input.Entries
                .Where(entry => !entry.IsPseudo && entry.Resolves)
                .Where(entry => entry.Group.StartsWith(AssetConventions.SceneGroupPrefix, StringComparison.Ordinal))
                .Where(entry => entry.AssetPath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                .Select(entry => entry.AssetPath).ToList();
            var contentScenes = SourceManifests.All
                .SelectMany(manifest => FindAssets("t:Scene", NormalizePath(manifest.Root).TrimEnd('/')))
                .ToList();
            result.SceneSet = ResourceMatrixCollectors.MergeSceneSet(buildScenes, addressableScenes, contentScenes);
            input.Meta.SceneCount = result.SceneSet.Count;
        }

        static void CollectDefaultMaterial(MatrixInput input, ScanResult result)
        {
            result.DefaultMaterials = DefaultMaterialRules.Scan(result.SceneSet);
            ResourceMatrixCollectors.ApplyDefaultMaterial(result.DefaultMaterials, input);
        }

        /// <summary>
        /// 默认材质扫描结果映射成两条正交发现：非空默认 Lit 槽红/fail，null 槽只报告。
        /// 保留这个公开入口给测试；生产路径走 <see cref="ResourceMatrixCollectors.ApplyDefaultMaterial"/>，
        /// 两者调用同一条映射，红标志只由 NonNullDefault 派生。
        /// </summary>
        public static List<MatrixFindingInput> BuildDefaultMaterialFindings(DefaultMaterialRules.ScanResult scan) =>
            ResourceMatrixCollectors.BuildDefaultMaterialFindings(scan);

        static void CollectImportError(MatrixInput input)
        {
            int entries = 0;
            int shaders = 0;
            bool present = false;
            foreach (var root in input.ContentRoots.Where(root => root.Present))
            {
                string path = ArtifactPath(root.Root, "known-shader-errors.json");
                if (!File.Exists(path)) continue;
                present = true;
                try
                {
                    var json = JObject.Parse(File.ReadAllText(path, Encoding.UTF8));
                    var rows = json["entries"] as JArray ?? new JArray();
                    entries += rows.Count;
                    shaders += rows.Select(row => row["shaderName"]?.Value<string>() ?? row["shader"]?.Value<string>() ?? "")
                        .Where(name => !string.IsNullOrEmpty(name))
                        .Distinct(StringComparer.Ordinal).Count();
                }
                catch (Exception e)
                {
                    input.Problems.Add($"SHADER-ERRORS-READ: {path}: {e.Message}");
                }
            }
            string known = present ? $"known-shader-errors {entries} 条 / {shaders} shader（只报告）" : "known-shader-errors 不存在";
            input.Findings.Add(new MatrixFindingInput
            {
                Kind = MatrixFindingKind.ImportError,
                Red = false,
                Status = "not-run",
                Summary = $"preflight 不产生导入错误（导入错误由 full 检查执行）；{known}",
                Items = new List<string>(),
            });
        }

        static void CollectBudget(MatrixInput input)
        {
            ContentBudgetConfig config = ContentBudgetConfig.Load();
            string status = config.Status.ToString();
            string detail = config.Problem == null
                ? $"ContentBudgetConfig={status}，warnBytes={config.WarnBytes}，监视前缀 {config.GroupPrefixes.Count} 个"
                : $"ContentBudgetConfig={status}，warnBytes={config.WarnBytes}；{config.Problem}";
            input.Findings.Add(new MatrixFindingInput
            {
                Kind = MatrixFindingKind.BudgetWarning,
                Red = false,
                Status = "not-run",
                Summary = "pre-build N/A（没有 BuildLayout；" + detail + "）",
                Items = new List<string>(),
            });
            input.Validators.Add(new MatrixValidatorIssue
            {
                Name = "budget-config",
                Status = config.Status == ContentBudgetStatus.Loaded ? "pass" : "warning",
                Detail = detail,
            });
        }

        static void CollectDuplicateCandidates(MatrixInput input, AddressableAssetSettings settings)
        {
            if (settings == null)
            {
                input.Findings.Add(new MatrixFindingInput
                {
                    Kind = MatrixFindingKind.DuplicateCandidate,
                    Red = false,
                    Status = "not-run",
                    Summary = "找不到 Addressables 设置，重复候选没跑",
                    Items = new List<string>(),
                });
                return;
            }
            try
            {
                DependencyScanDetails details = AddressablesDependencyReport.ScanGroupLevelDetails(settings, includeAll: false);
                var findings = (details?.Result?.Findings ?? Array.Empty<DependencyFinding>())
                    .Where(finding => finding.Kind == DependencyFindingKind.PotentialScatter)
                    .OrderBy(finding => finding.AssetPath, StringComparer.Ordinal)
                    .ToList();
                input.Findings.Add(new MatrixFindingInput
                {
                    Kind = MatrixFindingKind.DuplicateCandidate,
                    Red = false,
                    Status = "report",
                    Summary = $"PotentialScatter {findings.Count}（只报告；组级近似，过滤 near-miss {details?.Exclusions?.Count ?? 0} 条）",
                    Items = findings.Select(DependencyReportText.Describe).ToList(),
                });
                input.Validators.Add(new MatrixValidatorIssue
                {
                    Name = "dependency-report",
                    Status = findings.Count == 0 ? "pass" : "warning",
                    Detail = $"潜在散落 {findings.Count} 条（只报告）；组 {details?.GroupCount ?? 0}、条目 {details?.EntryCount ?? 0}、" +
                             $"非 Addressable 依赖 {details?.NonAddressableDependencyCount ?? 0}",
                });
            }
            catch (Exception e)
            {
                input.Findings.Add(new MatrixFindingInput
                {
                    Kind = MatrixFindingKind.DuplicateCandidate,
                    Red = false,
                    Status = "error",
                    Summary = "重复候选扫描失败：" + e.Message,
                    Items = new List<string>(),
                });
                input.Validators.Add(new MatrixValidatorIssue
                {
                    Name = "dependency-report",
                    Status = "error",
                    Detail = e.Message,
                });
            }
        }

        static void CollectValidators(MatrixInput input, AddressableAssetSettings settings)
        {
            try
            {
                var issues = settings == null ? new List<AssetIssue>() : AssetKeyValidator.Validate(settings);
                int errors = issues.Count(issue => issue.Severity == IssueSeverity.Error);
                int warnings = issues.Count(issue => issue.Severity == IssueSeverity.Warning);
                input.Validators.Add(new MatrixValidatorIssue
                {
                    Name = "asset-key-validator",
                    Status = errors > 0 ? "fail" : warnings > 0 ? "warning" : "pass",
                    Detail = errors + " error, " + warnings + " warning" +
                             (issues.Count == 0
                                 ? ""
                                 : "：" + string.Join("；", issues.Take(20).Select(issue => issue.ToString()))),
                });
            }
            catch (Exception e)
            {
                input.Validators.Add(new MatrixValidatorIssue
                {
                    Name = "asset-key-validator",
                    Status = "error",
                    Detail = e.Message,
                });
            }

            try
            {
                bool ok = ThreeDAssetRules.Check(out string problem, out string report);
                input.Validators.Add(new MatrixValidatorIssue
                {
                    Name = "three-d-rules",
                    Status = ok ? "pass" : "fail",
                    Detail = ok ? report ?? "通过" : problem ?? "未通过",
                });
            }
            catch (Exception e)
            {
                input.Validators.Add(new MatrixValidatorIssue
                {
                    Name = "three-d-rules",
                    Status = "error",
                    Detail = e.Message,
                });
            }

            input.Validators.Add(new MatrixValidatorIssue
            {
                Name = "ui-assets",
                Status = "not-run",
                Detail = "not-run; see preflight.ui-assets（会 PackAtlases 写 Library，本矩阵不跑）",
            });
            input.Validators.Add(new MatrixValidatorIssue
            {
                Name = "audio",
                Status = "not-run",
                Detail = "not-run; see preflight.audio（会打开场景，本矩阵不跑）",
            });
            input.Validators.Add(new MatrixValidatorIssue
            {
                Name = "bundle-duplicates",
                Status = "not-run",
                Detail = "not-run; see preflight.duplicates（BundleDuplicateCheck 会写 Library、清 Console）",
            });
            input.Validators.Add(new MatrixValidatorIssue
            {
                Name = "expected-other-dimensions",
                Status = "not-run",
                Detail = "AssetKeys/AssetLabels/JunoFrameworkResourcePaths 由稳定资源路径清单检查按 EXPD-KEYS/EXPD-LABELS/EXPD-MANIFEST 校验；只读矩阵只比对 addressables-expected.json",
            });
        }

        static string BuildLog(ScanResult scan, string jsonPath, string markdownPath)
        {
            MatrixReport report = scan.Report;
            var text = new StringBuilder();
            text.AppendLine($"{Tag} 资源完备矩阵 {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            text.AppendLine("判定：" + (report.Pass ? "PASS" : "FAIL"));
            text.AppendLine("Addressables：" + report.Addressables.Groups + " 组 / " + report.Addressables.RawEntries +
                            " 原始条目 / " + report.Addressables.AssetEntries + " 资产条目 / " +
                            report.Addressables.PseudoEntries + " 伪条目 / " + report.Addressables.EmptyGroups +
                            " 空组 / " + report.Addressables.TestEntries + " Test 条目 / " +
                            report.Addressables.Labels + " label");
            foreach (var root in report.ContentRoots)
                text.AppendLine($"内容根 {root.Root}：present={root.Present} 文件 {root.Files} / 登记 {root.Include} / 生成 {root.Generated} / " +
                                $"ungrouped {root.Ungrouped} / present-unreferenced {root.PresentUnreferenced} / ok {root.Ok}");
            text.AppendLine("未解析 GUID：" + report.Unresolved.Total + "（known " + report.Unresolved.KnownMissing +
                            " / excluded " + report.Unresolved.Excluded + " / unknown " + report.Unresolved.UnknownMissing +
                            "；script " + report.Unresolved.ScriptContext + " / asset " + report.Unresolved.AssetContext +
                            " / both " + report.Unresolved.BothContext + "）");
            text.AppendLine("expected：" + (report.Expected.Present
                ? report.Expected.Groups + " 组 / " + report.Expected.Entries + " 条；live 匹配 " + report.Expected.Matched
                : "N/A"));
            text.AppendLine("状态：" + StateLine(report));
            text.AppendLine("发现：" + FindingLine(report));
            foreach (var check in report.Coverage)
                text.AppendLine($"覆盖 {check.Name}：声明 {(check.Declared.HasValue ? check.Declared.Value.ToString() : "—")} / 实际 {check.Observed} / " +
                                (check.Ok ? "一致" : "不一致"));
            foreach (var validator in report.Validators)
                text.AppendLine("校验器 " + validator.Name + "：" + validator.Status + "；" + validator.Detail);
            foreach (string problem in report.Problems)
                text.AppendLine("问题：" + problem);
            foreach (var item in report.Items.Where(item => item.Red))
                text.AppendLine("红主条目：" + MatrixReport.StateName(item.State) + " " + MatrixReport.ItemLabel(item) + "；" + item.Reason);
            foreach (var finding in report.Findings.Where(finding => finding.Red))
                text.AppendLine("红发现：" + MatrixReport.FindingName(finding.Kind) + "；" + finding.Summary);
            text.AppendLine("场景集：" + string.Join("、", scan.SceneSet));
            text.AppendLine("场景打开/恢复：前 " + scan.SceneCountBefore + " 个，active=" + scan.ActiveSceneBefore +
                            "；后 " + scan.SceneCountAfter + " 个，active=" + scan.ActiveSceneAfter +
                            "；本次打开 " + string.Join("、", scan.DefaultMaterials?.Opened ?? new List<string>()));
            text.AppendLine("默认材质：非空默认 " + (scan.DefaultMaterials?.NonNullDefault ?? 0) +
                            " / null 槽 " + (scan.DefaultMaterials?.NullSlots ?? 0));
            text.AppendLine("耗时：" + scan.DurationSeconds.ToString("0.0") + " s");
            text.AppendLine("报告：" + markdownPath + "；" + jsonPath);
            return text.ToString();
        }

        /// <summary>矩阵的计数摘要；合成检查（preflight.resource-matrix）复用它。</summary>
        public static string SummaryLine(MatrixReport report)
        {
            int redValidators = report.Validators.Count(validator => validator.Status == "fail" || validator.Status == "error");
            return $"红主状态 {report.RedItemCount}、红发现 {report.RedFindingCount}、问题 {report.Problems.Count}、校验器失败 {redValidators}；" +
                   $"条目 {report.Items.Count}（无未分类项时状态数之和等于条目数）；Addressables {report.Addressables.Groups}/{report.Addressables.RawEntries}；" +
                   $"内容根 {report.ContentRoots.Sum(root => root.Files)}；未解析 {report.Unresolved.Total}；expected {report.Expected.Groups}/{report.Expected.Entries}";
        }

        static string StateLine(MatrixReport report) => string.Join("、", MatrixReport.StateOrder
            .Select(state => MatrixReport.StateName(state) + "=" + report.Count(state)));

        static string FindingLine(MatrixReport report) => string.Join("；", MatrixReport.FindingOrder
            .Select(kind => MatrixReport.FindingName(kind) + "=" + report.Count(kind)));

        static string ActiveScenePath()
        {
            Scene scene = SceneManager.GetActiveScene();
            return scene.IsValid() ? scene.path : "";
        }

        static IEnumerable<string> FindAssets(string filter, string root)
        {
            if (string.IsNullOrEmpty(root) || !AssetDatabase.IsValidFolder(root)) return Array.Empty<string>();
            return AssetDatabase.FindAssets(filter, new[] { root })
                .Select(AssetDatabase.GUIDToAssetPath)
                .Where(path => !string.IsNullOrEmpty(path));
        }

        static bool IsSceneOrPrefab(string path) =>
            path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase);

        static string ArtifactPath(string root, string name) =>
            NormalizePath(Path.Combine("ArtSource", Path.GetFileName(root), name));

        static string FullPath(string projectRelative) =>
            Path.GetFullPath(Path.Combine(Application.dataPath, "..", projectRelative));

        static string NormalizePath(string path) =>
            string.IsNullOrEmpty(path) ? "" : path.Replace('\\', '/');

        static string Normalize(string text) =>
            (text ?? "").Replace("\r\n", "\n").Replace("\r", "\n");
    }
}
