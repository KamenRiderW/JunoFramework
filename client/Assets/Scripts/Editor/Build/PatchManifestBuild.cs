using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using JunoFramework.Game.HotUpdate;
using UnityEditor;
using UnityEditor.AddressableAssets.Build;
using UnityEditor.AddressableAssets.Settings;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 补丁清单：完整构建写空清单，热更构建写相对发版存档的累计 diff。
    /// 热更新流程调整（docs/modules/assets-and-hot-update.md），客户端读它见 PatchManifestLoader。
    /// - 来源是这次构建写出的远程 catalog 里、加载地址是 http(s) 的 bundle，减去发版存档 cachedBundles[].bundleFileId 里的文件名。
    ///   这样自然包含 Patch_*、远程分组的改动包和 Patch_Code，不依赖 AssetBundleBuildResults 的全量列表，也不依赖只筛补丁分组的报告。
    /// - 写：先写临时文件再 rename；写失败让构建失败。上传顺序是 bundles → patch_manifest.json → catalog。
    /// - 检查：Verify 读回清单，和目录里的 catalog / 远程文件 / 发版存档重算的集合比，漏写、多写、大小不对都报出来。
    /// </summary>
    public static class PatchManifestBuild
    {
        [Serializable]
        sealed class CatalogJson
        {
            public string[] m_InternalIds;
        }

        public static string ManifestPathFor(string remoteFolder) => Path.Combine(remoteFolder, PatchManifest.FileName).Replace('\\', '/');

        /// <summary>这次构建对应的远程 catalog 和它的 .hash（Addressables 的名字是 catalog_ + PlayerBuildVersion）。</summary>
        static string CatalogPath(AddressableAssetSettings settings, string remoteFolder, string extension) =>
            Path.Combine(remoteFolder, "catalog_" + settings.PlayerBuildVersion + extension).Replace('\\', '/');

        /// <summary>
        /// PlayerBuildVersion 是 Addressables 的 profile 变量，改 PlayerSettings.bundleVersion 后到下次求值前可能还是旧值；
        /// 那会让 catalog 按旧版本命名，而清单的 version 用新值，客户端的 catalogHash 对不上。发现不一致就别写清单。
        /// </summary>
        internal static string VersionMismatchProblem(AddressableAssetSettings settings)
        {
            // 只有本项目约定的 Player Version Override（[UnityEditor.PlayerSettings.bundleVersion]）才让 catalog 名字和安装包版本绑定。
            // 拷走的项目如果改成默认的 UTC 时间戳或别的表达式，两者本来就不应该相等，不在这里拦。
            string overrideVersion = settings.OverridePlayerVersion;
            if (string.IsNullOrEmpty(overrideVersion) ||
                overrideVersion.IndexOf("PlayerSettings.bundleVersion", StringComparison.OrdinalIgnoreCase) < 0)
                return null;
            string buildVersion = settings.PlayerBuildVersion;
            string playerVersion = PlayerSettings.bundleVersion;
            if (string.Equals(buildVersion, playerVersion, StringComparison.Ordinal)) return null;
            return $"Addressables 的 PlayerBuildVersion（{buildVersion}）和 Player Settings 的 Version（{playerVersion}）不一致：" +
                   "改了版本号以后 Addressables 的 profile 可能还没重新求值，catalog 的名字和清单的 version 会对不上；" +
                   "让编辑器做一次 domain reload（或重启 Editor）再构建。";
        }

        /// <summary>
        /// 在远程产物文件夹写清单。contentUpdate = false（完整构建）写空清单；true（热更构建）写累计 diff。
        /// 失败返回 false，原因在 problem（调用方让构建失败）。
        /// </summary>
        public static bool Write(AddressableAssetSettings settings, string archive, bool contentUpdate, out string report, out string problem)
        {
            report = null;
            problem = null;
            if (settings == null)
            {
                problem = "找不到 Addressables 设置。";
                return false;
            }
            problem = VersionMismatchProblem(settings);
            if (problem != null) return false;

            string remoteFolder = AppUpdateSettings.RemoteBuildFolder(settings);
            string fullRemoteFolder = BuildPaths.Resolve(remoteFolder);
            string catalogJson = CatalogPath(settings, remoteFolder, ".json");
            string catalogHashPath = CatalogPath(settings, remoteFolder, ".hash");
            if (!File.Exists(BuildPaths.Resolve(catalogJson)) || !File.Exists(BuildPaths.Resolve(catalogHashPath)))
            {
                problem = $"找不到这次构建的远程 catalog：{catalogJson} / {catalogHashPath}。";
                return false;
            }

            List<PatchManifest.PatchBundle> bundles;
            if (contentUpdate)
            {
                var (names, readProblem) = ReadRemoteBundleNames(catalogJson);
                if (readProblem != null)
                {
                    problem = readProblem;
                    return false;
                }
                var release = ReleaseBundleFiles(archive, out string releaseProblem);
                if (release == null)
                {
                    problem = releaseProblem;
                    return false;
                }
                // 先做减法再找文件：没变的包可能已经不在这次产物文件夹里（服务器上还留着），它们不进清单，也不该让构建失败。
                var (resolved, resolveProblem) = ResolveBundles(SelectNewNames(names, release), fullRemoteFolder);
                if (resolveProblem != null)
                {
                    problem = resolveProblem;
                    return false;
                }
                bundles = resolved;
            }
            else bundles = new List<PatchManifest.PatchBundle>();

            var manifest = Create(PlayerSettings.bundleVersion, EditorUserBuildSettings.activeBuildTarget.ToString(),
                File.ReadAllText(BuildPaths.Resolve(catalogHashPath)).Trim(), bundles);
            string manifestDisplay = ManifestPathFor(remoteFolder);
            try
            {
                WriteAtomic(manifestDisplay, manifest);
            }
            catch (Exception e)
            {
                string fullManifest = BuildPaths.Resolve(manifestDisplay);
                string message = e.Message.Replace(fullManifest, manifestDisplay).Replace(fullManifest.Replace('/', '\\'), manifestDisplay)
                    .Replace(fullManifest + ".tmp", manifestDisplay + ".tmp").Replace(fullManifest.Replace('/', '\\') + ".tmp", manifestDisplay + ".tmp");
                problem = $"写补丁清单失败（{manifestDisplay}）：{message}";
                return false;
            }

            var sb = new StringBuilder();
            sb.Append($"补丁清单：{ManifestPathFor(remoteFolder)}（{(contentUpdate ? "热更构建" : "完整构建")}，" +
                      (manifest.bundles.Length == 0 ? "空清单" : $"{manifest.bundles.Length} 个包、{manifest.TotalBytes} 字节") +
                      $"，contentHash {manifest.contentHash}）");
            foreach (var bundle in manifest.bundles)
                sb.AppendLine().Append($"  {bundle.file}  {bundle.bytes} B{(bundle.code ? "（代码）" : "")}");
            sb.AppendLine().Append("上传顺序：先传 bundles，再传 patch_manifest.json，最后传 catalog（清单和 catalog 不缓存或只缓存很短时间）。");
            report = sb.ToString();
            return true;
        }

        /// <summary>
        /// 一致性检查：读回远程文件夹里的清单，和远程 catalog / 实际文件 / 发版存档重算出来的集合比。
        /// 返回问题列表（空 = 一致），summary 是给日志的一行说明。
        /// </summary>
        public static List<string> Verify(AddressableAssetSettings settings, string archive, out string summary)
        {
            summary = null;
            var problems = new List<string>();
            if (settings == null)
            {
                problems.Add("找不到 Addressables 设置。");
                return problems;
            }
            string versionProblem = VersionMismatchProblem(settings);
            if (versionProblem != null)
            {
                problems.Add(versionProblem);
                return problems;
            }

            string remoteFolder = AppUpdateSettings.RemoteBuildFolder(settings);
            string fullRemoteFolder = BuildPaths.Resolve(remoteFolder);
            string manifestPath = ManifestPathFor(remoteFolder);
            string catalogJson = CatalogPath(settings, remoteFolder, ".json");
            string catalogHashPath = CatalogPath(settings, remoteFolder, ".hash");
            if (!File.Exists(BuildPaths.Resolve(manifestPath)))
            {
                problems.Add($"没有 {manifestPath}：先做一次完整构建（完整构建会写空清单）。");
                return problems;
            }
            if (!File.Exists(BuildPaths.Resolve(catalogJson)) || !File.Exists(BuildPaths.Resolve(catalogHashPath)))
            {
                problems.Add($"找不到远程 catalog：{catalogJson} / {catalogHashPath}。");
                return problems;
            }

            var (names, readProblem) = ReadRemoteBundleNames(catalogJson);
            if (readProblem != null)
            {
                problems.Add(readProblem);
                return problems;
            }
            var release = ReleaseBundleFiles(archive, out string releaseProblem);
            if (release == null)
            {
                problems.Add(releaseProblem);
                return problems;
            }
            var (expected, resolveProblem) = ResolveBundles(SelectNewNames(names, release), fullRemoteFolder);
            if (resolveProblem != null)
            {
                problems.Add(resolveProblem);
                return problems;
            }

            var manifest = PatchManifest.Parse(File.ReadAllText(BuildPaths.Resolve(manifestPath)), out string parseProblem);
            if (manifest == null)
            {
                problems.Add($"{manifestPath} 读不了：{parseProblem}");
                return problems;
            }

            problems.AddRange(Compare(manifest, expected, File.ReadAllText(BuildPaths.Resolve(catalogHashPath)).Trim(),
                PlayerSettings.bundleVersion, EditorUserBuildSettings.activeBuildTarget.ToString()));
            summary = $"{manifestPath}：{manifest.Describe()}；contentHash {manifest.contentHash}";
            return problems;
        }

        /// <summary>清单和期望的包集合比：校验字段、漏写、多写、大小和代码标记。expected 来自 catalog − 发版存档。</summary>
        internal static List<string> Compare(PatchManifest manifest, IReadOnlyList<PatchManifest.PatchBundle> expected,
            string catalogHash, string version, string platform)
        {
            var problems = new List<string>();
            if (!manifest.Validate(version, platform, catalogHash, out string problem)) problems.Add(problem);

            var wanted = (expected ?? Array.Empty<PatchManifest.PatchBundle>())
                .Where(b => b != null && !string.IsNullOrEmpty(b.file))
                .ToDictionary(b => b.file, b => b, StringComparer.OrdinalIgnoreCase);
            var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var bundle in manifest.bundles ?? Array.Empty<PatchManifest.PatchBundle>())
            {
                if (bundle == null || string.IsNullOrEmpty(bundle.file)) continue;
                listed.Add(bundle.file);
                if (!wanted.TryGetValue(bundle.file, out var expectedBundle))
                {
                    problems.Add($"清单多写了 {bundle.file}（远程 catalog 里没有这个新包）。");
                    continue;
                }
                if (bundle.bytes != expectedBundle.bytes)
                    problems.Add($"{bundle.file} 的大小不对：清单 {bundle.bytes} B，文件 {expectedBundle.bytes} B。");
                if (bundle.code != expectedBundle.code)
                    problems.Add($"{bundle.file} 的代码标记不对：清单 {(bundle.code ? "是" : "不是")}，按包名应该是 {(expectedBundle.code ? "是" : "不是")}。");
            }
            foreach (string file in wanted.Keys.Where(f => !listed.Contains(f)).OrderBy(f => f, StringComparer.Ordinal))
                problems.Add($"清单漏了 {file}（{wanted[file].bytes} B）。");
            return problems;
        }

        /// <summary>下载列表：新目录的远程包文件名减去发版存档里的文件，按文件名排序。</summary>
        internal static List<string> SelectNewNames(IEnumerable<string> remoteFiles, ISet<string> releaseFiles)
        {
            return (remoteFiles ?? Enumerable.Empty<string>())
                .Where(f => !string.IsNullOrEmpty(f) && !releaseFiles.Contains(f))
                .OrderBy(f => f, StringComparer.Ordinal)
                .ToList();
        }

        internal static PatchManifest Create(string version, string platform, string catalogHash, IEnumerable<PatchManifest.PatchBundle> bundles)
        {
            // 复制一份：清单和调用方（或构建结果）不共用可变对象，检查里改一份不会连带改到另一份。
            var sorted = (bundles ?? Enumerable.Empty<PatchManifest.PatchBundle>())
                .Where(b => b != null)
                .OrderBy(b => b.file, StringComparer.Ordinal)
                .Select(b => new PatchManifest.PatchBundle { file = b.file, bytes = b.bytes, code = b.code })
                .ToArray();
            return new PatchManifest
            {
                schema = PatchManifest.CurrentSchema,
                version = version,
                platform = platform,
                catalogHash = catalogHash,
                contentHash = PatchManifest.ComputeContentHash(version, platform, sorted),
                bundles = sorted,
            };
        }

        /// <summary>这次构建的远程 catalog 里、加载地址是 http(s) 的 bundle 文件名（去重、排序）。不碰产物文件夹。</summary>
        internal static (List<string> Files, string Problem) ReadRemoteBundleNames(string catalogJsonPath)
        {
            CatalogJson catalog;
            try
            {
                catalog = JsonUtility.FromJson<CatalogJson>(File.ReadAllText(BuildPaths.Resolve(catalogJsonPath)));
            }
            catch (Exception e)
            {
                return (null, $"读不了远程 catalog {catalogJsonPath}：{e.Message}");
            }
            if (catalog?.m_InternalIds == null)
                return (null, $"远程 catalog 里没有 m_InternalIds：{catalogJsonPath}");

            var names = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string id in catalog.m_InternalIds)
            {
                if (!IsRemoteBundle(id)) continue;
                string name = FileNameOf(id);
                if (string.IsNullOrEmpty(name))
                    return (null, $"远程 catalog 里的包地址读不出文件名：{id}");
                if (!seen.Add(name))
                    return (null, $"远程 catalog 里同一个包出现了两次：{name}");
                names.Add(name);
            }
            names.Sort(StringComparer.Ordinal);
            return (names, null);
        }

        /// <summary>给清单里的文件名在远程产物文件夹里找大小（只查这几个文件，没变的包不需要在产物文件夹里）。</summary>
        internal static (List<PatchManifest.PatchBundle> Bundles, string Problem) ResolveBundles(IEnumerable<string> files, string remoteFolder)
        {
            var names = (files ?? Enumerable.Empty<string>()).Where(f => !string.IsNullOrEmpty(f)).ToList();
            if (names.Count == 0) return (new List<PatchManifest.PatchBundle>(), null);

            string fullRemoteFolder = BuildPaths.Resolve(remoteFolder);
            var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in Directory.GetFiles(fullRemoteFolder, "*.bundle", SearchOption.AllDirectories)
                         .OrderBy(p => p, StringComparer.Ordinal))
            {
                string name = Path.GetFileName(path);
                if (paths.ContainsKey(name))
                    return (null, $"远程产物里有两个同名的包 {name}（{BuildPaths.Relative(paths[name])} 和 {BuildPaths.Relative(path)}），清单按文件名分不出该传哪个。");
                paths[name] = path;
            }

            var bundles = new List<PatchManifest.PatchBundle>();
            foreach (string name in names)
            {
                if (!paths.TryGetValue(name, out string path))
                    return (null, $"这次要进清单的包不在产物文件夹里：{name}");
                bundles.Add(new PatchManifest.PatchBundle
                {
                    file = name,
                    bytes = new FileInfo(path).Length,
                    code = PatchManifest.IsCodeBundle(name),
                });
            }
            bundles.Sort((a, b) => string.CompareOrdinal(a.file, b.file));
            return (bundles, null);
        }

        /// <summary>发版存档里的 bundle 文件名（cachedBundles[].bundleFileId，通常是远程加载地址）。</summary>
        internal static HashSet<string> ReleaseBundleFiles(string archive, out string problem)
        {
            problem = null;
            try
            {
                var state = ContentUpdateScript.LoadContentState(archive);
                if (state == null)
                {
                    problem = $"读不了发版存档 {archive}。";
                    return null;
                }
                // cachedBundles 是 diff 的依据。没有它就把所有远程包都当成补丁（清单会变成整包），宁可让构建失败。
                if (state.cachedBundles == null)
                {
                    problem = $"发版存档 {archive} 里没有 cachedBundles（太旧或坏了），算不出补丁清单。";
                    return null;
                }
                var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var bundle in state.cachedBundles)
                {
                    string name = FileNameOf(bundle?.bundleFileId);
                    if (!string.IsNullOrEmpty(name)) files.Add(name);
                }
                return files;
            }
            catch (Exception e)
            {
                problem = $"读发版存档 {archive} 失败：{e.Message}";
                return null;
            }
        }

        /// <summary>先写临时文件再 rename，客户端不会读到半份清单；失败时删掉临时文件，异常交给调用方。</summary>
        internal static void WriteAtomic(string path, PatchManifest manifest)
        {
            path = BuildPaths.Resolve(path);
            string temp = path + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonUtility.ToJson(manifest, true) + "\n");
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            catch
            {
                if (File.Exists(temp)) File.Delete(temp);
                throw;
            }
        }

        static bool IsRemoteBundle(string id) =>
            !string.IsNullOrEmpty(id) && id.EndsWith(".bundle", StringComparison.OrdinalIgnoreCase) &&
            (id.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || id.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

        /// <summary>地址或路径里的文件名（去掉 ? / # 和目录，两种斜杠都认）。</summary>
        internal static string FileNameOf(string pathOrUrl)
        {
            if (string.IsNullOrEmpty(pathOrUrl)) return null;
            int cut = pathOrUrl.IndexOfAny(new[] { '?', '#' });
            if (cut >= 0) pathOrUrl = pathOrUrl.Substring(0, cut);
            pathOrUrl = pathOrUrl.Replace('\\', '/');
            int slash = pathOrUrl.LastIndexOf('/');
            return slash >= 0 ? pathOrUrl.Substring(slash + 1) : pathOrUrl;
        }
    }
}
