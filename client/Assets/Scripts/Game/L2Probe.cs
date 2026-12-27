using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using JunoFramework.Core.Diagnostics;
using UnityEngine;

namespace JunoFramework.Game
{
    /// <summary>探针清单的数据形状（plan §4.3）：由构建期 PlayerBuild.L2ProbeManifest 从 BuildPlan.Probe 写出，Player 用 JsonUtility 读。</summary>
    [Serializable]
    public sealed class L2ProbeManifestData
    {
        public int schemaVersion = 1;
        public List<L2ProbeModuleData> modules = new List<L2ProbeModuleData>();
    }

    [Serializable]
    public sealed class L2ProbeModuleData
    {
        public string id = "";
        public bool enabled;
        public List<string> assemblies = new List<string>();
        public List<string> namespaces = new List<string>();
        public List<string> types = new List<string>();
    }

    /// <summary>探针结果（plan §4.3：expected/actual/exitCode）：写进 -l2ProbeResult 指定的文件，供构建证据收集。</summary>
    [Serializable]
    public sealed class L2ProbeResultData
    {
        public int schemaVersion = 1;
        public string status = "failed";
        public string manifestPath = "";
        public int exitCode = 1;
        public List<L2ProbeModuleResultData> modules = new List<L2ProbeModuleResultData>();
        public List<string> problems = new List<string>();
    }

    [Serializable]
    public sealed class L2ProbeModuleResultData
    {
        public string id = "";
        public bool enabled;
        public string expected = "";
        public string actual = "";
        public List<string> found = new List<string>();
        public List<string> missing = new List<string>();
        public List<string> problems = new List<string>();
    }

    /// <summary>
    /// 常驻类型探针（plan §4.3，修 A2-04/A3-10/A3-O3）：随包 core 里运行，不引用任何可选模块。
    /// Player 带 <c>-l2Probe</c> 启动时（可选 <c>-l2ProbeManifest &lt;path&gt;</c>、<c>-l2ProbeResult &lt;path&gt;</c>）在 AfterSceneLoad 后读
    /// StreamingAssets/l2-probe.json：关闭的模块，其私有程序集/命名空间/类型不得出现在任何已加载程序集里；开启的模块先 Assembly.Load
    /// 再要求关键类型存在。任一不符写结果并以非零码退出——这样即使模块代码被并进 Game/Game.Hot（DLL 名不变），类型仍在也能抓到；
    /// 开启态也不会因为程序集还没加载而假绿。WebGL/Android 不跑探针（StreamingAssets 不可用，另行开票）。
    /// </summary>
    public static class L2Probe
    {
        public const string ManifestFileName = "l2-probe.json";
        const string Flag = "-l2Probe";
        const string ManifestArg = "-l2ProbeManifest";
        const string ResultArg = "-l2ProbeResult";

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void AutoRun()
        {
            // 只在 Player 里自动跑；Editor 里由测试/工具显式调 Run()，避免影响日常 Play。
            if (Application.isEditor) return;
            if (!HasFlag()) return;
            Run();
        }

        /// <summary>跑一次探针并返回退出码（0 = 全部符合；1 = 有缺席/存在不符或清单读不了）。</summary>
        public static int Run()
        {
            string manifestPath = ArgumentValue(ManifestArg) ??
                                  Path.Combine(Application.streamingAssetsPath, ManifestFileName);
            string resultPath = ArgumentValue(ResultArg) ??
                                Path.Combine(Application.persistentDataPath, "l2-probe-result.json");
            var result = new L2ProbeResultData { manifestPath = manifestPath };
            try
            {
                if (!File.Exists(manifestPath))
                    throw new FileNotFoundException($"探针清单不存在：{manifestPath}", manifestPath);
                L2ProbeManifestData manifest = JsonUtility.FromJson<L2ProbeManifestData>(File.ReadAllText(manifestPath));
                if (manifest == null || manifest.modules == null)
                    throw new InvalidDataException($"探针清单不是有效 JSON：{manifestPath}");

                var loaded = LoadedTypes();
                var loadedAssemblies = new HashSet<string>(
                    AppDomain.CurrentDomain.GetAssemblies().Select(assembly => assembly.GetName().Name),
                    StringComparer.Ordinal);
                bool ok = true;
                foreach (L2ProbeModuleData module in manifest.modules)
                {
                    L2ProbeModuleResultData moduleResult = Check(module, loaded, loadedAssemblies);
                    ok &= moduleResult.problems.Count == 0;
                    result.modules.Add(moduleResult);
                }
                result.status = ok ? "ok" : "failed";
                result.exitCode = ok ? 0 : 1;
            }
            catch (Exception e)
            {
                result.status = "failed";
                result.exitCode = 1;
                result.problems.Add($"{e.GetType().Name}: {e.Message}");
            }

            bool written = WriteResult(resultPath, result);
            if (!written) GameLog.Error($"[L2Probe] 结果写不进 {resultPath}（manifest={manifestPath}，exit={result.exitCode}）");
            GameLog.Warn($"[L2Probe] manifest={manifestPath} result={resultPath} status={result.status} exit={result.exitCode}");

#if !UNITY_EDITOR
            Application.Quit(result.exitCode);
#endif
            return result.exitCode;
        }

