using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Game.Contracts;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Localization;
using JunoFramework.Game.Quality;
using JunoFramework.Game.UI;
using UnityEngine;

namespace JunoFramework.Game
{
    public enum BootState
    {
        Initializing,
        Ready,
        Failed,

        /// <summary>这个版本低于版本要求的最低版本：停在 Loading 上的"去更新"。</summary>
        UpdateRequired,
    }

    /// <summary>
    /// 启动入口：Boot 场景里第一个运行的脚本，依次应用系统设置、建界面系统和 Loading、初始化资源、检查更新、加载热更代码，再进第一个场景。
    /// Boot 场景是 Build Settings 里唯一的场景。详细步骤：先应用系统策略值（含屏幕模式，GameScreen 按它锁方向），
    /// 再创建常驻的 EventSystem、开发者界面、UI 系统（UI 相机）、画面区域两边的填充（ScreenFrame）和 Loading，
    /// 再初始化 IAssetManager，发布 Services（资源、场景、界面），检查 / 更新远程 catalog（失败时离线继续，见 RemoteContent），
    /// 同时做强更检查（AppUpdate：低于最低版本停在"去更新"，低于最新版本问一次），换上远程版的
    /// Loading 表现（本机已缓存时；没缓存就在后台下载，见 RemoteLoadingView），把 Boot label 预加载进常驻作用域，
    /// 加载热更代码（CodeLoader：热更入口建和游戏服务器的连接、登录服务这些框架的服务，发布 GameServices；游戏自己的服务在发布时由游戏层建），
    /// 最后用 SceneLoader 进入第一个场景（_firstSceneKey，默认登录场景；登录成功后由登录场景切到通用主场景）。
    /// 离线构建（JUNOFRAMEWORK_OFFLINE，3a-3a）：跳过强更检查、远程目录检查、热更/补丁、远程 Loading，热更入口换成 OfflineGameEntry（不发布 GameServices），
    /// 第一个场景用 _offlineFirstSceneKey（留空时退回 _firstSceneKey）。
    /// 场景和它的远程内容在进场景前按需下载；进度条从头到尾连续。
    /// 初始化失败、进第一个场景失败时不进游戏：普通模式只显示一行提示，开发者模式另外弹出详情。Addressables 的 InitializeAsync
    /// 失败后再调用不会真的重试，所以这里不提供进程内重试，需要重启应用（WebGL：刷新页面）。
    /// </summary>
    public class Bootstrap : MonoBehaviour
    {
        /// <summary>初始化失败时玩家看到的一行提示（随包的启动阶段文字）。</summary>
#if UNITY_WEBGL && !UNITY_EDITOR
        public static string FailedMessage => GameText.Get(LoadingTexts.InitFailedWeb);
#else
        public static string FailedMessage => GameText.Get(LoadingTexts.InitFailedApp);
#endif
        public const string InitFailedTitle = "Initialization failed";
        public const string FirstSceneFailedTitle = "Entering the first scene failed";

        /// <summary>Boot 之后进入的场景（Addressables 里场景的 key）。</summary>
        [SerializeField] string _firstSceneKey = FrameworkKeys.Scene_Login;

        /// <summary>
        /// 离线包（JUNOFRAMEWORK_OFFLINE 构建）进入的第一个场景（Addressables 里的 key）。留空时退回 _firstSceneKey。
        /// 游戏场景名由项目写在 Boot.unity 里（框架源码不写死游戏名）。
        /// </summary>
        [SerializeField] string _offlineFirstSceneKey;
        [SerializeField] LoadingScreen _loadingScreenPrefab;
        [SerializeField] UiManager _uiRootPrefab;

        [Tooltip("画面区域两边的填充（Assets/Prefabs/Boot/ScreenFrame.prefab）。")]
        [SerializeField] ScreenFrame _screenFramePrefab;

        [Tooltip("系统策略值（Assets/Data/System/SystemSettings.asset），第一次启动时最先应用。")]
        [SerializeField] SystemSettings _systemSettings;

        [Tooltip("启动阶段用的文字（Assets/Data/Text/BootTexts.json，转换表格时生成）：表格下载之前的 Loading 用它。")]
        [SerializeField] TextAsset _bootTexts;

        LoadingScreen _screen;
        bool _failureDialogOpen;
        string _failureTitle;

        public BootState State { get; private set; } = BootState.Initializing;
        public string Error { get; private set; }

        /// <summary>失败详情（异常、平台、版本），开发者模式的对话框显示的就是它。</summary>
        public string ErrorDetails { get; private set; }

        /// <summary>
        /// 最近一次启动各阶段的耗时（一行文字，例如 "initialize 120 ms, catalog 35 ms, ..."），第一个场景进入后才有；
        /// 同时打一条 [Boot] Timing 日志。给真机 / WebGL 上看首次启动耗时用（Run Smoke Tests 的汇总里也会带上）。
        /// </summary>
        public static string LastTiming { get; private set; }

        /// <summary>最近一次成功启动配置的第一个场景（key）；进入成功后才记录，失败的启动不覆盖。</summary>
        public static string FirstSceneKey { get; private set; }

        /// <summary>最近一次成功启动实际进入的第一个场景（key），测试用它确认 Boot 进了配置的场景。</summary>
        public static string EnteredFirstSceneKey { get; private set; }

