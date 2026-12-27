using System.IO;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 旧版备份：出安装包、构建正式的远程内容之前，先把要被覆盖的旧版留一份在 Backups/ 里。
    /// 放在项目根目录的 Backups/（不进 git），每样只留一版。
    /// - 出安装包前：Builds/[平台]/[类型]/ 整个挪到 Backups/Builds/[平台]/[类型]/（PlayerBuild）。
    /// - 用 Production profile 构建远程内容前：复制 ServerData/Production/[平台]/ 和 ContentState/[平台]/Production/[分发方式]/[版本号]/
    ///   到 Backups/ 下同样的路径（AddressablesBuild）。开发用的 ServerData/[平台]/ 随时能重建，不备份。
    /// 误点了出包可以退回上一版，也方便对比新旧包的大小（以前旧包被覆盖后就没法逐文件对比了）。
    /// </summary>
    public static class BuildBackups
    {
        public const string Root = "Backups";

        /// <summary>
        /// 出安装包前调用。outputPath 是安装包路径（.apk / .exe）或 WebGL 的输出目录。返回说明，没有可备份的返回 null。
        /// isFolder 由调用方按平台明确传（WebGL 是目录）；不传时才看目录是否存在/有没有扩展名（R9：带点的目录不能靠扩展名猜）。
        /// </summary>
        public static string BackupPlayer(string outputPath, bool? isFolder = null)
        {
            bool folderOutput = isFolder ?? (Directory.Exists(outputPath) || !Path.HasExtension(outputPath));
            string folder = folderOutput ? outputPath : Path.GetDirectoryName(outputPath);
            if (string.IsNullOrEmpty(folder)) return null;
            // 项目内路径统一按项目根解析：batchmode 从别处启动时 cwd 不是项目根。
            string fullFolder = BuildPaths.Resolve(folder);
            if (!Directory.Exists(fullFolder)) return null;
            string projectRoot = BuildPaths.ProjectRoot;
            string relative = Path.GetRelativePath(projectRoot, fullFolder);
            if (relative == "." || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, System.StringComparison.Ordinal))
                return null; // 项目外的输出没有安全的备份位置：原地覆盖，不挪整目录。
            string dest = Path.Combine(projectRoot, Root, relative);
            if (string.Equals(Path.GetFullPath(dest), fullFolder, System.StringComparison.OrdinalIgnoreCase)) return null;
            Replace(dest);
            Directory.Move(fullFolder, dest);
            return $"上一版安装包挪到了 {BuildPaths.Relative(dest)}/";
        }

        /// <summary>用 Production 构建远程内容前调用。返回说明，没有可备份的返回 null。</summary>
        public static string BackupProduction(string target, AssetConventions.DistributionMode mode, string version)
        {
            var parts = new System.Collections.Generic.List<string>();
            foreach (var source in new[]
                     {
                         $"ServerData/{AssetConventions.ProductionProfile}/{target}",
                         $"{AddressablesBuild.ArchiveFolder(target, AssetConventions.ProductionProfile, mode)}/{version}",
                     })
            {
                string sourceFull = BuildPaths.Resolve(source);
                if (!Directory.Exists(sourceFull)) continue;
                string dest = BuildPaths.Resolve($"{Root}/{source}");
                Replace(dest);
                Copy(sourceFull, dest);
                parts.Add(BuildPaths.Relative(dest) + "/");
            }
            return parts.Count == 0 ? null : "上一版 Production 内容备份到了 " + string.Join("、", parts);
        }

        static void Replace(string dest)
        {
            if (Directory.Exists(dest)) Directory.Delete(dest, true);
            string parent = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        }

        static void Copy(string source, string dest)
        {
            Directory.CreateDirectory(dest);
            foreach (var file in Directory.GetFiles(source))
                File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), true);
            foreach (var dir in Directory.GetDirectories(source))
                Copy(dir, Path.Combine(dest, Path.GetFileName(dir)));
        }
    }
}
