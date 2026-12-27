using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 「资源完备矩阵（full）」的正反例。
    /// 覆盖 known-shader 注册表过滤（构建日志记录中的已知 4 条/3 shader）、UI/音频结果和导入扫描到 validator-issues/finding 的映射，
    /// 以及一次真实 full 夹具运行：注入临时坏 shader + 坏材质，断言报红且可定位、场景恢复、effects 契约、preflight 仍 not-run。
    /// 菜单 JunoFramework/自检工具/正反例：资源完备矩阵（full）；raw 日志写 TestOutput/CheckTests/（可用 CheckTestEvidence.UseOutputRoot 作用域重定向）。
    /// </summary>
    public static class ResourceMatrixFullCheckTest
    {
        const string Tag = "[ResourceMatrixFullCheckTest]";
        const string EvidencePath = "TestOutput/CheckTests/test.resource-matrix-full.log";
        const string ReportFolder = "TestOutput/CheckTests/resource-matrix-full";
        const string FixtureRoot = "Assets/__TmpResourceMatrixFullTest";
        const string BadShaderPath = FixtureRoot + "/Bad.shader";
        const string BadMaterialPath = FixtureRoot + "/Bad.mat";
        const string RockPath = "Assets/ThirdParty/3DGameKit/Art/Shaders/Rock.shader";
        const string StoneworkPath = "Assets/ThirdParty/3DGameKit/Art/Shaders/Stonework.shader";
        const string TerrainPath = "Assets/ThirdParty/3DGameKit/Art/Shaders/Terrain.shader";

        // 已知 shader error 的原文（构建日志记录中的 4 条；shader 名、归一化路径和消息用于过滤回归）。
        const string RockMessage =
            "maximum ps_4_0 sampler register index (16) exceeded at /Documents/JunoFramework-4a/Library/PackageCache/com.unity.render-pipelines.universal@14.0.12/ShaderLibrary/LightCookie/LightCookieInput.hlsl(12) (on d3d11)";
        const string StoneworkLightCookieMessage =
            "maximum ps_4_0 sampler register index (16) exceeded at /Documents/JunoFramework-4a/Library/PackageCache/com.unity.render-pipelines.universal@14.0.12/ShaderLibrary/LightCookie/LightCookieInput.hlsl(12) (on d3d11)";
        const string StoneworkShadowsMessage =
            "maximum ps_4_0 sampler register index (16) exceeded at /Documents/JunoFramework-4a/Library/PackageCache/com.unity.render-pipelines.universal@14.0.12/ShaderLibrary/Shadows.hlsl(54) (on d3d11)";
        const string TerrainMessage =
            "maximum ps_4_0 sampler register index (16) exceeded at /Documents/JunoFramework-4a/Library/PackageCache/com.unity.render-pipelines.universal@14.0.12/ShaderLibrary/LightCookie/LightCookieInput.hlsl(12) (on d3d11)";
        const string RockPattern =
            @"maximum ps_4_0 sampler register index \(16\) exceeded at .*LightCookieInput\.hlsl\(12\)";

        static int _pass, _fail;

        public static void Run()
        {
            CheckTestEvidence.Result evidence = CheckTestEvidence.Capture(RunChecks, EvidencePath, Tag);
            Debug.Log($"{Tag} 证据日志：{evidence.Path}（{evidence.Lines} 行）");
        }

        static void RunChecks()
        {
            _pass = _fail = 0;
            try
            {
                KnownRegistry();
                KnownFilterBoundaries();
                FailurePaths();
                AggregateRuleResults();
                AggregateImportResults();
                EffectsContract();
                FixtureFullRun();
            }
            catch (Exception e)
            {
                Check(false, "意外的异常：" + e);
            }

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
        }

        static void Check(bool ok, string message)
        {
            if (ok)
            {
                _pass++;
                Debug.Log($"{Tag} PASS {message}");
            }
            else
            {
                _fail++;
                Debug.LogError($"{Tag} FAIL {message}");
            }
        }

        static void KnownRegistry()
        {
            var problems = new List<string>();
            var entries = ResourceMatrixFullCheck.LoadKnownEntries(problems);
            Check(problems.Count == 0, "known-shader-errors.json 应能读且无格式问题：" + string.Join("；", problems));
            Check(entries.Count == 4, $"known 登记 {entries.Count} 条，期望 4");
            var names = entries.Select(entry => entry.ShaderName).Distinct(StringComparer.Ordinal).OrderBy(name => name).ToList();
            Check(names.Count == 3 && names.SequenceEqual(new[] { "Custom/MossMask", "Custom/Rock", "Custom/Terrain" }),
                $"known shader 名 {string.Join("、", names)}，期望 3 个（Custom/MossMask、Custom/Rock、Custom/Terrain）");
            Check(entries.All(entry => entry.Owner == "S4" && !string.IsNullOrEmpty(entry.Trigger)),
                "known 登记应全部带 owner=S4 和 trigger");
            Check(File.Exists(FullPath(RockPath)) && File.Exists(FullPath(StoneworkPath)) && File.Exists(FullPath(TerrainPath)),
                "3 个 known shader 文件应实际存在");
            var identities = entries
                .Select(entry => entry.ShaderName + " -> " + entry.ShaderProjectPath)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(value => value, StringComparer.Ordinal)
                .ToList();
            var expectedIdentities = new[]
                {
                    "Custom/MossMask -> " + StoneworkPath,
                    "Custom/Rock -> " + RockPath,
                    "Custom/Terrain -> " + TerrainPath,
                }
                .OrderBy(value => value, StringComparer.Ordinal)
                .ToList();
            Check(identities.SequenceEqual(expectedIdentities),
                "registry 的 shader 路径应按内容根归一化成工程路径：" + string.Join("；", identities));
            Check(entries.All(entry => entry.ContentRoot == "Assets/ThirdParty/3DGameKit"),
                "known 登记应记录所属内容根（manifest.Root）");

            var records = new List<ResourceMatrixFullCheck.ShaderErrorRecord>
            {
                Record("Custom/Rock", RockPath, RockMessage),
                Record("Custom/MossMask", StoneworkPath, StoneworkLightCookieMessage),
                Record("Custom/MossMask", StoneworkPath, StoneworkShadowsMessage),
                Record("Custom/Terrain", TerrainPath, TerrainMessage),
            };
            ResourceMatrixFullCheck.ClassifyKnown(entries, records);
            Check(records.All(record => record.Known), "构建日志里的已知 4 条原文应全部命中 known");
            Check(records.All(record => record.KnownOwner == "S4"), "命中记录应带 owner=S4");

            var imports = new ResourceMatrixFullCheck.ImportScanResult
            {
                ScopeCount = 4,
                ShaderCount = 3,
                KnownEntries = entries,
                KnownEntryCount = entries.Count,
                KnownShaderCount = names.Count,
                ShaderErrors = records,
                KnownHits = records.Count,
            };
            MatrixInput input = MinimalInput();
            input.Validators.Add(new MatrixValidatorIssue
            {
                Name = "ui-assets", Status = "not-run", Detail = "not-run; see preflight.ui-assets",
            });
            input.Validators.Add(new MatrixValidatorIssue
            {
                Name = "audio", Status = "not-run", Detail = "not-run; see preflight.audio",
            });
            ResourceMatrixFullCheck.ApplyImportResults(input, imports);
            MatrixReport report = ResourceMatrixCore.Build(input);
            Check(report.Findings.Where(finding => finding.Kind == MatrixFindingKind.ImportError)
                    .All(finding => !finding.Red),
                "只有 4 条 known 时 import-error 不应红：" +
                string.Join("；", report.Findings.Where(finding => finding.Kind == MatrixFindingKind.ImportError && finding.Red)
                    .Select(finding => finding.Summary)));
            Check(report.Pass, "只有 4 条 known 时总体应 PASS：" + string.Join("；", report.Problems));
            MatrixFinding knownFinding = report.Findings.Single(finding =>
                finding.Kind == MatrixFindingKind.ImportError && finding.Status == "report" &&
                finding.Summary.Contains("命中 4 条"));
            Check(knownFinding.Items.Count == 4, $"known 报告 finding 应有 4 条明细，实际 {knownFinding.Items.Count}");
        }

        static void KnownFilterBoundaries()
        {
            var entries = ResourceMatrixFullCheck.LoadKnownEntries(new List<string>());
            Check(ResourceMatrixFullCheck.NormalizeShaderProjectPath("Assets/ThirdParty/3DGameKit", "Art/Shaders/Rock.shader") == RockPath,
                "内容根相对 shader 路径应归一化成工程路径");
            Check(ResourceMatrixFullCheck.NormalizeShaderProjectPath("Assets/ThirdParty/3DGameKit", RockPath) == RockPath,
                "已是 Assets/ 的 shader 路径不应重复拼内容根");

            Check(ResourceMatrixFullCheck.IsKnown(entries, "Custom/Rock", RockPath, RockMessage),
                "registry 的 shaderName + 归一化路径 + message 应命中 known");
            Check(!ResourceMatrixFullCheck.IsKnown(entries, "Custom/Other", RockPath, RockMessage),
                "同一条 message、只换 shader 名（路径仍对）不应命中 known");
            Check(!ResourceMatrixFullCheck.IsKnown(entries, "Custom/Rock", BadShaderPath, RockMessage),
                "同一条 message、同 shaderName，只换 asset 路径不应命中 known（换路径要红）");
            Check(!ResourceMatrixFullCheck.IsKnown(entries, "Custom/Rock", "", RockMessage),
                "缺 asset 路径时不应命中带路径的登记");
            Check(ResourceMatrixFullCheck.IsKnown(entries, "Custom/Rock", RockPath.ToUpperInvariant(), RockMessage),
                "AssetDatabase 路径在 Windows 上不区分大小写（同 SourceManifests 口径）");
            Check(!ResourceMatrixFullCheck.IsKnown(entries, "Custom/Other", BadShaderPath, RockMessage),
                "message 对但 shader 名/路径都对不上时不应命中 known");
            Check(!ResourceMatrixFullCheck.IsKnown(entries, "Custom/Rock", RockPath,
                    RockMessage.Replace("exceeded", "exceeded!")),
                "messagePattern 有一处改坏就不应命中 known（新错误要红）");
            Check(!ResourceMatrixFullCheck.IsKnown(entries, "Custom/Rock", RockPath,
                    "undeclared identifier '_Bogus' at /x/Rock.shader(10)"),
                "known shader 上的新 shader error 不应被 known 吞掉");
            string truncated = RockMessage.Substring(0, RockMessage.IndexOf(" at ", StringComparison.Ordinal));
            Check(!truncated.Contains(" at ") && ResourceMatrixFullCheck.IsKnown(entries, "Custom/Rock", RockPath, truncated),
                "ShaderUtil 截断掉位置的消息应仍能按 pattern 前缀命中 known");
            Check(!ResourceMatrixFullCheck.IsKnown(entries, "Custom/Rock", RockPath,
                    truncated.Replace("(16)", "(17)")),
                "截断消息的 pattern 前缀不匹配时不应命中 known");

            // 身份字段只有一半时按有的那半边匹配（M1 修复口径）：只有 shader → 只比路径；只有 shaderName → 只比名字。
            var pathOnly = new ResourceMatrixFullCheck.KnownShaderError
            {
                Shader = "Art/Shaders/Rock.shader",
                ContentRoot = "Assets/ThirdParty/3DGameKit",
                ShaderProjectPath = ResourceMatrixFullCheck.NormalizeShaderProjectPath(
                    "Assets/ThirdParty/3DGameKit", "Art/Shaders/Rock.shader"),
                Pattern = RockPattern,
                Regex = new Regex(RockPattern, RegexOptions.CultureInvariant),
                Reason = "fixture path-only",
                Owner = "S4",
            };
            var pathOnlyEntries = new List<ResourceMatrixFullCheck.KnownShaderError> { pathOnly };
            Check(ResourceMatrixFullCheck.IsKnown(pathOnlyEntries, "", RockPath, RockMessage),
                "只有 shader 没有 shaderName 的登记也应按归一化路径命中 known");
            Check(!ResourceMatrixFullCheck.IsKnown(pathOnlyEntries, "", BadShaderPath, RockMessage),
                "只有 shader 路径的登记换路径后必须不命中");
            Check(ResourceMatrixFullCheck.IsKnown(pathOnlyEntries, "Custom/Rock", RockPath, RockMessage),
                "只有路径的登记按归一化路径命中（shaderName 不参与身份）");

            var nameOnly = new ResourceMatrixFullCheck.KnownShaderError
            {
                ShaderName = "Custom/Rock",
                Pattern = RockPattern,
                Regex = new Regex(RockPattern, RegexOptions.CultureInvariant),
            };
            Check(ResourceMatrixFullCheck.IsKnown(new List<ResourceMatrixFullCheck.KnownShaderError> { nameOnly },
                    "Custom/Rock", BadShaderPath, RockMessage),
                "只有 shaderName 的登记应按名字命中（路径不参与）");
        }

        /// <summary>
        /// 失败路径的反例：registry 缺失（S2）和 ShaderUtil/log 无法归因（S1）都必须是 FAIL 类 problem/红 finding，
        /// 不能静默跳过或降级成“只报告”。全部用内存/不存在的路径，不写资产。
        /// </summary>
        static void FailurePaths()
        {
            var missingProblems = new List<string>();
            var missingEntries = new List<ResourceMatrixFullCheck.KnownShaderError>();
            ResourceMatrixFullCheck.LoadKnownEntriesFromRoot("Assets/__TmpNoSuchContentRoot", missingEntries, missingProblems);
            Check(missingEntries.Count == 0 &&
                  missingProblems.Any(problem => problem.StartsWith("KNOWN-SHADER-MISSING", StringComparison.Ordinal)),
                "registry 缺失不能静默跳过，应写 KNOWN-SHADER-MISSING：" + string.Join("；", missingProblems));
            MatrixInput missingInput = MinimalInput();
            ResourceMatrixFullCheck.ApplyImportResults(missingInput, new ResourceMatrixFullCheck.ImportScanResult
            {
                Problems = missingProblems,
            });
            Check(!ResourceMatrixCore.Build(missingInput).Pass,
                "KNOWN-SHADER-MISSING 必须让 full 总体 FAIL");

            var shaderProblems = new List<string>();
            ResourceMatrixFullCheck.CollectShaderUtilErrors(
                new List<string> { "Assets/__TmpNoSuchShader.shader" },
                new List<ResourceMatrixFullCheck.ShaderErrorRecord>(),
                new ResourceMatrixFullCheck.ImportScanResult { Problems = shaderProblems });
            Check(shaderProblems.Any(problem => problem.StartsWith("SHADER-MESSAGES-FAILED", StringComparison.Ordinal)),
                "单个 shader 查不了 ShaderUtil 消息时应写 SHADER-MESSAGES-FAILED：" + string.Join("；", shaderProblems));
            MatrixInput shaderInput = MinimalInput();
            ResourceMatrixFullCheck.ApplyImportResults(shaderInput, new ResourceMatrixFullCheck.ImportScanResult
            {
                Problems = shaderProblems,
            });
            Check(!ResourceMatrixCore.Build(shaderInput).Pass,
                "SHADER-MESSAGES-FAILED 必须让 full 总体 FAIL");

            var otherResult = new ResourceMatrixFullCheck.ImportScanResult();
            ResourceMatrixFullCheck.CollectLogError(
                "NullReferenceException: fixture unattributed import error",
                null,
                new Dictionary<string, string>(StringComparer.Ordinal),
                new List<ResourceMatrixFullCheck.ShaderErrorRecord>(),
                otherResult,
                new HashSet<string>(StringComparer.Ordinal));
            Check(otherResult.OtherErrors.Count == 1 &&
                  otherResult.Problems.Any(problem => problem.StartsWith("IMPORT-UNATTRIBUTED", StringComparison.Ordinal)),
                "无法归因的导入期 error 日志应写 IMPORT-UNATTRIBUTED：" + string.Join("；", otherResult.Problems));
            MatrixInput otherInput = MinimalInput();
            ResourceMatrixFullCheck.ApplyImportResults(otherInput, otherResult);
            MatrixReport otherReport = ResourceMatrixCore.Build(otherInput);
            Check(!otherReport.Pass &&
                  otherReport.Findings.Any(finding => finding.Kind == MatrixFindingKind.ImportError &&
                                                      finding.Red && finding.Status == "fail" &&
                                                      finding.Summary.Contains("IMPORT-UNATTRIBUTED")),
                "无法归因的 error 日志必须让 full 总体 FAIL 并有红 finding");
        }

        static void AggregateRuleResults()
        {
            MatrixInput passInput = MinimalInput();
            passInput.Validators.Add(new MatrixValidatorIssue
            {
                Name = "ui-assets", Status = "not-run", Detail = "not-run; see preflight.ui-assets",
            });
            passInput.Validators.Add(new MatrixValidatorIssue
            {
                Name = "audio", Status = "not-run", Detail = "not-run; see preflight.audio",
            });
            ResourceMatrixFullCheck.ApplyRuleResults(passInput, "pass", "界面资源规矩检查通过（fixture）",
                "pass", "声音规矩检查通过（fixture）");
            MatrixReport passReport = ResourceMatrixCore.Build(passInput);
            Check(passReport.Validators.Count(validator => validator.Name == "ui-assets") == 1 &&
                  passReport.Validators.Single(validator => validator.Name == "ui-assets").Status == "pass",
                "ApplyRuleResults 应替换 ui-assets 的 not-run，且只留一条");
            Check(passReport.Validators.Single(validator => validator.Name == "audio").Status == "pass",
                "ApplyRuleResults 应替换 audio 的 not-run 为 pass");
            Check(passReport.Pass, "UI/音频都 pass 时不应让矩阵 FAIL：" + string.Join("；", passReport.Problems));

            MatrixInput failInput = MinimalInput();
            ResourceMatrixFullCheck.ApplyRuleResults(failInput, "fail", "界面资源规矩不通过：fixture",
                "error", "声音规矩检查没跑成：fixture");
            MatrixReport failReport = ResourceMatrixCore.Build(failInput);
            Check(failReport.Validators.Single(validator => validator.Name == "ui-assets").Status == "fail" &&
                  failReport.Validators.Single(validator => validator.Name == "audio").Status == "error",
                "UI fail / 音频 error 应原样进 validator-issues");
            Check(!failReport.Pass, "validator fail/error 必须让 full 总体 FAIL");
        }

        static void AggregateImportResults()
        {
            MatrixInput redInput = MinimalInput();
            redInput.Findings.Add(new MatrixFindingInput
            {
                Kind = MatrixFindingKind.ImportError, Red = false, Status = "not-run",
                Summary = "preflight 的导入错误 not-run", Items = new List<string>(),
            });
            var redImports = new ResourceMatrixFullCheck.ImportScanResult
            {
                ScopeCount = 2,
                ShaderCount = 1,
                KnownEntryCount = 4,
                KnownShaderCount = 3,
            };
            redImports.ShaderErrors.Add(Record("JunoFramework/__TmpFullCheck/BadShader", BadShaderPath,
                "Parse error: syntax error, unexpected '}' at line 7"));
            redImports.ShaderErrors.Add(Record("Custom/Rock", RockPath, RockMessage));
            ResourceMatrixFullCheck.ClassifyKnown(
                ResourceMatrixFullCheck.LoadKnownEntries(new List<string>()), redImports.ShaderErrors);
            redImports.KnownHits = redImports.ShaderErrors.Count(record => record.Known);
            ResourceMatrixFullCheck.ApplyImportResults(redInput, redImports);
            MatrixReport redReport = ResourceMatrixCore.Build(redInput);
            MatrixFinding redFinding = redReport.Findings.FirstOrDefault(finding =>
                finding.Kind == MatrixFindingKind.ImportError && finding.Red);
            Check(redFinding != null && redFinding.Status == "fail",
                "一个新 shader error 应映射成 import-error 红/fail");
            Check(redFinding != null && redFinding.Items.Any(item => item.Contains(BadShaderPath)),
                "红 finding 明细应能定位到临时 shader 路径");
            Check(!redReport.Pass, "新 shader error 必须让 full 总体 FAIL");
            Check(!redReport.Findings.Any(finding => finding.Kind == MatrixFindingKind.ImportError &&
                                                     finding.Status == "not-run"),
                "full 跑过后不应再留 preflight 的 import-error not-run");

            MatrixInput failureInput = MinimalInput();
            var failureImports = new ResourceMatrixFullCheck.ImportScanResult { ScopeCount = 1 };
            failureImports.ImportFailures.Add($"{BadMaterialPath}：Unknown error occurred while loading '{BadMaterialPath}'");
            ResourceMatrixFullCheck.ApplyImportResults(failureInput, failureImports);
            MatrixReport failureReport = ResourceMatrixCore.Build(failureInput);
            Check(!failureReport.Pass &&
                  failureReport.Findings.Any(finding => finding.Kind == MatrixFindingKind.ImportError && finding.Red &&
                                                        finding.Items.Any(item => item.Contains(BadMaterialPath))),
                "受控重导入失败应映射成红 finding 且带失败路径");

            MatrixInput notRunInput = MinimalInput();
            ResourceMatrixFullCheck.ApplyImportResults(notRunInput, new ResourceMatrixFullCheck.ImportScanResult
            {
                NotRun = true,
                NotRunReason = "fixture: ShaderUtil 不可用",
            });
            MatrixReport notRunReport = ResourceMatrixCore.Build(notRunInput);
            Check(notRunReport.Pass && notRunReport.Findings.Any(finding =>
                    finding.Kind == MatrixFindingKind.ImportError && finding.Status == "not-run"),
                "API 不可用时 import-error 必须标 not-run，不能降级成红或静默通过");
        }

        static void EffectsContract()
        {
            BuildCheckEffects effects = ResourceMatrixFullCheck.Effects;
            Check((effects & BuildCheckEffects.ReadOnly) == 0, "full 的 effects 不能含 ReadOnly");
            Check((effects & BuildCheckEffects.OpensScenes) != 0, "full 会跑 UI/音频规矩，effects 必须含 OpensScenes");
            Check((effects & BuildCheckEffects.WritesLibraryFiles) != 0,
                "full 会重导入/打包图集，effects 必须含 WritesLibraryFiles");
            Check((effects & BuildCheckEffects.ClearsConsole) == 0,
                "full 不清 Console（保留现场），effects 不应含 ClearsConsole");
            Check((effects & BuildCheckEffects.ModifiesProject) == 0,
                "full 不改项目文件，effects 不应含 ModifiesProject");
        }

        static void FixtureFullRun()
        {
            Scene original = SceneManager.GetActiveScene();
            bool ran = false;
            ResourceMatrixFullCheck.FullResult result = null;
            string reportFolder = null;
            try
            {
                CreateFixture();
                Check(AssetDatabase.LoadAssetAtPath<Shader>(BadShaderPath) == null ||
                      ShaderUtil.ShaderHasError(AssetDatabase.LoadAssetAtPath<Shader>(BadShaderPath)),
                    "临时坏 shader 应导入为编译错误状态");

                reportFolder = CheckTestEvidence.ResolvePath(ReportFolder);
                string baseMatrix = ResourceMatrixScanner.ReportFolder + "/resource-matrix.json";
                string baseMatrixBefore = ReadIfExists(baseMatrix);
                string ambientOverride = CheckTestEvidence.OutputRootOverride;
                string ambientEnvironment = Environment.GetEnvironmentVariable(
                    CheckTestEvidence.OutputRootEnvironmentVariable);
                using (CheckTestEvidence.UseOutputRoot(ambientOverride))
                using (CheckTestEvidence.UseOutputRootEnvironment(ambientEnvironment))
                {
                    result = ResourceMatrixFullCheck.Run(new ResourceMatrixFullCheck.Options
                    {
                        IncludeProjectContent = false,
                        IncludeProjectShaders = false,
                        RunUiAudio = true,
                        ExtraPaths = new List<string> { BadShaderPath, BadMaterialPath },
                    }, reportFolder);
                }
                ran = true;

                Check(result.Imports != null && !result.Imports.NotRun,
                    "受控重导入应跑成（不是 not-run）：" + result.Imports?.NotRunReason);
                Check(result.Imports != null && result.Imports.KnownEntryCount == 4 &&
                      result.Imports.KnownShaderCount == 3,
                    $"full 应真实读到 known 登记 4 条 / 3 shader，实际 {result.Imports?.KnownEntryCount} / {result.Imports?.KnownShaderCount}");
                Check(result.Imports != null && result.Imports.ScopeCount == 2,
                    $"夹具范围应只重导入 2 个文件（坏 shader + 坏材质），实际 {result.Imports?.ScopeCount}");
                Check(result.Imports != null && result.Imports.ShaderErrors.Any(record =>
                        !record.Known && record.AssetPath.EndsWith("Bad.shader", StringComparison.Ordinal)),
                    "坏 shader 的 shader error 必须作为红记录（AssetPath 可定位）：" +
                    string.Join("；", result.Imports?.ShaderErrors.Select(record => record.AssetPath + " known=" + record.Known)));

                MatrixFinding shaderFinding = result.Report.Findings.FirstOrDefault(finding =>
                    finding.Kind == MatrixFindingKind.ImportError && finding.Red &&
                    finding.Items.Any(item => item.Contains("Bad.shader")));
                Check(shaderFinding != null && shaderFinding.Status == "fail",
                    "full 报告必须有红 import-error 且明细定位到 Bad.shader");
                MatrixFinding failureFinding = result.Report.Findings.FirstOrDefault(finding =>
                    finding.Kind == MatrixFindingKind.ImportError && finding.Red &&
                    finding.Items.Any(item => item.Contains("Bad.mat")));
                Check(failureFinding != null,
                    "坏材质的受控重导入失败必须红且定位到 Bad.mat：" +
                    string.Join("；", result.Report.Findings.Where(finding => finding.Kind == MatrixFindingKind.ImportError)
                        .Select(finding => finding.Status + ":" + finding.Summary)));
                Check(!result.Report.Pass, "注入坏 shader/坏材质时 full 必须 FAIL");

                Check(result.Report.Validators.Single(validator => validator.Name == "ui-assets").Status != "not-run",
                    "full 必须真实跑 UiAssetRules 并填 ui-assets（不能留 preflight 的 not-run）");
                Check(result.Report.Validators.Single(validator => validator.Name == "audio").Status != "not-run",
                    "full 必须真实跑 AudioRules 并填 audio（不能留 preflight 的 not-run）");
                Check(result.UiStatus == "pass" || result.UiStatus == "fail" || result.UiStatus == "error",
                    $"UI 规则状态 {result.UiStatus} 应是真实运行结果");
                Check(result.AudioStatus == "pass" || result.AudioStatus == "fail" || result.AudioStatus == "error",
                    $"音频规则状态 {result.AudioStatus} 应是真实运行结果");
                if (result.UiStatus != "error")
                    Check(result.UiDetail != null && result.UiDetail.Contains("界面资源规矩"),
                        "UI 的真实 pass/fail detail 应是 UiAssetRules 的报告/问题清单：" + result.UiDetail);
                if (result.AudioStatus != "error")
                    Check(result.AudioDetail != null && result.AudioDetail.Contains("声音规矩"),
                        "音频的真实 pass/fail detail 应是 AudioRules 的报告/问题清单：" + result.AudioDetail);

                Check(result.ActiveSceneBefore == result.ActiveSceneAfter &&
                      result.SceneCountBefore == result.SceneCountAfter && result.SceneRestoreProblem == null,
                    $"full 后场景应恢复：前 {result.SceneCountBefore} 个 active={result.ActiveSceneBefore}；" +
                    $"后 {result.SceneCountAfter} 个 active={result.ActiveSceneAfter}；problem={result.SceneRestoreProblem}");
                Check(result.Report.Problems.All(problem => !problem.StartsWith("SCENE-RESTORE", StringComparison.Ordinal)),
                    "报告里不应有 SCENE-RESTORE 问题");

                Check(result.BaseScan != null &&
                      result.BaseScan.Report.Findings.Any(finding => finding.Kind == MatrixFindingKind.ImportError &&
                                                                     finding.Status == "not-run"),
                    "preflight/只读矩阵的 import-error 必须仍是 not-run");
                Check(result.BaseScan != null &&
                      result.BaseScan.Report.Validators.Single(validator => validator.Name == "ui-assets").Status == "not-run" &&
                      result.BaseScan.Report.Validators.Single(validator => validator.Name == "audio").Status == "not-run",
                    "preflight/只读矩阵的 ui-assets/audio 必须仍是 not-run");
                Check(ReadIfExists(baseMatrix) == baseMatrixBefore,
                    "full 不应覆盖只读矩阵的 resource-matrix.json");

                Check(File.Exists(result.JsonPath) && File.Exists(result.MarkdownPath) && File.Exists(result.LogPath),
                    "full 应写 .json/.md/.log 三份报告");
                Check(ReadIfExists(result.JsonPath).Contains("\"pass\": false"), "full JSON 应记录 pass=false");
                Check(ReadIfExists(result.JsonPath).Contains("Bad.shader"),
                    "full JSON 的 finding 明细应能定位到 Bad.shader");
                Check(ReadIfExists(result.MarkdownPath).Contains("**FAIL**") &&
                      ReadIfExists(result.MarkdownPath).Contains("import-error"),
                    "full Markdown 应显示总体 FAIL 和 import-error 红行（明细在 JSON/日志）");
                Check(ReadIfExists(result.LogPath).Contains("Bad.shader") &&
                      ReadIfExists(result.LogPath).Contains("Bad.mat"),
                    "full 日志应能定位到注入的 Bad.shader/Bad.mat");
                Check(ResourceMatrixCore.Build(result.Input).ToJson() == result.Report.ToJson(),
                    "同一输入再次 Build 的 JSON 应字节一致");
                Check(result.LogPath.EndsWith("/resource-matrix-full.log", StringComparison.Ordinal) &&
                      result.MarkdownPath.EndsWith("/resource-matrix-full.md", StringComparison.Ordinal) &&
                      result.JsonPath.EndsWith("/resource-matrix-full.json", StringComparison.Ordinal),
                    "full 报告文件名不能和只读矩阵的 resource-matrix.* 混用");

                Debug.Log($"{Tag} full 夹具运行：耗时 {result.DurationSeconds:0.0} s；导入 {result.Imports.DurationSeconds:0.0} s；" +
                          $"shader 红 {result.Imports.RedShaderErrors} / known {result.Imports.KnownHits}；" +
                          $"导入失败 {result.Imports.ImportFailures.Count}；UI {result.UiStatus} / 音频 {result.AudioStatus}；" +
                          $"判定 {(result.Report.Pass ? "PASS" : "FAIL")}");
            }
            catch (Exception e)
            {
                Check(false, "full 夹具运行异常：" + e);
            }
            finally
            {
                try
                {
                    AssetDatabase.DeleteAsset(FixtureRoot);
                    AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                }
                catch (Exception e)
                {
                    Check(false, "清理临时夹具失败：" + e.Message);
                }
                if (original.IsValid() && original.isLoaded) SceneManager.SetActiveScene(original);
            }

            Check(!Directory.Exists(FullPath(FixtureRoot)) && !File.Exists(FullPath(FixtureRoot + ".meta")),
                "临时夹具目录和 .meta 必须删除干净");
            if (ran) Debug.Log($"{Tag} full 夹具结束：输出 {reportFolder}/resource-matrix-full.*");
        }

        static void CreateFixture()
        {
            string folder = FullPath(FixtureRoot);
            if (Directory.Exists(folder)) AssetDatabase.DeleteAsset(FixtureRoot);
            Directory.CreateDirectory(folder);
            File.WriteAllText(FullPath(BadShaderPath),
                "Shader \"Tmp/Broken\"\n" +
                "{\n" +
                "    SubShader\n" +
                "    {\n" +
                "        Pass\n" +
                "        {\n" +
                "            #pragma vertex vert\n" +
                "            void vert() { this is broken; }\n" +
                "        }\n" +
                "    }\n" +
                "}\n", new UTF8Encoding(false));
            File.WriteAllText(FullPath(BadMaterialPath),
                "%YAML 1.1\n" +
                "%TAG !u! tag:unity3d.com,2011:\n" +
                "--- !u!21 &2100000\n" +
                "Material:\n" +
                "  m_Name: Bad\n" +
                "  m_Shader: {fileID: 0}\n" +
                "  broken: [unclosed\n", new UTF8Encoding(false));
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            AssetDatabase.ImportAsset(BadShaderPath, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
            AssetDatabase.ImportAsset(BadMaterialPath, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
        }

        static ResourceMatrixFullCheck.ShaderErrorRecord Record(string shaderName, string assetPath, string message) =>
            new ResourceMatrixFullCheck.ShaderErrorRecord
            {
                ShaderName = shaderName,
                AssetPath = assetPath,
                Message = message,
                FromLog = true,
            };

        /// <summary>聚合映射用最小矩阵：1 组 1 个可解析条目，无内容根/expected，默认 PASS 基线。</summary>
        static MatrixInput MinimalInput()
        {
            return new MatrixInput
            {
                Groups = { new MatrixGroupInput { Name = "Main", EntryCount = 1 } },
                Entries =
                {
                    new MatrixEntryInput
                    {
                        Group = "Main",
                        Guid = "11111111111111111111111111111111",
                        Address = "Main/Ok",
                        AssetPath = "Assets/Fixture/Ok.mat",
                        Resolves = true,
                    },
                },
            };
        }

        static string ReadIfExists(string relative)
        {
            string full = FullPath(relative);
            return File.Exists(full) ? File.ReadAllText(full) : "";
        }

        static string FullPath(string projectRelative) =>
            Path.GetFullPath(Path.Combine(Application.dataPath, "..", projectRelative));
    }
}
