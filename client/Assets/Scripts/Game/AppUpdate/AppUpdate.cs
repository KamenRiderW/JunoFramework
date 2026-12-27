using System;
using System.Runtime.InteropServices;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Game.Contracts;
using JunoFramework.Game.Localization;
using UnityEngine;
using UnityEngine.Networking;
using static JunoFramework.Game.Async.Delay;

#if UNITY_EDITOR || DEVELOPMENT_BUILD
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("JunoFramework.Tests.Gameplay")]
#endif

namespace JunoFramework.Game
{
    /// <summary>
    /// 强更检查：启动时取服务器上的版本要求、和本机版本比，版本太旧时弹框让玩家去更新。
    /// 它是强更检查的唯一入口（见 docs/modules/assets-and-hot-update.md）。随包代码：旧版本装出去以后改不了，版本要求文件的格式只能加字段（AppVersionPolicy）。
    /// - 启动时（Bootstrap，和 catalog 检查同时）：生产 signed 构建只解析签名源按已验证索引校验过的 app_version.json 字节
    ///  （CheckVerified，单源）；Editor/无签名开发例外才用 CheckAsync 自己取。和 Application.version 比，
    ///   总共最多等 SystemSettings 的启动检查时限（和 catalog 检查一样 5 秒，失败按 catalog 的重试间隔重试）；
    ///   超时、取不到、内容不对都照常往下走（只打日志，玩家看不到）。没有远程 catalog 时不检查（NoRemote）。
    ///   之后 PromptAsync 在 Loading 上提示：低于最低版本只有"去更新"，停在那里；低于最新版本"去更新 / 以后再说"，每次启动最多一次。
    /// - 服务器回"需要更新"（客户端的协议版本比服务器旧）：signed 构建只使用启动时已验证的 Policy/PolicyUrl（不 fetch 未签名文件，
    ///   没有就 fail closed）；Editor/无签名开发例外才重新取一次版本要求。然后弹 UI 系统的确认框（只有"去更新"），点了就去更新。
    ///   协议不走热更（docs/decisions/protocol-tables-and-server.md），重新启动拿不到新协议，一定要装新版本。
    /// - 去更新（OpenUpdate）：打开版本要求里的更新地址；WebGL 刷新页面。
    /// 取文件、打开网址、刷新都可以替换（测试用，默认就是正式行为）。日志打 [Update]。仅限主线程。
    /// </summary>
    public static class AppUpdate
    {
        // 登录以后才会用到的文字（表格已经读进来了），在 Net sheet；启动阶段的在 LoadingTexts（Boot sheet，随包）。
        static readonly TextKey UpdateTitleKey = new TextKey("Net.UpdateTitle");

#if UNITY_WEBGL && !UNITY_EDITOR
        public static string RequiredMessage => GameText.Get(LoadingTexts.UpdateRequiredWeb);
        public static string AvailableMessage => GameText.Get(LoadingTexts.UpdateAvailableWeb);
        public static string UpdateButton => GameText.Get(LoadingTexts.Reload);
#else
        public static string RequiredMessage => GameText.Get(LoadingTexts.UpdateRequired);
        public static string AvailableMessage => GameText.Get(LoadingTexts.UpdateAvailable);
        public static string UpdateButton => GameText.Get(LoadingTexts.Update);
#endif
        public static string LaterButton => GameText.Get(LoadingTexts.Later);
        public static string UpdateTitle => GameText.Get(UpdateTitleKey);

        static AppVersion _current;
        static bool _currentParsed;

        /// <summary>
        /// 这个进程的版本要求来源：signed 构建由启动时的 <see cref="CheckVerified"/>/<see cref="MarkUnavailable"/> 标记；
        /// Editor/无签名开发例外由 <see cref="CheckAsync"/> 标记。服务器回 NeedUpdate 时只能按来源选择路径：
        /// signed 构建只使用启动时验过的 Policy/PolicyUrl，绝不 fetch/parse 未签名的 app_version.json。
        /// </summary>
        static bool _signedSource;

        /// <summary>Policy 是不是由签名源按已验证索引提供的（signed 构建里只有它为 true 才允许打开更新地址）。</summary>
        static bool _verifiedPolicy;

