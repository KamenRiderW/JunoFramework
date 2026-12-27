using JunoFramework.Game.Hot;
using System;
using System.Runtime.CompilerServices;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Core.Events;
using JunoFramework.Game;
using JunoFramework.Game.Contracts;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Localization;
using JunoFramework.Game.Login;
using JunoFramework.Game.UI;
using JunoFramework.Generated;
using JunoFramework.Shared;

[assembly: InternalsVisibleTo("JunoFramework.Tests.Gameplay")]

namespace JunoFramework.Gameplay.Login
{
    /// <summary>
    /// 登录场景的入口：管账号密码登录、SDK 登录和自动登录，登录成功后进主场景。
    /// 场景是 Assets/Scenes/Login.unity，key Scene/Login。Boot 之后进入的第一个场景：Boot → 登录 → 通用主场景。
    /// - 场景文件上打了 Preload_Login（登录界面），LoadAsync 里创建登录界面，OnEnter 显示。
    /// - OnEnter 时在 EventBus.Global 上订阅 EnterGameEvent / LoginFailedEvent，绑定这个场景的生命周期（destroyCancellationToken），
    ///   离开登录场景后自动注销。
    /// - 点登录：先在本地检查账号、密码不为空，账号名符合 AccountName（只用 ASCII），再交给 GameServices.Login；点 SDK 登录 / 注册：先等 GameServices.LoginSdk 给凭证，再交给 GameServices.Login。
    ///   结果都以事件回来：进入游戏 → 初始化 PlayerSession（记着是不是 SDK 登录的）→ GameFlow 切到主场景；失败 → 显示原因，可以重试。
    /// - 界面的样子（LoginHudMode）：登录 SDK 替代游戏自己的账号时（正式包的真 SDK）只有"登录""注册"，
    ///   **启动后第一次进登录场景时先静默自动登录**（之后退出登录、被踢回来的不自动登，免得两台设备互踢）；Editor、开发包是账号密码加 SDK 一行；
    ///   登录 SDK 不能用时（正式包里没有原生 SDK）只有账号密码。SDK 模式里的提示不提"SDK"（玩家不知道它），自己取消的不提示。
    /// - SDK 里切换了账号（SdkAccountWatcher 记下的新凭证）：进场景时有就直接用它登录（不再自动登录）；在登录场景里收到时，
    ///   空闲就马上登；正在等 SDK 的改用新凭证（SDK 回来的结果不要了）；服务器正在登的等它有结果——失败了用新凭证登，成功了不进主场景、
    ///   回登录场景重新登（同一条连接只能登录一次）。结果已经收到、还排着的也算"服务器正在登"（ILoginService.IsLoggingIn）。
    /// - SDK 登录途中 SDK 自己登出了（SdkLoggedOutEvent.RaisedCount 在发登录时记下）：登录成功了也不进游戏，
    ///   结束这一次登录（GameFlow.EndLogin）、界面回到空闲，不提示（是玩家自己在 SDK 里登出的）。登出之后又切换了账号的，按切换处理。
    /// 失败处理：登录失败是正常结果，普通模式也显示提示（要更新时另外弹框，见 OnLoginFailed）；切主场景失败时（场景内容坏了，GameFlow 已打日志、开发者模式弹详情）显示一行提示，可以重试。
    /// 返回键（没开窗口时）：确认退出游戏（GameFlow.RequestQuit；WebGL 上不处理）。
    /// </summary>
    public sealed class LoginEntry : SceneEntry
    {
        // 玩家可见的文字在文本表的 Login sheet；用到的字都在主字体里（登录界面出来时中文补充字体还在下载）。
        static readonly TextKey EmptyAccountKey = new TextKey("Login.EmptyAccount");
        static readonly TextKey InvalidAccountKey = new TextKey("Login.InvalidAccount");
        static readonly TextKey EmptyPasswordKey = new TextKey("Login.EmptyPassword");
        static readonly TextKey LoggingInKey = new TextKey("Login.LoggingIn");
        static readonly TextKey WaitingForSdkKey = new TextKey("Login.WaitingForSdk");
        static readonly TextKey EnteringKey = new TextKey("Login.Entering");
        static readonly TextKey EnterFailedKey = new TextKey("Login.EnterFailed");
        static readonly TextKey SdkCancelledKey = new TextKey("Login.SdkCancelled");
        static readonly TextKey SdkFailedKey = new TextKey("Login.SdkFailed");
        static readonly TextKey InvalidInputKey = new TextKey("Login.InvalidInput");
        static readonly TextKey NetworkErrorKey = new TextKey("Login.NetworkError");
        static readonly TextKey WrongPasswordKey = new TextKey("Login.WrongPassword");
        static readonly TextKey TimeoutKey = new TextKey("Login.Timeout");
        static readonly TextKey ServerRejectedKey = new TextKey("Login.ServerRejected");
        static readonly TextKey InvalidSdkTokenKey = new TextKey("Login.InvalidSdkToken");
        static readonly TextKey FailedKey = new TextKey("Login.Failed");
        static readonly TextKey AutoLoggingInKey = new TextKey("Login.AutoLoggingIn");

