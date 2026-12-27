using System.IO;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>解析选项：配置路径、项目根、是否按 L3 过滤、CLI 要求的活动构建平台。</summary>
    public sealed class ModuleResolveOptions
    {
        public string ProjectRoot;
        public string ModulesPath;
        public bool? StripL3;
        public BuildTarget? ExpectedBuildTarget;

        public ModuleResolveOptions()
        {
            ProjectRoot = DefaultProjectRoot;
            ModulesPath = JunoFrameworkModuleCatalog.ModulesPath;
        }

        /// <summary>默认项目根：<c>Application.dataPath/..</c>，不用进程 cwd（batchmode 的 cwd 不可靠）。</summary>
        public static string DefaultProjectRoot =>
            Path.GetFullPath(Path.Combine(Application.dataPath, ".."));

        internal string FullProjectRoot =>
            Path.GetFullPath(string.IsNullOrWhiteSpace(ProjectRoot) ? DefaultProjectRoot : ProjectRoot);

        internal string FullModulesPath => ResolvePath(ModulesPath, JunoFrameworkModuleCatalog.ModulesPath);

        internal bool StripL3OrDefault => StripL3 ?? DefaultStripL3();

        string ResolvePath(string path, string fallback)
        {
            string value = string.IsNullOrWhiteSpace(path) ? fallback : path;
            return Path.IsPathRooted(value) ? value : Path.Combine(FullProjectRoot, value);
        }

        static bool DefaultStripL3()
        {
#if JUNOFRAMEWORK_L3_STRIP
            return true;
#else
            return false;
#endif
        }
    }
}
