using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Core.Events;
using JunoFramework.Game;
using JunoFramework.Game.Audio;
using JunoFramework.Game.Hot;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Input;
using JunoFramework.Game.Localization;
using JunoFramework.Game.Login;
using JunoFramework.Game.UI;
using JunoFramework.Gameplay.Growth;
using JunoFramework.Gameplay.Growth.Service;
using JunoFramework.Gameplay.Service;
using JunoFramework.Generated;
using UnityEngine;

namespace JunoFramework.Gameplay.PlayScene
{
    public enum GameplayState
    {
        /// <summary>还没进入（加载中）。</summary>
        NotStarted,
        Playing,
        Paused,

        /// <summary>玩家死了：画面停住、挡住玩法输入、显示死亡面板（基础玩法没有死亡窗时只停住并兜底挡输入），等重生。只从 Playing / Paused 进入，只能回 Playing 一次。</summary>
        Dead,

        /// <summary>这一局结束了，显示着结算面板。</summary>
        Finished,
    }

    /// <summary>
    /// 所有玩法场景入口的基类：管暂停、切到后台时自动暂停、结算领奖和退出，具体玩法写在子类里。
    /// 继承 SceneEntry。管这些通用的事：
    /// - 暂停：向 GameTime 申请 timeScale = 0（用 Time.deltaTime 的逻辑、粒子、动画一起停；申请绑定场景的生命周期，第 5 项补充 3）。
    ///   暂停面板是窗口栈里的模态窗口（Ui/GameplayPausePanel，挡住玩法输入、处理返回键和暂停键）；"继续"接着玩、"退出"回主场景。
    ///   app 切到后台 / 失去焦点时自动暂停，回来后停在暂停面板上，玩家点"继续"才接着玩。Editor 里不自动暂停
    ///   （编辑器经常失焦，自动化测试也会被打断）。
    /// - 常驻窗口：LoadAsync 末尾打开 HUD（虚钩子，基础玩法没有）和暂停按钮窗口（Ui/GameplayChrome，非阻塞、不接返回键），
    ///   一直留在窗口栈底部；暂停/死亡/结算窗口打开时隐藏暂停按钮，它们打不开时按钮保持可见作为屏幕出口。
    /// - 结束：子类调 Finish(title, summary)，打开结算窗口（Ui/GameplayResultPanel），点"返回"回主场景。
    ///  Finish(title, summary, score) 同时领这一局的奖励：把"玩法 id（GameplayId）+ 成绩"报给成长服务，奖励由服务器算；
    ///   结算面板的奖励行先显示 "Claiming reward..."，结果回来后显示 "+N Gold"。请求不跟场景绑定，结果回来前离开也不丢（成长服务的数值照样更新）。
    ///   没登录时（开发时的路径）不领、奖励行为空。中途退出不结算，也就不领。
    /// - 返回键（安卓返回键、Esc；UI 系统没有窗口要处理时才轮到场景）：对局中暂停、暂停时继续、死亡时请求重生、结算时回主场景（第 5 项补充 2）。
    ///  暂停键（玩法动作 Pause，手柄的 Start 键等）：对局中暂停、暂停时继续；死亡/结算时顶部窗口吞掉。
    /// - 输入：暂停、死亡、结算时挡住玩法输入（模态窗口自己挡；没有死亡窗/窗口打不开时由本入口兜底挡，GameInput.Block，绑定场景的生命周期），
    ///   暂停键照常能按。窗口打开走 OpenModal：预加载命中时同步完成；没同步完成时先临时挡输入，成功后续接、取消/失败时释放并走失败出口。
    /// - 死亡/重生：子类调 EnterDeath(title, summary) 进 Dead（挡时间、显示死亡面板；DeathPanelKey 为 null 时不开窗、只用本入口兜底挡输入）；
    ///   死亡面板的按钮或返回键走 OnRespawnRequested（默认 Respawn，子类可以覆盖成先恢复检查点快照），Respawn 回 Playing。一次死亡只进一次、只恢复一次。
    /// - 离开：OnExit（新场景开始加载前）取消未完成的窗口打开、解绑窗口事件、子类收回池里的对象；之后 UI 系统 CloseSceneUi 关闭本场景的窗口。
    /// 子类：LoadAsync 里建池、预热，最后调 base.LoadAsync；OnGameplayStart 里开始这一局；Update 里只在 IsPlaying 时推进；OnGameplayExit 里收回对象。
    /// 在别的程序集里重写 SceneEntry 的方法要写 protected override。
    /// </summary>
    public abstract class GameplayEntry : SceneEntry
    {
        [Tooltip("结算领到奖励（金币）时的音效（音效表里的界面音效；结算时玩法是暂停的，所以用界面音效）。")]
        [SoundName(SoundKind.Ui)] [SerializeField] string _rewardSound = "Coin";

