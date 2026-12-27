using System;
using JunoFramework.Game.Localization;
using JunoFramework.Game.UI.Controls;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using JunoFramework.Shared;

namespace JunoFramework.Gameplay.Login
{
    /// <summary>登录界面的样子。</summary>
    public enum LoginHudMode
    {
        /// <summary>只有账号密码（没有能用的登录 SDK：正式包里没有原生 SDK 的平台）。</summary>
        Account,

        /// <summary>账号密码，下面多一行"SDK 登录""SDK 注册"（Editor、开发包）。</summary>
        AccountAndSdk,

        /// <summary>登录 SDK 替代游戏自己的账号：账号密码框隐藏，只有"登录""注册"（正式包的真 SDK）。</summary>
        Sdk,
    }

    /// <summary>
    /// 登录界面：账号、密码输入框和登录按钮，SDK 的"登录""注册"一行，还有一行状态。
    /// 登录界面（UI/LoginHud）：状态行显示状态 / 失败提示。只管显示和发出请求，登录流程在 LoginEntry。
    /// 三种样子（LoginHudMode，SetMode）：只有账号密码 / 账号密码加 SDK 一行 / 只有 SDK。框里的东西由竖排布局排（Box 上的
    /// VerticalLayoutGroup + ContentSizeFitter），隐藏的不占位置，框跟着变矮。
    /// 画布按屏幕模式的设计区缩放（UiScreenFit），内容按安全区排布。
    /// 文字是 TextMeshPro：账号框只接受 AccountName 允许的字符（只用 ASCII），状态行按普通 / 出错换样式。
    /// 在密码框里按回车（手机软键盘的"完成"也算）等于点登录。
    /// </summary>
    public sealed class LoginHud : MonoBehaviour
    {
        // 状态文字在青绿色的登录框上（第 7 项换皮），带深色描边：普通是米白，出错是浅珊瑚红（样式表 UiTextStyles）。
        public const string NormalStatusStyle = "BodyCream";
        public const string ErrorStatusStyle = "BodyError";

        // SDK 那一行按钮的文字：开发包里是"SDK 登录""SDK 注册"，SDK 模式里是"登录""注册"（文本表 Login sheet）。
        static readonly TextKey SdkLogInKey = new TextKey("Login.SdkLogIn");
        static readonly TextKey SdkRegisterKey = new TextKey("Login.SdkRegister");
        static readonly TextKey LogInKey = new TextKey("Login.LogIn");
        static readonly TextKey RegisterKey = new TextKey("Login.Register");

        [SerializeField] TMP_InputField _account;
        [SerializeField] TMP_InputField _password;
        [SerializeField] Button _loginButton;

        [Tooltip("SDK 的\"登录\"\"注册\"那一行（SdkButton、SdkRegisterButton 的父物体）。")]
        [SerializeField] GameObject _sdkRow;

        [SerializeField] Button _sdkButton;
        [SerializeField] Button _sdkRegisterButton;
        [SerializeField] UiLocalizedText _sdkButtonLabel;
        [SerializeField] UiLocalizedText _sdkRegisterLabel;
        [SerializeField] TMP_Text _status;

        UiTextStyle _statusStyle;

        /// <summary>点了登录（或在密码框里按回车）：账号、密码是输入框里的原文。</summary>
        public event Action<string, string> LoginRequested;

        /// <summary>点了 SDK 登录（SDK 模式里是"登录"）。</summary>
        public event Action SdkLoginRequested;

        /// <summary>点了 SDK 注册（SDK 模式里是"注册"）。</summary>
        public event Action SdkRegisterRequested;

        public TMP_InputField AccountField => _account;
        public TMP_InputField PasswordField => _password;
        public Button LoginButton => _loginButton;
        public Button SdkButton => _sdkButton;
        public Button SdkRegisterButton => _sdkRegisterButton;

        /// <summary>现在的样子。</summary>
        public LoginHudMode Mode { get; private set; } = LoginHudMode.AccountAndSdk;

        /// <summary>正在等结果：输入框和按钮都不可用。</summary>
        public bool IsBusy { get; private set; }

        public string StatusText => _status.text;

        /// <summary>状态行当前的样式名（测试用）。</summary>
        public string StatusStyle => _statusStyle != null ? _statusStyle.Style : null;

        /// <summary>状态行显示的是失败提示。</summary>
        public bool IsShowingError { get; private set; }

        void Awake()
        {
            _statusStyle = _status.GetComponent<UiTextStyle>();
            // 键盘、手机软键盘、粘贴输入时，不允许的字符直接丢掉（代码直接设 text 时 TextMeshPro 3.0.7 不过滤）；
            // 本地和"服务器"还会再检查整个账号名。
            _account.onValidateInput = (text, index, c) => AccountName.IsAllowedChar(c) ? c : '\0';
            _loginButton.onClick.AddListener(RequestLogin);
            _sdkButton.onClick.AddListener(() =>
            {
                if (!IsBusy) SdkLoginRequested?.Invoke();
            });
            _sdkRegisterButton.onClick.AddListener(() =>
            {
                if (!IsBusy) SdkRegisterRequested?.Invoke();
            });
            // 回车（手机软键盘的"完成"也算）= 登录：onSubmit 只在提交时触发；onEndEdit 失焦也触发，还得自己查按键，手机上查不到。
            _password.onSubmit.AddListener(_ => RequestLogin());
            SetMode(Mode);
            ShowIdle();
        }

        /// <summary>换样子：账号密码那几个、SDK 那一行显示与否，SDK 按钮的文字。</summary>
        public void SetMode(LoginHudMode mode)
        {
            Mode = mode;
            bool account = mode != LoginHudMode.Sdk;
            _account.gameObject.SetActive(account);
            _password.gameObject.SetActive(account);
            _loginButton.gameObject.SetActive(account);
            _sdkRow.SetActive(mode != LoginHudMode.Account);
            _sdkButtonLabel.Set(mode == LoginHudMode.Sdk ? LogInKey : SdkLogInKey);
            _sdkRegisterLabel.Set(mode == LoginHudMode.Sdk ? RegisterKey : SdkRegisterKey);
        }

        void RequestLogin()
        {
            if (!IsBusy && Mode != LoginHudMode.Sdk) LoginRequested?.Invoke(_account.text, _password.text);
        }

        /// <summary>可以输入、可以点。</summary>
        public void ShowIdle() => SetState(false, "", false);

        /// <summary>等结果：显示一行进度文字，输入和按钮都锁住。</summary>
        public void ShowBusy(string message) => SetState(true, message, false);

        /// <summary>显示失败提示，恢复可操作（可以重试）。</summary>
        public void ShowError(string message) => SetState(false, message, true);

        void SetState(bool busy, string message, bool error)
        {
            IsBusy = busy;
            IsShowingError = error;
            _status.text = message ?? "";
            if (_statusStyle != null) _statusStyle.SetStyle(error ? ErrorStatusStyle : NormalStatusStyle);
            _account.interactable = !busy;
            _password.interactable = !busy;
            _loginButton.interactable = !busy;
            _sdkButton.interactable = !busy;
            _sdkRegisterButton.interactable = !busy;
        }
    }
}
