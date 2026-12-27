using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;

namespace JunoFramework.Game.HotUpdate
{
    /// <summary>
    /// 补丁清单的格式：热更构建写远程内容文件夹、客户端在登录前读的那份 JSON（docs/modules/assets-and-hot-update.md「资源热更」）。
    /// 字段固定：schema、version（这次构建对应的安装包版本，客户端要求等于 Application.version）、platform、
    /// catalogHash（对应的远程内容目录 .hash 的内容）、contentHash（排序后的 bundle 文件名 + 字节数 + version + platform 的 SHA-256）、
    /// bundles（文件名、字节数、是不是代码补丁）。清单的来源是"新目录的远程 bundle 集合 − 发版存档的 cachedBundles"，
    /// 所以自然包含 Patch_*、远程分组的改动包和 Patch_Code。完整构建写一份空清单。
    /// 客户端和构建工具都用这个类读写，字段名就是 JSON 里的字段名，改格式要加字段（旧客户端不认识的字段会被忽略）。
    /// </summary>
    [Serializable]
    public sealed class PatchManifest
    {
        public const int CurrentSchema = 1;
        public const string FileName = "patch_manifest.json";

        /// <summary>
        /// 热更代码的包名开头：Addressables 的包名是小写的分组名 + "_"，Patch_Code 分组就是 patch_code_。
        /// 和 AssetConventions.PatchGroupPrefix + CodeGroup 对应，构建时的一致性检查会核对它。
        /// </summary>
        public const string CodeBundlePrefix = "patch_code_";

        public int schema;
        public string version;
        public string platform;
        public string catalogHash;
        public string contentHash;
        public PatchBundle[] bundles = Array.Empty<PatchBundle>();

        [Serializable]
        public sealed class PatchBundle
        {
            /// <summary>远程资源包的文件名（不带目录）。</summary>
            public string file;

            /// <summary>文件字节数。</summary>
            public long bytes;

            /// <summary>是不是热更代码的包（Patch_Code）。</summary>
            public bool code;
        }

        /// <summary>清单里的包一共多少字节。</summary>
        public long TotalBytes => bundles == null ? 0 : bundles.Sum(b => b?.bytes ?? 0);

        /// <summary>按包名判断是不是热更代码的包（Patch_Code 的包名以 patch_code_ 开头）。</summary>
        public static bool IsCodeBundle(string file) =>
            !string.IsNullOrEmpty(file) && file.StartsWith(CodeBundlePrefix, StringComparison.OrdinalIgnoreCase);

        /// <summary>这次安装包对应的平台名，和构建工具写的 platform 一致（用 EditorUserBuildSettings.activeBuildTarget.ToString()）。</summary>
        public static string PlatformName => PlatformNameFor(Application.platform);

        /// <summary>RuntimePlatform 对应的构建平台名（编辑器按 Windows / macOS / Linux 对应的 Standalone 平台算）。</summary>
        public static string PlatformNameFor(RuntimePlatform platform)
        {
            switch (platform)
            {
                case RuntimePlatform.Android: return "Android";
                case RuntimePlatform.IPhonePlayer: return "iOS";
                case RuntimePlatform.WebGLPlayer: return "WebGL";
                case RuntimePlatform.WindowsPlayer:
                case RuntimePlatform.WindowsEditor: return "StandaloneWindows64";
                case RuntimePlatform.OSXPlayer:
                case RuntimePlatform.OSXEditor: return "StandaloneOSX";
                case RuntimePlatform.LinuxPlayer:
                case RuntimePlatform.LinuxEditor: return "StandaloneLinux64";
                default: return platform.ToString();
            }
        }

        /// <summary>清单的地址：和远程内容目录（.hash）在同一个文件夹。</summary>
        public static string UrlFor(string remoteCatalogUrl)
        {
            if (string.IsNullOrEmpty(remoteCatalogUrl)) return null;
            int slash = remoteCatalogUrl.LastIndexOf('/');
            return (slash >= 0 ? remoteCatalogUrl.Substring(0, slash + 1) : "") + FileName;
        }

