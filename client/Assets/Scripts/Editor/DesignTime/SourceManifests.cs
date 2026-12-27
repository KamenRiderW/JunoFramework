using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 扫描 Assets 下声明内容根的 source-manifest.json，校验根、豁免规则和音频文件夹。
    /// 3D 导入规则、声音组件豁免、界面文字/界面资源豁免和声音导入规则都按它认内容根，框架代码不写死任何第三方目录名。
    /// </summary>
    public static class SourceManifests
    {
        /// <summary>一个合法的 source-manifest：根目录、豁免规则、根内的音频文件夹（相对根）。</summary>
        public sealed class Manifest
        {
            public readonly string Path;
            public readonly string Root;
            public readonly string[] ExemptRules;
            public readonly string[] AudioFolders;

            public Manifest(string path, string root, string[] exemptRules, string[] audioFolders)
            {
                Path = path;
                Root = root;
                ExemptRules = exemptRules ?? Array.Empty<string>();
                AudioFolders = audioFolders ?? Array.Empty<string>();
            }

            public bool Exempts(string rule) => Array.IndexOf(ExemptRules, rule) >= 0;
        }

        /// <summary>声音组件豁免：根内的场景、预制体可以有 AudioSource / AudioListener（声音导入规则照常套用）。</summary>
        public const string AudioComponentsRule = "audio-components";

        /// <summary>界面文字豁免：根内的预制体、场景、配置不查界面文字规矩（根外仍查，见 UiTextRules.Collect）。</summary>
        public const string UiTextRule = "ui-text";

        /// <summary>界面资源豁免：根内的 Sprite 不查界面资源规矩第 8 条的位置要求（根外仍查，见 UiAssetRules.Check）。</summary>
        public const string UiAssetsRule = "ui-assets";

        /// <summary>source-manifest 能声明的全部豁免规则；不在这里的一律报错。</summary>
        public static readonly string[] AllowedRules = { AudioComponentsRule, UiTextRule, UiAssetsRule };

        /// <summary>source-manifest 能声明的音频文件夹；格式和 Assets/Audio/ 下的一样，导入设置按文件夹套用。</summary>
        public static readonly string[] AllowedAudioFolders =
        {
            "Audio/Sfx/Short", "Audio/Sfx/Long", "Audio/Ambience", "Audio/Music",
        };

        const string FileName = "source-manifest.json";
        const int SchemaVersion = 1;

        static Manifest[] _manifests;
        static string[] _problems;

        /// <summary>合法的 source-manifest，按文件路径排序；扫描一次后缓存。</summary>
        public static IReadOnlyList<Manifest> All
        {
            get
            {
                Scan();
                return _manifests;
            }
        }

        /// <summary>source-manifest 本身的问题（读不出来、根不存在、根重叠、豁免规则不认识、音频文件夹不认识）。</summary>
        public static IReadOnlyList<string> Problems
        {
            get
            {
                Scan();
                return _problems;
            }
        }

        /// <summary>丢了缓存：导入/删了 source-manifest 或检查开始前调用。</summary>
        public static void Invalidate()
        {
            _manifests = null;
            _problems = null;
        }

        /// <summary>assetPath 在任一合法内容根下。</summary>
        public static bool IsUnderRoot(string assetPath) => ForAsset(assetPath) != null;

        /// <summary>assetPath 所在的内容根（没有返回 null）。</summary>
        public static Manifest ForAsset(string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath)) return null;
            foreach (var manifest in All)
                if (IsUnder(assetPath, manifest.Root))
                    return manifest;
            return null;
        }

        /// <summary>这个场景/预制体在声明了 audio-components 豁免的根内：允许有 AudioSource、AudioListener。</summary>
        public static bool ExemptsAudioComponents(string assetPath)
        {
            var manifest = ForAsset(assetPath);
            return manifest != null && manifest.Exempts(AudioComponentsRule);
        }

        /// <summary>这个场景/预制体/配置在声明了 ui-text 豁免的根内：界面文字规矩不收集它的文字（根外仍查）。</summary>
        public static bool ExemptsUiText(string assetPath)
        {
            var manifest = ForAsset(assetPath);
            return manifest != null && manifest.Exempts(UiTextRule);
        }

        /// <summary>这个 Sprite 在声明了 ui-assets 豁免的根内：界面资源规矩不报第 8 条的放置位置（根外仍查）。</summary>
        public static bool ExemptsUiAssets(string assetPath)
        {
            var manifest = ForAsset(assetPath);
            return manifest != null && manifest.Exempts(UiAssetsRule);
        }

        /// <summary>声音文件在内容根的哪个音频文件夹下（相对根的写法，如 Audio/Sfx/Short；不在返回 null）。</summary>
        public static string AudioFolderOf(string assetPath)
        {
            string found = null;
            int foundLength = 0;
            foreach (var manifest in All)
            {
                foreach (string folder in manifest.AudioFolders)
                {
                    string prefix = manifest.Root + "/" + folder + "/";
                    // Windows 路径不区分大小写：manifest 手写的大小写和实际目录不一致时也要认出来。
                    if (assetPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && prefix.Length > foundLength)
                    {
                        found = folder;
                        foundLength = prefix.Length;
                    }
                }
            }
            return found;
        }

        /// <summary>内容根里的某个音频文件夹的绝对路径（如 root + "/Audio/Sfx/Long/"）；这个根没声明它时返回 null。</summary>
        public static string AudioFolderPath(string assetPath, string relativeFolder)
        {
            var manifest = ForAsset(assetPath);
            return manifest != null && manifest.AudioFolders.Contains(relativeFolder)
                ? manifest.Root + "/" + relativeFolder + "/"
                : null;
        }

        // Windows 路径不区分大小写，manifest 的 root 大小写和实际目录不一致时不能静默不套用。
        static bool IsUnder(string assetPath, string root) =>
            assetPath.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);

        static void Scan()
        {
            if (_manifests != null) return;
            var manifests = new List<Manifest>();
            var problems = new List<string>();
            string[] files;
            try
            {
                files = Directory.GetFiles(Application.dataPath, FileName, SearchOption.AllDirectories);
            }
            catch (Exception e)
            {
                files = Array.Empty<string>();
                problems.Add($"扫描 {FileName} 失败：{e.Message}");
            }
            Array.Sort(files, StringComparer.Ordinal);
            foreach (string file in files)
            {
                string assetPath = "Assets" + file.Substring(Application.dataPath.Length).Replace('\\', '/');
                var manifest = Parse(assetPath, file, problems);
                if (manifest != null) manifests.Add(manifest);
            }
            for (int i = 0; i < manifests.Count; i++)
            for (int j = i + 1; j < manifests.Count; j++)
            {
                var a = manifests[i];
                var b = manifests[j];
                if (string.Equals(a.Root, b.Root, StringComparison.OrdinalIgnoreCase))
                    problems.Add($"{a.Path}、{b.Path}：两个 source-manifest 声明同一个根 {a.Root}（只能留一个）");
                else if (IsUnder(a.Root, b.Root) || IsUnder(b.Root, a.Root))
                    problems.Add($"{a.Path}、{b.Path}：内容根 {a.Root} 和 {b.Root} 重叠（一个根不能套在另一个里面）");
            }
            _manifests = manifests.ToArray();
            _problems = problems.ToArray();
        }

        static Manifest Parse(string assetPath, string absolutePath, List<string> problems)
        {
            ManifestData data;
            try
            {
                data = JsonUtility.FromJson<ManifestData>(File.ReadAllText(absolutePath));
            }
            catch (Exception e)
            {
                problems.Add($"{assetPath}：读不出来（{e.Message}）");
                return null;
            }
            if (data == null)
            {
                problems.Add($"{assetPath}：是空的");
                return null;
            }
            string root = Normalize(data.root);
            bool ok = true;
            if (data.schemaVersion != SchemaVersion)
            {
                problems.Add($"{assetPath}：schemaVersion 是 {data.schemaVersion}，只认识 {SchemaVersion}");
                ok = false;
            }
            if (string.IsNullOrEmpty(root) || !root.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"{assetPath}：root 要是 Assets/ 下面的文件夹（现在 '{data.root}'）");
                ok = false;
            }
            else
            {
                if (!string.Equals(assetPath, root + "/" + FileName, StringComparison.OrdinalIgnoreCase))
                {
                    problems.Add($"{assetPath}：要和它声明的 root 放在一起（应为 {root}/{FileName}）");
                    ok = false;
                }
                if (!Directory.Exists(Path.Combine(Path.GetDirectoryName(Application.dataPath) ?? ".", root)))
                {
                    problems.Add($"{assetPath}：root {root} 不存在");
                    ok = false;
                }
            }
            var rules = data.exemptRules ?? Array.Empty<string>();
            foreach (string rule in rules)
            {
                if (!AllowedRules.Contains(rule))
                {
                    problems.Add($"{assetPath}：豁免规则 '{rule}' 不认识（只允许 {string.Join("、", AllowedRules)}）");
                    ok = false;
                }
            }
            // 音频文件夹和根路径一样不区分大小写：audio/sfx/short 也接受，存成规范写法，
            // 后面 AudioFormatFor 按 /Sfx/Short/ 后缀匹配才认得出。
            var folders = (data.audioFolders ?? Array.Empty<string>()).Select(Normalize).Where(f => f.Length > 0)
                .Select(CanonicalAudioFolder).ToArray();
            foreach (string folder in folders)
            {
                if (!AllowedAudioFolders.Contains(folder, StringComparer.OrdinalIgnoreCase))
                {
                    problems.Add($"{assetPath}：音频文件夹 '{folder}' 不认识（只允许 {string.Join("、", AllowedAudioFolders)}）");
                    ok = false;
                }
            }
            if (folders.Distinct().Count() != folders.Length)
            {
                problems.Add($"{assetPath}：音频文件夹有重复");
                ok = false;
            }
            return ok ? new Manifest(assetPath, root, rules.Distinct().ToArray(), folders.Distinct().ToArray()) : null;
        }

        static string Normalize(string path) => (path ?? "").Replace('\\', '/').Trim('/');

        /// <summary>允许的音频文件夹存成 AllowedAudioFolders 里的规范写法；不认识的原样留着，交给后面的检查报错。</summary>
        static string CanonicalAudioFolder(string folder) =>
            AllowedAudioFolders.FirstOrDefault(allowed => string.Equals(allowed, folder, StringComparison.OrdinalIgnoreCase)) ?? folder;

        [Serializable]
        sealed class ManifestData
        {
            public int schemaVersion;
            public string root;
            public string[] exemptRules;
            public string[] audioFolders;
        }
    }

    /// <summary>source-manifest.json 导入、删除或改名后丢掉缓存，保证导入规则立刻按新的内容根走。</summary>
    sealed class SourceManifestWatcher : AssetPostprocessor
    {
        static void OnPostprocessAllAssets(string[] importedAssets, string[] deletedAssets, string[] movedAssets,
            string[] movedFromAssetPaths)
        {
            if (importedAssets.Concat(deletedAssets).Concat(movedAssets).Concat(movedFromAssetPaths)
                .Any(path => path.EndsWith("/source-manifest.json", StringComparison.Ordinal)))
                SourceManifests.Invalidate();
        }
    }
}