        /// <summary>子类可替换（测试用）。</summary>
        protected virtual IAssetManager CreateManager()
        {
            var settings = SystemSettings.Current;
            return new AddressablesAssetManager("Global")
            {
                CacheReadyTimeoutSeconds = settings.CacheReadyTimeoutSeconds,
                DownloadAllBatchBundles = settings.FullDownloadBatchBundles,
                DownloadAllBatchBytes = settings.FullDownloadBatchBytes,
            };
        }

        void Start()
        {
            // 应用在前台时屏幕不变暗、不锁屏（安卓是窗口的 FLAG_KEEP_SCREEN_ON，iOS 是 idleTimerDisabled）。
            // 只在应用窗口显示时起作用，切到后台后系统照常息屏。WebGL 上浏览器不理会这个设置。
            Screen.sleepTimeout = SleepTimeout.NeverSleep;

            // 系统策略值最先应用（后面建的服务从 SystemSettings.Current 取默认值）。只在第一次：从别的场景回到 Boot、测试里建的 Bootstrap 不再应用。
            if (!SystemSettings.IsApplied)
            {
                SystemSettings.Apply(_systemSettings);
                GameText.InitBoot(_bootTexts); // 按存档 / 系统语言选语言（上线的语言在 SystemSettings 里），读随包的启动阶段文字
                if (GameTime.TargetFrameRate != GameTime.DefaultFrameRate) GameTime.SetTargetFrameRate(GameTime.DefaultFrameRate);
                GameScreen.Refresh(); // 屏幕模式在配置里：马上按它锁方向、算画面区域，后面建的界面和相机用的就是对的
                GameQuality.Initialize(); // 画质：玩家选过的档，没选过用默认档
            }

            // 最先创建：初始化失败时也要能显示提示、操作界面、打开开发者模式。
            PersistentEventSystem.Ensure();
            DevHooks.EnsureUi();
            // UI 系统要在 Loading 之前：Loading 的界面走 UI 相机。第一次启动时接管 Boot 场景的主相机。
            bool firstStart = UiManager.Instance == null;
            var ui = UiManager.EnsureCreated(_uiRootPrefab);
            if (firstStart) ui.AdoptScene(gameObject.scene);
            ScreenFrame.EnsureCreated(_screenFramePrefab);
            _screen = LoadingScreen.EnsureCreated(_loadingScreenPrefab);
            RunAsync().Forget();
        }

        void OnDestroy() => DevHooks.EnabledChanged -= OnDevModeChanged;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad()
        {
            LastTiming = null;
            FirstSceneKey = null;
            EnteredFirstSceneKey = null;
        }