        public static string EmptyAccountMessage => GameText.Get(EmptyAccountKey);
        public static string InvalidAccountMessage => GameText.Get(InvalidAccountKey);
        public static string EmptyPasswordMessage => GameText.Get(EmptyPasswordKey);
        public static string LoggingInMessage => GameText.Get(LoggingInKey);
        public static string WaitingForSdkMessage => GameText.Get(WaitingForSdkKey);
        public static string EnteringMessage => GameText.Get(EnteringKey);
        public static string EnterFailedMessage => GameText.Get(EnterFailedKey);
        public static string SdkCancelledMessage => GameText.Get(SdkCancelledKey);
        public static string SdkFailedMessage => GameText.Get(SdkFailedKey);
        public static string AutoLoggingInMessage => GameText.Get(AutoLoggingInKey);

        /// <summary>SDK 模式里登录失败的提示（不提"SDK"）。</summary>
        public static string SdkModeFailedMessage => GameText.Get(FailedKey);

        static bool _autoLoginTried;

        LoginHud _hud;
        bool _entering;
        bool _loggingInWithSdk;
        int _sdkLogoutsAtLogin; // 发 SDK 登录时 SdkLoggedOutEvent.RaisedCount 是几
        bool _waitingForSdk;

        /// <summary>登录界面；LoadAsync 成功后才有（测试用）。</summary>
        public LoginHud Hud => _hud;

        /// <summary>已经收到进入游戏、正在切到主场景。</summary>
        public bool IsEntering => _entering;

        /// <summary>这次启动里已经试过自动登录了（之后再进登录场景不再自动登）。</summary>
        public static bool AutoLoginTried => _autoLoginTried;

        /// <summary>登录界面的样子：没有登录 SDK（这次运行没提供）或 SDK 不能用时只有账号密码；SDK 替代游戏自己的账号时只有 SDK；其余账号密码加 SDK。</summary>
        internal static LoginHudMode ModeFor(ILoginSdk sdk) =>
            sdk == null || !sdk.IsAvailable ? LoginHudMode.Account : sdk.ReplacesGameLogin ? LoginHudMode.Sdk : LoginHudMode.AccountAndSdk;

        /// <summary>登录失败时玩家看到的提示。SDK 模式里 SDK 的凭证没通过验证不提"SDK"。</summary>
        public static string MessageFor(LoginFailureReason reason, LoginHudMode mode) =>
            mode == LoginHudMode.Sdk && reason == LoginFailureReason.InvalidSdkToken ? SdkModeFailedMessage : MessageFor(reason);