        /// <summary>最近一次检查的结果。</summary>
        public static AppUpdateStatus Status { get; private set; }

        /// <summary>最近一次取到的版本要求；从没取到过时为 null。重新检查没取到时留着上一次的（"去更新"要用里面的地址）。</summary>
        public static AppVersionPolicy Policy { get; private set; }

        /// <summary>版本要求文件的地址；没有远程 catalog 时为 null。</summary>
        public static string PolicyUrl { get; private set; }

        /// <summary>最近一次检查的说明（取不到的原因、比较的结果），开发者面板和日志用。</summary>
        public static string Detail { get; private set; } = "";

        /// <summary>这个安装包的版本（Application.version）；格式不对时为 null（出包前会查，不该出现），这时不检查。</summary>
        public static AppVersion CurrentVersion
        {
            get
            {
                if (!_currentParsed)
                {
                    _currentParsed = true;
                    AppVersion.TryParse(Application.version, out _current);
                }
                return _current;
            }
        }

        /// <summary>取文本：返回内容；服务器上没有（404）返回 null；其他失败抛异常。可替换（测试用）。</summary>
        public static Func<string, CancellationToken, UniTask<string>> Fetch { get; set; } = FetchAsync;

        /// <summary>打开网址，默认 Application.OpenURL。可替换（测试用）。</summary>
        public static Action<string> OpenUrlAction { get; set; } = DefaultOpenUrl;

        /// <summary>刷新页面（WebGL），默认调浏览器的 location.reload。可替换（测试用）。</summary>
        public static Action ReloadAction { get; set; } = DefaultReload;

        // ---- 检查 ----

        /// <summary>
        /// 启动时的检查（生产路径）：只解析签名源按已验证索引校验过长度/SHA 的 `app_version.json` 字节，不再自己 fetch。
        /// 结果放进 Status / Policy / Detail。不抛异常；字节非法时按 Unavailable 继续。
        /// </summary>
        public static AppUpdateStatus CheckVerified(byte[] utf8, string source)
        {
            // signed 构建的启动路径（Bootstrap 只在签名索引验证通过后调用）：从这一刻起 NeedUpdate 只认这份已验证要求。
            _signedSource = true;
            _verifiedPolicy = false;
            var current = CurrentVersion;
            if (current == null)
            {
                Detail = $"this build's version '{Application.version}' is not a version ({AppVersion.FormatDescription}); not checking";
                Status = AppUpdateStatus.Unavailable;
                return Status;
            }
            string text;
            try
            {
                text = new System.Text.UTF8Encoding(false, true).GetString(utf8 ?? Array.Empty<byte>());
            }
            catch (Exception e)
            {
                PolicyUrl = source;
                Detail = $"{source} is not valid UTF-8: {e.Message}";
                Status = AppUpdateStatus.Unavailable;
                GameLog.Error($"[Update] The verified version requirement could not be decoded ({Detail}); ignoring it.");
                return Status;
            }
            var policy = AppVersionPolicy.Parse(text, out string error);
            PolicyUrl = source;
            if (policy == null)
            {
                Detail = $"{source} is invalid: {error}";
                Status = AppUpdateStatus.Unavailable;
                GameLog.Error($"[Update] The verified version requirement file is invalid ({error}); ignoring it.");
                return Status;
            }
            _verifiedPolicy = true;
            Status = Judge(policy, current, source);
            LogCheckResult();
            return Status;
        }

        /// <summary>
        /// 有签名身份但这次签名源没验过：不取未签名的版本要求（不静默降级），状态按不可用、不弹强更。
        /// </summary>
        public static void MarkUnavailable(string reason)
        {
            _signedSource = true;
            _verifiedPolicy = false;
            Status = AppUpdateStatus.Unavailable;
            Policy = null;
            PolicyUrl = null;
            Detail = reason;
            LogCheckResult();
        }

