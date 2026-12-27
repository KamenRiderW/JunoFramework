using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Core.Diagnostics;
using UnityEngine;
using UnityEngine.Networking;

namespace JunoFramework.Game.HotUpdate
{
    public enum PatchManifestStatus
    {
        NotRead,

        /// <summary>没有远程内容目录（Editor 的 Use Asset Database）：不读清单。</summary>
        NoRemote,

        /// <summary>读到了、校验通过。</summary>
        Ok,

        /// <summary>在线时取不到、格式坏或者和这次构建对不上：按暂存失败处理（失败界面在后续的启动协调器里）。</summary>
        Failed,
    }

    /// <summary>
    /// 补丁清单的客户端入口：启动时读清单并校验。
    /// 位置是内容目录检查之后、登录之前：读远程内容文件夹里的 patch_manifest.json 和目录的 .hash，
    /// 校验 schema / version（等于 Application.version）/ platform / catalogHash / contentHash，把这次要准备的 bundle 打进日志。
    /// 热更新流程调整（docs/modules/assets-and-hot-update.md）。Bootstrap 经 HotUpdateFlow 每次启动都读
    /// （目录 UpToDate 也读：上次没下完的补丁还能靠清单找出来），读出可信的清单后由协调器暂存、下载和激活。没有远程目录时不读；
    /// 目录检查本身失败（离线）时由 Bootstrap 跳过。取不到（在线）/格式坏/对不上都是 Failed，不能当成"没有补丁"。
    /// 仅限主线程。取文件可替换（测试用）。
    /// </summary>
    public static class PatchManifestLoader
    {
        /// <summary>日志标签，和别的系统一样在 Console 里按它过滤。</summary>
        public const string LogTag = "[Patch]";

        /// <summary>取文本：返回内容；服务器上没有（404）返回 null；其他失败抛异常。可替换（测试用）。</summary>
        public static Func<string, CancellationToken, UniTask<string>> Fetch { get; set; } = FetchAsync;

        public static PatchManifestStatus Status { get; private set; } = PatchManifestStatus.NotRead;

        /// <summary>最近一次读到的清单（Status == Ok 时不为 null）。</summary>
        public static PatchManifest Manifest { get; private set; }

        /// <summary>清单的地址（没有远程目录时为 null）。</summary>
        public static string ManifestUrl { get; private set; }

        /// <summary>最近一次读的结果说明：成功时是包的个数/大小，失败时是原因。</summary>
        public static string Detail { get; private set; } = "";

        /// <summary>
        /// 生产路径：只解析签名源按已验证索引校验过长度/SHA 的 `patch_manifest.json` 字节，不再自己 fetch。
        /// catalogHash 用签名索引里的 Addressables `.hash` token 校验；不抛异常，失败时 Status=Failed、Detail 是原因。
        /// </summary>
        public static PatchManifestStatus LoadVerified(byte[] utf8, string expectedCatalogHash, string sourceUrl)
        {
            Reset();
            ManifestUrl = sourceUrl;
            string text;
            try
            {
                text = new System.Text.UTF8Encoding(false, true).GetString(utf8 ?? Array.Empty<byte>());
            }
            catch (Exception e)
            {
                Fail($"{sourceUrl} is not valid UTF-8: {e.Message}");
                return Status;
            }
            var manifest = PatchManifest.Parse(text, out string parseProblem);
            if (manifest == null)
            {
                Fail($"{sourceUrl} is invalid: {parseProblem}");
                return Status;
            }
            if (!manifest.Validate(Application.version, PatchManifest.PlatformName, expectedCatalogHash, out string problem))
            {
                Fail($"{sourceUrl} does not match this build: {problem}");
                return Status;
            }
            Manifest = manifest;
            Status = PatchManifestStatus.Ok;
            Detail = $"{manifest.Describe()}, contentHash {manifest.contentHash}";
            GameLog.Info($"{LogTag} Verified manifest {manifest.contentHash} for {manifest.version} / {manifest.platform}: {manifest.Describe()}.");
            if (manifest.bundles.Length > 0)
            {
                foreach (var bundle in manifest.bundles)
                    GameLog.Info($"{LogTag}   {bundle.file}  {bundle.bytes} B{(bundle.code ? "  (code)" : "")}");
            }
            return Status;
        }