        static readonly TextKey ClaimingRewardKey = new TextKey("Gameplay.ClaimingReward");
        static readonly TextKey RewardFailedKey = new TextKey("Gameplay.RewardFailed");
        static readonly TextKey RewardGoldKey = new TextKey("Gameplay.RewardGold");

        public static string ClaimingRewardText => GameText.Get(ClaimingRewardKey);
        public static string RewardFailedText => GameText.Get(RewardFailedKey);

        /// <summary>一次还没完成的模态窗口打开：取消令牌（跟随场景销毁）+ 异步期间的临时输入挡板。</summary>
        sealed class ModalRequest
        {
            public CancellationTokenSource Cts;
            public IDisposable TempBlock;
            public bool Canceled;
            public bool Canceling;
        }

        bool _quitting;
        IDisposable _timeHold;
        IDisposable _inputHold;
        bool _rewardSubscribed;
        string _currentRewardText = "";
        ModalRequest _pendingModal;
        bool _loadCompleted;
        bool _hudAttempted;
        string _sceneName = "";

        GameplayChrome _chromeWindow;
        GameplayPausePanel _pausePanel;
        GameplayDeathPanel _deathPanel;
        GameplayResultPanel _resultPanel;

        /// <summary>切后台 / 失焦时是否自动暂停（只在包里生效）。测试会临时关掉，免得窗口失焦打断测试。</summary>
        public static bool AutoPauseEnabled { get; set; } = true;

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        /// <summary>测试口子（只在 Editor/开发包）：临时替换某个窗口 key（失败/异步注入用）。参数是槽位名和原 key，返回替换值；返回 null = 不替换。</summary>
        internal static Func<string, string, string> DevKeyOverride;

        /// <summary>测试口子（只在 Editor/开发包）：让 GameplayPausePanel.OnOpen 故意抛异常，验证打开失败时的失败出口。</summary>
        internal static bool DevThrowPausePanelOnOpen;
#endif

        public GameplayState State { get; private set; } = GameplayState.NotStarted;

        /// <summary>这一局领奖的请求编号；没领（没结算、不领奖的结算、没登录）时为 0。</summary>
        public int RewardRequestId { get; private set; }

        /// <summary>开局要对局编号的请求编号；没要（没登录、不领奖的玩法）时为 0。</summary>
        public int MatchRequestId { get; private set; }

        /// <summary>玩法 id（GrowthRules 里的，领奖时报给服务器）。为 null 的玩法不领奖。</summary>
        protected virtual string GameplayId => null;

        /// <summary>
        /// 这个玩法要不要触屏控件（摇杆、按钮、其余地方拖动转镜头，界面 UI/TouchControls）。要的进场景时打开，
        /// 在触屏设备上（或开发者面板设成 On 时）显示、玩法输入被挡住时藏起来，切场景时 UI 系统关掉。
        /// 默认不要：点屏幕操作的玩法（比如打靶）盖一层转镜头区域会挡住点击。
        /// </summary>
        protected virtual bool UsesTouchControls => false;
        public bool IsPlaying => State == GameplayState.Playing;

        /// <summary>
        /// 当前是否允许暂停（子类在不可暂停的阶段，例如链式转场途中，覆盖返回 false；默认 true，现有入口行为不变）。
        /// 暂停按钮、暂停键、返回键和切后台自动暂停都经 Pause() 检查它。
        /// </summary>
        protected virtual bool CanPause => true;

        /// <summary>常驻暂停按钮窗口；打开失败时为 null。</summary>
        public GameplayChrome Chrome => _chromeWindow;
        /// <summary>暂停面板（没开着时为 null）。</summary>
        public GameplayPausePanel PausePanel => _pausePanel;
        /// <summary>死亡面板（没开着或这个玩法没有死亡窗时为 null）。</summary>
        public GameplayDeathPanel DeathPanel => _deathPanel;
        /// <summary>结算面板（没开着时为 null）。</summary>
        public GameplayResultPanel ResultPanel => _resultPanel;

