using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using JunoFramework.Game;
using UnityEditor;
using UnityEditor.AddressableAssets.Settings;
using UnityEngine;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// 强更检查的版本要求设置：按平台记着最低版本、最新版本和更新地址，构建完写进远程内容。
    /// docs/modules/assets-and-hot-update.md。设置在 ProjectSettings/JunoFrameworkAppUpdate.json（进 git，按平台：
    /// 最低版本、最新版本、更新地址），用窗口 AppUpdateWindow（菜单"远程内容/版本要求…"）改。
    /// - 完整构建、热更构建（含出包）后按它往当前 profile 的远程产物文件夹（Remote.BuildPath，开发 profile 是 ServerData/[BuildTarget]）写 app_version.json，
    ///   和 catalog 放在一起、一起上传；窗口里保存时也写一次（只上传这一个文件就能改要求）。
    /// - 构建前检查（Problem）：Player Settings 的 Version 是版本号格式、版本要求的格式、最低版本不高于这次出包的版本、要求更新时（非 WebGL）填了更新地址。
    /// **新安装包在商店上架以后才提高最低版本**，提前上传会把旧客户端逼去还没有新版本的商店（docs/manual.md 的 6.4 节"本地测试正式包 / 正式发布"）。
    /// </summary>
    public static class AppUpdateSettings
    {
        public const string FilePath = "ProjectSettings/JunoFrameworkAppUpdate.json";

        /// <summary>文件里写全这几个平台。</summary>
        public static readonly BuildTarget[] Platforms = { BuildTarget.StandaloneWindows64, BuildTarget.Android, BuildTarget.iOS, BuildTarget.WebGL };

        [Serializable]
        class Data
        {
            public List<Entry> platforms = new List<Entry>();
        }

        [Serializable]
        class Entry
        {
            public string platform;
            public string minVersion = "";
            public string latestVersion = "";
            public string updateUrl = "";
        }

        /// <summary>这个平台的版本要求；文件没有、没写这个平台时是空的（不要求）。文件读不了时 problem 是原因。</summary>
        public static AppVersionPolicy PolicyFor(BuildTarget target, out string problem)
        {
            var entry = Load(out problem)?.platforms?.FirstOrDefault(e => e.platform == target.ToString());
            return entry == null ? new AppVersionPolicy() : new AppVersionPolicy { minVersion = entry.minVersion ?? "", latestVersion = entry.latestVersion ?? "", updateUrl = entry.updateUrl ?? "" };
        }

        public static AppVersionPolicy PolicyFor(BuildTarget target) => PolicyFor(target, out _);

        static Data Load(out string problem)
        {
            problem = null;
            string fullPath = BuildPaths.Resolve(FilePath);
            if (!File.Exists(fullPath)) return new Data();
            try
            {
                return JsonUtility.FromJson<Data>(File.ReadAllText(fullPath)) ?? new Data();
            }
            catch (Exception e)
            {
                problem = $"{FilePath} 读不了：{e.Message}";
                return null;
            }
        }

        /// <summary>存盘（所有平台一起，没给的平台保持原样）。</summary>
        public static void Save(IReadOnlyDictionary<BuildTarget, AppVersionPolicy> policies)
        {
            var targets = Platforms.Concat(policies.Keys.Where(t => !Platforms.Contains(t))).ToList();
            var data = new Data();
            foreach (var target in targets)
            {
                var policy = policies.TryGetValue(target, out var given) ? given : PolicyFor(target);
                data.platforms.Add(new Entry { platform = target.ToString(), minVersion = policy.minVersion, latestVersion = policy.latestVersion, updateUrl = policy.updateUrl });
            }
            File.WriteAllText(BuildPaths.Resolve(FilePath), JsonUtility.ToJson(data, true) + "\n");
        }

        // ---- 检查 ----

        /// <summary>出包、构建前的检查：有问题返回原因（中止），否则 null。</summary>
        public static string Problem(BuildTarget target, string bundleVersion)
        {
            if (!AppVersion.TryParse(bundleVersion, out var version))
                return $"Player Settings 的 Version \"{bundleVersion}\" 不是版本号（要是 1–4 段数字、用点隔开，比如 1.2.0）：强更检查按它比大小";
            var policy = PolicyFor(target, out string fileProblem);
            if (fileProblem != null) return fileProblem;
            return PolicyProblem(target, policy, version);
        }

        /// <summary>一个平台的版本要求有没有问题（窗口里保存前也用）：有问题返回原因，否则 null。</summary>
        public static string PolicyProblem(BuildTarget target, AppVersionPolicy policy, AppVersion buildVersion)
        {
            string name = JunoFrameworkTools.PlatformName(target);
            string invalid = policy.Validate();
            if (invalid != null) return $"版本要求（{name}）：{invalid}";
            if (AppVersion.TryParse(policy.minVersion, out var min) && buildVersion != null && min > buildVersion)
                return $"版本要求（{name}）的最低版本 {policy.minVersion} 高于这次出包的版本 {buildVersion}：新包自己也会被要求更新。先改 Player Settings 的 Version，或者调低最低版本";
            bool asks = !string.IsNullOrEmpty(policy.minVersion) || !string.IsNullOrEmpty(policy.latestVersion);
            if (asks && target != BuildTarget.WebGL && string.IsNullOrWhiteSpace(policy.updateUrl))
                return $"版本要求（{name}）写了最低 / 最新版本，但没填更新地址：玩家点\"去更新\"没处去";
            return null;
        }

        /// <summary>只提醒、不中止的：最新版本高于这次出包的版本（新包启动时也会提示有新版本）。没有返回 null。</summary>
        public static string Warning(BuildTarget target, string bundleVersion)
        {
            var policy = PolicyFor(target);
            if (AppVersion.TryParse(bundleVersion, out var version) && AppVersion.TryParse(policy.latestVersion, out var latest) && latest > version)
                return $"版本要求（{JunoFrameworkTools.PlatformName(target)}）的最新版本 {policy.latestVersion} 高于这次出包的版本 {bundleVersion}：这个包启动时会提示\"有新版本\"。";
            return null;
        }

        // ---- 写版本要求文件 ----

        /// <summary>当前 profile 的远程产物文件夹（Remote.BuildPath，按当前平台展开）。</summary>
        public static string RemoteBuildFolder(AddressableAssetSettings settings) =>
            settings.profileSettings.EvaluateString(settings.activeProfileId,
                settings.profileSettings.GetValueByName(settings.activeProfileId, AssetConventions.RemoteBuildPath));

        /// <summary>某个 profile、某个平台的远程产物文件夹（不管当前平台是什么）。</summary>
        public static string RemoteBuildFolder(AddressableAssetSettings settings, string profileId, BuildTarget target)
        {
            string raw = settings.profileSettings.GetValueByName(profileId, AssetConventions.RemoteBuildPath) ?? "";
            return settings.profileSettings.EvaluateString(profileId, raw.Replace("[BuildTarget]", target.ToString()));
        }

        /// <summary>
        /// 把每个平台的版本要求写进已经构建过的远程产物文件夹（两个 profile 都看，文件夹里有 catalog 才写），返回写了的文件。
        /// 窗口里保存时用：只上传这些文件就能改要求，不用重新构建。
        /// </summary>
        public static List<string> WriteToBuiltFolders(AddressableAssetSettings settings)
        {
            var written = new List<string>();
            foreach (string profileName in new[] { AssetConventions.DevelopmentProfile, AssetConventions.ProductionProfile })
            {
                string profileId = settings.profileSettings.GetProfileId(profileName);
                if (string.IsNullOrEmpty(profileId)) continue;
                foreach (var target in Platforms)
                {
                    string folder = RemoteBuildFolder(settings, profileId, target);
                    string fullFolder = BuildPaths.Resolve(folder);
                    if (Directory.Exists(fullFolder) && Directory.GetFiles(fullFolder, "catalog_*.hash").Length > 0) written.Add(WriteFile(folder, target));
                }
            }
            return written;
        }

        /// <summary>把这个平台的版本要求写成 folder/app_version.json，返回文件路径。先写临时文件再原子替换：写一半失败不会留下半个 JSON。</summary>
        public static string WriteFile(string folder, BuildTarget target)
        {
            string fullFolder = BuildPaths.Resolve(folder);
            Directory.CreateDirectory(fullFolder);
            string path = Path.Combine(fullFolder, AppVersionPolicy.FileName).Replace('\\', '/');
            string temp = path + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonUtility.ToJson(PolicyFor(target), true) + "\n");
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            catch
            {
                if (File.Exists(temp)) File.Delete(temp);
                throw;
            }
            return Path.Combine(folder, AppVersionPolicy.FileName).Replace('\\', '/');
        }

        /// <summary>构建完成后写进当前 profile 的远程产物文件夹，返回给构建日志的一行。</summary>
        public static string WriteAfterBuild(AddressableAssetSettings settings, BuildTarget target)
        {
            string path = WriteFile(RemoteBuildFolder(settings), target);
            return $"版本要求：{path}（{PolicyFor(target)}）";
        }
    }
}