        /// <summary>
        /// 开发/Editor 测试口子：没有签名身份时（例外）自己取远程清单和 .hash。生产启动不再调用它（单源）。
        /// 不抛异常（取消除外）：失败时 Status = Failed、Detail 是原因，由调用方决定怎么处理。
        /// </summary>
        public static async UniTask<PatchManifestStatus> LoadAsync(IAssetManager assets, CancellationToken ct)
        {
            Reset();
            string catalogUrl = assets?.RemoteCatalogUrl;
            if (string.IsNullOrEmpty(catalogUrl))
            {
                Status = PatchManifestStatus.NoRemote;
                Detail = "no remote catalog";
                GameLog.Info($"{LogTag} No remote catalog; not reading the patch manifest.");
                return Status;
            }

            ManifestUrl = PatchManifest.UrlFor(catalogUrl);
            using (var budget = new RealtimeBudget(ct, SystemSettings.Current.CatalogTimeBudgetSeconds))
            {
                try
                {
                    var (manifestText, catalogHashText) =
                        await UniTask.WhenAll(Fetch(ManifestUrl, budget.Token), Fetch(catalogUrl, budget.Token));
                    Judge(manifestText, catalogHashText, catalogUrl);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    Fail($"{ManifestUrl} did not answer within {budget.Seconds:0.#} s");
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception e)
                {
                    Fail($"{ManifestUrl} could not be fetched: {e.Message}");
                }
            }
            return Status;
        }

        static void Judge(string manifestText, string catalogHashText, string catalogUrl)
        {
            if (manifestText == null)
            {
                Fail($"{ManifestUrl} is not on the server");
                return;
            }
            if (string.IsNullOrWhiteSpace(catalogHashText))
            {
                Fail($"{catalogUrl} did not return a catalog hash");
                return;
            }
            string catalogHash = catalogHashText.Trim();
            var manifest = PatchManifest.Parse(manifestText, out string parseProblem);
            if (manifest == null)
            {
                Fail($"{ManifestUrl} is invalid: {parseProblem}");
                return;
            }
            if (!manifest.Validate(Application.version, PatchManifest.PlatformName, catalogHash, out string problem))
            {
                Fail($"{ManifestUrl} does not match this build: {problem}");
                return;
            }

            Manifest = manifest;
            Status = PatchManifestStatus.Ok;
            Detail = $"{manifest.Describe()}, contentHash {manifest.contentHash}";
            GameLog.Info($"{LogTag} Manifest {manifest.contentHash} for {manifest.version} / {manifest.platform}: {manifest.Describe()}.");
            if (manifest.bundles.Length > 0)
            {
                foreach (var bundle in manifest.bundles)
                    GameLog.Info($"{LogTag}   {bundle.file}  {bundle.bytes} B{(bundle.code ? "  (code)" : "")}");
            }
        }

        static void Fail(string reason)
        {
            Status = PatchManifestStatus.Failed;
            Detail = reason;
            GameLog.Error($"{LogTag} Patch manifest failed: {reason}");
        }

        static void Reset()
        {
            Status = PatchManifestStatus.NotRead;
            Manifest = null;
            ManifestUrl = null;
            Detail = "";
        }

        static async UniTask<string> FetchAsync(string url, CancellationToken ct)
        {
            // 和版本要求文件一样带上按分钟变的参数：清单和 catalog 都要不缓存或只缓存很短时间。
            string busted = url + (url.IndexOf('?') < 0 ? "?" : "&") + "t=" + DateTime.UtcNow.Ticks / TimeSpan.TicksPerMinute;
            using (var request = UnityWebRequest.Get(busted))
            {
                try
                {
                    await request.SendWebRequest().ToUniTask(cancellationToken: ct, cancelImmediately: true);
                }
                catch (UnityWebRequestException e) when (e.ResponseCode == 404)
                {
                    return null;
                }
                return request.downloadHandler.text;
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad()
        {
            Fetch = FetchAsync;
            Reset();
        }
    }
}
