using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.SceneManagement;
using Debug = UnityEngine.Debug;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 资源完备矩阵的 full 检查：受控重导入、shader error 过滤和真实 UI/音频规则汇总。
    /// 在 02 的只读矩阵/扫描器之上，重导入 source-manifest 内容根和项目 shader，采 Console/ShaderUtil；
    /// 按 known-shader-errors.json 的 shaderName + 归一化 shader 路径 + messagePattern 过滤 4a 已知 4 条，再调用 UiAssetRules/AudioRules 填 validator-issues；
    /// 写 TestOutput/4c-a/matrix/resource-matrix-full.*，不进 preflight/Release 自动链路。
    /// </summary>
    public static class ResourceMatrixFullCheck
    {
        public const string ReportFolder = "TestOutput/4c-a/matrix";
        public const string Tag = "[ResourceMatrixFull]";

        /// <summary>本检查的副作用：打开场景（UI/音频规则）和写 Library（图集/重导入）；不清 Console、不改项目文件。</summary>
        public const BuildCheckEffects Effects = BuildCheckEffects.OpensScenes | BuildCheckEffects.WritesLibraryFiles;

        /// <summary>full 扫描的范围开关；生产用默认值，CheckTest 用 ExtraPaths 只重导入临时夹具、避免每次跑全内容。</summary>
        public sealed class Options
        {
            /// <summary>重导入 source-manifest 内容根下的全部文件（默认 true；生产 full 的“受控重导入”范围）。</summary>
            public bool IncludeProjectContent = true;

            /// <summary>重导入 Assets 下全部 shader（默认 true）。</summary>
            public bool IncludeProjectShaders = true;

            /// <summary>真实调用 UiAssetRules/AudioRules（默认 true；测试可关掉只测导入链路）。</summary>
            public bool RunUiAudio = true;

            /// <summary>额外重导入的路径（注入夹具用；默认空）。</summary>
            public List<string> ExtraPaths = new List<string>();
        }

        /// <summary>known-shader-errors.json 的一条登记，正则预编译后用于过滤；shader 路径按所属内容根归一化成工程路径参与身份。</summary>
        public sealed class KnownShaderError
        {
            /// <summary>注册表原文的 shader 路径（内容根相对，如 Art/Shaders/Rock.shader；也接受 Assets/ 工程路径）。</summary>
            public string Shader;

            /// <summary>条目所属内容根（source-manifest 的 root，如 Assets/ThirdParty/3DGameKit）。</summary>
            public string ContentRoot;

            /// <summary>归一化后的工程路径（root + "/" + shader；已以 Assets/ 开头时原样）；没有 shader 字段时为空。</summary>
            public string ShaderProjectPath;

            public string ShaderName;
            public string Pattern;
            public Regex Regex;
            public string Reason;
            public string Owner;
            public string Trigger;
            public string SourcePath;
        }

        /// <summary>一次 shader error 记录；Known 表示命中 known-shader-errors.json，只报告不红。</summary>
        public sealed class ShaderErrorRecord
        {
            public string ShaderName;
            public string AssetPath;
            public string Platform;
            public string Message;
            public bool FromLog;
            public bool Known;
            public string KnownReason;
            public string KnownOwner;
        }

        /// <summary>受控重导入的汇总：范围、shader 错误（红/known）、导入失败和只报告的其他 error 日志。</summary>
        public sealed class ImportScanResult
        {
            public int ScopeCount;
            public int ShaderCount;
            public int ShaderMessageCount;
            public bool NotRun;
            public string NotRunReason;
            public List<ShaderErrorRecord> ShaderErrors = new List<ShaderErrorRecord>();
            public List<string> ImportFailures = new List<string>();
            public List<string> OtherErrors = new List<string>();
            public List<string> Problems = new List<string>();
            public List<KnownShaderError> KnownEntries = new List<KnownShaderError>();
            public int KnownHits;
            public int KnownEntryCount;
            public int KnownShaderCount;
            public double DurationSeconds;

            public int RedShaderErrors => ShaderErrors.Count(record => !record.Known);
        }

        /// <summary>一次 full 检查的内存结果：基础扫描、规则状态、导入扫描、最终报告和场景前后状态。</summary>
        public sealed class FullResult
        {
            public MatrixInput Input;
            public MatrixReport Report;
            public ResourceMatrixScanner.ScanResult BaseScan;
            public ImportScanResult Imports;
            public string UiStatus;
            public string UiDetail;
            public string AudioStatus;
            public string AudioDetail;
            public string ActiveSceneBefore;
            public string ActiveSceneAfter;
            public int SceneCountBefore;
            public int SceneCountAfter;
            public string SceneRestoreProblem;
            public double DurationSeconds;
            public string JsonPath;
            public string MarkdownPath;
            public string LogPath;
        }

        /// <summary>菜单入口：跑 full 检查并写报告；异常只记日志，不抛出到菜单外。</summary>
        public static void CheckMenu()
        {
            try
            {
                Run();
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} 资源完备矩阵 full 没跑成：{e}");
            }
        }

        /// <summary>跑一次 full 检查：基础只读矩阵 + UI/音频规则 + 受控重导入/导入错误 + 重建报告并写文件。</summary>
        public static FullResult Run(Options options = null, string reportFolder = ReportFolder)
        {
            options = options ?? new Options();
            EvidenceOutputScope.ClearForMenu(Tag);
            string targetFolder = string.IsNullOrEmpty(reportFolder) ? ReportFolder : reportFolder;
            int estimatedScope = -1;
            try
            {
                estimatedScope = CollectScope(options, new ImportScanResult()).Count;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"{Tag} 受控重导入范围预估失败：{e.Message}");
            }
            string scopeText = estimatedScope >= 0 ? $"{estimatedScope} 个文件" : "范围读不出";
            Debug.Log($"{Tag} full 检查开始：预计受控重导入 {scopeText}" +
                      $"（内容根 {options.IncludeProjectContent}、项目 shader {options.IncludeProjectShaders}、" +
                      $"额外路径 {options.ExtraPaths?.Count ?? 0} 个）；全程约 10–15 分钟，报告写 {targetFolder}。" +
                      "只读快速检查用不带 full 的「资源完备矩阵」菜单。");
            var watch = Stopwatch.StartNew();
            var result = new FullResult
            {
                ActiveSceneBefore = ActiveScenePath(),
                SceneCountBefore = SceneManager.sceneCount,
            };
            Scene original = SceneManager.GetActiveScene();
            bool baseFailed = false;
            try
            {
                try
                {
                    result.BaseScan = ResourceMatrixScanner.Scan();
                    result.Input = result.BaseScan.Input;
                }
                catch (Exception e)
                {
                    baseFailed = true;
                    result.Input = new MatrixInput();
                    result.Input.Problems.Add("BASE-SCAN: " + e.Message);
                }

                if (!baseFailed)
                {
                    if (options.RunUiAudio) RunRules(result);
                    else ApplyRuleResults(result.Input, "not-run", "test scope: UI/audio 未跑", "not-run", "test scope: UI/audio 未跑");

                    result.Imports = ScanImports(options);
                    ApplyImportResults(result.Input, result.Imports);
                }
            }
            finally
            {
                result.SceneRestoreProblem = RestoreScene(original, result);
                if (!string.IsNullOrEmpty(result.SceneRestoreProblem)) result.Input.Problems.Add(result.SceneRestoreProblem);
                watch.Stop();
                result.DurationSeconds = watch.Elapsed.TotalSeconds;
            }

            result.Report = ResourceMatrixCore.Build(result.Input);
            WriteReports(result, reportFolder);
            LogSummary(result);
            return result;
        }

        /// <summary>真实调用 UI/音频规则核心，把 PASS/FAIL 换成 validator-issues；不重写规则本身。</summary>
        static void RunRules(FullResult result)
        {
            AddressableAssetSettings settings = AddressableAssetSettingsDefaultObject.Settings;
            string uiStatus;
            string uiDetail;
            try
            {
                if (settings == null)
                {
                    uiStatus = "error";
                    uiDetail = "ADDRESSABLES-SETTINGS-MISSING: 找不到 Addressables 设置，UiAssetRules 没法复用";
                }
                else
                {
                    bool ok = UiAssetRules.Check(settings, out string problem, out string report);
                    uiStatus = ok ? "pass" : "fail";
                    uiDetail = ok ? report : problem;
                }
            }
            catch (Exception e)
            {
                uiStatus = "error";
                uiDetail = "UiAssetRules.Check 抛异常：" + e.Message;
            }

            string audioStatus;
            string audioDetail;
            try
            {
                bool ok = AudioRules.Check(out string problem, out string report);
                audioStatus = ok ? "pass" : "fail";
                if (!ok && !string.IsNullOrEmpty(problem) && problem.StartsWith("声音规矩检查没跑成", StringComparison.Ordinal))
                    audioStatus = "error";
                audioDetail = ok ? report : problem;
            }
            catch (Exception e)
            {
                audioStatus = "error";
                audioDetail = "AudioRules.Check 抛异常：" + e.Message;
            }

            result.UiStatus = uiStatus;
            result.UiDetail = uiDetail;
            result.AudioStatus = audioStatus;
            result.AudioDetail = audioDetail;
            ApplyRuleResults(result.Input, uiStatus, uiDetail, audioStatus, audioDetail);
        }

        /// <summary>把 UI/音频规则结果写进 validator-issues（替换 preflight 的 not-run）；抽出来供测试用合成 PASS/FAIL 断言聚合。</summary>
        internal static void ApplyRuleResults(MatrixInput input, string uiStatus, string uiDetail, string audioStatus, string audioDetail)
        {
            if (input == null) return;
            SetValidator(input, "ui-assets", uiStatus, uiDetail);
            SetValidator(input, "audio", audioStatus, audioDetail);
        }

        static void SetValidator(MatrixInput input, string name, string status, string detail)
        {
            input.Validators.RemoveAll(validator => validator.Name == name);
            input.Validators.Add(new MatrixValidatorIssue
            {
                Name = name,
                Status = status,
                Detail = string.IsNullOrEmpty(detail) ? status : detail,
            });
        }

        /// <summary>受控重导入：内容根文件 + 项目 shader + 额外注入路径；采 Console error 和 ShaderUtil，按 known 注册表过滤。</summary>
        public static ImportScanResult ScanImports(Options options)
        {
            options = options ?? new Options();
            var watch = Stopwatch.StartNew();
            var result = new ImportScanResult();
            try
            {
                result.KnownEntries = LoadKnownEntries(result.Problems);
                result.KnownEntryCount = result.KnownEntries.Count;
                result.KnownShaderCount = result.KnownEntries
                    .Select(entry => string.IsNullOrEmpty(entry.ShaderName) ? entry.ShaderProjectPath : entry.ShaderName)
                    .Where(name => !string.IsNullOrEmpty(name))
                    .Distinct(StringComparer.Ordinal).Count();

                List<string> scope = CollectScope(options, result);
                result.ScopeCount = scope.Count;
                result.ShaderCount = scope.Count(path => path.EndsWith(".shader", StringComparison.OrdinalIgnoreCase));

                var records = new List<ShaderErrorRecord>();
                var shaderNameToPath = ShaderNameMap();
                var importFailureKeys = new HashSet<string>(StringComparer.Ordinal);
                string currentPath = null;
                Application.LogCallback handler = (condition, stackTrace, type) =>
                {
                    if (type != LogType.Error && type != LogType.Exception) return;
                    CollectLogError(condition ?? "", currentPath, shaderNameToPath, records, result, importFailureKeys);
                };

                Application.logMessageReceived += handler;
                try
                {
                    foreach (string path in scope)
                    {
                        currentPath = path;
                        try
                        {
                            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
                        }
                        catch (Exception e)
                        {
                            AddImportFailure(result.ImportFailures, importFailureKeys,
                                $"{path}：IMPORT-EXCEPTION {e.GetType().Name}: {e.Message}");
                        }
                        finally
                        {
                            currentPath = null;
                        }
                    }
                }
                finally
                {
                    Application.logMessageReceived -= handler;
                }

                CollectShaderUtilErrors(scope, records, result);
                result.ShaderErrors = NormalizeRecords(records);
                ClassifyKnown(result.KnownEntries, result.ShaderErrors);
                result.KnownHits = result.ShaderErrors.Count(record => record.Known);
                result.ShaderMessageCount = result.ShaderErrors.Count;
            }
            catch (Exception e)
            {
                result.NotRun = true;
                result.NotRunReason = e.GetType().Name + ": " + e.Message;
            }
            watch.Stop();
            result.DurationSeconds = watch.Elapsed.TotalSeconds;
            return result;
        }

        /// <summary>把导入扫描结果换成 import-error 发现：红 shader/导入失败/无法归因的日志；known 只报告。</summary>
        internal static void ApplyImportResults(MatrixInput input, ImportScanResult imports)
        {
            if (input == null || imports == null) return;
            input.Findings.RemoveAll(finding => finding.Kind == MatrixFindingKind.ImportError);
            if (imports.Problems.Count > 0) input.Problems.AddRange(imports.Problems);

            if (imports.NotRun)
            {
                input.Findings.Add(new MatrixFindingInput
                {
                    Kind = MatrixFindingKind.ImportError,
                    Red = false,
                    Status = "not-run",
                    Summary = "full 受控重导入没跑成：" + imports.NotRunReason,
                    Items = new List<string>(),
                });
                return;
            }

            var red = imports.ShaderErrors.Where(record => !record.Known)
                .OrderBy(record => record.AssetPath, StringComparer.Ordinal)
                .ThenBy(record => record.Message, StringComparer.Ordinal)
                .ToList();
            var known = imports.ShaderErrors.Where(record => record.Known)
                .OrderBy(record => record.AssetPath, StringComparer.Ordinal)
                .ThenBy(record => record.Message, StringComparer.Ordinal)
                .ToList();

            input.Findings.Add(new MatrixFindingInput
            {
                Kind = MatrixFindingKind.ImportError,
                Red = red.Count > 0,
                Status = red.Count > 0 ? "fail" : "pass",
                Summary = $"shader error 红 {red.Count} / known {known.Count}；受控重导入 {imports.ScopeCount} 个文件（{imports.ShaderCount} 个 shader）",
                Items = red.Select(DescribeShaderError).ToList(),
            });
            input.Findings.Add(new MatrixFindingInput
            {
                Kind = MatrixFindingKind.ImportError,
                Red = false,
                Status = "report",
                Summary = $"known-shader-errors 登记 {imports.KnownEntryCount} 条 / {imports.KnownShaderCount} shader，本次命中 {imports.KnownHits} 条（只报告）",
                Items = known.Select(DescribeKnownError).ToList(),
            });
            input.Findings.Add(new MatrixFindingInput
            {
                Kind = MatrixFindingKind.ImportError,
                Red = imports.ImportFailures.Count > 0,
                Status = imports.ImportFailures.Count > 0 ? "fail" : "pass",
                Summary = $"受控重导入 {imports.ScopeCount} 个文件，导入失败 {imports.ImportFailures.Count}",
                Items = imports.ImportFailures.OrderBy(value => value, StringComparer.Ordinal).ToList(),
            });
            if (imports.OtherErrors.Count > 0)
            {
                // 无法归因的 error 日志不能降级成“只报告”：按 IMPORT-UNATTRIBUTED 判红（collectors 已同时写 Problems）。
                input.Findings.Add(new MatrixFindingInput
                {
                    Kind = MatrixFindingKind.ImportError,
                    Red = true,
                    Status = "fail",
                    Summary = $"重导入期间其他 error 日志 {imports.OtherErrors.Count} 条（无法归因到导入失败，按 IMPORT-UNATTRIBUTED 判红）",
                    Items = imports.OtherErrors.OrderBy(value => value, StringComparer.Ordinal).Take(20).ToList(),
                });
            }
        }

        static string DescribeShaderError(ShaderErrorRecord record)
        {
            string name = string.IsNullOrEmpty(record.ShaderName) ? "（无 shader 名）" : record.ShaderName;
            string platform = string.IsNullOrEmpty(record.Platform) ? "" : " [" + record.Platform + "]";
            return $"{name}（{record.AssetPath}）{platform}：{Short(record.Message)}";
        }

        static string DescribeKnownError(ShaderErrorRecord record) =>
            DescribeShaderError(record) + "（known" +
            (string.IsNullOrEmpty(record.KnownOwner) ? "" : " / owner " + record.KnownOwner) + "）";

        static string Short(string message)
        {
            string line = FirstLine(message);
            return line.Length > 500 ? line.Substring(0, 500) + "…" : line;
        }

        static string FirstLine(string message)
        {
            if (string.IsNullOrEmpty(message)) return "";
            int index = message.IndexOf('\n');
            return (index < 0 ? message : message.Substring(0, index)).Trim();
        }

        static List<string> CollectScope(Options options, ImportScanResult result)
        {
            var paths = new HashSet<string>(StringComparer.Ordinal);
            if (options.IncludeProjectContent)
            {
                foreach (var manifest in SourceManifests.All.OrderBy(value => value.Root, StringComparer.Ordinal))
                {
                    string root = NormalizePath(manifest.Root).TrimEnd('/');
                    string fullRoot = FullPath(root);
                    if (!Directory.Exists(fullRoot))
                    {
                        result.Problems.Add($"CONTENT-ROOT-MISSING: {root}");
                        continue;
                    }
                    foreach (string file in Directory.EnumerateFiles(fullRoot, "*", SearchOption.AllDirectories))
                    {
                        if (file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
                        string relative = NormalizePath(file.Substring(fullRoot.Length)).TrimStart('/');
                        if (string.IsNullOrEmpty(relative)) continue;
                        string path = root + "/" + relative;
                        if (IsReimportable(path)) paths.Add(path);
                    }
                }
            }
            if (options.IncludeProjectShaders)
            {
                foreach (string guid in AssetDatabase.FindAssets("t:Shader", new[] { "Assets" }))
                {
                    string path = AssetDatabase.GUIDToAssetPath(guid);
                    if (IsReimportable(path)) paths.Add(path);
                }
            }
            if (options.ExtraPaths != null)
            {
                foreach (string extra in options.ExtraPaths)
                {
                    string path = NormalizePath(extra);
                    if (string.IsNullOrEmpty(path)) continue;
                    if (!File.Exists(FullPath(path)))
                    {
                        result.ImportFailures.Add($"{path}：注入路径不存在");
                        continue;
                    }
                    if (IsReimportable(path)) paths.Add(path);
                }
            }
            return paths.OrderBy(path => path, StringComparer.Ordinal).ToList();
        }

        /// <summary>重导入不碰脚本/程序集（会触发域重载打断检查），也不碰 .meta。</summary>
        static bool IsReimportable(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string extension = Path.GetExtension(path);
            return !string.Equals(extension, ".cs", StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(extension, ".dll", StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(extension, ".asmdef", StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(extension, ".asmref", StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(extension, ".meta", StringComparison.OrdinalIgnoreCase);
        }

        static Dictionary<string, string> ShaderNameMap()
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string guid in AssetDatabase.FindAssets("t:Shader", new[] { "Assets" }))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                var shader = AssetDatabase.LoadAssetAtPath<Shader>(path);
                if (shader == null || string.IsNullOrEmpty(shader.name)) continue;
                map[shader.name] = path;
            }
            return map;
        }

        internal static void CollectLogError(string message, string currentPath, Dictionary<string, string> shaderNameToPath,
            List<ShaderErrorRecord> records, ImportScanResult result, HashSet<string> importFailureKeys)
        {
            Match shaderMatch = ShaderLogRegex.Match(message);
            if (shaderMatch.Success)
            {
                string shaderName = shaderMatch.Groups[1].Value;
                string detail = shaderMatch.Groups[2].Value;
                string assetPath = "";
                if (!string.IsNullOrEmpty(shaderName)) shaderNameToPath.TryGetValue(shaderName, out assetPath);
                if (string.IsNullOrEmpty(assetPath) && !string.IsNullOrEmpty(currentPath) &&
                    currentPath.EndsWith(".shader", StringComparison.OrdinalIgnoreCase))
                    assetPath = currentPath;
                records.Add(new ShaderErrorRecord
                {
                    ShaderName = shaderName,
                    AssetPath = assetPath ?? "",
                    Message = FirstLine(detail),
                    FromLog = true,
                });
                return;
            }

            if (TryExtractImportPath(message, out string importPath))
            {
                string item = message.IndexOf(importPath, StringComparison.Ordinal) >= 0
                    ? FirstLine(message)
                    : importPath + "：" + FirstLine(message);
                AddImportFailure(result.ImportFailures, importFailureKeys, item);
                return;
            }

            string owner = string.IsNullOrEmpty(currentPath) ? "?" : currentPath;
            result.OtherErrors.Add($"{owner}：{FirstLine(message)}");
            // full 采集到 error 日志就是红；无法归因时不能降级成“只报告”。
            result.Problems.Add($"IMPORT-UNATTRIBUTED: {owner}：{FirstLine(message)}");
        }

        static void AddImportFailure(List<string> failures, HashSet<string> keys, string item)
        {
            if (keys.Add(item)) failures.Add(item);
        }

        static readonly Regex ShaderLogRegex = new Regex(@"^Shader error in '([^']*)':\s*(.*)$",
            RegexOptions.Singleline | RegexOptions.Compiled | RegexOptions.CultureInvariant);

        static readonly Regex[] ImportErrorRegexes =
        {
            new Regex(@"Unknown error occurred while loading '([^']+)'", RegexOptions.Compiled | RegexOptions.CultureInvariant),
            new Regex(@"Unable to parse file ([^:]+):", RegexOptions.Compiled | RegexOptions.CultureInvariant),
            new Regex(@"(?:Failed to import|Error importing|Import of)[^\n']*'([^']+)'", RegexOptions.Compiled | RegexOptions.CultureInvariant),
            new Regex(@"Could not create asset from '([^']+)'", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        };

        static bool TryExtractImportPath(string message, out string path)
        {
            foreach (var regex in ImportErrorRegexes)
            {
                Match match = regex.Match(message);
                if (match.Success && !string.IsNullOrEmpty(match.Groups[1].Value))
                {
                    path = match.Groups[1].Value;
                    return true;
                }
            }
            path = null;
            return false;
        }

        internal static void CollectShaderUtilErrors(List<string> scope, List<ShaderErrorRecord> records, ImportScanResult result)
        {
            foreach (string path in scope.Where(value => value.EndsWith(".shader", StringComparison.OrdinalIgnoreCase)))
            {
                var shader = AssetDatabase.LoadAssetAtPath<Shader>(path);
                if (shader == null)
                {
                    result.Problems.Add($"SHADER-MESSAGES-FAILED: {path}：AssetDatabase 加载不到 Shader，无法确认 shader messages");
                    continue;
                }
                ShaderMessage[] messages;
                try
                {
                    messages = ShaderUtil.GetShaderMessages(shader);
                }
                catch (Exception e)
                {
                    // ShaderUtil 不可用/单个 shader 查不了：按工具 Stops 写 FAIL 类 problem，不能只报告。
                    result.Problems.Add($"SHADER-MESSAGES-FAILED: {path}：ShaderUtil.GetShaderMessages 失败：{e.Message}");
                    continue;
                }
                if (messages == null) continue;
                foreach (var message in messages)
                {
                    if (message.severity != ShaderCompilerMessageSeverity.Error) continue;
                    records.Add(new ShaderErrorRecord
                    {
                        ShaderName = shader.name ?? "",
                        AssetPath = path,
                        Platform = message.platform.ToString(),
                        Message = FirstLine(message.message),
                        FromLog = false,
                    });
                }
            }
        }

        static List<ShaderErrorRecord> NormalizeRecords(List<ShaderErrorRecord> records)
        {
            var output = new List<ShaderErrorRecord>();
            var logKeys = new HashSet<string>(StringComparer.Ordinal);
            var logBases = new HashSet<string>(StringComparer.Ordinal);
            foreach (var record in records.Where(value => value.FromLog))
            {
                string identity = Identity(record);
                string key = identity + "|" + FirstLine(record.Message);
                if (!logKeys.Add(key)) continue;
                output.Add(record);
                logBases.Add(identity + "|" + MessageBase(record.Message));
            }
            foreach (var record in records.Where(value => !value.FromLog))
            {
                string identity = Identity(record);
                string key = identity + "|" + MessageBase(record.Message);
                // 控制台日志已经带来同一条错误（通常还带 at 文件:行），就不再用 ShaderUtil 的截断消息重复计数。
                if (logBases.Contains(key)) continue;
                if (output.Any(existing => Identity(existing) == identity &&
                                           MessageBase(existing.Message) == MessageBase(record.Message))) continue;
                output.Add(record);
            }
            return output
                .OrderBy(record => record.AssetPath, StringComparer.Ordinal)
                .ThenBy(record => record.ShaderName, StringComparer.Ordinal)
                .ThenBy(record => record.Message, StringComparer.Ordinal)
                .ToList();
        }

        static string Identity(ShaderErrorRecord record) =>
            string.IsNullOrEmpty(record.AssetPath) ? "name:" + record.ShaderName : "path:" + record.AssetPath;

        static string MessageBase(string message)
        {
            int index = message.IndexOf(" at ", StringComparison.Ordinal);
            return (index < 0 ? message : message.Substring(0, index)).Trim();
        }

        /// <summary>把命中的 known 注册表信息写到记录上；抽出来供测试用 4a 构建日志原文直接验证。</summary>
        internal static void ClassifyKnown(List<KnownShaderError> entries, List<ShaderErrorRecord> records)
        {
            if (entries == null || records == null) return;
            foreach (var record in records)
            {
                if (record.Known) continue;
                if (!IsKnown(entries, record.ShaderName, record.AssetPath, record.Message,
                        out string reason, out string owner)) continue;
                record.Known = true;
                record.KnownReason = reason;
                record.KnownOwner = owner;
            }
        }

        internal static List<KnownShaderError> LoadKnownEntries(List<string> problems)
        {
            var entries = new List<KnownShaderError>();
            foreach (var manifest in SourceManifests.All.OrderBy(value => value.Root, StringComparer.Ordinal))
                LoadKnownEntriesFromRoot(manifest.Root, entries, problems);
            return entries
                .GroupBy(entry => entry.ShaderName + "|" + entry.ShaderProjectPath + "|" + entry.Pattern, StringComparer.Ordinal)
                .Select(group => group.First())
                .ToList();
        }

        /// <summary>
        /// 读一个内容根的 known-shader-errors.json：shader 路径按内容根归一化成工程路径；
        /// 文件缺失/条目没身份/正则坏都写 Problems（S2：registry 缺失不能静默跳过）。
        /// </summary>
        internal static void LoadKnownEntriesFromRoot(string contentRoot, List<KnownShaderError> entries, List<string> problems)
        {
            string root = NormalizePath(contentRoot).TrimEnd('/');
            string path = ArtifactPath(root, "known-shader-errors.json");
            string fullPath = FullPath(path);
            if (!File.Exists(fullPath))
            {
                problems.Add($"KNOWN-SHADER-MISSING: {path}（内容根 {root} 没有 known-shader-errors.json）");
                return;
            }
            try
            {
                var json = JObject.Parse(File.ReadAllText(fullPath, Encoding.UTF8));
                var rows = json["entries"] as JArray ?? new JArray();
                int index = 0;
                foreach (var row in rows)
                {
                    index++;
                    var entry = new KnownShaderError
                    {
                        Shader = row["shader"]?.Value<string>() ?? "",
                        ContentRoot = root,
                        ShaderName = row["shaderName"]?.Value<string>() ?? "",
                        Pattern = row["messagePattern"]?.Value<string>() ?? "",
                        Reason = row["reason"]?.Value<string>() ?? "",
                        Owner = row["owner"]?.Value<string>() ?? "",
                        Trigger = row["trigger"]?.Value<string>() ?? "",
                        SourcePath = path,
                    };
                    entry.ShaderProjectPath = NormalizeShaderProjectPath(root, entry.Shader);
                    if (string.IsNullOrEmpty(entry.ShaderName) && string.IsNullOrEmpty(entry.ShaderProjectPath))
                    {
                        problems.Add($"KNOWN-SHADER-IDENTITY: {path} 第 {index} 条既没有 shader 也没有 shaderName");
                        continue;
                    }
                    if (string.IsNullOrEmpty(entry.Pattern))
                    {
                        problems.Add($"KNOWN-SHADER-PATTERN: {path} 第 {index} 条没有 messagePattern");
                        continue;
                    }
                    try
                    {
                        entry.Regex = new Regex(entry.Pattern, RegexOptions.Compiled | RegexOptions.CultureInvariant);
                    }
                    catch (Exception e)
                    {
                        problems.Add($"KNOWN-SHADER-PATTERN: {path} 第 {index} 条正则无效：{e.Message}");
                        continue;
                    }
                    entries.Add(entry);
                }
            }
            catch (Exception e)
            {
                problems.Add($"KNOWN-SHADER-READ: {path}: {e.Message}");
            }
        }

        /// <summary>
        /// 注册表的 shader 是内容根相对路径（Art/Shaders/Rock.shader）时拼上内容根；
        /// 已经是 Assets/ 工程路径时直接用。统一成 '/'，供身份匹配和 scanner 的 AssetPath 对齐。
        /// </summary>
        internal static string NormalizeShaderProjectPath(string contentRoot, string shader)
        {
            string value = NormalizePath(shader).Trim().TrimStart('/');
            if (string.IsNullOrEmpty(value)) return "";
            if (value.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)) return value.TrimEnd('/');
            string root = NormalizePath(contentRoot).Trim().TrimEnd('/');
            if (string.IsNullOrEmpty(root)) return value.TrimEnd('/');
            return (root + "/" + value).TrimEnd('/');
        }

        /// <summary>
        /// shader error 是否命中 known：登记有 shaderName 时要比 shaderName，有 shader 时要比归一化后的工程路径，
        /// 两者都有时都要匹配；messagePattern 必须同时匹配。路径参与身份，换路径要红。
        /// </summary>
        internal static bool IsKnown(List<KnownShaderError> entries, string shaderName, string assetPath, string message)
        {
            if (entries == null || string.IsNullOrEmpty(message)) return false;
            string reason;
            string owner;
            return IsKnown(entries, shaderName, assetPath, message, out reason, out owner);
        }

        internal static bool IsKnown(List<KnownShaderError> entries, string shaderName, string assetPath, string message,
            out string reason, out string owner)
        {
            reason = null;
            owner = null;
            if (entries == null || string.IsNullOrEmpty(message)) return false;
            foreach (var entry in entries)
            {
                if (!ShaderIdentityMatches(entry, shaderName, assetPath)) continue;
                if (!MessageMatches(entry, message)) continue;
                reason = entry.Reason;
                owner = entry.Owner;
                return true;
            }
            return false;
        }

        static bool ShaderIdentityMatches(KnownShaderError entry, string shaderName, string assetPath)
        {
            bool hasName = !string.IsNullOrEmpty(entry.ShaderName);
            bool hasPath = !string.IsNullOrEmpty(entry.ShaderProjectPath);
            if (!hasName && !hasPath) return false;
            if (hasName &&
                (string.IsNullOrEmpty(shaderName) || !string.Equals(entry.ShaderName, shaderName, StringComparison.Ordinal)))
                return false;
            if (hasPath && !AssetPathEquals(entry.ShaderProjectPath, assetPath)) return false;
            return true;
        }

        /// <summary>
        /// Unity 资产路径比较：分隔符/首尾斜杠规范成 '/'；Windows 的 AssetDatabase 路径不区分大小写（同 SourceManifests 的根匹配口径）。
        /// </summary>
        static bool AssetPathEquals(string expected, string actual)
        {
            if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(actual)) return false;
            string left = NormalizePath(expected).Trim().Trim('/');
            string right = NormalizePath(actual).Trim().Trim('/');
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 构建日志里的 messagePattern 带 " at 文件(行)"；Editor 的 ShaderUtil 消息会截掉这一段。
        /// 因此：消息带 at 时必须完整匹配 pattern；消息不带 at 时，才允许匹配 pattern 的 " at " 前缀部分。
        /// </summary>
        internal static bool MessageMatches(KnownShaderError entry, string message)
        {
            if (entry.Regex == null || string.IsNullOrEmpty(message)) return false;
            if (entry.Regex.IsMatch(message)) return true;
            if (message.IndexOf(" at ", StringComparison.Ordinal) >= 0) return false;
            int index = entry.Pattern.IndexOf(" at ", StringComparison.Ordinal);
            if (index < 0) return false;
            try
            {
                return Regex.IsMatch(message, entry.Pattern.Substring(0, index) + "(?: at .*)?$",
                    RegexOptions.CultureInvariant);
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        static string ActiveScenePath()
        {
            Scene scene = SceneManager.GetActiveScene();
            return scene.IsValid() ? scene.path : "";
        }

        /// <summary>记录前后场景；不一致时尝试恢复原活动场景，仍不一致就返回一条 Problem（真红，不静默）。</summary>
        static string RestoreScene(Scene original, FullResult result)
        {
            result.ActiveSceneAfter = ActiveScenePath();
            result.SceneCountAfter = SceneManager.sceneCount;
            if (result.ActiveSceneAfter == result.ActiveSceneBefore && result.SceneCountAfter == result.SceneCountBefore)
                return null;

            if (original.IsValid() && original.isLoaded && SceneManager.GetActiveScene() != original)
            {
                try
                {
                    SceneManager.SetActiveScene(original);
                }
                catch (Exception e)
                {
                    return $"SCENE-RESTORE: 恢复活动场景失败：{e.Message}；前 {result.SceneCountBefore} 个 active={result.ActiveSceneBefore}；后 {result.SceneCountAfter} 个 active={result.ActiveSceneAfter}";
                }
            }
            result.ActiveSceneAfter = ActiveScenePath();
            result.SceneCountAfter = SceneManager.sceneCount;
            if (result.ActiveSceneAfter == result.ActiveSceneBefore && result.SceneCountAfter == result.SceneCountBefore)
                return null;
            return $"SCENE-RESTORE: 前 {result.SceneCountBefore} 个 active={result.ActiveSceneBefore}；后 {result.SceneCountAfter} 个 active={result.ActiveSceneAfter}";
        }

        static void WriteReports(FullResult result, string reportFolder)
        {
            string folder = string.IsNullOrEmpty(reportFolder) ? ReportFolder : reportFolder;
            Directory.CreateDirectory(folder);
            result.JsonPath = folder + "/resource-matrix-full.json";
            result.MarkdownPath = folder + "/resource-matrix-full.md";
            result.LogPath = folder + "/resource-matrix-full.log";
            File.WriteAllText(result.JsonPath, Normalize(result.Report.ToJson()) + "\n", new UTF8Encoding(false));
            File.WriteAllText(result.MarkdownPath, Normalize(result.Report.ToMarkdown()), new UTF8Encoding(false));
            File.WriteAllText(result.LogPath, BuildLog(result), new UTF8Encoding(true));
        }

        static void LogSummary(FullResult result)
        {
            MatrixReport report = result.Report;
            int redValidators = report.Validators.Count(validator => validator.Status == "fail" || validator.Status == "error");
            int redShader = result.Imports?.RedShaderErrors ?? 0;
            int known = result.Imports?.KnownHits ?? 0;
            int failures = result.Imports?.ImportFailures.Count ?? 0;
            string summary = $"红主状态 {report.RedItemCount}、红发现 {report.RedFindingCount}、问题 {report.Problems.Count}、校验器失败 {redValidators}；" +
                             $"shader error 红 {redShader} / known {known}；导入失败 {failures}；UI {result.UiStatus ?? "-"} / 音频 {result.AudioStatus ?? "-"}";
            if (report.Pass) Debug.Log($"{Tag} 资源完备矩阵 full PASS：{summary}");
            else Debug.LogError($"{Tag} 资源完备矩阵 full FAIL：{summary}");
            Debug.Log($"{Tag} 报告：{result.MarkdownPath}（JSON {result.JsonPath}，日志 {result.LogPath}）");
        }

        static string BuildLog(FullResult result)
        {
            MatrixReport report = result.Report;
            var text = new StringBuilder();
            text.AppendLine($"{Tag} 资源完备矩阵 full {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            text.AppendLine("判定：" + (report.Pass ? "PASS" : "FAIL"));
            text.AppendLine($"副作用（BuildCheckEffects）：{Effects}（不清 Console、不改项目文件）");
            text.AppendLine($"红主状态 {report.RedItemCount} / 红发现 {report.RedFindingCount} / 问题 {report.Problems.Count} / " +
                            $"校验器失败 {report.Validators.Count(validator => validator.Status == "fail" || validator.Status == "error")}");
            if (result.BaseScan != null)
            {
                text.AppendLine($"基础矩阵耗时：{result.BaseScan.DurationSeconds:0.0} s；场景集 {string.Join("、", result.BaseScan.SceneSet)}");
            }
            text.AppendLine("UI 校验器：" + (result.UiStatus ?? "-") + "；" + FirstLine(result.UiDetail ?? ""));
            text.AppendLine("音频校验器：" + (result.AudioStatus ?? "-") + "；" + FirstLine(result.AudioDetail ?? ""));
            if (result.Imports == null)
            {
                text.AppendLine("导入扫描：没有结果");
            }
            else if (result.Imports.NotRun)
            {
                text.AppendLine("导入扫描：not-run；" + result.Imports.NotRunReason);
            }
            else
            {
                text.AppendLine($"导入扫描：范围 {result.Imports.ScopeCount} 个文件 / {result.Imports.ShaderCount} 个 shader；" +
                                $"shader error 红 {result.Imports.RedShaderErrors} / known {result.Imports.KnownHits}；" +
                                $"导入失败 {result.Imports.ImportFailures.Count}；其他 error 日志 {result.Imports.OtherErrors.Count}；" +
                                $"耗时 {result.Imports.DurationSeconds:0.0} s");
                text.AppendLine($"known 登记：{result.Imports.KnownEntryCount} 条 / {result.Imports.KnownShaderCount} shader");
                foreach (var error in result.Imports.ShaderErrors)
                    text.AppendLine("  " + (error.Known ? "known " : "红 ") + DescribeShaderError(error));
                foreach (string failure in result.Imports.ImportFailures)
                    text.AppendLine("  导入失败：" + failure);
                foreach (string other in result.Imports.OtherErrors.Take(20))
                    text.AppendLine("  其他 error：" + other);
                foreach (string problem in result.Imports.Problems)
                    text.AppendLine("  导入扫描问题：" + problem);
            }
            foreach (string problem in report.Problems)
                text.AppendLine("问题：" + problem);
            foreach (var finding in report.Findings.Where(finding => finding.Red))
                text.AppendLine("红发现：" + MatrixReport.FindingName(finding.Kind) + "；" + finding.Summary);
            foreach (var validator in report.Validators)
                text.AppendLine("校验器 " + validator.Name + "：" + validator.Status + "；" + FirstLine(validator.Detail));
            text.AppendLine("场景打开/恢复：前 " + result.SceneCountBefore + " 个，active=" + result.ActiveSceneBefore +
                            "；后 " + result.SceneCountAfter + " 个，active=" + result.ActiveSceneAfter +
                            (string.IsNullOrEmpty(result.SceneRestoreProblem) ? "；已恢复" : "；" + result.SceneRestoreProblem));
            text.AppendLine("总耗时：" + result.DurationSeconds.ToString("0.0") + " s");
            text.AppendLine("报告：" + result.MarkdownPath + "；" + result.JsonPath);
            return text.ToString();
        }

        static string NormalizePath(string path) =>
            string.IsNullOrEmpty(path) ? "" : path.Replace('\\', '/');

        static string Normalize(string text) =>
            (text ?? "").Replace("\r\n", "\n").Replace("\r", "\n");

        static string FullPath(string projectRelative) =>
            Path.GetFullPath(Path.Combine(Application.dataPath, "..", projectRelative));

        static string ArtifactPath(string root, string name) =>
            NormalizePath(Path.Combine("ArtSource", Path.GetFileName(root), name));
    }
}