        async UniTask RunAsync()
        {
            var progress = _screen.Begin();
            var timing = new StageTimer();
            IAssetManager manager = null;
            HotUpdateFlow hotUpdate = null;
            PatchManifest firstSceneManifest = null;
            bool catalogChanged = false;
            bool codeLoaded = false;
            try
            {
                if (Services.IsReady)
                {
                    // 已经初始化过又进了 Boot 场景（正常流程不会：回登录直接换到登录场景；只有测试会这样走）时，不重复初始化。
                    GameLog.Info("[Boot] Services already ready, skipping initialization.");
                }
                else
                {
                    progress.Range(0f, 0.04f, GameText.Get(LoadingTexts.Initializing)).Report(0f);
                    manager = CreateManager();

#if !JUNOFRAMEWORK_OFFLINE
                    // 构建身份/公钥（构建时注入；Editor/无签名产品缺失）：决定是否走签名源、以及 guard 的初始 keyId。
                    ContentSigningIdentity.TryLoad(out ContentSigningIdentity signingIdentity, out string identityError);
                    if (signingIdentity == null)
                        GameLog.Info($"[Boot] Signed content source is not available: {identityError}");

                    // 证据日志开关要在 guard 恢复之前生效：恢复/回退的 EVIDENCE 行也要能被 -contentSigningDiag 打开（ReleaseLocal）。
                    SignedContentSource.ApplyCommandLineEvidenceFlag();
                    // 启动最前面清掉上次中断（杀进程/断电）留下的 `.part`。此时还没有任何下载或缓存写入，
                    // 不与 active 写入并发；正在写的 `.part` 由缓存自己跳过（single-flight 保护）。
#if UNITY_WEBGL && !UNITY_EDITOR
                    // WebGL 不建持久已验证 store，没有 `.part`/content 文件可清；浏览器 HTTP 缓存由浏览器管理。
                    SignedContentSource.LogEvidence("[Content] EVIDENCE temp-cleanup skipped=webgl (no persistent verified store)");
#else
                    var temporaryCleanup = VerifiedContentCache.Shared.CleanupTemporaryFiles();
                    SignedContentSource.LogEvidence($"[Content] EVIDENCE temp-cleanup deleted={temporaryCleanup.DeletedCount} " +
                                                    $"skippedActive={temporaryCleanup.SkippedActivePaths.Count} " +
                                                    $"failed={temporaryCleanup.FailedPaths.Count} files={VerifiedContentCache.Shared.FilesDirectory}");
                    if (temporaryCleanup.DeletedCount > 0 || temporaryCleanup.FailedPaths.Count > 0)
                        GameLog.Info($"[Content] Interrupted download cleanup: deleted={temporaryCleanup.DeletedCount} " +
                                     $"failed={temporaryCleanup.FailedPaths.Count}.");
#endif
                    // 热更新流程Addressables 初始化之前读 guard/已验证内容，必要时恢复备份或回落安装包基线
                    // （初始化时会加载本机运行时目录缓存，之后再读就晚了）。见 `docs/modules/assets-and-hot-update.md`。
                    var catalogStorage = new HotUpdateCatalogStorage();
                    var prompts = new HotUpdatePrompts(_screen, progress.Range(0.1f, 0.15f));
                    hotUpdate = new HotUpdateFlow(manager, new HotUpdateGuardFile(), catalogStorage, prompts,
                        new HotUpdateFlowOptions
                        {
                            CheckDiskSpace = Application.platform != RuntimePlatform.WebGLPlayer,
                            EstimatedSize = Application.platform == RuntimePlatform.WebGLPlayer,
                            InitialKeyId = signingIdentity?.KeyId ?? "",
                        });
                    var startup = await hotUpdate.PrepareBeforeInitializeAsync(destroyCancellationToken);
                    HotUpdateStatus.RecordStartup(startup);
                    timing.Mark($"guard ({startup})");
#else
                    // 离线包没有热更：不读 guard、不准备补丁、不记录热更状态。
                    GameLog.Info("[Offline] hot update skipped");
                    timing.Mark("offline (hot update skipped)");
#endif

                    await manager.InitializeAsync(destroyCancellationToken);
                    timing.Mark("initialize");
                    var persistentScope = manager.CreateScope("Persistent");
                    var ui = UiManager.Instance;
                    ui.Bind(manager);
                    var scenes = new SceneLoader(manager, _screen, ui);
                    Services.Publish(manager, persistentScope, scenes, ui);
                    _screen.ConfigureLoadingInterfaces(manager, persistentScope);
                    GameLog.Info("[Boot] IAssetManager initialized.");

#if !JUNOFRAMEWORK_OFFLINE
                    // Addressables 初始化（只用安装包/本地 catalog）之后，签名源一次 fetch/验签 pointer/index/sig；
                    // 只有验签/绑定/高水位通过才用已验证字节解析 catalog、app_version、patch_manifest。
                    // 签名失败/网络失败都继续用上一个可用版本或安装包基线；签名构建不再自己取未签名的版本要求/清单。
                    var appUpdate = AppUpdateProvider.Current;
                    var signedSource = new SignedContentSource(manager, hotUpdate, catalogStorage, signingIdentity);
                    scenes.RemoteContent.Probe = signedSource;
                    await scenes.RemoteContent.CheckAsync(progress.Range(0.04f, 0.1f, RemoteContent.CheckingStage), destroyCancellationToken);
                    timing.Mark($"catalog ({scenes.RemoteContent.CatalogStatus})");
                    var signed = scenes.RemoteContent.SignedResult;
                    if (signed != null && signed.IsVerified)
                    {
                        appUpdate.CheckVerified(signed.AppVersionBytes, signed.AppVersionUrl);
                        SignedContentSource.LogEvidence($"[Content] EVIDENCE app-version status={appUpdate.Status} " +
                                                        $"source={signed.AppVersionUrl} bytes={signed.AppVersionBytes?.Length ?? 0}");
                        hotUpdate.AttachSignedCatalog(signed.ToUpdate());
                    }
                    else if (signingIdentity != null)
                    {
                        // 有签名身份但这次没验过：绝不退回未签名的版本要求（不静默降级）。
                        appUpdate.MarkUnavailable("the signed content source did not verify; the unsigned version requirement was not fetched");
                    }
                    else
                    {
                        // 开发/Editor 例外：没有签名身份时按原来的远程检查。
                        await appUpdate.CheckAsync(manager, destroyCancellationToken);
                    }
                    timing.Mark($"version ({appUpdate.Status})");
                    if (appUpdate.Status == AppUpdateStatus.UpdateRequired) State = BootState.UpdateRequired;
                    await appUpdate.PromptAsync(new LoadingScreenPrompt(_screen), destroyCancellationToken); // 要更新才能进游戏时停在这里

                    // 补丁清单 + 暂存 + 下载（热更新流程）：目录检查之后、登录之前读清单；有补丁时先暂存新目录、
                    // 弹通知窗、按清单下载。目录检查失败（离线）时不读、不下载，按原来的离线规则继续。
                    var update = await hotUpdate.RunAsync(
                        ct => ReadPatchManifestAsync(manager, signed, signingIdentity != null, ct), scenes.RemoteContent.CatalogStatus,
                        destroyCancellationToken);
                    HotUpdateStatus.RecordPatch(update.Outcome, update.Detail);
                    timing.Mark($"patch ({update.Outcome})");
                    if (update.Outcome == HotUpdateOutcome.Quit)
                    {
                        HotUpdateStatus.RecordPatch(HotUpdateOutcome.Quit, "the player quit during the hot update");
                        QuitAfterHotUpdate(hotUpdate, "[Boot] The player quit during the hot update; not entering the game.");
                        return;
                    }
                    if (update.Outcome == HotUpdateOutcome.RetryOnly)
                    {
                        Fail(InitFailedTitle, new InvalidOperationException("The previous version could not be restored; restart the app to try again."), "Hot update");
                        return;
                    }
                    if (update.Outcome == HotUpdateOutcome.ReadyToStage)
                    {
                        var applied = await ApplyPatchAsync(hotUpdate, manager, update.Manifest, progress, timing, destroyCancellationToken);
                        codeLoaded = applied.CodeLoaded;
                        if (applied.Outcome == HotUpdateOutcome.ReadyToStage)
                        {
                            HotUpdateStatus.RecordPatch(HotUpdateOutcome.ReadyToStage, "the patch was applied and the new catalog activated");
                            firstSceneManifest = update.Manifest;
                            catalogChanged = applied.CatalogChanged;
                        }
                        else if (applied.Outcome == HotUpdateOutcome.Quit)
                        {
                            HotUpdateStatus.RecordPatch(HotUpdateOutcome.Quit, "the player quit after the patch could not be activated");
                            QuitAfterHotUpdate(hotUpdate, "[Boot] The player quit after the patch could not be activated; not entering the game.");
                            return;
                        }
                        else if (applied.Outcome == HotUpdateOutcome.ContinueOldVersion)
                        {
                            HotUpdateStatus.RecordPatch(HotUpdateOutcome.ContinueOldVersion,
                                "the patch was not applied; continuing with the previous usable version");
                        }
                        else
                        {
                            Fail(InitFailedTitle, new InvalidOperationException("The new content could not be prepared and there is no usable previous version; restart the app."), "Hot update");
                            return;
                        }
                    }
                    else if (update.Outcome == HotUpdateOutcome.NoPatch || update.Outcome == HotUpdateOutcome.Verified)
                    {
                        // 空清单/已验证也是“这份内容能进登录”：第一个场景成功后记已验证（当前目录就是清单里的那份），
                        // 以后备份“上一个可用版本”时就有依据。目录有更新时只换目录，不清缓存；旧缓存留到第一个场景成功后。
                        // “用旧版本继续”不在这里，绝不能换目录。
                        firstSceneManifest = update.Manifest;
                        if (hotUpdate.HasCatalogUpdate)
                        {
                            // 没有 bundle 的目录更新也可能激活失败：先写 pending、再备份，失败时下次启动才能恢复/回落。
                            if (!hotUpdate.BeginCatalogActivation(update.Manifest))
                            {
                                Fail(InitFailedTitle, new InvalidOperationException(
                                    "The catalog update could not be recorded before activation; restart the app."), "Hot update");
                                return;
                            }
                            MaybeKillAfterPendingProbe("catalog");
                            if (!await hotUpdate.BackupBeforeActivationAsync(destroyCancellationToken))
                            {
                                hotUpdate.ReportAttemptResult("the previous usable version could not be backed up before activating the catalog update");
                                Fail(InitFailedTitle, new InvalidOperationException(
                                    "The catalog update could not be backed up; restart the app."), "Hot update");
                                return;
                            }
                            try
                            {
                                // 签名源已经暂存了已验证 locator；这里只写活动 store + 换 locator，不再 fetch。
                                var activation = await hotUpdate.ActivateAsync(update.Manifest, destroyCancellationToken);
                                if (activation != HotUpdateActivation.Activated)
                                {
                                    hotUpdate.ReportAttemptResult("activating the verified catalog update failed");
                                    Fail(InitFailedTitle, new InvalidOperationException(
                                        "The verified catalog update could not be activated; restart the app."), "Activating catalog updates without a patch");
                                    return;
                                }
                                catalogChanged = true;
                                GameLog.Info("[Boot] Activated the verified catalog update without a patch to stage.");
                            }
                            catch (Exception e)
                            {
                                // 不能在同一进程假装还在旧目录上：目录可能已经换了一部分，重启由 guard/已验证内容决定下次跑哪份。
                                hotUpdate.ReportAttemptResult("activating the catalog update failed");
                                Fail(InitFailedTitle, e, "Activating catalog updates without a patch");
                                return;
                            }
                        }
                    }

                    // 远程版 Loading 表现：本机已缓存就换上（渐变）；没缓存就在后台下载，从下一次 Loading 开始用。不挡启动。
                    // 回退路径（用旧版本继续）也做这一步。
                    var viewStatus = await RemoteLoadingView.StartAsync(manager, persistentScope, _screen, destroyCancellationToken);
                    timing.Mark($"loading view ({viewStatus})");
#else
                    // 离线包：不做强更检查、不查远程目录（Addressables 本地初始化照常）、不读补丁清单、不下载远程 Loading。
                    GameLog.Info("[Offline] app update check skipped");
                    GameLog.Info("[Offline] remote content check skipped");
                    GameLog.Info("[Offline] patch manifest skipped");
                    GameLog.Info("[Offline] remote loading skipped");
                    timing.Mark("offline (no app update / remote content / patch / remote loading)");
#endif

                    // 有补丁时代码已经在激活之前加载、验证过（ApplyPatchAsync），这里只预加载；否则按原来的顺序先预加载再加载代码。
                    float preloadFrom = codeLoaded ? 0.2f : 0.1f;
                    float preloadTo = codeLoaded ? 0.25f : 0.15f;
                    var preload = await persistentScope.PreloadAsync(FrameworkKeys.Label_Boot,
                        progress.Range(preloadFrom, preloadTo, GameText.Get(LoadingTexts.LoadingAssets)), SceneLoader.AskPreloadFailureAsync,
                        destroyCancellationToken);
                    GameLog.Info($"[Boot] Boot preload: {preload}");
                    timing.Mark("boot preload");
                    if (!codeLoaded)
                    {
                        // 热更代码：加载、调 [GameInit]、调热更入口（建业务服务、发布 GameServices）。
                        // 没有补丁时从当前目录读（不再下载：变过的代码已经由补丁清单在登录前下完）。
                        await CodeLoader.StartAsync(manager, null, progress.Range(0.15f, 0.2f, GameText.Get(LoadingTexts.LoadingAssets)),
                            destroyCancellationToken);
                        timing.Mark($"code ({CodeLoader.Source})");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                Fail(InitFailedTitle, e, null);
                return;
            }

            string firstSceneKey = _firstSceneKey;
#if JUNOFRAMEWORK_OFFLINE
            // 离线包进 Boot.unity 里配的离线首场景（框架源码不写死游戏场景名）；没填时退回 _firstSceneKey。
            if (!string.IsNullOrEmpty(_offlineFirstSceneKey)) firstSceneKey = _offlineFirstSceneKey;
            else GameLog.Warn("[Offline] _offlineFirstSceneKey is empty in Boot.unity; using _firstSceneKey.");
#endif
            // 游戏层可覆盖启动首场景（例如离线验证产品）；没登记时保持原来的首场景，不产生新日志。
            string startupScene = StartupSceneProvider.Current;
            if (!string.IsNullOrEmpty(startupScene))
            {
                GameLog.Info($"[Boot] StartupSceneProvider: {startupScene}");
                firstSceneKey = startupScene;
            }

            try
            {
                // 从别的场景切回 Boot 时，那次切换还在收尾，等它结束。
                await UniTask.WaitWhile(() => Services.Scenes.IsLoading, cancellationToken: destroyCancellationToken);
                await Services.Scenes.LoadAsync(firstSceneKey);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                // 场景不存在（配置错了）、场景本身加载失败（内容坏了）：游戏没法继续，和初始化失败一样处理。
                // 这时 Boot 场景还在（场景没切过去），提示能显示出来。首场景没成功，这次内容就没有“已验证”；
                // pending 留着，下次启动按 guard 恢复备份/回落基线（见 `docs/modules/assets-and-hot-update.md`）。
                if (firstSceneManifest != null && hotUpdate != null)
                {
                    hotUpdate.ReportAttemptResult("the first scene failed: " + e.Message);
                    GameLog.Warn("[Boot] The first scene did not load; this patch stays unverified and the next start restores the previous version.");
                }
                Fail(FirstSceneFailedTitle, e, $"First scene: {firstSceneKey}");
                return;
            }

            // 首场景已经进来了：后面是记账，出问题不能再判启动失败。
            FirstSceneKey = firstSceneKey;
            EnteredFirstSceneKey = Services.Scenes.CurrentSceneKey;
            timing.Mark("first scene");
            await FinishAfterFirstSceneAsync(timing, firstSceneManifest, hotUpdate, manager, catalogChanged);
        }

        /// <summary>
        /// 第一个场景进入后的收尾：先记 LastTiming（首场景已经进了，记账失败也不影响），再跑可覆写的记账。
        /// 记账异常（取消除外）只打一条 [Boot] 警告、保持 Ready，游戏照常跑。
        /// </summary>
        protected async UniTask FinishAfterFirstSceneAsync(StageTimer timing, PatchManifest firstSceneManifest,
            HotUpdateFlow hotUpdate, IAssetManager manager, bool catalogChanged)
        {
            State = BootState.Ready;
            SignedContentSource.LogEvidence($"[Content] EVIDENCE first scene reached: {EnteredFirstSceneKey ?? "(unknown)"}; state=Ready");
            LastTiming = timing.ToString();
            try
            {
                await AfterFirstSceneAsync(firstSceneManifest, hotUpdate, manager, catalogChanged, timing);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e)
            {
                GameLog.Warn("[Boot] The first scene was reached, but recording the verified content failed; the game keeps running: " + e);
            }
            LastTiming = timing.ToString(); // 成功时把 "clean cache" 也带上；失败时保持首场景那一刻的值
            GameLog.Info($"[Boot] Timing: {LastTiming}");
        }

        /// <summary>
        /// 第一个场景成功才算这次内容验证通过（见 `docs/modules/assets-and-hot-update.md`）：写已验证内容、清 pending，
        /// 到这时才清激活前的旧 bundle 缓存（回退时还要用）。空清单也记：当前目录就是清单里那份，下次备份“上一个可用版本”有依据。
        /// 子类可覆写（测试注入记账失败）；抛出的异常由 FinishAfterFirstSceneAsync 转成警告。
        /// </summary>
        protected virtual async UniTask AfterFirstSceneAsync(PatchManifest firstSceneManifest, HotUpdateFlow hotUpdate,
            IAssetManager manager, bool catalogChanged, StageTimer timing)
        {
            if (firstSceneManifest != null && hotUpdate != null)
            {
                hotUpdate.MarkVerified(firstSceneManifest);
                GameLog.Info("[Boot] First scene reached; verified content recorded and pending cleared.");
            }
            HotUpdateStatus.RecordFirstSceneReached();
            if (manager != null)
            {
                // 首场景 Verified 后清理已验证缓存，保留当前+上一版+安装基线三档和 active/pending；
                // 计划从 guard + 已验证签名索引重建，cache-state 只是派生的诊断文件。
                if (hotUpdate != null && VerifiedContentRuntime.HasVerifiedIndex)
                {
                    hotUpdate.WriteCacheState();
                    if (SignedContentSource.EvidenceLogging)
                    {
                        long remaining = await manager.GetRemoteRemainingSizeAsync(CancellationToken.None);
#if UNITY_WEBGL && !UNITY_EDITOR
                        // 没有持久已验证 store/三档缓存；下载大小按签名索引估算全量，活动引用只在这次页面进程的 provider 内存里。
                        SignedContentSource.LogEvidence($"[Content] EVIDENCE verified-cache remaining={remaining} " +
                                                        "activeCount=0 active=[] cacheRoot=none (WebGL no persistent store)");
                        SignedContentSource.LogEvidence($"[Content] EVIDENCE webgl-no-persistent-store " +
                                                        $"junoFrameworkContentFilesDir={VerifiedContentCache.Shared.FilesDirectory} " +
                                                        $"exists={System.IO.Directory.Exists(VerifiedContentCache.Shared.FilesDirectory)}");
#else
                        var active = VerifiedContentCache.Shared.ActiveHashes();
                        SignedContentSource.LogEvidence($"[Content] EVIDENCE verified-cache remaining={remaining} " +
                                                        $"activeCount={active.Count} active=[{string.Join(",", active)}] " +
                                                        $"cacheRoot={VerifiedContentCache.Shared.RootPath}");
#endif
                    }
                    var cleanup = await hotUpdate.CleanupVerifiedCacheAsync(CancellationToken.None);
                    timing.Mark($"clean verified cache ({cleanup.Status}, deleted {cleanup.DeletedCount}, kept {cleanup.KeptHashes.Count})");
                }
                else if (catalogChanged)
                {
                    // 没有签名索引（Editor/开发例外/离线）：保持旧行为。
                    await manager.CleanBundleCacheAsync();
                    timing.Mark("clean cache");
                }
            }
            await RunCacheClearProbeIfRequested(manager);
        }

        /// <summary>
        /// 证据用（命令行显式打开 `-contentCacheClearProbe`；只删除非 active/pending 的已验证缓存，不绕过签名/状态机）：在真实 Player 里读下载大小、
        /// 执行开发者显式清缓存（异步结果）、再读一次大小和 active；不改变正常启动逻辑。
        /// </summary>
        static async UniTask RunCacheClearProbeIfRequested(IAssetManager manager)
        {
            bool requested;
            try
            {
                requested = manager != null && Array.IndexOf(Environment.GetCommandLineArgs(), "-contentCacheClearProbe") >= 0;
            }
            catch (Exception)
            {
                return; // 平台没有命令行（WebGL 用网址参数，不跑这个探针）
            }
            if (!requested) return;
            long before = await manager.GetRemoteRemainingSizeAsync(CancellationToken.None);
            var activeBefore = VerifiedContentCache.Shared.ActiveHashes();
            var result = await manager.ClearDownloadCacheAsync();
            long after = await manager.GetRemoteRemainingSizeAsync(CancellationToken.None);
            var activeAfter = VerifiedContentCache.Shared.ActiveHashes();
            SignedContentSource.LogEvidence($"[Content] EVIDENCE cache-clear-probe remainingBefore={before} remainingAfter={after} " +
                                            $"cleared={result.Cleared} inUse={result.InUse} failed={result.Failed} performed={result.Performed} " +
                                            $"activeBefore=[{string.Join(",", activeBefore)}] activeAfter=[{string.Join(",", activeAfter)}]");
        }

        /// <summary>
        /// 证据用（只在 Editor/开发包编译，命令行 `-contentCacheKillAfterPending`）：guard pending 写成功、备份/激活之前
        /// 直接结束进程，模拟 A4 的“pending 后中断”；下一次启动应恢复上一可用版本/安装基线。
        /// </summary>
        static void MaybeKillAfterPendingProbe(string where)
        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            bool requested;
            try
            {
                requested = Array.IndexOf(Environment.GetCommandLineArgs(), "-contentCacheKillAfterPending") >= 0;
            }
            catch (Exception)
            {
                return;
            }
            if (!requested) return;
            SignedContentSource.LogEvidence($"[Content] EVIDENCE kill-after-pending where={where}; terminating the process before backup/activation.");
            try
            {
                System.Diagnostics.Process.GetCurrentProcess().Kill();
            }
            catch (Exception e)
            {
                GameLog.Error($"[Boot] Could not kill the process after pending: {e.Message}");
            }
#endif
        }

        /// <summary>玩家在热更新窗口/失败窗选择退出：卸掉暂存目录、退出应用（Editor 里 Application.Quit 不生效；WebGL/iOS 不能退出，留在 Loading）。</summary>
        static void QuitAfterHotUpdate(HotUpdateFlow flow, string message)
        {
            flow?.AbortStaging();
            GameLog.Info(message);
            if (!HotUpdatePrompts.CanQuit)
            {
                GameLog.Warn("[Boot] This platform cannot quit the app; staying on the loading screen.");
                return;
            }
            Application.Quit();
        }

        /// <summary>
        /// 读补丁清单，把结果换成协调器的输入（单源）：签名源验过时只解析它按签名索引校验过的字节；
        /// 有签名身份但这次没验过时拒绝读未签名清单（fail closed）；只有没有签名身份的 Editor/开发例外才自己取。
        /// </summary>
        static async UniTask<HotUpdateManifest> ReadPatchManifestAsync(IAssetManager assets, SignedSourceResult signed,
            bool signingConfigured, CancellationToken ct)
        {
            PatchManifestStatus status;
            if (signed != null && signed.IsVerified)
            {
                status = PatchManifestLoader.LoadVerified(signed.PatchManifestBytes, signed.Index.CatalogHash, signed.PatchManifestUrl);
                SignedContentSource.LogEvidence($"[Content] EVIDENCE patch-manifest status={status} " +
                                                $"source={signed.PatchManifestUrl} bytes={signed.PatchManifestBytes?.Length ?? 0} " +
                                                $"catalogHash={signed.Index.CatalogHash}");
            }
            else if (signingConfigured)
                return HotUpdateManifest.Failed("the signed source is not verified; the patch manifest was not read");
            else
                status = await PatchManifestLoader.LoadAsync(assets, ct);
            switch (status)
            {
                case PatchManifestStatus.Ok:
                    return HotUpdateManifest.Ok(PatchManifestLoader.Manifest);
                case PatchManifestStatus.NoRemote:
                    return HotUpdateManifest.NoRemote();
                default:
                    return HotUpdateManifest.Failed(PatchManifestLoader.Detail);
            }
        }

        /// <summary>
        /// 补丁下载完之后、激活之前（见 `docs/modules/assets-and-hot-update.md`）：加载代码（读取全部成功后写 pending）→ 备份旧目录 → 激活新目录。
        /// pending 在全部读取成功之后、第一个 Assembly.Load 之前写，通知窗/下载阶段退出不计数；代码从暂存 locator 读，激活之前加载。
        /// 代码清单/元数据/DLL 读取失败（第一个 Assembly.Load 之前）当场卸暂存目录、不写 pending，从当前目录加载旧代码进登录（热更新流程）；
        /// 代码真的加载之后（`CodeLoader.FirstAssemblyLoaded`）的失败只能靠 guard 让下次启动回退。
        /// 返回 (Outcome, CatalogChanged, CodeLoaded)：ReadyToStage = 激活成功；ContinueOldVersion = 已经回退到上一个可用版本；
        /// Quit = 玩家退出；其他 = 回退不了，由 Bootstrap 按初始化失败处理。CodeLoaded 表示代码加载已经执行过，之后不再加载。
        /// </summary>
        async UniTask<(HotUpdateOutcome Outcome, bool CatalogChanged, bool CodeLoaded)> ApplyPatchAsync(HotUpdateFlow flow,
            IAssetManager assets, PatchManifest manifest, LoadingProgress progress, StageTimer timing, CancellationToken ct)
        {
            bool pendingFailed = false;
            try
            {
                // 代码验证在激活之前（B+）：清单、补充元数据和 DLL 全部读完才统一 Assembly.Load；有暂存目录时固定在它里面读，
                // 同名代码不会解析到旧目录。pending 在这条路的“全部读完、还没加载”时写（beforeAssemblyLoad）。
                await CodeLoader.StartAsync(assets, flow.StagedCatalog, progress.Range(0.15f, 0.2f, GameText.Get(LoadingTexts.LoadingAssets)), ct,
                    () =>
                    {
                        if (flow.BeginAttempt(manifest))
                        {
                            MaybeKillAfterPendingProbe("patch");
                            return true;
                        }
                        pendingFailed = true;
                        return false;
                    });
                timing.Mark($"code ({CodeLoader.Source})");

                // 激活之前备份当前已验证的运行时目录（或安装包基线）：备份信息必须写进 guard 才能激活，
                // 否则崩溃后 guard 里没有回退目标（见 `docs/modules/assets-and-hot-update.md`）。
                if (!await flow.BackupBeforeActivationAsync(ct))
                {
                    GameLog.Error("[Boot] The previous usable version could not be backed up; not activating the patch.");
                    if (CodeLoader.FirstAssemblyLoaded)
                        throw new InvalidOperationException("The previous usable version could not be backed up after the patch code was loaded; restart the app.");
                    flow.ReportAttemptResult("the previous usable version could not be backed up");
                    flow.AbortStaging();
                    var backupFallback = await flow.FallbackToOldVersionAsync(ct);
                    if (backupFallback == HotUpdateOutcome.ContinueOldVersion)
                        GameLog.Warn("[Boot] The patch was not activated because the previous version could not be backed up; " +
                                     "continuing with the previous usable version.");
                    return (backupFallback, false, true);
                }

                bool hadCatalogUpdate = flow.HasCatalogUpdate;
                var activation = await flow.ActivateAsync(manifest, ct);
                if (activation == HotUpdateActivation.NotActivated)
                {
                    // 激活之前就失败了（远程 hash 变了、取不到目录）。代码补丁已经 Assembly.Load 过的话，这个进程里
                    // 换不回旧代码，只能重启、让 guard 在下一次启动恢复备份/回落基线；只有代码没加载过（资源补丁、
                    // Windows 的代码随包）才能当场回退旧版本。
                    if (CodeLoader.FirstAssemblyLoaded)
                    {
                        flow.ReportAttemptResult("not activated after the patch code was loaded");
                        throw new InvalidOperationException("The new content directory was not activated after the patch code was loaded; " +
                                                            "restart the app. The previous version is restored on the next start.");
                    }
                    flow.ReportAttemptResult("not activated; falling back");
                    var fallback = await flow.FallbackToOldVersionAsync(ct);
                    if (fallback == HotUpdateOutcome.ContinueOldVersion)
                        GameLog.Warn("[Boot] The new content directory was not activated; continuing with the previous usable version.");
                    return (fallback, false, true);
                }
                if (activation == HotUpdateActivation.Failed)
                {
                    // 激活已经发起但结果不对：同一进程里不能假装还在旧目录上跑，提示重启；pending 留着，下次启动恢复备份/回落基线。
                    flow.ReportAttemptResult("activation failed");
                    throw new InvalidOperationException("The new content directory could not be activated; restart the app. " +
                                                        "The previous version is restored on the next start.");
                }
                return (HotUpdateOutcome.ReadyToStage, hadCatalogUpdate, true);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                if (pendingFailed)
                {
                    // pending 没写成功就不暂存（崩溃检测会丢）：当场回退旧版本，和下载失败一样。
                    GameLog.Error("[Boot] Could not write the pending marker after reading the patch; running the previous version instead.");
                    flow.AbortStaging();
                    flow.ClearPending();
                    return (await flow.FallbackToOldVersionAsync(ct), false, false);
                }
                if (CodeLoader.FailedBeforeAnyAssembly)
                {
                    // 第一个 Assembly.Load 之前的清单/元数据/DLL 读取失败：旧目录和旧代码还在，不用重启。
                    // 当场卸掉暂存目录、不写 pending，随后从当前目录重新加载旧代码进登录（热更新流程）。
                    GameLog.Error($"[Boot] The patch code could not be read before any assembly was loaded; continuing with the previous usable version: {e}");
                    return (await flow.AbandonPatchBeforeLoadAsync(ct), false, false);
                }
                // 第一个 Assembly.Load 之后（或者代码已经加载过）的失败：写 pending 让下次启动恢复备份/回落基线，本次按初始化失败重启。
                flow.ReportAttemptResult((CodeLoader.FirstAssemblyLoaded ? "failed after loading code: " : "failed after code loading started: ") + e.Message);
                flow.AbortStaging();
                throw;
            }
        }

        /// <summary>失败：普通模式只显示一行提示；开发者模式开着就立刻弹详情，关着时之后用隐藏操作打开开发者模式也会弹出来。</summary>
        void Fail(string title, Exception e, string context)
        {
            GameLog.Exception(e);
            HotUpdateStatus.RecordFailure($"{title}: {e.Message}");
            Error = e.Message;
            ErrorDetails = BuildErrorDetails(e, context);
            State = BootState.Failed;
            _failureTitle = title;
            _screen.ShowMessage(FailedMessage);

            DevHooks.EnabledChanged += OnDevModeChanged;
            if (DevHooks.Enabled) ShowFailureDialog();
        }

        void OnDevModeChanged(bool enabled)
        {
            if (enabled) ShowFailureDialog();
        }

        void ShowFailureDialog()
        {
            if (!_failureDialogOpen) ShowFailureDialogAsync().Forget();
        }

        async UniTaskVoid ShowFailureDialogAsync()
        {
            _failureDialogOpen = true;
            try
            {
                await DevHooks.AskAsync(_failureTitle, ErrorDetails, DevHooks.CloseButtons, 0, destroyCancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                _failureDialogOpen = false;
            }
        }

        /// <summary>按阶段记耗时。"startup" 是从进程启动到 Bootstrap 开始的时间（引擎启动 + 加载 Boot 场景）。</summary>
        protected sealed class StageTimer
        {
            readonly System.Text.StringBuilder _text = new System.Text.StringBuilder();
            double _last = Time.realtimeSinceStartupAsDouble;

            public StageTimer() => _text.Append($"startup {_last:F2} s");

            public void Mark(string stage)
            {
                double now = Time.realtimeSinceStartupAsDouble;
                _text.Append($", {stage} {(now - _last) * 1000:F0} ms");
                _last = now;
            }

            public override string ToString() => _text.ToString();
        }

        static string BuildErrorDetails(Exception e, string context) =>
            (context != null ? context + "\n" : "") +
            $"Platform: {Application.platform}\n" +
            $"Unity: {Application.unityVersion}    App: {Application.version}\n" +
            $"Build: {(Debug.isDebugBuild ? "Development" : "Release")}\n\n" +
            e;
    }
}