        /// <summary>登录失败时玩家看到的提示。</summary>
        public static string MessageFor(LoginFailureReason reason)
        {
            switch (reason)
            {
                case LoginFailureReason.InvalidInput: return GameText.Get(InvalidInputKey);
                case LoginFailureReason.WrongPassword: return GameText.Get(WrongPasswordKey);
                case LoginFailureReason.Timeout: return GameText.Get(TimeoutKey);
                case LoginFailureReason.ServerRejected: return GameText.Get(ServerRejectedKey);
                case LoginFailureReason.InvalidSdkToken: return GameText.Get(InvalidSdkTokenKey);
                case LoginFailureReason.NetworkError: return GameText.Get(NetworkErrorKey);
                case LoginFailureReason.NeedUpdate: return AppUpdateProvider.Current.RequiredMessage;
                case LoginFailureReason.ServerMaintenance: return GameText.Get(NetTexts.Maintenance);
                default: return GameText.Get(FailedKey);
            }
        }

        protected override async UniTask LoadAsync(IProgress<float> progress, CancellationToken ct)
        {
            // 可能被重试（开发者模式的 Retry）：Scope 是新的，上一次建的界面先销毁。
            if (_hud != null)
            {
                Destroy(_hud.gameObject);
                _hud = null;
            }

            // 在 Preload_Login 里，已经预加载进 Scope，这里当帧命中。
            var go = await Scope.InstantiateAsync(AssetKeys.UI_LoginHud, transform, ct);
            var hud = go.GetComponent<LoginHud>();
            if (hud == null)
            {
                Destroy(go);
                throw new InvalidOperationException($"'{AssetKeys.UI_LoginHud}' has no LoginHud component.");
            }
            hud.LoginRequested += OnLoginRequested;
            hud.SdkLoginRequested += OnSdkLoginRequested;
            hud.SdkRegisterRequested += OnSdkRegisterRequested;
            go.SetActive(false); // OnEnter 时再显示
            _hud = hud;
            progress.Report(1f);
        }

        protected override void OnEnter()
        {
            // 绑定场景的生命周期：这个场景销毁时自动注销，离开登录场景后不会再收到。
            EventBus.Global.Subscribe<EnterGameEvent>(OnEnterGame, destroyCancellationToken);
            EventBus.Global.Subscribe<LoginFailedEvent>(OnLoginFailed, destroyCancellationToken);

            // 界面字体：主字体和样式表从此常驻；中文补充字体在后台下载，玩家登录的这段时间里下好，进主场景时多半不用再等。
            UiFonts.HoldMainFont();
            UiFonts.PrefetchCjk();

            // LoadAsync 失败时（普通模式照常进入场景）没有界面，那次失败已经打过日志。
            if (_hud == null) return;
            _hud.gameObject.SetActive(true);
            var sdk = GameServices.HasLoginSdk ? GameServices.LoginSdk : null;
            var mode = ModeFor(sdk);
            _hud.SetMode(mode);
            _hud.ShowIdle();
            SdkPendingCredentials.PendingCredentialArrived += OnPendingCredential;
            destroyCancellationToken.Register(() => SdkPendingCredentials.PendingCredentialArrived -= OnPendingCredential);
            if (TryUseSwitchedAccount()) return;
            if (mode == LoginHudMode.Sdk && !_autoLoginTried)
            {
                _autoLoginTried = true;
                SdkSignInAsync(SdkCall.AutoLogin).Forget();
            }
        }

        void OnPendingCredential() => TryUseSwitchedAccount();

        /// <summary>
        /// 有 SDK 里切换过来的新凭证、现在能登录（没在等 SDK、服务器没在登、没在进主场景）就用它登录，返回 true。
        /// 不能马上登的留着：等 SDK 的、服务器在登的有了结果以后再来取。
        /// </summary>
        bool TryUseSwitchedAccount()
        {
            if (!SdkPendingCredentials.HasPendingCredential || _hud == null || _entering || _waitingForSdk || !Services.IsReady || !GameServices.HasLogin || GameServices.Login.IsLoggingIn) return false;
            var credential = SdkPendingCredentials.TakePendingCredential();
            _autoLoginTried = true; // 这次启动不再自动登录
            _loggingInWithSdk = true;
            _sdkLogoutsAtLogin = SdkLoggedOutEvent.RaisedCount;
            GameLog.Info($"[Login] Logging in with the account switched inside the login SDK ({credential}).");
            if (GameServices.Login.LoginWithSdk(credential)) _hud.ShowBusy(LoggingInMessage);
            else _hud.ShowIdle();
            return true;
        }