        /// <summary>
        /// 开发/Editor 测试口子：没有签名身份时（例外）直接取远程版本要求。生产启动不再调用它（单源），
        /// signed 构建的 NeedUpdate 路径也不会走它（见 <see cref="ResolveNeedUpdateAsync"/>）。
        /// 结果放进 Status / Policy / Detail。不抛异常（取消除外）。
        /// </summary>
        public static async UniTask<AppUpdateStatus> CheckAsync(IAssetManager assets, CancellationToken ct)
        {
            // 这是未签名开发例外入口；Bootstrap 只在没有 ContentSigningIdentity 时调用。
            _signedSource = false;
            _verifiedPolicy = false;
            using (var budget = new RealtimeBudget(ct, SystemSettings.Current.CatalogTimeBudgetSeconds))
            {
                Status = await CheckWithinAsync(assets, budget, ct);
            }
            string message = $"[Update] {Status}: {Detail}";
            if (Status == AppUpdateStatus.Unavailable) GameLog.Warn(message);
            else GameLog.Info(message);
            return Status;
        }

        static async UniTask<AppUpdateStatus> CheckWithinAsync(IAssetManager assets, RealtimeBudget budget, CancellationToken ct)
        {
            // 不先清掉 Policy：这次取不到时留着上一次取到的，"去更新"的按钮还有地址可开。
            var current = CurrentVersion;
            if (current == null)
            {
                Detail = $"this build's version '{Application.version}' is not a version ({AppVersion.FormatDescription}); not checking";
                return AppUpdateStatus.Unavailable;
            }
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            if (_simulated != null)
            {
                PolicyUrl = "(simulated)";
                return Judge(_simulated, current, "simulated (developer build)");
            }
#endif
            string catalogUrl = assets?.RemoteCatalogUrl;
            if (string.IsNullOrEmpty(catalogUrl))
            {
                PolicyUrl = null;
                Detail = "no remote catalog";
                return AppUpdateStatus.NoRemote;
            }
            PolicyUrl = PolicyUrlFor(catalogUrl);

            string text;
            try
            {
                text = await FetchWithRetriesAsync(PolicyUrl, budget, ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Detail = $"{PolicyUrl} did not answer within {budget.Seconds:0.#} s";
                return AppUpdateStatus.Unavailable;
            }
            catch (Exception e) when (!(e is OperationCanceledException))
            {
                Detail = $"{PolicyUrl} could not be fetched: {e.Message}";
                return AppUpdateStatus.Unavailable;
            }
            if (text == null)
            {
                Detail = $"{PolicyUrl} is not on the server (no version requirement)";
                return AppUpdateStatus.Unavailable;
            }
            var policy = AppVersionPolicy.Parse(text, out string error);
            if (policy == null)
            {
                Detail = $"{PolicyUrl} is invalid: {error}";
                GameLog.Error($"[Update] The version requirement file is invalid ({error}); ignoring it.");
                return AppUpdateStatus.Unavailable;
            }
            return Judge(policy, current, PolicyUrl);
        }

        static AppUpdateStatus Judge(AppVersionPolicy policy, AppVersion current, string from)
        {
            Policy = policy;
            var status = policy.Evaluate(current);
            Detail = $"this build {current}; {policy} ({from})";
            return status;
        }

        static void LogCheckResult()
        {
            string message = $"[Update] {Status}: {Detail}";
            if (Status == AppUpdateStatus.Unavailable) GameLog.Warn(message);
            else GameLog.Info(message);
        }

        /// <summary>失败按 catalog 检查的间隔重试，直到成功、服务器上没有（null）或者到时间（抛 OperationCanceledException）。</summary>
        static async UniTask<string> FetchWithRetriesAsync(string url, RealtimeBudget budget, CancellationToken ct)
        {
            var delays = SystemSettings.Current.CatalogRetryDelays;
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    return await Fetch(url, budget.Token);
                }
                catch (Exception e) when (!(e is OperationCanceledException) && attempt < delays.Count)
                {
                    GameLog.Info($"[Update] Fetching {url} failed (attempt {attempt + 1}), retrying in {delays[attempt]} s: {e.Message}");
                    await DelayOrNextFrame(delays[attempt], budget.Token);
                }
            }
        }

