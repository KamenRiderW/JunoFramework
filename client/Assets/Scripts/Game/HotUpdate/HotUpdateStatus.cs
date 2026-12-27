using System.IO;
using System.Text;
using UnityEngine;

namespace JunoFramework.Game.HotUpdate
{
    /// <summary>
    /// 热更新状态的一行说明：开发者面板的 Status 组（`Hot Update` 按钮）和启动日志都用它。
    /// 热更新流程见 `docs/modules/assets-and-hot-update.md`。
    /// Describe 只读：Application.persistentDataPath 下的 guard 文件、运行时目录缓存和备份文件夹；不写任何东西。
    /// 这次启动的 guard 去向/补丁结果由 Bootstrap 记账；进入 Play 时自动清空（关 Domain Reload 也不会带着上一次的）。
    /// 仅限主线程。
    /// </summary>
    public static class HotUpdateStatus
    {
        static string _startup;
        static string _patch;
        static string _failure;
        static bool _firstSceneReached;

        /// <summary>Addressables 初始化之前读 guard 的结果。</summary>
        public static void RecordStartup(HotUpdateStartup startup) => _startup = startup.ToString();

        /// <summary>读补丁清单/下载/激活的结果。</summary>
        public static void RecordPatch(HotUpdateOutcome outcome, string detail) =>
            _patch = string.IsNullOrEmpty(detail) ? outcome.ToString() : $"{outcome}: {detail}";

        /// <summary>这次启动最终失败了（初始化、首场景、热更新），写玩家看到的标题和原因。</summary>
        public static void RecordFailure(string detail) => _failure = detail;

        /// <summary>第一个场景（登录）进去了；只有这时才算这次内容验证通过。</summary>
        public static void RecordFirstSceneReached() => _firstSceneReached = true;

        /// <summary>
        /// 开发者面板显示的全部状态：这次启动的 guard 去向、补丁结果、失败原因、首场景，
        /// 加上本机 guard 文件里的已验证内容/pending/备份，以及运行时目录缓存和备份文件夹在不在。
        /// </summary>
        public static string Describe()
        {
            var sb = new StringBuilder();
            sb.AppendLine("This start:");
            sb.AppendLine($"  Guard: {_startup ?? "-"}");
            sb.AppendLine($"  Patch: {_patch ?? "-"}");
            if (!string.IsNullOrEmpty(_failure)) sb.AppendLine($"  Failure: {_failure}");
            sb.AppendLine($"  First scene: {(_firstSceneReached ? "reached" : "not reached")}");
            sb.AppendLine();

            var store = new HotUpdateGuardFile();
            var guard = store.Load();
            if (guard != null)
                sb.AppendLine($"Guard file: {DescribeGuard(guard, true)}");
            else
                sb.AppendLine($"Guard file: {(store.LastLoadWasCorrupt ? "unreadable (treated as none)" : "none (the built-in content)")}");

            var catalogs = new HotUpdateCatalogStorage();
            if (!catalogs.SupportsRuntimeCatalog)
                sb.AppendLine("Runtime catalog: not persistent here (WebGL keeps it in the browser)");
            else if (!catalogs.RuntimeCatalogExists)
                sb.AppendLine("Runtime catalog: none (the built-in baseline is active)");
            else
                sb.AppendLine($"Runtime catalog: {ShortOr(catalogs.CurrentRuntimeCatalogHash, "hash unreadable")}");
            sb.Append($"Backup folder: {(Directory.Exists(catalogs.BackupDirectory) ? "present" : "missing")}");
            return sb.ToString();
        }

        /// <summary>
        /// guard 的一行说明：应用版本、已验证内容、pending 的次数/结果、备份。
        /// includeTimes 为 true 时带上各条记录的时间（面板用）；日志用不带时间的短形式。
        /// </summary>
        public static string DescribeGuard(HotUpdateGuard guard, bool includeTimes = false)
        {
            if (guard == null) return "none";
            string verified = guard.verified == null
                ? "none"
                : $"{Short(guard.verified.manifestHash)} / {Short(guard.verified.catalogHash)}"
                  + (includeTimes ? $" at {guard.verified.timeUtc}" : "");
            string pending = guard.pending == null
                ? "none"
                : $"attempt {guard.pending.attempts} of {Short(guard.pending.manifestHash)} / {Short(guard.pending.catalogHash)}"
                  + $" ({guard.pending.lastResult})" + (includeTimes ? $" at {guard.pending.timeUtc}" : "");
            string backup = guard.backup == null
                ? "none"
                : $"{guard.backup.kind} {Short(guard.backup.catalogHash)}" + (includeTimes ? $" at {guard.backup.timeUtc}" : "");
            string highWater = $"seq {guard.sequence} payload {Short(guard.payloadHash)} key {Short(guard.currentKeyId)}";
            string rotation = $"rotation epoch {guard.rotationEpoch} trusted [{(guard.trustedKeyIds == null ? "" : string.Join(",", guard.trustedKeyIds))}]";
            return $"app {guard.appVersion}, high water {highWater}, {rotation}, verified {verified}, pending {pending}, backup {backup}";
        }

        /// <summary>清掉这次启动的记录（进入 Play 时自动调；测试用完也调，免得面板里留着测试数据）。</summary>
        public static void ResetSession()
        {
            _startup = null;
            _patch = null;
            _failure = null;
            _firstSceneReached = false;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad() => ResetSession();

        static string Short(string hash) => string.IsNullOrEmpty(hash) ? "-" : hash.Length <= 12 ? hash : hash.Substring(0, 12);

        static string ShortOr(string hash, string empty) => string.IsNullOrEmpty(hash) ? empty : Short(hash);
    }
}