        static L2ProbeModuleResultData Check(L2ProbeModuleData module, List<Type> loaded,
            HashSet<string> loadedAssemblies)
        {
            var result = new L2ProbeModuleResultData
            {
                id = module.id ?? "",
                enabled = module.enabled,
                expected = module.enabled ? "present" : "absent",
            };
            if (module.enabled)
            {
                foreach (string assemblyName in module.assemblies ?? new List<string>())
                {
                    try
                    {
                        Assembly.Load(new AssemblyName(assemblyName));
                    }
                    catch (Exception e)
                    {
                        result.problems.Add($"程序集 {assemblyName} 加载失败：{e.GetType().Name}: {e.Message}");
                    }
                }
                // Assembly.Load 之后重新取，开启态不因“还没加载”假红。
                List<Type> afterLoad = LoadedTypes();
                foreach (string typeName in module.types ?? new List<string>())
                {
                    if (!afterLoad.Any(type => type.FullName == typeName)) result.missing.Add(typeName);
                }
                foreach (string space in module.namespaces ?? new List<string>())
                {
                    if (!afterLoad.Any(type => InNamespace(type, space))) result.missing.Add(space + ".*");
                }
                if (result.missing.Count > 0)
                    result.problems.Add("开启模块缺少类型：" + string.Join(", ", result.missing));
                result.actual = result.missing.Count == 0 ? "present" : "absent";
                return result;
            }

            var found = new HashSet<string>(StringComparer.Ordinal);
            foreach (string assemblyName in module.assemblies ?? new List<string>())
            {
                if (loadedAssemblies.Contains(assemblyName)) found.Add("assembly:" + assemblyName);
            }
            foreach (string typeName in module.types ?? new List<string>())
            {
                if (loaded.Any(type => type.FullName == typeName)) found.Add("type:" + typeName);
            }
            foreach (string space in module.namespaces ?? new List<string>())
            {
                foreach (Type type in loaded.Where(type => InNamespace(type, space)))
                    found.Add($"namespace:{space}({type.FullName})");
            }
            result.found = found.OrderBy(value => value, StringComparer.Ordinal).ToList();
            if (result.found.Count > 0)
                result.problems.Add("关闭模块的私有程序集/类型仍在：" + string.Join(", ", result.found));
            result.actual = result.found.Count == 0 ? "absent" : "present";
            return result;
        }

        static List<Type> LoadedTypes()
        {
            var types = new List<Type>();
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    types.AddRange(assembly.GetTypes());
                }
                catch (ReflectionTypeLoadException e)
                {
                    types.AddRange(e.Types.Where(type => type != null));
                }
                catch (Exception)
                {
                    // 个别动态/反射程序集取类型会抛；探针扫描其余程序集即可。
                }
            }
            return types;
        }

        static bool InNamespace(Type type, string space) =>
            !string.IsNullOrEmpty(space) && type.Namespace != null &&
            (type.Namespace == space || type.Namespace.StartsWith(space + ".", StringComparison.Ordinal));

        static bool WriteResult(string path, L2ProbeResultData result)
        {
            try
            {
                string directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                File.WriteAllText(path, JsonUtility.ToJson(result, true) + "\n", new UTF8Encoding(false));
                return true;
            }
            catch (Exception e)
            {
                GameLog.Error($"[L2Probe] 写结果失败：{e.Message}");
                return false;
            }
        }

        static bool HasFlag()
        {
            // 精确匹配：-l2ProbeManifest/-l2ProbeResult 不算 -l2Probe。
            foreach (string arg in Environment.GetCommandLineArgs())
                if (arg == Flag) return true;
            return false;
        }

        /// <summary>读命令行参数值；<c>-name value</c> 和 <c>-name=value</c> 都接受，没有这个参数返回 null。</summary>
        static string ArgumentValue(string name)
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == name && i + 1 < args.Length) return args[i + 1];
                if (args[i].StartsWith(name + "=", StringComparison.Ordinal))
                    return args[i].Substring(name.Length + 1);
            }
            return null;
        }
    }
}