        /// <summary>版本要求文件的地址：远程 catalog（.hash）所在的文件夹 + app_version.json。</summary>
        public static string PolicyUrlFor(string catalogUrl)
        {
            int slash = catalogUrl.LastIndexOf('/');
            return (slash >= 0 ? catalogUrl.Substring(0, slash + 1) : "") + AppVersionPolicy.FileName;
        }

        static async UniTask<string> FetchAsync(string url, CancellationToken ct)
        {
            // 带上按分钟变的参数：浏览器、中间的缓存不会一直给旧的（CDN 对这个文件也要不缓存或只缓存很短，和 catalog 一样）。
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

        // ---- 启动时的提示 ----

        /// <summary>
        /// 按 Status 在 Loading 上提示（测试用；Bootstrap 通过 AppUpdateProvider 走契约版本）：UpdateRequired 时只有"去更新"、进度条收起，永远不返回（ct 取消时抛取消异常）；
        /// UpdateAvailable 时"去更新 / 以后再说"，点"以后再说"返回；其他直接返回。
        /// </summary>
        public static UniTask PromptAsync(LoadingScreen screen, CancellationToken ct) =>
            PromptAsync(new LoadingScreenPrompt(screen), ct);

        /// <summary>
        /// 按 Status 在 prompt 上提示（契约版本）：UpdateRequired 时只有"去更新"、进度条收起，永远不返回（ct 取消时抛取消异常）；
        /// UpdateAvailable 时"去更新 / 以后再说"，点"以后再说"返回；其他直接返回。点"去更新"后提示还在（没更新就回来的玩家还能选）。
        /// </summary>
        public static async UniTask PromptAsync(IAppUpdatePrompt prompt, CancellationToken ct)
        {
            if (Status == AppUpdateStatus.UpdateRequired)
            {
                GameLog.Warn($"[Update] This version is too old; the player has to update ({Detail}).");
                var required = new[] { new PromptChoice(UpdateButton, true) };
                while (true)
                {
                    await prompt.AskAsync(RequiredMessage, required, ct);
                    OpenUpdate();
                }
            }
            if (Status != AppUpdateStatus.UpdateAvailable) return;
            GameLog.Info("[Update] A newer version is available; asking the player once.");
            var available = new[] { new PromptChoice(UpdateButton), new PromptChoice(LaterButton) };
            while (await prompt.AskAsync(AvailableMessage, available, ct) == 0)
                OpenUpdate();
            GameLog.Info("[Update] The player chose to update later.");
        }

        // ---- 服务器说"需要更新" ----

        /// <summary>
        /// 服务器回"需要更新"（客户端的协议版本比服务器旧）后的界面（登录界面、登录后断线时调）：先按版本要求来源确定
        /// "去更新"要用的地址，再弹系统栈的确认框（只有"去更新"一个按钮），点了就去更新。
        /// 返回玩家点没点"去更新"（确认框被关掉、返回键时 false，什么也不做）。要在 UI 系统可用以后调（Services 已发布）；
        /// assets 默认 Services.Assets（测试换成假的，只在未签名开发例外里用）。
        /// </summary>
        public static async UniTask<bool> ShowNeedUpdateAsync(CancellationToken ct = default, IAssetManager assets = null)
        {
            Status = await ResolveNeedUpdateAsync(ct, assets);
            GameLog.Info($"[Update] The server needs a newer client; asking the player to update (version check {Status}: {Detail}).");
            bool update = await Services.Ui.SystemConfirmAsync(UpdateTitle, RequiredMessage, UpdateButton, "", ct); // 系统提示：放系统栈
            if (update) OpenUpdate();
            return update;
        }

        /// <summary>
        /// 服务器回 NeedUpdate 时版本要求的来源选择（单源）：
        /// - signed 构建（启动时调用过 <see cref="CheckVerified"/> 或 <see cref="MarkUnavailable"/>）：只使用启动时已验签/摘要校验过的
        ///   <see cref="Policy"/>/<see cref="PolicyUrl"/>，**不 fetch、不解析未签名的 app_version.json**；没有已验证要求时 fail closed
        ///   （Status=Unavailable、不打开任何更新地址）；
        /// - Editor/无签名开发例外（启动时调用过 <see cref="CheckAsync"/>）：保持原来的"重新取一次版本要求"行为。
        /// 不弹框、不打开网址；<see cref="ShowNeedUpdateAsync"/> 和测试/证据共用。不抛异常（取消除外）。
        /// </summary>
        internal static async UniTask<AppUpdateStatus> ResolveNeedUpdateAsync(CancellationToken ct, IAssetManager assets)
        {
            if (_signedSource)
            {
                if (!_verifiedPolicy || Policy == null)
                {
                    Status = AppUpdateStatus.Unavailable;
                    Detail = "this is a signed build; no verified version requirement was loaded at start, " +
                             "and the unsigned app_version.json was not fetched";
                    PolicyUrl = null;
                    LogCheckResult();
                    return Status;
                }
                var current = CurrentVersion;
                if (current == null)
                {
                    Status = AppUpdateStatus.Unavailable;
                    Detail = $"this build's version '{Application.version}' is not a version ({AppVersion.FormatDescription}); not checking";
                    LogCheckResult();
                    return Status;
                }
                Status = Judge(Policy, current, PolicyUrl ?? "(verified at start)");
                LogCheckResult();
                return Status;
            }

            // 开发/Editor 例外：没有签名身份时才允许重新取远程版本要求。
            using (var budget = new RealtimeBudget(ct, SystemSettings.Current.CatalogTimeBudgetSeconds))
            {
                Status = await CheckWithinAsync(assets ?? Services.Assets, budget, ct);
            }
            string message = $"[Update] {Status}: {Detail}";
            if (Status == AppUpdateStatus.Unavailable) GameLog.Warn(message);
            else GameLog.Info(message);
            return Status;
        }

        // ---- 去更新 ----

        /// <summary>去更新：WebGL 刷新页面；其他平台打开版本要求里的更新地址（没有地址时只打错误日志）。</summary>
        public static void OpenUpdate()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            GameLog.Info("[Update] Reloading the page to get the new version.");
            ReloadAction?.Invoke();
#else
            // signed 构建只能打开启动时按已验证索引校验过的地址；没有就 fail closed，绝不打开未验证 URL。
            if (_signedSource && !_verifiedPolicy)
            {
                GameLog.Error("[Update] This is a signed build without a verified version requirement; not opening any update URL.");
                return;
            }
            string url = Policy?.updateUrl;
            if (string.IsNullOrEmpty(url))
            {
                GameLog.Error("[Update] No update URL in the version requirement; cannot open the store page.");
                return;
            }
            GameLog.Info($"[Update] Opening {url}");
            OpenUrlAction?.Invoke(url);
#endif
        }

