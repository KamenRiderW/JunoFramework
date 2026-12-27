using System.IO;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 构建相关路径的唯一口径。项目根取 <see cref="ModuleResolveOptions.DefaultProjectRoot"/>
    /// （Application.dataPath/..），不用进程当前目录（batchmode 从别处启动时 cwd 不可靠）。
    /// 绝对路径原样规范化；相对路径按项目根补全。日志/报告里需要相对路径时用 <see cref="Relative"/>。
    /// </summary>
    internal static class BuildPaths
    {
        public static string ProjectRoot => ModuleResolveOptions.DefaultProjectRoot;

        /// <summary>把相对路径按项目根补成绝对路径；绝对路径只做规范化。空值原样返回。</summary>
        public static string Resolve(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return path;
            return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(ProjectRoot, path));
        }

        public static bool Exists(string path) =>
            !string.IsNullOrWhiteSpace(path) && (File.Exists(Resolve(path)) || Directory.Exists(Resolve(path)));

        /// <summary>项目内路径显示用：相对项目根、正斜杠；项目外路径保持绝对路径。</summary>
        public static string Relative(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return path;
            string full = Resolve(path);
            string relative = Path.GetRelativePath(ProjectRoot, full);
            if (relative == ".") return "";
            if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, System.StringComparison.Ordinal) ||
                relative.StartsWith("../", System.StringComparison.Ordinal))
                return full.Replace('\\', '/');
            return relative.Replace('\\', '/');
        }
    }
}
