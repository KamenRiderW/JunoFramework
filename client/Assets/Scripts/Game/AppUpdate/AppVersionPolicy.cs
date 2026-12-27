using System;
using JunoFramework.Game.Contracts;
using UnityEngine;

namespace JunoFramework.Game
{
    /// <summary>
    /// 版本要求文件的格式和判断：写着最低版本、最新版本、更新地址，按本机版本判断要不要更新；格式只能加字段。
    /// 文件是 app_version.json（见 docs/modules/assets-and-hot-update.md）：放在 CDN 上和 catalog 同一个文件夹（每个平台一份），
    /// 文件名不带版本号，所有已经装出去的版本都读它。**读它的代码在随包代码里，旧版本装出去以后改不了，所以格式不能改，只能加字段**
    /// （JsonUtility 忽略不认识的字段）。由编辑器按 ProjectSettings/JunoFrameworkAppUpdate.json 写出（菜单"远程内容/版本要求…"）。
    /// </summary>
    [Serializable]
    public sealed class AppVersionPolicy
    {
        public const string FileName = "app_version.json";

        /// <summary>最低版本：低于它要更新才能进游戏。空 = 不要求。</summary>
        public string minVersion = "";

        /// <summary>最新版本：低于它提示一次"有新版本"（能跳过）。空 = 不提示。</summary>
        public string latestVersion = "";

        /// <summary>"去更新"打开的地址（商店页、下载页）。WebGL 不用（刷新页面就是新版本）。</summary>
        public string updateUrl = "";

        /// <summary>解析文件内容；内容不对（不是 JSON、版本号格式不对、最低高于最新）返回 null，原因放进 error。</summary>
        public static AppVersionPolicy Parse(string json, out string error)
        {
            AppVersionPolicy policy;
            try
            {
                policy = string.IsNullOrWhiteSpace(json) ? null : JsonUtility.FromJson<AppVersionPolicy>(json);
            }
            catch (Exception e)
            {
                error = $"not valid JSON ({e.Message})";
                return null;
            }
            if (policy == null)
            {
                error = "empty";
                return null;
            }
            error = policy.Validate();
            return error == null ? policy : null;
        }

        /// <summary>检查版本号格式、最低不高于最新；没问题返回 null。</summary>
        public string Validate()
        {
            if (!TryParseOptional(minVersion, out var min)) return $"minVersion '{minVersion}' is not a version ({AppVersion.FormatDescription})";
            if (!TryParseOptional(latestVersion, out var latest)) return $"latestVersion '{latestVersion}' is not a version ({AppVersion.FormatDescription})";
            if (min != null && latest != null && min > latest) return $"minVersion {minVersion} is higher than latestVersion {latestVersion}";
            return null;
        }

        /// <summary>这个版本该怎么办（先 Validate 过）：低于最低 → UpdateRequired，低于最新 → UpdateAvailable，否则 UpToDate。</summary>
        public AppUpdateStatus Evaluate(AppVersion current)
        {
            if (current == null) throw new ArgumentNullException(nameof(current));
            TryParseOptional(minVersion, out var min);
            TryParseOptional(latestVersion, out var latest);
            if (min != null && current < min) return AppUpdateStatus.UpdateRequired;
            if (latest != null && current < latest) return AppUpdateStatus.UpdateAvailable;
            return AppUpdateStatus.UpToDate;
        }

        public override string ToString() =>
            $"min {Show(minVersion)}, latest {Show(latestVersion)}, url {Show(updateUrl)}";

        static string Show(string value) => string.IsNullOrEmpty(value) ? "(none)" : value;

        /// <summary>空串（不要求）算合格、version 为 null。</summary>
        static bool TryParseOptional(string text, out AppVersion version)
        {
            version = null;
            return string.IsNullOrEmpty(text) || AppVersion.TryParse(text, out version);
        }
    }
}