        static void DefaultOpenUrl(string url) => Application.OpenURL(url);

        static void DefaultReload()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            JunoFrameworkAppUpdate_Reload();
#else
            GameLog.Info("[Update] Reloading the page only works in WebGL.");
#endif
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        [DllImport("__Internal")] static extern void JunoFrameworkAppUpdate_Reload();
#endif

        /// <summary>开发者面板显示的说明。</summary>
        public static string Describe() =>
            $"This build: {Application.version}{(CurrentVersion == null ? " (not a valid version)" : "")}\n" +
            $"Status: {Status}\nRequirement file: {PolicyUrl ?? "(none)"}\n{Detail}";

        // ---- 测试口子（编译开关里：会改变行为） ----

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        static AppVersionPolicy _simulated;

        /// <summary>模拟版本要求（不去取文件，没有远程 catalog 时也生效）；null 取消模拟。下一次检查起生效。启动参数 -simulateAppUpdate 和测试用。</summary>
        public static void DevSimulatePolicy(AppVersionPolicy policy) => _simulated = policy;

        public static AppVersionPolicy DevSimulatedPolicy => _simulated;
#endif

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        internal static void ResetOnLoad()
        {
            Status = AppUpdateStatus.NotChecked;
            Policy = null;
            PolicyUrl = null;
            Detail = "";
            _current = null;
            _currentParsed = false;
            _signedSource = false;
            _verifiedPolicy = false;
            Fetch = FetchAsync;
            OpenUrlAction = DefaultOpenUrl;
            ReloadAction = DefaultReload;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            _simulated = null;
#endif
        }
    }
}