        /// <summary>常驻暂停按钮窗口的 key。</summary>
        protected virtual string ChromeKey => AssetKeys.UI_GameplayChrome;
        /// <summary>暂停面板的 key。</summary>
        protected virtual string PausePanelKey => AssetKeys.UI_GameplayPausePanel;
        /// <summary>结算面板的 key。</summary>
        protected virtual string ResultPanelKey => AssetKeys.UI_GameplayResultPanel;
        /// <summary>死亡面板的 key；null（基础玩法）= 没有死亡面板。</summary>
        protected virtual string DeathPanelKey => null;

        /// <summary>打开这个入口常驻的 HUD 窗口（没有 HUD 的入口不用重写）；失败时返回 null 由子类记错。</summary>
        protected virtual UniTask OpenHudWindowAsync(CancellationToken ct) => UniTask.CompletedTask;

        /// <summary>关闭这个入口常驻的 HUD 窗口（重试 LoadAsync 时由 CloseOwnWindows 调）；有 HUD 窗口的入口重写。</summary>
        protected virtual void CloseHudWindow()
        {
        }

        [GameInit(GameInitStage.Reset)]
        static void ResetOnLoad()
        {
            AutoPauseEnabled = true;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            DevKeyOverride = null;
            DevThrowPausePanelOnOpen = false;
#endif
        }

        string SceneName
        {
            get
            {
                if (!string.IsNullOrEmpty(_sceneName)) return _sceneName;
                return this != null ? gameObject.scene.name : "";
            }
        }

        /// <summary>状态方法的前置守卫：没进入时忽略；OnExit 之后忽略并打一条日志。</summary>
        bool EnsureActive(string action)
        {
            if (!HasEntered) return false;
            if (!HasExited) return true;
            GameLog.Info($"[Gameplay] '{SceneName}' {action} ignored after exit.");
            return false;
        }

        static string ResolveKey(string slot, string key)
        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            if (DevKeyOverride != null)
            {
                string overridden = DevKeyOverride(slot, key);
                if (overridden != null) return overridden;
            }
#endif
            return key;
        }

        protected sealed override void OnEnter()
        {
            _sceneName = gameObject.scene.name;
            // LoadAsync 没走完（失败后用户选 Continue）时补开一次常驻窗口；正常路径在 LoadAsync 里已经开好。
            if (!_loadCompleted) ReopenMissingWindowsOnEnterAsync().Forget();
            else if (_chromeWindow != null) SubscribeChrome();

            State = GameplayState.Playing;
            if (UsesTouchControls) Services.Ui.OpenControlsAsync(AssetKeys.UI_TouchControls, destroyCancellationToken).Forget();
            // 向服务器要这一局的对局编号（领奖时带上，同一局只能领一次）。没登录（开发时的路径）不要。
            if (GameplayId != null && PlayerSession.IsActive) MatchRequestId = GameplayServices.Growth.StartGameplay(GameplayId);
            OnGameplayStart();
        }

        /// <summary>
        /// 打开了这个入口常驻的 HUD 窗口并打开常驻暂停按钮窗口（在 Loading 隐藏前完成，避开开局首帧挡板）。
        /// 子类在各自准备完成后、最后一步调用 base.LoadAsync；取消/异常时关掉本次已开的窗口后原样抛出（SceneLoader 重试/继续/取消处理）。
        /// </summary>
        protected override async UniTask LoadAsync(IProgress<float> progress, CancellationToken ct)
        {
            CloseOwnWindows();
            _loadCompleted = false;
            try
            {
                _hudAttempted = false;
                await OpenHudWindowAsync(ct);
                _hudAttempted = true;

                string chromeKey = ResolveKey("Chrome", ChromeKey);
                _chromeWindow = await OpenPanelAsync<GameplayChrome>(chromeKey, ct);
                if (_chromeWindow == null)
                {
                    GameLog.Error($"[Gameplay] {GetType().Name} in scene '{SceneName}' could not open its Chrome window '{chromeKey}'; pause / result UI is unavailable.", this);
                }
                else
                {
                    SubscribeChrome();
                }
                _loadCompleted = true;
            }
            catch
            {
                CloseOwnWindows();
                throw;
            }
        }

