using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 加载界面边界检查（框架层与公共示例 vs 可拔除示例玩法层）。
    /// 手写框架源码（Assets/Scripts/Game 排除 Generated/Editor/Tests，以及 Core/Shared/Dev）零 GameKit/禁止路径引用；
    /// Boot.unity 无 GameKit/3DGameKit/UI/GameKitLoadingInterface 文本且不引用 GameKit 资产 GUID；
    /// 内置正/负例自检证明检查不是恒绿/恒红。由 ModuleResolverCheckTest.Run() 调用；结果看本类日志。
    /// 不进冒烟组。
    /// </summary>
    public static class LoadingInterfaceBoundaryCheckTest
    {
        const string Tag = "[LoadingInterfaceBoundaryCheckTest]";
        const string BootScenePath = "Assets/Scenes/Boot.unity";
        const string KnownGameKitPrefabPath = "Assets/Prefabs/GameKit/GameKitLoadingInterface.prefab";
        const string KnownGameKitPrefabGuid = "57859ce8321e8af44b83efd47cf83cef";

        static readonly string[] SourceRoots =
        {
            "Assets/Scripts/Game",
            "Assets/Scripts/Core",
            "Assets/Scripts/Shared",
            "Assets/Scripts/Dev",
        };

        static readonly string[] SourceForbiddenPatterns =
        {
            "GameKit",
            "3DGameKit",
            "UI/GameKitLoadingInterface",
            "Assets/Prefabs/GameKit",
            "Assets/Data/GameKit",
        };

        static readonly string[] BootForbiddenPatterns =
        {
            "GameKit",
            "3DGameKit",
            "UI/GameKitLoadingInterface",
        };

        static readonly Regex BootGuidRegex = new Regex(@"guid:\s*([0-9a-fA-F]{32})", RegexOptions.Compiled);

        static int _pass, _fail;

        static string ProjectRoot => Path.GetFullPath(Path.Combine(Application.dataPath, ".."));

        /// <summary>运行边界检查并返回失败数；调用方（ModuleResolverCheckTest）据此把失败计入自己的摘要。</summary>
        public static int Run()
        {
            _pass = _fail = 0;
            try
            {
                RunFrameworkSourceChecks();
                RunBootChecks();
                RunSyntheticChecks();
            }
            catch (Exception e)
            {
                Check(false, "未捕获异常 " + e.GetType().Name + ": " + e.Message);
            }

            string summary = $"{Tag} {(_fail == 0 ? "ALL OK" : "HAS FAILURES")}: {_pass} PASS, {_fail} FAIL";
            if (_fail == 0) Debug.Log(summary);
            else Debug.LogError(summary);
            return _fail;
        }

        // ---- 真实仓库：框架手写源码 ----

        static void RunFrameworkSourceChecks()
        {
            List<string> files = CollectFrameworkSourceFiles();
            Check(files.Count >= 100, $"框架手写源码扫描范围非空（{files.Count} 个 .cs）");

            var problems = new List<string>();
            foreach (string relative in files)
            {
                string full = Path.Combine(ProjectRoot, relative.Replace('/', Path.DirectorySeparatorChar));
                string text;
                try
                {
                    text = File.ReadAllText(full);
                }
                catch (Exception e)
                {
                    problems.Add($"读取失败 {relative}: {e.Message}");
                    continue;
                }
                problems.AddRange(SourceTextProblems(relative, text));
            }
            Check(problems.Count == 0,
                "手写框架源码（Game 排除 Generated/Editor/Tests + Core/Shared/Dev）零 GameKit/禁止路径引用" + Detail(problems));

            string generatedProbe = "public const string UI_GameKitLoadingInterface = \"UI/GameKitLoadingInterface\";";
            bool exclusionOk = files.All(relative => !relative.StartsWith("Assets/Scripts/Game/Generated/", StringComparison.Ordinal))
                && !IsScannedSourcePath("Assets/Scripts/Game/Generated/AssetKeys.cs")
                && !IsScannedSourcePath("Assets/Scripts/Game/Loading/Editor/Probe.cs")
                && !IsScannedSourcePath("Assets/Scripts/Game/Loading/Tests/Probe.cs")
                && SourceTextProblems("Assets/Scripts/Game/Generated/AssetKeys.cs", generatedProbe).Count > 0;
            Check(exclusionOk,
                "扫描排除生效：Game/Generated/** 与 /Editor/、/Tests/ 不纳入手写框架源码（合成 Generated 文本含 GameKit 仍会被原样匹配）");
        }

        internal static List<string> CollectFrameworkSourceFiles()
        {
            var result = new List<string>();
            foreach (string root in SourceRoots)
            {
                string directory = Path.Combine(ProjectRoot, root.Replace('/', Path.DirectorySeparatorChar));
                if (!Directory.Exists(directory)) continue;
                foreach (string file in Directory.GetFiles(directory, "*.cs", SearchOption.AllDirectories))
                {
                    string relative = file.Substring(ProjectRoot.Length + 1).Replace('\\', '/');
                    if (IsScannedSourcePath(relative)) result.Add(relative);
                }
            }
            result.Sort(StringComparer.Ordinal);
            return result;
        }

        internal static string NormalizeRelative(string path) => (path ?? "").Replace('\\', '/');

        internal static bool IsScannedSourcePath(string relativePath)
        {
            string relative = NormalizeRelative(relativePath);
            if (!relative.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return false;
            if (relative.StartsWith("Assets/Scripts/Game/Generated/", StringComparison.Ordinal)) return false;
            if (("/" + relative).IndexOf("/Editor/", StringComparison.Ordinal) >= 0) return false;
            if (("/" + relative).IndexOf("/Tests/", StringComparison.Ordinal) >= 0) return false;
            foreach (string root in SourceRoots)
            {
                if (relative.StartsWith(root + "/", StringComparison.Ordinal)) return true;
            }
            return false;
        }

        internal static List<string> SourceTextProblems(string relativePath, string text)
        {
            var problems = new List<string>();
            if (string.IsNullOrEmpty(text)) return problems;
            string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                var matched = new List<string>();
                foreach (string pattern in SourceForbiddenPatterns)
                {
                    if (line.IndexOf(pattern, StringComparison.OrdinalIgnoreCase) >= 0) matched.Add(pattern);
                }
                if (matched.Count == 0) continue;
                string snippet = line.Trim();
                if (snippet.Length > 160) snippet = snippet.Substring(0, 160);
                problems.Add($"SOURCE_KIT_REF {relativePath}:{i + 1}: [{string.Join("/", matched)}] {snippet}");
            }
            return problems;
        }

        // ---- 真实仓库：Boot.unity ----

        static void RunBootChecks()
        {
            string bootPath = Path.Combine(ProjectRoot, BootScenePath.Replace('/', Path.DirectorySeparatorChar));
            string bootText = File.Exists(bootPath) ? File.ReadAllText(bootPath) : null;
            List<string> guids = CollectGameKitGuids(bootText);
            List<string> problems = BootProblems(bootText, guids);
            Check(problems.Count == 0,
                "Boot.unity 无 GameKit/3DGameKit/UI/GameKitLoadingInterface 文本，且不引用 GameKit 资产 GUID" + Detail(problems));
        }

        static List<string> CollectGameKitGuids(string bootText)
        {
            var guids = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { KnownGameKitPrefabGuid };
            string prefabMeta = Path.Combine(ProjectRoot,
                KnownGameKitPrefabPath.Replace('/', Path.DirectorySeparatorChar) + ".meta");
            if (File.Exists(prefabMeta))
            {
                Match match = Regex.Match(File.ReadAllText(prefabMeta), @"^guid:\s*([0-9a-fA-F]{32})", RegexOptions.Multiline);
                if (match.Success) guids.Add(match.Groups[1].Value);
            }
            if (!string.IsNullOrEmpty(bootText))
            {
                foreach (Match match in BootGuidRegex.Matches(bootText))
                {
                    string guid = match.Groups[1].Value;
                    string assetPath = AssetDatabase.GUIDToAssetPath(guid);
                    if (!string.IsNullOrEmpty(assetPath) &&
                        assetPath.IndexOf("GameKit", StringComparison.OrdinalIgnoreCase) >= 0)
                        guids.Add(guid);
                }
            }
            return guids.ToList();
        }

        internal static List<string> BootProblems(string bootText, IEnumerable<string> gameKitGuids)
        {
            var problems = new List<string>();
            if (bootText == null)
            {
                problems.Add("读不到 Boot.unity");
                return problems;
            }
            foreach (string pattern in BootForbiddenPatterns)
            {
                if (bootText.IndexOf(pattern, StringComparison.OrdinalIgnoreCase) >= 0)
                    problems.Add($"Boot.unity 含 {pattern} 引用");
            }
            if (gameKitGuids != null)
            {
                foreach (string guid in gameKitGuids)
                {
                    if (!string.IsNullOrEmpty(guid) &&
                        bootText.IndexOf(guid, StringComparison.OrdinalIgnoreCase) >= 0)
                        problems.Add($"Boot.unity 引用 GameKit 资产 GUID {guid}");
                }
            }
            return problems;
        }

        // ---- 正/负例自检（内置合成输入） ----

        static void RunSyntheticChecks()
        {
            string cleanSource = "namespace Clean { static class Clean { } }\n";
            List<string> cleanSourceProblems = SourceTextProblems("Assets/Scripts/Game/Clean.cs", cleanSource);
            Check(cleanSourceProblems.Count == 0,
                "负例基线：干净框架源码文本通过（检查不是恒红）" + Detail(cleanSourceProblems));

            List<string> badSourceProblems = SourceTextProblems("Assets/Scripts/Game/Loading/Bad.cs",
                "class Bad\n{\n    // GameKit probe\n}\n");
            Check(badSourceProblems.Count == 1 &&
                  badSourceProblems[0].Contains("SOURCE_KIT_REF") &&
                  badSourceProblems[0].Contains("Assets/Scripts/Game/Loading/Bad.cs:3"),
                "负例：框架源码出现 GameKit 字样会红并报 SOURCE_KIT_REF file:line" + Detail(badSourceProblems));

            List<string> badCaseProblems = SourceTextProblems("Assets/Scripts/Core/Bad.cs",
                "// gamekit lowercase probe\n");
            Check(badCaseProblems.Count == 1 && badCaseProblems[0].Contains(":1:"),
                "负例：框架源码小写 gamekit 也按不区分大小写命中" + Detail(badCaseProblems));

            List<string> badPathProblems = SourceTextProblems("Assets/Scripts/Shared/Bad.cs",
                "// path probe Assets/Data/GameKit/Probe.asset\n");
            Check(badPathProblems.Count == 1 &&
                  badPathProblems[0].Contains("Assets/Data/GameKit"),
                "负例：框架源码出现禁止路径 Assets/Data/GameKit 会红" + Detail(badPathProblems));

            List<string> cleanBootProblems = BootProblems("m_Name: Boot\n", new string[0]);
            Check(cleanBootProblems.Count == 0,
                "负例基线：干净 Boot 文本通过（检查不是恒红）" + Detail(cleanBootProblems));

            List<string> bootGuidProblems = BootProblems(
                "m_Name: Boot\n  m_Prefab: {fileID: 1, guid: " + KnownGameKitPrefabGuid + ", type: 3}\n",
                new[] { KnownGameKitPrefabGuid });
            Check(bootGuidProblems.Count > 0 &&
                  bootGuidProblems.Any(p => p.Contains("GUID") && p.Contains(KnownGameKitPrefabGuid)),
                "负例：Boot 引用 GameKit 资产 GUID 会红" + Detail(bootGuidProblems));

            List<string> bootNameProblems = BootProblems("m_Name: Boot\n  m_Name: GameKitLoadingInterface\n", new string[0]);
            Check(bootNameProblems.Count > 0 && bootNameProblems.Any(p => p.Contains("GameKit")),
                "负例：Boot 出现 GameKit 名称会红" + Detail(bootNameProblems));

            List<string> bootKeyProblems = BootProblems("m_Name: Boot\n  key: UI/GameKitLoadingInterface\n", new string[0]);
            Check(bootKeyProblems.Count > 0 &&
                  bootKeyProblems.Any(p => p.Contains("UI/GameKitLoadingInterface")),
                "负例：Boot 出现加载界面 key UI/GameKitLoadingInterface 会红" + Detail(bootKeyProblems));
        }

        // ---- 辅助 ----

        static string Detail(List<string> problems) =>
            problems == null || problems.Count == 0 ? "" : " — " + string.Join("；", problems);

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