        /// <summary>返回键（没开窗口时）：确认退出游戏（WebGL 上不处理）。</summary>
        protected override bool OnBack() => GameFlow.RequestQuit();

        void OnLoginRequested(string account, string password)
        {
            if (!CanStartLogin()) return;
            account = account?.Trim() ?? "";
            if (account.Length == 0)
            {
                _hud.ShowError(EmptyAccountMessage);
                return;
            }
            if (!AccountName.IsValid(account))
            {
                _hud.ShowError(InvalidAccountMessage);
                return;
            }
            if (string.IsNullOrEmpty(password))
            {
                _hud.ShowError(EmptyPasswordMessage);
                return;
            }
            _loggingInWithSdk = false;
            if (GameServices.Login.Login(account, password)) _hud.ShowBusy(LoggingInMessage);
        }

        enum SdkCall
        {
            Login,
            Register,
            AutoLogin,
        }

        void OnSdkLoginRequested()
        {
            if (CanStartLogin()) SdkSignInAsync(SdkCall.Login).Forget();
        }

        void OnSdkRegisterRequested()
        {
            if (CanStartLogin()) SdkSignInAsync(SdkCall.Register).Forget();
        }

        /// <summary>
        /// 等登录 SDK 给凭证（登录、注册、自动登录），再交给 GameServices.Login。SDK 模式里：等 SDK 时显示"正在登录…"（自动登录时"正在自动登录…"），
        /// 玩家自己取消的、自动登录没有存着的凭证的不提示，失败只说"登录失败"；开发包里照旧说 SDK 怎么了。
        /// </summary>
        async UniTaskVoid SdkSignInAsync(SdkCall call)
        {
            if (!GameServices.HasLoginSdk || !GameServices.HasLogin) return;
            bool sdkMode = _hud.Mode == LoginHudMode.Sdk;
            _hud.ShowBusy(call == SdkCall.AutoLogin ? AutoLoggingInMessage : sdkMode ? LoggingInMessage : WaitingForSdkMessage);
            var sdk = GameServices.LoginSdk;
            SdkLoginResult result;
            _waitingForSdk = true;
            try
            {
                result = call == SdkCall.Register ? await sdk.RegisterAsync(destroyCancellationToken)
                    : call == SdkCall.AutoLogin ? await sdk.AutoLoginAsync(destroyCancellationToken)
                    : await sdk.LoginAsync(destroyCancellationToken);
            }
            catch (OperationCanceledException)
            {
                return; // 等 SDK 的时候离开了登录场景
            }
            catch (Exception e)
            {
                // ILoginSdk 约定不抛异常；真抛了（SDK 的原生层出错）也不能让界面一直锁在"等 SDK"上。
                GameLog.Error($"[Login] The login SDK threw instead of returning a result: {e}");
                _waitingForSdk = false;
                if (this != null && _hud != null && !TryUseSwitchedAccount()) _hud.ShowError(sdkMode ? SdkModeFailedMessage : SdkFailedMessage);
                return;
            }
            if (this == null || _hud == null) return;
            _waitingForSdk = false;
            if (TryUseSwitchedAccount())
            {
                GameLog.Info($"[Login] The SDK's {call} result ({result}) is not used: the account was switched inside the SDK meanwhile.");
                return;
            }
            if (!result.Success)
            {
                if (result.NoCredential || sdkMode && result.Cancelled) _hud.ShowIdle();
                else if (result.Cancelled) _hud.ShowError(SdkCancelledMessage);
                else _hud.ShowError(sdkMode ? SdkModeFailedMessage : SdkFailedMessage);
                return;
            }
            _loggingInWithSdk = true;
            _sdkLogoutsAtLogin = SdkLoggedOutEvent.RaisedCount; // 拿到凭证、发登录的这一刻记（SDK 界面开着时登出又登进的不算）
            if (GameServices.Login.LoginWithSdk(result.Credential)) _hud.ShowBusy(LoggingInMessage);
            else _hud.ShowIdle();
        }