        async UniTaskVoid ReopenMissingWindowsOnEnterAsync()
        {
            if (!_hudAttempted)
            {
                try
                {
                    await OpenHudWindowAsync(destroyCancellationToken);
                    _hudAttempted = true;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception e)
                {
                    if (this != null) GameLog.Error($"[Gameplay] {GetType().Name} in scene '{SceneName}' could not open its HUD window: {e.Message}", this);
                }
            }
            if (_chromeWindow != null || this == null) return;
            string chromeKey = ResolveKey("Chrome", ChromeKey);
            var panel = await OpenPanelAsync<GameplayChrome>(chromeKey, destroyCancellationToken);
            if (this == null) return;
            if (panel == null)
            {
                GameLog.Error($"[Gameplay] {GetType().Name} in scene '{SceneName}' has no GameplayChrome; pause / result UI is unavailable.", this);
                return;
            }
            if (HasExited)
            {
                if (!panel.IsClosed) panel.Close();
                return;
            }
            _chromeWindow = panel;
            SubscribeChrome();
            RefreshPauseButton();
        }

        /// <summary>打开一个不带类型参数的界面窗口（捕获参数/加载异常返回 null；取消时原样抛出让 SceneLoader 处理）。</summary>
        protected static async UniTask<TPanel> OpenPanelAsync<TPanel>(string key, CancellationToken ct) where TPanel : UiPanel
        {
            try
            {
                return await Services.Ui.OpenAsync<TPanel>(key, null, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>打开一个带类型参数的界面窗口（编译期检查参数类型；捕获参数/加载异常返回 null；取消时原样抛出）。</summary>
        protected static async UniTask<TPanel> OpenPanelAsync<TPanel, TArgs>(string key, TArgs args, CancellationToken ct) where TPanel : UiPanel<TArgs>
        {
            try
            {
                return await Services.Ui.OpenAsync<TPanel, TArgs>(key, args, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>这一局开始（Loading 隐藏之后）。</summary>
        protected abstract void OnGameplayStart();

        /// <summary>离开场景前（新场景开始加载前）：把池里在用的对象收回（PrefabPool.ReleaseAll）等。</summary>
        protected virtual void OnGameplayExit()
        {
        }

        /// <summary>暂停状态变化（true = 暂停）。</summary>
        protected virtual void OnPauseChanged(bool paused)
        {
        }

        public void Pause()
        {
            if (!EnsureActive("Pause")) return;
            if (!CanPause) return;
            if (State != GameplayState.Playing) return;
            State = GameplayState.Paused;
            HoldTime("paused");
            ReleaseInputHold();
            string key = ResolveKey("Pause", PausePanelKey);
            OpenModal<GameplayPausePanel>(key,
                ct => Services.Ui.OpenAsync<GameplayPausePanel>(key, null, ct),
                panel =>
                {
                    _pausePanel = panel;
                    panel.ResumeClicked -= Resume;
                    panel.ResumeClicked += Resume;
                    panel.QuitClicked -= OnQuitClicked;
                    panel.QuitClicked += OnQuitClicked;
                },
                "pause panel");
            RefreshPauseButton();
            OnPauseChanged(true);
        }

        public void Resume()
        {
            if (!EnsureActive("Resume")) return;
            if (State != GameplayState.Paused || _quitting) return;
            State = GameplayState.Playing;
            CancelPendingModal();
            ClosePausePanel();
            ReleaseTime();
            ReleaseInputHold();
            RefreshPauseButton();
            OnPauseChanged(false);
        }

        /// <summary>
        /// 玩家死了：进入 Dead，画面停住、挡住玩法输入、显示死亡面板（title/summary 由子类给；文字由表现层提供）。
        /// 只能从 Playing / Paused 进入；已经在 Dead、还没开始或这一局已经结束时忽略，并打一条日志（一次死亡只进一次）。
        /// 基础玩法没有死亡面板（DeathPanelKey 为 null）：不开窗，由本入口兜底挡住玩法输入，屏幕暂停按钮保持可见。
        /// </summary>
        public void EnterDeath(string title = "", string summary = "")
        {
            if (!EnsureActive("EnterDeath")) return;
            if (State != GameplayState.Playing && State != GameplayState.Paused)
            {
                GameLog.Warn($"[Gameplay] '{SceneName}' EnterDeath ignored in state {State}.");
                return;
            }
            State = GameplayState.Dead;
            HoldTime("dead");
            CancelPendingModal();
            string deathKey = ResolveKey("Death", DeathPanelKey);
            if (string.IsNullOrEmpty(deathKey))
            {
                // 没有死亡窗：从 Paused 先关暂停面板（释放它的输入挡板），本入口兜底挡输入（BlockCount 保持 1）；
                // 从 Playing 不动其它窗口，暂停按钮保持可见。
                ClosePausePanel();
                AcquireInputHold("dead fallback (no death panel)");
                RefreshPauseButton();
                GameLog.Info($"[Gameplay] '{SceneName}' entered Dead.");
                return;
            }
            ClosePausePanel();
            ReleaseInputHold();
            OpenModal<GameplayDeathPanel, GameplayDeathPanel.Args>(deathKey,
                new GameplayDeathPanel.Args(title, summary),
                panel =>
                {
                    _deathPanel = panel;
                    panel.RespawnClicked -= OnRespawnRequested;
                    panel.RespawnClicked += OnRespawnRequested;
                },
                "death panel");
            RefreshPauseButton();
            GameLog.Info($"[Gameplay] '{SceneName}' entered Dead.");
        }

        /// <summary>
        /// 从死亡面板回到 Playing：恢复时间、放开玩法输入。只有 Dead 能调；一次死亡只成功一次，其他状态忽略并打日志。
        /// 检查点快照的恢复不在这里：子类在 <see cref="OnRespawnRequested"/> 里先恢复、再调这里。
        /// </summary>
        public void Respawn()
        {
            if (!EnsureActive("Respawn")) return;
            if (State != GameplayState.Dead)
            {
                GameLog.Warn($"[Gameplay] '{SceneName}' Respawn ignored in state {State}.");
                return;
            }
            State = GameplayState.Playing;
            CancelPendingModal();
            CloseDeathPanel();
            ClosePausePanel();
            ReleaseTime();
            ReleaseInputHold();
            RefreshPauseButton();
            GameLog.Info($"[Gameplay] '{SceneName}' respawned (Dead -> Playing).");
        }

        /// <summary>
        /// 死亡面板上的"重生"（面板按钮或返回键）。默认直接 <see cref="Respawn"/>；
        /// 子类覆盖成先恢复检查点快照、再调 Respawn——Dead 的 guard 保证一次死亡只恢复一次。
        /// </summary>
        protected virtual void OnRespawnRequested() => Respawn();

        /// <summary>这一局结束：画面停住，显示结算面板。不领奖（例如内容没加载成功、玩不了的时候）。</summary>
        protected void Finish(string title, string summary) => FinishRound(title, summary, null);

        /// <summary>这一局结束并领奖：画面停住，显示结算面板，把成绩报给成长服务（奖励由服务器按 GameplayId 算）。</summary>
        protected void Finish(string title, string summary, int score) => FinishRound(title, summary, score);

        void FinishRound(string title, string summary, int? score)
        {
            if (!EnsureActive("Finish")) return;
            if (State != GameplayState.Playing && State != GameplayState.Paused) return;
            State = GameplayState.Finished;
            HoldTime("round finished");
            CancelPendingModal();
            ClosePausePanel();
            ReleaseInputHold();
            _currentRewardText = "";
            string key = ResolveKey("Result", ResultPanelKey);
            OpenModal<GameplayResultPanel, GameplayResultPanel.Args>(key,
                new GameplayResultPanel.Args(title, summary),
                panel =>
                {
                    _resultPanel = panel;
                    panel.BackClicked -= OnQuitClicked;
                    panel.BackClicked += OnQuitClicked;
                    if (!string.IsNullOrEmpty(_currentRewardText)) panel.ShowReward(_currentRewardText);
                },
                "result panel");
            RefreshPauseButton();
            GameLog.Info($"[Gameplay] '{SceneName}' finished: {title} / {summary}");
            if (score.HasValue) ClaimReward(score.Value);
        }

        void ClaimReward(int score)
        {
            if (GameplayId == null) return;
            if (!PlayerSession.IsActive)
            {
                GameLog.Info($"[Gameplay] '{SceneName}' finished without a logged-in player: no reward.");
                return;
            }
            if (!_rewardSubscribed)
            {
                // 结果在真实时间后回来（这时 timeScale 是 0）；离开场景时订阅自动注销，请求照样在服务器处理完。
                _rewardSubscribed = true;
                EventBus.Global.Subscribe<GrowthChangedEvent>(OnRewardChanged, destroyCancellationToken);
                EventBus.Global.Subscribe<GrowthRequestFailedEvent>(OnRewardFailed, destroyCancellationToken);
            }
            RewardRequestId = GameplayServices.Growth.ClaimGameplayReward(GameplayId, score);
            _currentRewardText = ClaimingRewardText;
            ShowResultReward();
        }

        void OnRewardChanged(GrowthChangedEvent e)
        {
            if (e.RequestId != RewardRequestId || e.Cause != GrowthRequest.ClaimGameplayReward) return;
            _currentRewardText = RewardText(e.GoldDelta);
            ShowResultReward();
            if (e.GoldDelta > 0) GameAudio.Play(_rewardSound);
        }

        /// <summary>奖励行的文字，例如 "+70 Gold"。</summary>
        public static string RewardText(long gold) => GameText.Format(RewardGoldKey, ("gold", GrowthFormat.Number(gold)));

        void OnRewardFailed(GrowthRequestFailedEvent e)
        {
            if (e.RequestId != RewardRequestId || e.Request != GrowthRequest.ClaimGameplayReward) return;
            _currentRewardText = RewardFailedText;
            ShowResultReward();
        }

        void ShowResultReward()
        {
            if (HasExited) return;
            var panel = _resultPanel;
            if (panel != null && !panel.IsClosed) panel.ShowReward(_currentRewardText);
        }

        /// <summary>打开一张带类型参数的模态窗口（参数类型编译期检查）。</summary>
        void OpenModal<TPanel, TArgs>(string key, TArgs args, Action<TPanel> onOpened, string what) where TPanel : UiPanel<TArgs> =>
            OpenModal<TPanel>(key, ct => Services.Ui.OpenAsync<TPanel, TArgs>(key, args, ct), onOpened, what);

        /// <summary>打开一张模态窗口（同步命中时直接绑事件；没同步完成时先临时挡输入，再用续体完成/取消/走失败出口）。</summary>
        void OpenModal<TPanel>(string key, Func<CancellationToken, UniTask<TPanel>> open, Action<TPanel> onOpened, string what) where TPanel : UiPanel
        {
            if (HasExited)
            {
                GameLog.Info($"[Gameplay] '{SceneName}' opening the {what} ignored after exit.");
                return;
            }
            CancelPendingModal();
            var req = new ModalRequest();
            req.Cts = CancellationTokenSource.CreateLinkedTokenSource(destroyCancellationToken);
            _pendingModal = req;
            UniTask<TPanel> task;
            try
            {
                task = open(req.Cts.Token);
            }
            catch (Exception e)
            {
                _pendingModal = null;
                req.Cts.Dispose();
                ModalFailed(key, what, e);
                return;
            }

            if (task.Status != UniTaskStatus.Pending)
            {
                TPanel panel = null;
                Exception error = null;
                bool canceled = false;
                try
                {
                    panel = task.GetAwaiter().GetResult();
                }
                catch (OperationCanceledException e)
                {
                    canceled = true;
                    error = e;
                }
                catch (Exception e)
                {
                    error = e;
                }
                _pendingModal = null;
                req.Cts.Dispose();
                if (canceled)
                {
                    if (panel != null && !panel.IsClosed) panel.Close();
                    return;
                }
                if (panel == null)
                {
                    ModalFailed(key, what, error);
                    return;
                }
                if (HasExited)
                {
                    if (!panel.IsClosed) panel.Close();
                    return;
                }
                onOpened(panel);
                RefreshPauseButton();
                return;
            }

            req.TempBlock = GameInput.Block($"modal opening ({what})", req.Cts.Token);
            OpenModalAsync(req, task, onOpened, key, what).Forget();
        }

        async UniTaskVoid OpenModalAsync<TPanel>(ModalRequest req, UniTask<TPanel> task, Action<TPanel> onOpened, string key, string what) where TPanel : UiPanel
        {
            TPanel panel = null;
            Exception error = null;
            bool canceled = false;
            try
            {
                panel = await task;
            }
            catch (OperationCanceledException e)
            {
                canceled = true;
                error = e;
            }
            catch (Exception e)
            {
                error = e;
            }

            bool current = ReferenceEquals(_pendingModal, req);
            if (current) _pendingModal = null;
            bool wasCanceled = canceled || req.Canceled;
            req.TempBlock?.Dispose();
            req.TempBlock = null;
            if (!req.Canceling && !req.Canceled)
            {
                try
                {
                    req.Cts.Dispose();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            if (this == null)
            {
                if (panel != null && !panel.IsClosed) panel.Close();
                return;
            }
            if (wasCanceled || !current || HasExited)
            {
                if (panel != null && !panel.IsClosed) panel.Close();
                return;
            }
            if (panel == null)
            {
                ModalFailed(key, what, error);
                return;
            }
            onOpened(panel);
            RefreshPauseButton();
        }

        void ModalFailed(string key, string what, Exception error)
        {
            string detail = error != null ? $" ({error.GetType().Name}: {error.Message})" : "";
            GameLog.Error($"[Gameplay] {GetType().Name} in scene '{SceneName}' could not open the {what} '{key}'{detail}; the pause button stays available as the way out.", this);
            if (HasExited) return;
            AcquireInputHold($"{what} fallback");
            RefreshPauseButton();
        }

        /// <summary>取消还没完成的模态窗口打开（状态离开/退出/切场景）：不记错误、不绑事件、不实例化迟到面板。</summary>
        void CancelPendingModal()
        {
            var req = _pendingModal;
            if (req == null) return;
            _pendingModal = null;
            req.Canceled = true;
            req.Canceling = true;
            try
            {
                req.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                req.Canceling = false;
            }
            req.TempBlock?.Dispose();
            req.TempBlock = null;
            try
            {
                req.Cts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        /// <summary>按当前状态刷新暂停按钮的显隐：Playing / 失败出口显示；模态窗口打开或正在打开时隐藏。</summary>
        void RefreshPauseButton()
        {
            if (_chromeWindow == null) return;
            bool visible;
            switch (State)
            {
                case GameplayState.Paused:
                    visible = _pausePanel == null && _pendingModal == null;
                    break;
                case GameplayState.Dead:
                    visible = _deathPanel == null && _pendingModal == null;
                    break;
                case GameplayState.Finished:
                    visible = _resultPanel == null && _pendingModal == null;
                    break;
                default:
                    visible = true;
                    break;
            }
            _chromeWindow.ShowPauseButton(visible);
        }

        void OnChromePauseClicked()
        {
            if (!EnsureActive("Chrome pause button")) return;
            switch (State)
            {
                case GameplayState.Playing:
                    Pause();
                    break;
                case GameplayState.Paused:
                    Resume();
                    break;
                case GameplayState.Dead:
                    OnRespawnRequested();
                    break;
                case GameplayState.Finished:
                    OnQuitClicked();
                    break;
            }
        }

        void SubscribeChrome()
        {
            if (_chromeWindow == null) return;
            _chromeWindow.PauseClicked -= OnChromePauseClicked;
            _chromeWindow.PauseClicked += OnChromePauseClicked;
        }

        void ClosePausePanel()
        {
            var panel = _pausePanel;
            _pausePanel = null;
            if (panel == null) return;
            panel.ResumeClicked -= Resume;
            panel.QuitClicked -= OnQuitClicked;
            if (!panel.IsClosed) panel.Close();
        }

        void CloseDeathPanel()
        {
            var panel = _deathPanel;
            _deathPanel = null;
            if (panel == null) return;
            panel.RespawnClicked -= OnRespawnRequested;
            if (!panel.IsClosed) panel.Close();
        }

        void CloseResultPanel()
        {
            var panel = _resultPanel;
            _resultPanel = null;
            if (panel == null) return;
            panel.BackClicked -= OnQuitClicked;
            if (!panel.IsClosed) panel.Close();
        }

        void CloseChromeWindow()
        {
            var chrome = _chromeWindow;
            _chromeWindow = null;
            if (chrome == null) return;
            chrome.PauseClicked -= OnChromePauseClicked;
            if (!chrome.IsClosed) chrome.Close();
        }

        void CloseOwnWindows()
        {
            CancelPendingModal();
            CloseDeathPanel();
            CloseResultPanel();
            ClosePausePanel();
            CloseChromeWindow();
            CloseHudWindow();
        }

        void UnsubscribeWindows()
        {
            if (_chromeWindow != null) _chromeWindow.PauseClicked -= OnChromePauseClicked;
            if (_pausePanel != null)
            {
                _pausePanel.ResumeClicked -= Resume;
                _pausePanel.QuitClicked -= OnQuitClicked;
            }
            if (_deathPanel != null) _deathPanel.RespawnClicked -= OnRespawnRequested;
            if (_resultPanel != null) _resultPanel.BackClicked -= OnQuitClicked;
        }

        /// <summary>暂停时间（GameTime 的申请，绑定这个场景的生命周期）；玩法输入的挡板由模态窗口或本入口兜底的 InputHold 提供。</summary>
        void HoldTime(string why)
        {
            if (_timeHold != null) return;
            _timeHold = GameTime.Pause($"{GetType().Name} in '{SceneName}': {why}", destroyCancellationToken);
        }

        void ReleaseTime()
        {
            _timeHold?.Dispose();
            _timeHold = null;
        }

        /// <summary>本入口兜底挡住玩法输入（没有死亡窗、窗口打不开时）；绑定场景生命周期，状态离开时释放。</summary>
        void AcquireInputHold(string why)
        {
            if (_inputHold != null) return;
            _inputHold = GameInput.Block($"{GetType().Name} in '{SceneName}': {why}", destroyCancellationToken);
        }

        void ReleaseInputHold()
        {
            _inputHold?.Dispose();
            _inputHold = null;
        }

        /// <summary>
        /// 这一局结束时回哪（暂停面板的"退出"、结算面板的"返回"、结算时按返回键）：默认回通用主场景。
        /// 这次运行没有主场景（<see cref="SceneFlow.MainAvailable"/> 为 false）的入口覆盖成重载自己的玩法场景（3a-3a）。
        /// 只在对局结束（Finished）和显式退出时经 QuitAsync 调到；对局中 / 暂停时的返回键不经过它。
        /// 返回 false 时留在当前场景、面板不变，可以再点（QuitAsync 会复位忙状态）。
        /// </summary>
        protected virtual UniTask<bool> ReturnAsync() => SceneFlow.ReturnToMainAsync();

        /// <summary>
        /// 回主场景（暂停面板的"退出"、结算面板的"返回"）。画面保持停住，直到场景销毁时暂停的申请自动撤销。
        /// 走 <see cref="ReturnAsync"/>（子类可以改返回哪个场景）；切换失败时（SceneFlow 已经打了日志）留在当前场景，面板不变，可以再点。
        /// </summary>
        public async UniTask<bool> QuitAsync()
        {
            if (_quitting) return false;
            _quitting = true;
            bool ok = await ReturnAsync();
            if (!ok && this != null) _quitting = false;
            return ok;
        }

        /// <summary>app 切到后台 / 失去焦点（包里由 OnApplicationPause / OnApplicationFocus 调，测试可以直接调）。</summary>
        public void HandleBackground()
        {
            if (!EnsureActive("HandleBackground")) return;
            if (!AutoPauseEnabled || State != GameplayState.Playing) return;
            GameLog.Info($"[Gameplay] '{SceneName}' auto-paused (the app went to the background or lost focus).");
            Pause();
        }

        /// <summary>返回键（UI 系统没有窗口要处理时）：对局中 = 暂停；暂停时 = 继续；死亡时 = 请求重生；结算时 = 回主场景（和结算面板的"返回"一样）。</summary>
        protected sealed override bool OnBack()
        {
            switch (State)
            {
                case GameplayState.Playing:
                    Pause();
                    return true;
                case GameplayState.Paused:
                    Resume();
                    return true;
                case GameplayState.Dead:
                    OnRespawnRequested();
                    return true;
                case GameplayState.Finished:
                    OnQuitClicked();
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>暂停键（UI 系统没有窗口要处理时）：对局中 = 暂停；暂停时 = 继续；结算时不处理（结算面板上点"返回"）。</summary>
        protected sealed override bool OnPauseKey()
        {
            switch (State)
            {
                case GameplayState.Playing:
                    Pause();
                    return true;
                case GameplayState.Paused:
                    Resume();
                    return true;
                default:
                    return false;
            }
        }

        protected sealed override void OnExit()
        {
            CancelPendingModal();
            UnsubscribeWindows();
            try
            {
                OnGameplayExit();
            }
            catch (Exception e)
            {
                GameLog.Exception(e, this);
            }
        }

        protected override void OnDestroy()
        {
            CancelPendingModal();
            UnsubscribeWindows();
            // 暂停的申请绑定了这个对象的生命周期（destroyCancellationToken），销毁时自动撤销，不会把暂停带到下一个场景。
            base.OnDestroy();
        }

        void OnQuitClicked() => QuitAsync().Forget();

#if !UNITY_EDITOR
        void OnApplicationPause(bool paused)
        {
            if (paused) HandleBackground();
        }

        void OnApplicationFocus(bool focus)
        {
            if (!focus) HandleBackground();
        }
#endif
    }
}