        /// <summary>确定性 hash：bundle 按文件名排序，每行"文件名、字节数"，再加上 version 和 platform。</summary>
        public static string ComputeContentHash(string version, string platform, IEnumerable<PatchBundle> bundles)
        {
            var sb = new StringBuilder();
            sb.Append("version\t").Append(version ?? "").Append('\n');
            sb.Append("platform\t").Append(platform ?? "").Append('\n');
            if (bundles != null)
            {
                foreach (var bundle in bundles
                             .Where(b => b != null && !string.IsNullOrEmpty(b.file))
                             .OrderBy(b => b.file, StringComparer.Ordinal))
                    sb.Append(bundle.file).Append('\t').Append(bundle.bytes.ToString(CultureInfo.InvariantCulture)).Append('\n');
            }
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()))).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>读清单；格式坏时返回 null，原因在 problem。字段缺失按空值处理，交给 Validate 报。</summary>
        public static PatchManifest Parse(string json, out string problem)
        {
            problem = null;
            if (string.IsNullOrWhiteSpace(json))
            {
                problem = "the manifest is empty";
                return null;
            }
            try
            {
                var manifest = JsonUtility.FromJson<PatchManifest>(json);
                if (manifest == null)
                {
                    problem = "the manifest is not a JSON object";
                    return null;
                }
                manifest.bundles ??= Array.Empty<PatchBundle>();
                return manifest;
            }
            catch (Exception e)
            {
                problem = $"the manifest is not valid JSON: {e.Message}";
                return null;
            }
        }

        /// <summary>
        /// 校验清单：schema、version（必须等于安装包版本）、platform、catalogHash 都要对，contentHash 要能重算出来，
        /// bundles 里文件名不能为空、不能带目录、不能重名，字节数不能是负数。不对时返回 false，原因在 problem。
        /// </summary>
        public bool Validate(string expectedVersion, string expectedPlatform, string expectedCatalogHash, out string problem)
        {
            problem = null;
            if (schema != CurrentSchema)
            {
                problem = $"schema {schema} is not {CurrentSchema}";
                return false;
            }
            if (!string.Equals(version, expectedVersion, StringComparison.Ordinal))
            {
                problem = $"version '{version}' is not this app's version '{expectedVersion}'";
                return false;
            }
            if (!string.Equals(platform, expectedPlatform, StringComparison.Ordinal))
            {
                problem = $"platform '{platform}' is not '{expectedPlatform}'";
                return false;
            }
            if (string.IsNullOrEmpty(expectedCatalogHash) || !string.Equals(catalogHash, expectedCatalogHash, StringComparison.OrdinalIgnoreCase))
            {
                problem = $"catalogHash '{catalogHash}' is not the remote catalog hash '{expectedCatalogHash}'";
                return false;
            }

            bundles ??= Array.Empty<PatchBundle>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var bundle in bundles)
            {
                if (bundle == null || string.IsNullOrEmpty(bundle.file))
                {
                    problem = "a bundle has no file name";
                    return false;
                }
                if (bundle.file.IndexOf('/') >= 0 || bundle.file.IndexOf('\\') >= 0)
                {
                    problem = $"bundle '{bundle.file}' is not a plain file name";
                    return false;
                }
                if (bundle.bytes < 0)
                {
                    problem = $"bundle '{bundle.file}' has a negative size";
                    return false;
                }
                if (!seen.Add(bundle.file))
                {
                    problem = $"bundle '{bundle.file}' is listed more than once";
                    return false;
                }
                // 代码标记由包名决定，清单里写错时客户端不加载/下载错误类别的包，这里当场拒绝。
                if (bundle.code != IsCodeBundle(bundle.file))
                {
                    problem = $"bundle '{bundle.file}' has the wrong code flag (expected {IsCodeBundle(bundle.file)})";
                    return false;
                }
            }

            string expectedContentHash = ComputeContentHash(version, platform, bundles);
            if (!string.Equals(contentHash, expectedContentHash, StringComparison.OrdinalIgnoreCase))
            {
                problem = $"contentHash '{contentHash}' does not match the bundles (expected {expectedContentHash})";
                return false;
            }
            return true;
        }

        /// <summary>日志里的一行说明（包的个数、总字节、代码包几个）。</summary>
        public string Describe()
        {
            int count = bundles?.Length ?? 0;
            int code = bundles?.Count(b => b != null && b.code) ?? 0;
            return count == 0
                ? "no bundles (nothing to download)"
                : $"{count} bundle(s) ({code} code), {TotalBytes} bytes";
        }
    }
}