        bool CanStartLogin() => _hud != null && !_hud.IsBusy && !_entering && Services.IsReady && GameServices.HasLogin && !GameServices.Login.IsLoggingIn;

        void OnLoginFailed(LoginFailedEvent e)
        {
            if (_entering || _hud == null) return;
            if (e.Reason != LoginFailureReason.NeedUpdate && TryUseSwitchedAccount()) return; // 在 SDK 里换了账号：这次的失败不提示，直接用新账号登
            _hud.ShowError(MessageFor(e.Reason, _hud.Mode));
            // 协议版本太旧：弹框让玩家去更新（协议不走热更，一定要装新版本），之后留在登录界面。
            if (e.Reason == LoginFailureReason.NeedUpdate) AppUpdateProvider.Current.ShowNeedUpdateAsync(destroyCancellationToken).Forget();
        }

        void OnEnterGame(EnterGameEvent e)
        {
            if (_entering) return;
            _entering = true;
            if (SdkPendingCredentials.HasPendingCredential)
            {
                // 登录的时候在 SDK 里换了账号：不进主场景，回登录场景用新账号重新登（这条连接已经登录过了，要断开重连）
                GameLog.Info($"[Login] Logged in as {e.Player}, but the account was switched inside the login SDK meanwhile; logging in again with the new account.");
                if (_hud != null) _hud.ShowBusy(LoggingInMessage);
                ReturnToLoginForSwitchedAccountAsync().Forget();
                return;
            }
            if (_loggingInWithSdk && SdkLoggedOutEvent.RaisedCount != _sdkLogoutsAtLogin)
            {
                // 登录途中 SDK 自己登出了（切换账号的上面先处理：先登出、再切换的按切换走）：不进游戏，这一次登录结束
                GameLog.Info($"[Login] Logged in as {e.Player}, but the login SDK logged out meanwhile; not entering the game.");
                GameFlow.EndLogin();
                _entering = false;
                _loggingInWithSdk = false;
                if (_hud != null) _hud.ShowIdle();
                return;
            }
            PlayerSession.Begin(e.Player, _loggingInWithSdk);
            if (_hud != null) _hud.ShowBusy(EnteringMessage);
            EnterMainAsync().Forget();
        }

        async UniTaskVoid EnterMainAsync()
        {
            bool ok = await GameFlow.EnterMainAsync();
            if (ok) return; // 登录场景已经销毁
            // 没进去（场景内容坏了等）：人还在登录界面，这一次登录要结束——不然 ConnectionWatcher 会把登录界面上的断线、被踢当成游戏里的来处理；
            // 连接也断开：服务器那边这条连接还登录着，重试登录会被拒（"已经登录过"），断开后重试会重新连、重新登录。
            GameFlow.EndLogin();
            if (this == null) return;
            _entering = false;
            if (_hud != null) _hud.ShowError(EnterFailedMessage);
        }

        /// <summary>
        /// 登录时在 SDK 里换了账号、这次登录成功后要回登录场景用新账号重新登：等结果；
        /// 回登录失败（场景加载坏了等）时人在登录界面，把忙碌/进入状态复位、显示提示，新凭证留着（下一次还能用），玩家可以重新操作。
        /// </summary>
        async UniTaskVoid ReturnToLoginForSwitchedAccountAsync()
        {
            if (await GameFlow.ReturnToLoginAsync()) return; // 登录场景已经重新载入，这个入口销毁了
            if (this == null) return;
            GameLog.Error("[Login] Returning to the login scene for the switched account failed twice; the form is usable again and the credential is kept.");
            _entering = false;
            if (_hud != null) _hud.ShowError(EnterFailedMessage);
        }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        /// <summary>测试用：当作这次启动还没试过自动登录（下次进登录场景、SDK 模式时会再自动登录）。</summary>
        public static void DevAllowAutoLoginAgain() => _autoLoginTried = false;
#endif

        [GameInit(GameInitStage.Reset)]
        static void ResetOnLoad() => _autoLoginTried = false;
    }
}
