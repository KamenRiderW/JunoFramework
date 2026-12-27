using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Game.Audio;
using JunoFramework.Game.Input;
using JunoFramework.Game.Localization;
using JunoFramework.Game.UI;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace JunoFramework.Game
{
    /// <summary>
    /// 换场景：盖上 Loading，下载缺的内容，加载场景、预加载，再交给新场景的场景入口。
    /// 场景在 Addressables 里，按 key 加载（只有 Boot 在 Build Settings 里，它不经过这里）：
    /// 查场景（key 和场景文件上打的 Preload_ label）→ 显示 Loading → 下载阶段（场景本身 + 这些 label 里本机还没有的远程内容，
    /// 见 RemoteContent；还带上挂接的全局内容还没读过的 key，比如表格的 Config 分组）→ 第一次切场景时加载全局音效表、读出挂接的全局内容
    /// （表格 GameTables；热更代码里，由热更入口用 AddGlobalContent 挂上）
    /// → 旧场景的 SceneEntry.OnExit → 关掉 UI 系统打开的所有界面 → 加载场景（旧场景随之销毁，它的 Scope 先释放；
    /// 旧场景的句柄由 Addressables 在卸载时释放）→ UI 系统接管新场景的主相机（Loading 隐藏后 UI 相机挂上去）
    /// → 找到新场景的 SceneEntry → 创建 Scope → 预加载这些 label → SceneEntry.LoadAsync → 隐藏 Loading → OnEnter。
    /// 通过 Services.Scenes 使用。仅限主线程。
    /// 失败处理：下载失败见 RemoteContent（玩家可见的提示 + Retry）；普通模式下预加载失败的资源跳过、LoadAsync 抛异常照常进入
    /// （都打错误日志）；开发者模式下弹对话框。场景不存在、场景本身加载失败：抛给调用方，原场景还在。
    /// </summary>
    public sealed class SceneLoader
    {
        /// <summary>场景文件上打的、以它开头的 label 就是这个场景的下载和预加载集合。</summary>
        public const string PreloadLabelPrefix = "Preload_";

        /// <summary>需要下载时，下载在这次切换的进度里占的比例；不需要下载时这一段不占进度。</summary>
        const float DownloadShare = 0.5f;

        /// <summary>加载场景本身在下载之后剩余进度里占的比例，剩下的按 SceneEntry 的权重分给预加载和 LoadAsync。</summary>
        const float SceneLoadShare = 0.2f;

        /// <summary>查下载量时如果有整包校验，最多占剩余进度的一小段（真实校验进度；没有校验就不前进）。</summary>
        const float SizeCheckShare = 0.05f;

        static readonly string[] PreloadFailureButtons = { "Retry", "Skip", "Skip All" };

        readonly IAssetManager _assets;
        readonly LoadingScreen _screen;
        readonly UiManager _ui;
        readonly List<GlobalContent> _globalContent = new List<GlobalContent>();

        /// <summary>挂接的全局内容：每次切场景的下载阶段带上 pendingKeys（读过以后应该给空的），进场景前调 ensureLoaded（读过以后应该什么都不做）。</summary>
        sealed class GlobalContent
        {
            public string Name;
            public Func<IReadOnlyList<string>> PendingKeys;
            public Func<IAssetManager, CancellationToken, UniTask> EnsureLoaded;
        }

        /// <summary>ui 可以为 null（没有 UI 系统时只切场景）。</summary>
        public SceneLoader(IAssetManager assets, LoadingScreen screen, UiManager ui)
        {
            _assets = assets ?? throw new ArgumentNullException(nameof(assets));
            _screen = screen != null ? screen : throw new ArgumentNullException(nameof(screen));
            _ui = ui;
            RemoteContent = new RemoteContent(assets, screen);
            FullDownload = new FullDownload(assets, () => RemoteContent.Consent)
            {
                StartedOffline = () => RemoteContent.CatalogStatus == CatalogStatus.Offline,
            };
        }

        /// <summary>catalog 更新和下载阶段（Bootstrap 启动时用它更新 catalog）。</summary>
        public RemoteContent RemoteContent { get; }

        /// <summary>"全部下载"：整个应用一份，切场景不中断。和下载阶段共用流量询问的同意（RemoteContent.Consent）。</summary>
        public FullDownload FullDownload { get; }

        /// <summary>
        /// 挂上一项全局内容：热更代码里要在第一次进场景前下载好、读出来的东西（现在是表格：热更入口 GameEntry 挂上）。
        /// 随包代码不引用热更代码，所以表格这类不能像全局音效表那样直接写在这里。按挂上的顺序处理。
        /// </summary>
        public void AddGlobalContent(string name, Func<IReadOnlyList<string>> pendingKeys, Func<IAssetManager, CancellationToken, UniTask> ensureLoaded)
        {
            if (pendingKeys == null) throw new ArgumentNullException(nameof(pendingKeys));
            if (ensureLoaded == null) throw new ArgumentNullException(nameof(ensureLoaded));
            _globalContent.Add(new GlobalContent { Name = name, PendingKeys = pendingKeys, EnsureLoaded = ensureLoaded });
        }

        /// <summary>正在切换场景。</summary>
        public bool IsLoading { get; private set; }

        /// <summary>最近一次切换进入的场景的 key（场景加载成功后才更新）。</summary>
        public string CurrentSceneKey { get; private set; }

        /// <summary>最近一次切换进入的场景的 SceneEntry（场景没有 SceneEntry 时为 null）。</summary>
        public SceneEntry CurrentEntry { get; private set; }

        /// <summary>
        /// 切换到 Addressables 里的场景，key 用 AssetKeys 常量（例如 AssetKeys.Scene_Main；随包代码里用 FrameworkKeys）。
        /// 切换中再调用、key 不存在或不是场景：抛 InvalidOperationException（都在显示 Loading 之前，原场景不受影响）。
        /// 场景本身加载失败（下载阶段已经过了，一般是内容坏了）：隐藏 Loading，把异常抛给调用方，原场景还在。
        /// </summary>
        public async UniTask LoadAsync(string sceneKey)
        {
            if (IsLoading) throw new InvalidOperationException("A scene switch is already in progress.");
            if (string.IsNullOrEmpty(sceneKey)) throw new ArgumentException("Scene key is null or empty.", nameof(sceneKey));
            IsLoading = true;
            try
            {
                var location = await _assets.ResolveSceneAsync(sceneKey, PreloadLabelPrefix);
                if (location == null)
                    throw new InvalidOperationException($"Scene '{sceneKey}' was not found in Addressables (or the key is not a scene).");
                await SwitchAsync(location);
            }
            finally
            {
                IsLoading = false;
            }
        }

        async UniTask SwitchAsync(SceneLocation location)
        {
            try
            {
                // 按目标场景准备加载界面（没有映射/未注册时目标就是框架公共界面，不改变现有流程），再显示 Loading。
                await _screen.PrepareSceneAsync(location.Key, CancellationToken.None);
                // 先把 Loading 亮出来，并让当前帧画完再去查包/加载：
                // 下面查下载量、Addressables 装载场景都要先做整包 SHA-256；虽然校验已改成每帧 1 MB 的跨帧增量，
                // 但开始前仍有主线程初始化。不先让出一帧，Loading 要等工作开始后才第一次出现在屏幕上（Android 实测 7.4 s）。
                // 阶段文字仍按原来的顺序由下载/场景/预加载报告，先出现的那一帧只有进度条和转场（真实进度 0）。
                var progress = _screen.Begin();
                float from = progress.Value;
                await UniTask.NextFrame();
                var labels = location.Labels;

                // 下载阶段：场景本身 + 它的 label（label 展开时不含场景，不会把同一个 label 下别的场景也下载了）。
                // 在加载场景之前：失败时玩家还在原场景的 Loading 界面上，Retry 之后再进。
                var keys = new List<string>(labels.Count + 1) { location.Key };
                keys.AddRange(labels);
                foreach (var content in _globalContent) keys.AddRange(content.PendingKeys()); // 表格：还没读过时带上 Config 分组（网页式下它是远程的）
                // 查下载量可能要做整包校验（冷 stamp、且还没被“全部下载”查过）：此时 Loading 已经显示，
                // 把真实的校验累计进度映射到剩余进度的一小段；没有校验（stamp 命中）就不前进，不造假。
                float sizeCheckFrom = from;
                float sizeCheckTo = Mathf.Lerp(from, 1f, SizeCheckShare);
                var sizeCheck = progress.Range(sizeCheckFrom, sizeCheckTo, GameText.Get(LoadingTexts.LoadingAssets));
                var sizeTask = RemoteContent.GetDownloadSizeAsync(keys, CancellationToken.None);
                while (sizeTask.Status == UniTaskStatus.Pending)
                {
                    sizeCheck.Report(VerifiedContentCache.CurrentVerificationFraction);
                    await UniTask.Yield();
                }
                long size = await sizeTask;
                float sizeChecked = Mathf.Lerp(sizeCheckFrom, sizeCheckTo, VerifiedContentCache.CurrentVerificationFraction);
                if (sizeChecked > from)
                {
                    sizeCheck.Report(VerifiedContentCache.CurrentVerificationFraction);
                    from = sizeChecked;
                }
                if (size != 0) // -1 = 查不出来，也走下载阶段，由它处理和提示
                {
                    float downloadEnd = Mathf.Lerp(from, 1f, DownloadShare);
                    await RemoteContent.DownloadAsync(keys, location.Key, progress.Range(from, downloadEnd), CancellationToken.None);
                    from = downloadEnd;
                }

                // 全局音效表：在 Common 里，随第一个场景下载好了；第一次进场景前加载、常驻（之后什么都不做）。
                await GameAudio.EnsureGlobalTableAsync(_assets, FrameworkKeys.Audio_Sounds);

                // 玩法输入的配置：也在 Common 里，同样第一次进场景前加载、常驻。
                await GameInput.EnsureConfigAsync(_assets, FrameworkKeys.Input_GameInput);

                // 挂接的全局内容（表格）：随第一个场景下载好了；第一次进场景前全部读出来、常驻（之后什么都不做）。
                foreach (var content in _globalContent) await content.EnsureLoaded(_assets, CancellationToken.None);

                // 旧场景的最后机会：新场景马上开始加载（旧场景随之销毁）。
                var previous = CurrentEntry;
                if (previous != null) previous.Exit();
                if (_ui != null) _ui.CloseSceneUi(); // 窗口栈、操作层不跨场景（系统栈、提示层留着）

                float sceneEnd = Mathf.Lerp(from, 1f, SceneLoadShare);
                var scene = await _assets.LoadSceneAsync(location.Key, progress.Range(from, sceneEnd, GameText.Get(LoadingTexts.LoadingScene)));
                CurrentSceneKey = location.Key;
                if (_ui != null) _ui.AdoptScene(scene);

                var entry = FindEntry(scene);
                CurrentEntry = entry;
                if (_ui != null) _ui.SceneEntry = entry; // 返回键的第二级；进入之前 SceneEntry.Back 不处理
                if (entry == null)
                {
                    GameLog.Warn($"[Scene] Scene '{location.Key}' has no SceneEntry, entering without preload.");
                    await _screen.EndAsync();
                    return;
                }

                entry.PreloadLabels = labels;
                bool prepared = await PrepareAsync(entry, scene.name, progress, sceneEnd, 1f);
                await _screen.EndAsync();
                if (prepared) entry.Enter();
            }
            catch
            {
                _screen.Hide();
                throw;
            }
        }

        /// <summary>
        /// 预加载失败时的处理：开发者模式下弹对话框（Retry / Skip / Skip All），普通模式直接 Skip。
        /// Bootstrap 预加载 Boot label 时也用它。
        /// </summary>
        public static async UniTask<PreloadDecision> AskPreloadFailureAsync(PreloadFailure failure, CancellationToken ct)
        {
            int choice = await DevHooks.AskAsync($"Preload failed: {failure.Location.Key}", failure.ToString(), PreloadFailureButtons, 1, ct);
            switch (choice)
            {
                case 0: return PreloadDecision.Retry;
                case 2: return PreloadDecision.SkipAll;
                default: return PreloadDecision.Skip;
            }
        }

        /// <summary>预加载 + LoadAsync。返回 false 表示场景在准备过程中被销毁了。</summary>
        async UniTask<bool> PrepareAsync(SceneEntry entry, string sceneName, LoadingProgress progress, float from, float to)
        {
            float preloadWeight = Mathf.Max(0f, entry.PreloadWeight);
            float loadWeight = Mathf.Max(0f, entry.LoadWeight);
            float split = preloadWeight + loadWeight > 0f ? preloadWeight / (preloadWeight + loadWeight) : 0.5f;
            float mid = Mathf.Lerp(from, to, split);

            for (int attempt = 1; ; attempt++)
            {
                if (entry == null) return false;

                var scope = _assets.CreateScope($"Scene:{sceneName}");
                entry.SetScope(scope); // 重试时会释放上一次的 Scope
                try
                {
                    var preloadStage = progress.Range(from, mid, GameText.Get(LoadingTexts.LoadingAssets));
                    var labels = entry.PreloadLabels;
                    if (labels != null && labels.Count > 0)
                    {
                        var result = await scope.PreloadAsync(labels, preloadStage, AskPreloadFailureAsync);
                        GameLog.Info($"[Scene] '{sceneName}' preload: {result}");
                    }
                    preloadStage.Report(1f);

                    var loadStage = progress.Range(mid, to, GameText.Get(LoadingTexts.Preparing));
                    await entry.LoadAsync(loadStage, scope.Token);
                    loadStage.Report(1f);
                    return true;
                }
                catch (OperationCanceledException) when (entry == null || scope.IsDisposed)
                {
                    return false;
                }
                catch (Exception e)
                {
                    string details = $"Scene: {sceneName}\nEntry: {entry.GetType().FullName}\nAttempt: {attempt}\n\n{e}";
                    GameLog.Error($"[Scene] {entry.GetType().Name}.LoadAsync failed in scene '{sceneName}' (attempt {attempt}): {e}");
                    int choice = await DevHooks.AskAsync($"Scene loading failed: {sceneName}", details, DevHooks.RetryContinueButtons, 1);
                    if (choice == 0) continue;
                    return entry != null;
                }
            }
        }

        static SceneEntry FindEntry(Scene scene)
        {
            SceneEntry found = null;
            foreach (var root in scene.GetRootGameObjects())
            {
                foreach (var entry in root.GetComponentsInChildren<SceneEntry>(true))
                {
                    if (found == null) found = entry;
                    else GameLog.Warn($"[Scene] Scene '{scene.name}' has more than one SceneEntry, using '{found.name}' and ignoring '{entry.name}'.", entry);
                }
            }
            return found;
        }
    }
}
