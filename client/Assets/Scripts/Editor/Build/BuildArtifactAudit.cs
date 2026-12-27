using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 构建产物完整性检查：只记录和核对（plan §4.2 原生插件 / §7 六链路）。
    /// 不 include/exclude、不改 Assets/Plugins/**。
    /// Windows：exe + *_Data/Managed；Android：APK 必需 .so、lib/&lt;abi&gt;、assets/bin/Data、Gradle 合并清单里的 androidlib；
    /// WebGL：wasm/data/framework.js/loader.js + inventory 的 jslib 导出正/负核对（启用必在、AppUpdate 关闭必不在，
    /// 规则 BUILD-ARTIFACT-JSLIB-MISSING/UNEXPECTED，plan §4.4）。
    /// 另含 plan §4.2 的程序集审计（AuditManagedAssemblies）：expected 由 plan + development + Optional profile 推导，
    /// actual 只认打包/构建后副本；失败用结构化 AuditIssue/规则 ID，由 ProductBuildRunner 汇总并隔离输出。
    /// 文件夹 hash 按 plan §7.2：相对路径\0大小\0小写 sha256\n（UTF-8/LF），排除调试/日志/缓存/清单自身。
    /// </summary>
    public static class BuildArtifactAudit
    {
        public const string ManifestFileName = "junoframework-build-manifest.json";

        /// <summary>程序集审计（plan §4.2）与 jslib 审计（plan §4.4）的规则 ID。</summary>
        public static class AuditRules
        {
            public const string Unexpected = "BUILD-ARTIFACT-UNEXPECTED";
            public const string Missing = "BUILD-ARTIFACT-MISSING";
            public const string Unreadable = "BUILD-ARTIFACT-UNREADABLE";
            /// <summary>enabled 的 WebGL jslib 导出没进 framework.js。</summary>
            public const string JslibMissing = "BUILD-ARTIFACT-JSLIB-MISSING";
            /// <summary>未启用的 jslib（AppUpdate 关闭）导出仍出现在 framework.js。</summary>
            public const string JslibUnexpected = "BUILD-ARTIFACT-JSLIB-UNEXPECTED";
        }

        const string AppUpdateModuleId = "game-app-update";

        /// <summary>一条程序集审计问题（结构化；runner 按 RuleId 加错，CLI 据此 exit 1）。</summary>
        public sealed class AuditIssue
        {
            public string RuleId = "";
            public string Message = "";
            public string Path = "";
        }

        /// <summary>actual 源覆盖（dry run/负例用）：ActualPath 是绝对/相对项目根的文件或目录，ActualKind 是下面三个之一。</summary>
        public sealed class ManagedAssemblyAuditOptions
        {
            public const string ManagedDirectory = "managed-dir";
            public const string ScriptingAssembliesJson = "scripting-json";
            public const string Apk = "apk";

            public string ActualPath;
            public string ActualKind;
        }

        /// <summary>程序集审计结果：expected/actual 都排序；Ok = 没有 issue；ExitCode 供 CLI/证据核对。</summary>
        public sealed class ManagedAssemblyAuditResult
        {
            public string Source = "";
            public string ActualKind = "";
            public List<string> Expected = new List<string>();
            public List<string> Actual = new List<string>();
            public List<AuditIssue> Issues = new List<AuditIssue>();
            public bool Ok => Issues.Count == 0;
            public int ExitCode => Ok ? 0 : 1;
        }

        public sealed class Artifact
        {
            public string Path = "";
            public string Kind = "";
            public long Size;
            public string Sha256 = "";
        }

        static readonly Regex JslibExport = new Regex(@"(?m)^\s*([A-Za-z_][A-Za-z0-9_]*)\s*:\s*function\b",
            RegexOptions.Compiled);

        public static bool Audit(BuildTarget target, string outputPath, BuildPlan plan,
            out List<Artifact> artifacts, out List<string> warnings, out List<string> problems)
        {
            artifacts = new List<Artifact>();
            warnings = new List<string>();
            problems = new List<string>();
            if (plan == null || !plan.IsProduct)
                problems.Add("产物审计没有产品 BuildPlan。");
            // 必需文件按产品计划的 backend 选，不能把 Windows 写死 Managed、Android 写死 IL2CPP/arm64。
            string backend = plan?.Product?.ScriptingBackend;
            if (backend != "Mono" && backend != "IL2CPP")
            {
                problems.Add($"BUILD-ARTIFACT：产品计划的 scriptingBackend=\"{backend}\" 不认识，无法按 backend 审计产物。");
                return false;
            }
            LogNativePlugins(plan, target, problems);
            switch (target)
            {
                case BuildTarget.StandaloneWindows64:
                    AuditWindows(outputPath, backend, artifacts, problems);
                    break;
                case BuildTarget.Android:
                    AuditAndroid(outputPath, backend, plan, artifacts, problems);
                    break;
                case BuildTarget.WebGL:
                    AuditWebGL(outputPath, plan, artifacts, warnings, problems);
                    break;
                default:
                    problems.Add($"产物审计还不认识平台 {target}。");
                    break;
            }
            return problems.Count == 0;
        }

        static void LogNativePlugins(BuildPlan plan, BuildTarget target, List<string> problems)
        {
            var plugins = plan?.NativePlugins ?? new List<BuildPlanNativePlugin>();
            if (plugins.Count == 0)
            {
                Debug.Log("[Build] Native plugins: 无（这个产品没有声明原生插件）");
                return;
            }
            foreach (var plugin in plugins)
            {
                bool applies = plugin.Platforms != null && plugin.Platforms.Contains(target.ToString());
                bool exists = !string.IsNullOrEmpty(plugin.Path) && BuildPaths.Exists(plugin.Path);
                string state = applies ? (exists ? "在" : "声明了但文件不存在") : "不属于这个平台";
                Debug.Log($"[Build] Native plugins: {plugin.Path}（platforms={string.Join(",", plugin.Platforms ?? new List<string>())}，" +
                          $"owner={plugin.Owner}，{state}）");
                if (applies && !exists)
                    problems.Add($"MOD-NATIVE：产品声明的原生插件 {plugin.Path} 不存在。");
            }
        }

        // ---- 程序集审计（plan §4.2）----

        /// <summary>
        /// 计划 vs 实际程序集审计。expected 公式（plan §4.2）：
        /// <code>
        /// hot = HotAssembliesForPlan(plan, development)
        /// expected = plan.Assemblies.Compile
        /// if (development) expected += plan.Assemblies.Optional
        /// else             expected -= CodeRules.DevOnlyAssemblies()
        /// expected += hot
        /// expected += { "JunoFramework.Protocol" }   // 唯一精确例外；M20/B2 移除
        /// FrameworkOnly 再减 JunoFramework.Tests.Gameplay
        /// </code>
        /// actual 只认打包/构建后副本（见 <see cref="ReadActualAssemblies"/>），所有源都过滤 JunoFramework.*。
        /// 读不到 actual 只报 UNREADABLE（fail-closed），不把 expected 全部误报成 MISSING。
        /// options 供 dry run/负例指定外部 actual 路径；正常构建不传。
        /// </summary>
        public static ManagedAssemblyAuditResult AuditManagedAssemblies(BuildPlan plan, BuildTarget target,
            string outputPath, bool development, ManagedAssemblyAuditOptions options = null)
        {
            var result = new ManagedAssemblyAuditResult();
            if (plan == null || !plan.IsProduct || plan.Product == null)
            {
                result.Issues.Add(new AuditIssue
                {
                    RuleId = AuditRules.Unreadable,
                    Message = "没有产品 BuildPlan，无法推导 expected 程序集。",
                });
                return LogManagedAudit(result);
            }
            string backend = plan.Product.ScriptingBackend;
            if (backend != "Mono" && backend != "IL2CPP")
            {
                result.Issues.Add(new AuditIssue
                {
                    RuleId = AuditRules.Unreadable,
                    Message = $"产品计划的 scriptingBackend=\"{backend}\" 不认识，无法选 actual 源。",
                    Path = outputPath ?? "",
                });
                return LogManagedAudit(result);
            }

            result.Expected = ExpectedAssemblies(plan, development);
            if (result.Expected.Count == 0)
            {
                // expected 为空等于“计划里没有程序集”，任何 actual 都会被判 UNEXPECTED；这是计划错误，fail-closed。
                result.Issues.Add(new AuditIssue
                {
                    RuleId = AuditRules.Unreadable,
                    Message = "计划推导出的 expected 程序集为空，拒绝给出审计结论。",
                    Path = outputPath ?? "",
                });
                return LogManagedAudit(result);
            }

            if (!ReadActualAssemblies(target, outputPath, backend, options, out string kind, out string source,
                    out List<string> actual, out string problem))
            {
                result.ActualKind = kind ?? "";
                result.Source = source ?? "";
                result.Issues.Add(new AuditIssue
                {
                    RuleId = AuditRules.Unreadable,
                    Message = problem,
                    Path = source ?? outputPath ?? "",
                });
                return LogManagedAudit(result);
            }

            result.ActualKind = kind;
            result.Source = source;
            result.Actual = actual;
            result.Issues.AddRange(CompareManagedAssemblies(result.Expected, result.Actual, kind, source));
            return LogManagedAudit(result);
        }

        /// <summary>按 plan 的 hotOrder 过滤 DevOnly；不读 BuildPlanScope 的静态 _current（独立 dry run 会取错）。</summary>
        internal static List<string> HotAssembliesForPlan(BuildPlan plan, bool development)
        {
            var hot = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (BuildPlanHotEntry entry in plan?.HotUpdate?.HotOrder ?? new List<BuildPlanHotEntry>())
            {
                if (entry == null || string.IsNullOrWhiteSpace(entry.Name)) continue;
                if (entry.DevOnly && !development) continue;
                if (seen.Add(entry.Name)) hot.Add(entry.Name);
            }
            return hot;
        }

        /// <summary>plan §4.2 的 expected 公式；排序、去重。internal 供 CheckTest 用纯数据验证正反例。</summary>
        internal static List<string> ExpectedAssemblies(BuildPlan plan, bool development)
        {
            var expected = new HashSet<string>(StringComparer.Ordinal);
            foreach (string assembly in plan?.Assemblies?.Compile ?? new List<string>())
                if (!string.IsNullOrWhiteSpace(assembly)) expected.Add(assembly);
            if (development)
            {
                foreach (string assembly in plan?.Assemblies?.Optional ?? new List<string>())
                    if (!string.IsNullOrWhiteSpace(assembly)) expected.Add(assembly);
            }
            else
            {
                foreach (var devOnly in CodeRules.DevOnlyAssemblies())
                    expected.Remove(devOnly.Name);
            }
            foreach (string hot in HotAssembliesForPlan(plan, development))
                expected.Add(hot);
            expected.Add("JunoFramework.Protocol");
            if (plan?.Tests != null && plan.Tests.Profile == JunoFrameworkModuleCatalog.TestProfileFrameworkOnly)
                expected.Remove("JunoFramework.Tests.Gameplay");

            var result = expected.ToList();
            result.Sort(StringComparer.Ordinal);
            return result;
        }

        /// <summary>expected/actual 的差集 → 结构化 issue（internal，正反例直接测）。</summary>
        internal static List<AuditIssue> CompareManagedAssemblies(IEnumerable<string> expected, IEnumerable<string> actual,
            string actualKind, string source)
        {
            var expectedSet = new HashSet<string>(expected ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
            var actualSet = new HashSet<string>(actual ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
            var issues = new List<AuditIssue>();
            foreach (string missing in expectedSet.OrderBy(name => name, StringComparer.Ordinal))
            {
                if (actualSet.Contains(missing)) continue;
                issues.Add(new AuditIssue
                {
                    RuleId = AuditRules.Missing,
                    Message = $"计划内程序集 {missing} 不在实际产物里（源={actualKind}：{source}）。",
                    Path = source ?? "",
                });
            }
            foreach (string unexpected in actualSet.OrderBy(name => name, StringComparer.Ordinal))
            {
                if (expectedSet.Contains(unexpected)) continue;
                issues.Add(new AuditIssue
                {
                    RuleId = AuditRules.Unexpected,
                    Message = $"计划外程序集 {unexpected} 出现在实际产物里（源={actualKind}：{source}）。",
                    Path = source ?? "",
                });
            }
            return issues;
        }

        /// <summary>
        /// 选 actual 源并读 JunoFramework.* 程序集名（去 .dll，排序去重）：
        /// Windows Mono → _Data/Managed/*.dll；Windows IL2CPP → _Data/ScriptingAssemblies.json；
        /// Android Mono → APK assets/bin/Data/Managed/*.dll；Android IL2CPP → APK assets/bin/Data/ScriptingAssemblies.json；
        /// WebGL IL2CPP → Library/PlayerDataCache/WebGL/Data/ScriptingAssemblies.json（BuildPlayer 后、HybridCLR 已 patch；缺了即 UNREADABLE）。
        /// </summary>
        static bool ReadActualAssemblies(BuildTarget target, string outputPath, string backend,
            ManagedAssemblyAuditOptions options, out string kind, out string source, out List<string> assemblies,
            out string problem)
        {
            assemblies = new List<string>();
            problem = null;
            if (options != null && !string.IsNullOrWhiteSpace(options.ActualPath))
            {
                source = BuildPaths.Resolve(options.ActualPath);
                kind = options.ActualKind;
            }
            else
            {
                source = DefaultActualPath(target, outputPath, backend, out kind);
            }

            if (string.IsNullOrEmpty(kind))
            {
                problem = $"不认识 {target} 的 actual 源（output={outputPath}，backend={backend}）。";
                return false;
            }
            switch (kind)
            {
                case ManagedAssemblyAuditOptions.ManagedDirectory:
                    if (!Directory.Exists(source))
                    {
                        problem = $"Managed 目录不存在（backend={backend}）：{source}";
                        return false;
                    }
                    foreach (string file in Directory.GetFiles(source, "*.dll", SearchOption.TopDirectoryOnly))
                    {
                        string name = Path.GetFileNameWithoutExtension(file);
                        if (IsJunoFrameworkAssembly(name)) assemblies.Add(name);
                    }
                    break;
                case ManagedAssemblyAuditOptions.ScriptingAssembliesJson:
                    if (!File.Exists(source))
                    {
                        problem = $"ScriptingAssemblies.json 不存在（backend={backend}）：{source}";
                        return false;
                    }
                    if (!ParseScriptingAssemblies(File.ReadAllText(source), source, out assemblies, out problem))
                        return false;
                    break;
                case ManagedAssemblyAuditOptions.Apk:
                    if (!File.Exists(source))
                    {
                        problem = $"APK 不存在：{source}";
                        return false;
                    }
                    if (!ReadApkAssemblies(source, backend, out assemblies, out problem)) return false;
                    break;
                default:
                    problem = $"不认识的 actual 源类型 \"{kind}\"（{source}）。";
                    return false;
            }
            assemblies = assemblies.Distinct(StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal).ToList();
            return true;
        }

        static string DefaultActualPath(BuildTarget target, string outputPath, string backend, out string kind)
        {
            string output = BuildPaths.Resolve(outputPath);
            switch (target)
            {
                case BuildTarget.StandaloneWindows:
                case BuildTarget.StandaloneWindows64:
                    {
                        string dataDir = Path.Combine(Path.GetDirectoryName(output) ?? ".",
                            Path.GetFileNameWithoutExtension(output) + "_Data");
                        kind = backend == "IL2CPP"
                            ? ManagedAssemblyAuditOptions.ScriptingAssembliesJson
                            : ManagedAssemblyAuditOptions.ManagedDirectory;
                        return backend == "IL2CPP"
                            ? Path.Combine(dataDir, "ScriptingAssemblies.json")
                            : Path.Combine(dataDir, "Managed");
                    }
                case BuildTarget.Android:
                    kind = ManagedAssemblyAuditOptions.Apk;
                    return output;
                case BuildTarget.WebGL:
                    kind = ManagedAssemblyAuditOptions.ScriptingAssembliesJson;
                    return BuildPaths.Resolve("Library/PlayerDataCache/WebGL/Data/ScriptingAssemblies.json");
                default:
                    kind = null;
                    return output;
            }
        }

        static bool ParseScriptingAssemblies(string json, string source, out List<string> assemblies, out string problem)
        {
            assemblies = new List<string>();
            problem = null;
            try
            {
                JObject root = JObject.Parse(json);
                if (!(root["names"] is JArray names))
                {
                    problem = $"ScriptingAssemblies.json 没有 names 数组：{source}";
                    return false;
                }
                foreach (JToken token in names)
                {
                    string name = token?.Value<string>();
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                        name = name.Substring(0, name.Length - 4);
                    if (IsJunoFrameworkAssembly(name)) assemblies.Add(name);
                }
                return true;
            }
            catch (Exception e)
            {
                problem = $"读不了 ScriptingAssemblies.json（{source}）：{e.Message}";
                return false;
            }
        }

        static bool ReadApkAssemblies(string apk, string backend, out List<string> assemblies, out string problem)
        {
            assemblies = new List<string>();
            problem = null;
            try
            {
                using ZipArchive zip = ZipFile.OpenRead(apk);
                if (backend == "Mono")
                {
                    const string prefix = "assets/bin/Data/Managed/";
                    foreach (ZipArchiveEntry entry in zip.Entries)
                    {
                        if (!entry.FullName.StartsWith(prefix, StringComparison.Ordinal)) continue;
                        string relative = entry.FullName.Substring(prefix.Length);
                        if (relative.Contains("/") || !relative.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                            continue;
                        string name = relative.Substring(0, relative.Length - 4);
                        if (IsJunoFrameworkAssembly(name)) assemblies.Add(name);
                    }
                    return true;
                }
                ZipArchiveEntry json = zip.GetEntry("assets/bin/Data/ScriptingAssemblies.json");
                if (json == null)
                {
                    problem = "APK 里没有 assets/bin/Data/ScriptingAssemblies.json（IL2CPP 程序集清单）。";
                    return false;
                }
                using var reader = new StreamReader(json.Open());
                return ParseScriptingAssemblies(reader.ReadToEnd(), "apk:" + apk, out assemblies, out problem);
            }
            catch (Exception e)
            {
                problem = $"读 APK 程序集清单失败（{apk}）：{e.Message}";
                return false;
            }
        }

        static bool IsJunoFrameworkAssembly(string name) =>
            !string.IsNullOrEmpty(name) && name.StartsWith("JunoFramework.", StringComparison.Ordinal);

        static ManagedAssemblyAuditResult LogManagedAudit(ManagedAssemblyAuditResult result)
        {
            Debug.Log($"[Build] 程序集审计：expected[{Names(result.Expected)}] actual[{Names(result.Actual)}] " +
                      $"源={result.ActualKind}:{result.Source} issues={result.Issues.Count}");
            foreach (AuditIssue issue in result.Issues)
                Debug.LogError($"[Build] {issue.RuleId}：{issue.Message}");
            return result;
        }

        static string Names(IEnumerable<string> values)
        {
            var list = values?.ToList() ?? new List<string>();
            return list.Count == 0 ? "无" : string.Join(",", list);
        }

        /// <summary>
        /// 审计失败时把整个产物（Windows exe 所在文件夹 + _Data + UnityPlayer.dll；WebGL 输出文件夹；APK 文件）
        /// 移到 <c>audit-failed/&lt;product&gt;/&lt;原文件夹或文件名&gt;</c>，不只移 outputPath；返回新路径，没东西可移/失败返回 null。
        /// </summary>
        public static string IsolateFailedOutput(string productId, BuildTarget target, string outputPath)
        {
            string output = BuildPaths.Resolve(outputPath);
            string item = output;
            if (target == BuildTarget.StandaloneWindows || target == BuildTarget.StandaloneWindows64)
                item = Path.GetDirectoryName(output);
            if (string.IsNullOrEmpty(item))
            {
                Debug.LogWarning($"[Build] 审计失败但没有可隔离的产物路径：{outputPath}");
                return null;
            }
            bool isDirectory = Directory.Exists(item);
            bool isFile = File.Exists(item);
            if (!isDirectory && !isFile)
            {
                Debug.LogWarning($"[Build] 审计失败但没有可隔离的产物：{item}");
                return null;
            }

            string name = Path.GetFileName(item.TrimEnd('/', '\\'));
            string destination = Path.Combine(BuildPaths.Resolve($"audit-failed/{SafeName(productId)}"), name);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destination) ?? ".");
                if (Directory.Exists(destination)) Directory.Delete(destination, true);
                if (File.Exists(destination)) File.Delete(destination);
                if (isDirectory) Directory.Move(item, destination);
                else File.Move(item, destination);
                Debug.LogError($"[Build] 程序集审计失败：产物已隔离到 {destination.Replace('\\', '/')}（不写成功清单）。");
                return destination.Replace('\\', '/');
            }
            catch (Exception e)
            {
                Debug.LogError($"[Build] 程序集审计失败，但产物隔离也失败（{item} → {destination}）：{e.Message}");
                return null;
            }
        }

        static string SafeName(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "unknown";
            var builder = new StringBuilder(value.Length);
            foreach (char c in value)
                builder.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
            return builder.ToString();
        }

        static void AuditWindows(string outputPath, string backend, List<Artifact> artifacts, List<string> problems)
        {
            outputPath = BuildPaths.Resolve(outputPath);
            if (string.IsNullOrEmpty(outputPath) || !File.Exists(outputPath))
            {
                problems.Add($"BUILD-ARTIFACT：Windows 安装包不存在：{outputPath}");
                return;
            }
            string dir = Path.GetDirectoryName(outputPath) ?? ".";
            string dataDir = Path.Combine(dir, Path.GetFileNameWithoutExtension(outputPath) + "_Data");
            if (!Directory.Exists(dataDir))
                problems.Add($"BUILD-ARTIFACT：Windows 包旁边没有数据文件夹：{dataDir}");
            else if (backend == "IL2CPP")
            {
                // IL2CPP 的程序集在 GameAssembly.dll 里，没有 Managed/；要求 Managed 会把成功的包判失败。
                if (!File.Exists(Path.Combine(dir, "GameAssembly.dll")))
                    problems.Add($"BUILD-ARTIFACT：Windows IL2CPP 包旁边没有 GameAssembly.dll：{dir}");
                if (Directory.Exists(Path.Combine(dataDir, "Managed")))
                    problems.Add($"BUILD-ARTIFACT：Windows IL2CPP 包里出现了 Managed/（Mono 程序集），和计划 backend 不一致：{dataDir}");
            }
            else if (!Directory.Exists(Path.Combine(dataDir, "Managed")))
                problems.Add($"BUILD-ARTIFACT：Windows Mono 数据文件夹里没有 Managed/（Mono 程序集）：{dataDir}");
            if (!File.Exists(Path.Combine(dir, "UnityPlayer.dll")))
                problems.Add($"BUILD-ARTIFACT：Windows 包旁边没有 UnityPlayer.dll：{dir}");
            artifacts.Add(FileArtifact(outputPath, "player"));
            if (Directory.Exists(dataDir)) artifacts.Add(FolderArtifact(dataDir, "data"));
        }

        static void AuditAndroid(string outputPath, string backend, BuildPlan plan, List<Artifact> artifacts,
            List<string> problems)
        {
            outputPath = BuildPaths.Resolve(outputPath);
            if (string.IsNullOrEmpty(outputPath) || !File.Exists(outputPath))
            {
                problems.Add($"BUILD-ARTIFACT：APK 不存在：{outputPath}");
                return;
            }
            if (!outputPath.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
                problems.Add($"BUILD-ARTIFACT：Android 产物不是 APK：{outputPath}（buildAppBundle 应为 false）。");
            artifacts.Add(FileArtifact(outputPath, "apk"));
            var expectedAbis = AndroidAbis(PlayerSettings.Android.targetArchitectures);
            if (expectedAbis.Count == 0)
                problems.Add("BUILD-ARTIFACT：Android 目标架构是空/未知，无法核对 APK 的 ABI；先设 PlayerSettings.Android.targetArchitectures。");
            try
            {
                using var zip = ZipFile.OpenRead(outputPath);
                var names = new HashSet<string>(zip.Entries.Select(entry => entry.FullName), StringComparer.Ordinal);
                foreach (string abi in expectedAbis)
                {
                    foreach (string required in RequiredAndroidLibraries(backend, abi))
                        if (!AndroidLibraryPresent(names, required))
                            problems.Add($"BUILD-ARTIFACT：APK 里缺少 {AndroidLibraryDisplay(required)}（backend={backend}，ABI={abi}）。");
                }
                if (!names.Any(name => name.StartsWith("assets/bin/Data/", StringComparison.Ordinal)))
                    problems.Add("BUILD-ARTIFACT：APK 里没有 assets/bin/Data/（玩家数据）。");
                if (backend == "Mono" && !names.Any(name =>
                        name.StartsWith("assets/bin/Data/Managed/", StringComparison.Ordinal)))
                    problems.Add("BUILD-ARTIFACT：Android Mono 包里没有 assets/bin/Data/Managed/（Mono 程序集）。");
                var abis = names.Where(name => name.StartsWith("lib/", StringComparison.Ordinal) && name.Count(c => c == '/') >= 2)
                    .Select(name => name.Split('/')[1]).Distinct().OrderBy(name => name, StringComparer.Ordinal).ToList();
                Debug.Log($"[Build] APK ABI：{(abis.Count > 0 ? string.Join(", ", abis) : "无")}（计划/设置：{string.Join(", ", expectedAbis)}）");
                if (!abis.SequenceEqual(expectedAbis))
                    problems.Add($"BUILD-ARTIFACT：APK 的目标架构应为 {string.Join(", ", expectedAbis)}，实际 {string.Join(", ", abis)}。");
            }
            catch (Exception e)
            {
                problems.Add($"BUILD-ARTIFACT：读 APK 失败：{e.Message}");
            }

            string merged = FindMergedAndroidManifest();
            if (merged == null)
            {
                // 缺合并清单时不能只 warning 就当“已检查”；这是审计缺口，构建不能算完整通过。
                problems.Add("BUILD-MANIFEST-UNVERIFIED：没有找到 Gradle 合并清单（Library/Bee/Android/**/merged_manifest*/AndroidManifest.xml）；" +
                             "APK 本身已检查必需库，但 androidlib 的合并没有核对。触发：Android 构建后 Library/Bee/Android 被清理或不在默认位置。");
                Debug.LogError("[Build] 没有找到 Gradle 合并清单，androidlib 的合并无法核对。");
                return;
            }
            string text = File.ReadAllText(merged);
            string nativeProblem = NativeAndroidManifestProblem(plan, text, merged);
            if (nativeProblem != null)
                problems.Add(nativeProblem);
            else if (RequiresNativeAndroidChecks(plan))
                Debug.Log($"[Build] Gradle 合并清单：通过（{merged}）");
            else
                Debug.Log($"[Build] Gradle 合并清单：通过（{merged}）；JunoFrameworkSdkActivity/INTERNET/networkSecurityConfig 检查 " +
                          "skipped (game-native disabled)。");
            artifacts.Add(FileArtifact(merged, "gradle-manifest"));
        }

        /// <summary>Android 合并清单里的 game-native 三项（SDK Activity、INTERNET、networkSecurityConfig）是否要检查：只看计划里有没有启用 game-native。</summary>
        internal static bool RequiresNativeAndroidChecks(BuildPlan plan) =>
            plan?.Modules?.Enabled != null && plan.Modules.Enabled.Contains("game-native");

        /// <summary>
        /// game-native 未启用时跳过合并清单的三项原生检查（返回 null）；启用时缺任一项返回 MOD-NATIVE 问题。
        /// 纯数据，CheckTest 用它证明两个分支；缺合并清单本身的 BUILD-MANIFEST-UNVERIFIED 仍无条件（审计缺口不能放宽）。
        /// </summary>
        internal static string NativeAndroidManifestProblem(BuildPlan plan, string manifestText, string source)
        {
            if (!RequiresNativeAndroidChecks(plan) || manifestText == null) return null;
            var missing = new List<string>();
            if (!manifestText.Contains("com.junoframework.sdk.JunoFrameworkSdkActivity")) missing.Add("JunoFrameworkSdkActivity");
            if (!manifestText.Contains("android.permission.INTERNET")) missing.Add("INTERNET 权限");
            if (!manifestText.Contains("networkSecurityConfig")) missing.Add("networkSecurityConfig");
            return missing.Count == 0
                ? null
                : $"MOD-NATIVE：Gradle 合并清单缺少 {string.Join("、", missing)}（{source}）。";
        }

        /// <summary>计划 backend 下指定 ABI 必需的库。Mono 的 JIT 运行库名带版本后缀，用前缀匹配。</summary>
        internal static List<string> RequiredAndroidLibraries(string backend, string abi)
        {
            var required = new List<string> { $"lib/{abi}/libunity.so" };
            if (backend == "IL2CPP") required.Add($"lib/{abi}/libil2cpp.so");
            else required.Add($"lib/{abi}/libmonobdwgc");
            return required;
        }

        internal static bool AndroidLibraryPresent(IEnumerable<string> names, string required)
        {
            if (!required.EndsWith("libmonobdwgc", StringComparison.Ordinal))
                return names.Contains(required);
            return names.Any(name =>
                name.StartsWith(required + ".so", StringComparison.Ordinal) ||
                name.StartsWith(required + "-", StringComparison.Ordinal));
        }

        static string AndroidLibraryDisplay(string required) =>
            required.EndsWith("libmonobdwgc", StringComparison.Ordinal) ? required + "*.so" : required;

        /// <summary>Android 目标架构 → APK 里的 ABI 目录名。</summary>
        internal static List<string> AndroidAbis(AndroidArchitecture architectures)
        {
            var result = new List<string>();
            if ((architectures & AndroidArchitecture.ARMv7) != 0) result.Add("armeabi-v7a");
            if ((architectures & AndroidArchitecture.ARM64) != 0) result.Add("arm64-v8a");
            if ((architectures & AndroidArchitecture.X86) != 0) result.Add("x86");
            if ((architectures & AndroidArchitecture.X86_64) != 0) result.Add("x86_64");
            return result;
        }

        static string FindMergedAndroidManifest()
        {
            string root = BuildPaths.Resolve("Library/Bee/Android");
            if (!Directory.Exists(root)) return null;
            try
            {
                var candidates = Directory.GetFiles(root, "AndroidManifest.xml", SearchOption.AllDirectories)
                    .Where(path => path.Replace('\\', '/').Contains("/merged_manifest", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(path => path, StringComparer.Ordinal)
                    .ToList();
                return candidates.FirstOrDefault(path => File.ReadAllText(path).Contains("JunoFrameworkSdkActivity"))
                       ?? candidates.FirstOrDefault();
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Build] 查 Gradle 合并清单失败：{e.Message}");
                return null;
            }
        }

        static void AuditWebGL(string outputPath, BuildPlan plan, List<Artifact> artifacts, List<string> warnings,
            List<string> problems)
        {
            outputPath = BuildPaths.Resolve(outputPath);
            if (string.IsNullOrEmpty(outputPath) || !Directory.Exists(outputPath))
            {
                problems.Add($"BUILD-ARTIFACT：WebGL 输出文件夹不存在：{outputPath}");
                return;
            }
            foreach (string required in new[] { "index.html" })
                if (!File.Exists(Path.Combine(outputPath, required)))
                    problems.Add($"BUILD-ARTIFACT：WebGL 输出里缺少 {required}。");
            var buildDir = Path.Combine(outputPath, "Build");
            if (!Directory.Exists(buildDir))
                problems.Add($"BUILD-ARTIFACT：WebGL 输出里缺少 Build/：{outputPath}");
            var files = Directory.Exists(buildDir)
                ? Directory.GetFiles(buildDir, "*", SearchOption.TopDirectoryOnly)
                : Array.Empty<string>();
            foreach (var (suffix, what) in new[]
                     {
                         (".wasm", "wasm"),
                         (".data", "data"),
                         (".framework.js", "framework.js"),
                         (".loader.js", "loader.js"),
                     })
                if (!HasWebGLArtifact(files, suffix))
                    problems.Add($"BUILD-ARTIFACT：WebGL Build/ 里缺少 *{suffix}（{what}，含 .br/.gz）。");

            var framework = FindWebGLArtifact(files, ".framework.js");
            if (framework != null)
                AuditJslibExports(plan, framework, warnings, problems);
            artifacts.Add(FolderArtifact(outputPath, "webgl"));
        }

        /// <summary>WebGL 正式包按 Player Settings 的 Brotli 压缩输出 .br（也接受 .gz）：找文件时三种后缀都算。</summary>
        static bool HasWebGLArtifact(string[] files, string suffix) =>
            FindWebGLArtifact(files, suffix) != null;

        /// <summary>优先未压缩文件，其次 .br、.gz；返回完整路径或 null。</summary>
        static string FindWebGLArtifact(string[] files, string suffix) =>
            files.FirstOrDefault(file => file.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            ?? files.FirstOrDefault(file => file.EndsWith(suffix + ".br", StringComparison.OrdinalIgnoreCase))
            ?? files.FirstOrDefault(file => file.EndsWith(suffix + ".gz", StringComparison.OrdinalIgnoreCase));

        /// <summary>读 Build/ 下的文本产物；.br/.gz 先解压（WebGL 正式包是 Brotli，见 docs/modules/assets-and-hot-update.md）。</summary>
        static string ReadWebGLText(string path)
        {
            if (path.EndsWith(".br", StringComparison.OrdinalIgnoreCase))
            {
                using (var file = File.OpenRead(path))
                using (var stream = new BrotliStream(file, CompressionMode.Decompress))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                    return reader.ReadToEnd();
            }
            if (path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
            {
                using (var file = File.OpenRead(path))
                using (var stream = new GZipStream(file, CompressionMode.Decompress))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                    return reader.ReadToEnd();
            }
            return File.ReadAllText(path);
        }

        /// <summary>
        /// jslib 导出正/负核对（plan §4.4）：
        /// - inventory 中属于 WebGL 且 enabled 的 jslib，导出符号必须出现在 framework.js（<see cref="AuditRules.JslibMissing"/>）；
        /// - <c>game-app-update</c> 关闭时它的导出（含 <c>JunoFrameworkAppUpdate_Reload</c>）必须不在（<see cref="AuditRules.JslibUnexpected"/>）。
        /// 源 jslib 存在但读不了（权限/占用/IO）时 fail-closed 成 <see cref="AuditRules.Unreadable"/>（带路径/原因），
        /// 让 runner 走和其它审计失败一样的产物隔离，而不是 BUILD-EXCEPTION。
        /// 具体规则 ID 写在问题文本开头：runner 把产物审计字符串统一包在 BUILD-ARTIFACT 下，文本是细规则的唯一出口（见 evidence）。
        /// </summary>
        static void AuditJslibExports(BuildPlan plan, string framework, List<string> warnings, List<string> problems)
        {
            List<BuildPlanNativePluginInventory> plugins = JslibInventoryForAudit(plan);
            if (plugins.Count == 0) return;
            string frameworkName = Path.GetFileName(framework);
            string text;
            try
            {
                text = ReadWebGLText(framework);
            }
            catch (Exception e)
            {
                problems.Add($"{AuditRules.Unreadable}：读取 {frameworkName} 失败：{e.Message}");
                return;
            }
            bool anyWebgl = false;
            foreach (BuildPlanNativePluginInventory plugin in plugins)
            {
                if (plugin == null || string.IsNullOrWhiteSpace(plugin.Path)) continue;
                if (plugin.Platforms == null || !plugin.Platforms.Contains("WebGL")) continue;
                if (!plugin.Path.EndsWith(".jslib", StringComparison.OrdinalIgnoreCase)) continue;
                anyWebgl = true;
                if (!BuildPaths.Exists(plugin.Path))
                {
                    if (plugin.Enabled)
                        problems.Add($"{AuditRules.JslibMissing}：jslib 不存在：{plugin.Path}");
                    continue;
                }
                string jslibText;
                try
                {
                    jslibText = File.ReadAllText(BuildPaths.Resolve(plugin.Path));
                }
                catch (Exception e)
                {
                    // plan §4.2 的 fail-closed 口径：源 jslib 存在但读不了（权限/占用/IO）也要落成结构化规则，
                    // 与 framework 读取失败一致走 runner 的审计隔离；不能穿成 BUILD-EXCEPTION 绕过隔离。
                    problems.Add($"{AuditRules.Unreadable}：读取 jslib {plugin.Path} 失败：{e.Message}");
                    continue;
                }
                var exports = JslibExport.Matches(jslibText)
                    .Select(match => match.Groups[1].Value).Distinct().OrderBy(name => name, StringComparer.Ordinal).ToList();
                if (exports.Count == 0)
                {
                    warnings.Add($"BUILD-MANIFEST-UNVERIFIED：{plugin.Path} 里没有识别到导出的函数，无法核对 {frameworkName}。");
                    continue;
                }
                if (plugin.Enabled)
                {
                    var missing = exports.Where(name => !text.Contains(name)).ToList();
                    if (missing.Count > 0)
                        problems.Add($"{AuditRules.JslibMissing}：{Path.GetFileName(plugin.Path)} 的导出符号不在 {frameworkName} 里：" +
                                     string.Join(", ", missing));
                    else
                        Debug.Log($"[Build] jslib 符号：{Path.GetFileName(plugin.Path)} 的 {string.Join(", ", exports)} 在 {frameworkName} 里。");
                    continue;
                }
                if (!string.Equals(plugin.Owner, AppUpdateModuleId, StringComparison.Ordinal)) continue;
                var unexpected = exports.Where(name => text.Contains(name)).ToList();
                if (unexpected.Count > 0)
                    problems.Add($"{AuditRules.JslibUnexpected}：{AppUpdateModuleId} 未启用，但 {Path.GetFileName(plugin.Path)} 的导出符号出现在 {frameworkName} 里：" +
                                 string.Join(", ", unexpected));
                else
                    Debug.Log($"[Build] jslib 符号：{AppUpdateModuleId} 未启用，{Path.GetFileName(plugin.Path)} 的导出符号都不在 {frameworkName} 里。");
            }
            if (!anyWebgl)
                Debug.Log("[Build] jslib 审计：计划 inventory 里没有 WebGL jslib。");
        }

        /// <summary>
        /// 审计优先取完整 inventory（含未启用模块）；旧/手工计划没有 inventory 时退回 NativePlugins
        /// （只含启用项，等价于原来的正向检查）。不按平台过滤，留给调用方按 WebGL 判断。
        /// </summary>
        static List<BuildPlanNativePluginInventory> JslibInventoryForAudit(BuildPlan plan)
        {
            if (plan?.NativePluginInventory != null && plan.NativePluginInventory.Count > 0)
                return plan.NativePluginInventory;
            var fallback = new List<BuildPlanNativePluginInventory>();
            foreach (BuildPlanNativePlugin plugin in plan?.NativePlugins ?? new List<BuildPlanNativePlugin>())
            {
                fallback.Add(new BuildPlanNativePluginInventory
                {
                    Owner = plugin.Owner,
                    Path = plugin.Path,
                    Platforms = plugin.Platforms,
                    Enabled = true,
                });
            }
            return fallback;
        }

        static Artifact FileArtifact(string path, string kind)
        {
            string full = BuildPaths.Resolve(path);
            return new Artifact
            {
                Path = full.Replace('\\', '/'),
                Kind = kind,
                Size = new FileInfo(full).Length,
                Sha256 = HashFile(full),
            };
        }

        static Artifact FolderArtifact(string folder, string kind)
        {
            string full = BuildPaths.Resolve(folder);
            return new Artifact
            {
                Path = full.Replace('\\', '/'),
                Kind = kind,
                Size = FolderBytes(full),
                Sha256 = HashFolder(full),
            };
        }

        public static string HashFile(string path)
        {
            using var sha = SHA256.Create();
            using var stream = File.OpenRead(path);
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        public static long FolderBytes(string folder) =>
            Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
                .Where(path => !IsExcluded(path.Substring(folder.Length).TrimStart('/', '\\')))
                .Sum(path => new FileInfo(path).Length);

        /// <summary>plan §7.2 的文件夹 hash：相对路径\0大小\0小写 sha256\n，UTF-8/LF；排除调试/日志/缓存/清单自身。</summary>
        public static string HashFolder(string folder)
        {
            var sb = new StringBuilder();
            foreach (string file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
                         .OrderBy(path => path, StringComparer.Ordinal))
            {
                string relative = file.Substring(folder.Length).TrimStart('/', '\\').Replace('\\', '/');
                if (IsExcluded(relative)) continue;
                byte[] bytes = File.ReadAllBytes(file);
                sb.Append(relative).Append('\0').Append(bytes.LongLength).Append('\0').Append(HashBytes(bytes)).Append('\n');
            }
            return HashBytes(Encoding.UTF8.GetBytes(sb.ToString()));
        }

        static string HashBytes(byte[] bytes)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        static bool IsExcluded(string relative)
        {
            string path = relative.Replace('\\', '/');
            if (path == ManifestFileName || path.EndsWith("/" + ManifestFileName, StringComparison.Ordinal)) return true;
            string name = Path.GetFileName(path);
            if (name.IndexOf("_DoNotShip", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (name == ".DS_Store" || name == "Thumbs.db") return true;
            string extension = Path.GetExtension(name).ToLowerInvariant();
            if (extension == ".pdb" || extension == ".mdb" || extension == ".debug" || extension == ".log" || extension == ".meta")
                return true;
            return path.Split('/').Any(segment => segment == "Library" || segment == "TestOutput");
        }

        /// <summary>
        /// 把这次构建的产物清单写进构建输出旁边（Windows/Android 写在包所在目录，WebGL 写在输出文件夹），
        /// 清单自身不参与文件夹 hash；返回路径。失败只记日志并返回 null。
        /// 清单里的 path 相对清单所在目录（整个包搬走后仍可核对），不是项目根；R2 记录为设计口径。
        /// </summary>
        public static string WriteManifest(BuildTarget target, string outputPath, BuildPlan plan, List<Artifact> artifacts)
        {
            try
            {
                string output = BuildPaths.Resolve(outputPath);
                string root = target == BuildTarget.WebGL || Directory.Exists(output)
                    ? output
                    : Path.GetDirectoryName(output) ?? ".";
                string manifestPath = Path.Combine(root, ManifestFileName).Replace('\\', '/');
                var sb = new StringBuilder();
                sb.Append("{\n");
                sb.Append("  \"schemaVersion\": 1,\n");
                sb.Append($"  \"productId\": {Quote(plan?.Product?.Id)},\n");
                sb.Append($"  \"platform\": {Quote(target.ToString())},\n");
                sb.Append($"  \"update\": {Quote(plan?.Product?.Update)},\n");
                sb.Append($"  \"distribution\": {Quote(plan?.Product?.Distribution)},\n");
                sb.Append("  \"artifacts\": [\n");
                for (int i = 0; i < artifacts.Count; i++)
                {
                    var artifact = artifacts[i];
                    string relative = RelativePath(root, artifact.Path);
                    sb.Append("    {");
                    sb.Append($"\"path\": {Quote(relative)}, \"kind\": {Quote(artifact.Kind)}, ");
                    sb.Append($"\"size\": {artifact.Size}, \"sha256\": {Quote(artifact.Sha256)}");
                    sb.Append(i + 1 < artifacts.Count ? "},\n" : "}\n");
                }
                sb.Append("  ]\n}\n");
                string json = sb.ToString().Replace("\r\n", "\n");
                File.WriteAllText(manifestPath, json, new UTF8Encoding(false));
                Debug.Log($"[Build] 产物清单：{manifestPath}（文件 {artifacts.Count} 项，清单 SHA-256 {HashFile(manifestPath)}）");
                return manifestPath;
            }
            catch (Exception e)
            {
                Debug.LogError($"[Build] 写产物清单失败：{e.Message}");
                return null;
            }
        }

        static string RelativePath(string root, string path)
        {
            try
            {
                return Path.GetRelativePath(root, path).Replace('\\', '/');
            }
            catch
            {
                return path.Replace('\\', '/');
            }
        }

        static string Quote(string value) =>
            "\"" + (value ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }
}
