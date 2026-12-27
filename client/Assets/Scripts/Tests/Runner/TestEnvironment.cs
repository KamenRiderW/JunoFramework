using JunoFramework.Game;
using JunoFramework.Game.Localization;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 跑整套冒烟测试、性能巡检之前，先把语言、登录 SDK、自动弹窗这些调成测试要的样子，结束时改回。
    /// 从 SmokeTestRunner 挪出来，两边共用。要处理的全局状态：
    /// - 语言（测试里写的预期文字是英文；巡检按英文找主界面的按钮，不同环境的系统语言不同时也一样）：切过去、不存档。
    /// - 登录 SDK 换成假的：安卓开发包上默认是真 SDK，会弹它自己的退出框、走真的账号服务器。
    /// - 关掉"全部下载"的提示、登录后自动弹的签到窗口：进主界面就开着一个窗口会挡住测试、盖住要量的画面。
    /// - 可选：玩法场景失焦自动暂停（巡检要关；冒烟测试各组自己处理）；Run In Background（巡检在桌面、WebGL 上要开：窗口不在前台也走帧）。
    /// Prepare 要在 Services、GameServices 起来以后调（第一个场景进来以后）。
    /// </summary>
    public sealed class TestEnvironment
    {
        string _language;
        FullDownload _fullDownload;
        bool _fullDownloadOffer;
        bool? _runInBackground;
        bool _hooksConfigured;

        /// <summary>换下来的登录 SDK（本来就是假的时为 null）。类型是 object：框架测试不引用 Login 实现程序集，
        /// 由可选测试程序集的 <see cref="ITestEnvironmentLoginSdk"/> 实现负责换/还原（3b-B）。</summary>
        public object LoginSdkBefore { get; private set; }

        /// <param name="tag">打日志用的前缀，比如 "[SmokeTestRunner]"。</param>
        /// <param name="language">切到哪种语言（不存档）；null 不切。</param>
        /// <param name="stopGameplayAutoPause">关掉玩法场景失焦时的自动暂停。</param>
        /// <param name="runInBackground">打开 Run In Background（只改这一次运行，不改设置）。</param>
        public static TestEnvironment Prepare(string tag, string language, bool stopGameplayAutoPause, bool runInBackground)
        {
            var env = new TestEnvironment();
            env.Configure(tag, language, stopGameplayAutoPause, runInBackground);
            return env;
        }

        /// <summary>
        /// 先保存、再打开 Run In Background（跑完由 Restore 还原成开始前的值；只改这一次运行，不改设置）。
        /// 在等第一个场景、还没有机会调 Prepare 的时候用：窗口不在前台时等待也要走帧，这时候就得打开。
        /// 已经保存过（Prepare 也调过）时什么也不做。
        /// </summary>
        public void SaveAndSetRunInBackground()
        {
            if (_runInBackground.HasValue) return;
            _runInBackground = Application.runInBackground;
            Application.runInBackground = true;
            Debug.Log($"[TestEnvironment] Run In Background {_runInBackground.Value} -> true (restored after the run).");
        }

        internal void Configure(string tag, string language, bool stopGameplayAutoPause, bool runInBackground)
        {
            if (language != null)
            {
                _language = GameText.Language;
                GameText.SetLanguage(language, false);
            }
            // 登录 SDK 只在可选测试程序集编进来时才能换（实现类型在那边）；offline 等构建没有实现，跳过。
            if (TestEnvironmentLoginSdks.HasSdk && !TestEnvironmentLoginSdks.IsFake)
            {
                string beforeName = TestEnvironmentLoginSdks.CurrentName;
                LoginSdkBefore = TestEnvironmentLoginSdks.SwapToFake();
                Debug.Log($"{tag} Login SDK swapped to the fake one for the run (was {beforeName}).");
            }
            _fullDownload = Services.Scenes.FullDownload;
            _fullDownloadOffer = _fullDownload.OfferEnabled;
            _fullDownload.OfferEnabled = false;
            if (!_hooksConfigured)
            {
                // 先标记再配置：配置抛异常时 Restore 仍会走到 RestoreAll（深度由 ConfigureAll 自己回退，不会泄漏）。
                _hooksConfigured = true;
                TestEnvironmentHooks.ConfigureAll(tag, stopGameplayAutoPause);
            }
            if (runInBackground && !_runInBackground.HasValue)
            {
                _runInBackground = Application.runInBackground;
                Application.runInBackground = true;
            }
        }

        /// <summary>还原 Prepare 改过的（可以重复调）。</summary>
        public void Restore()
        {
            if (LoginSdkBefore != null) TestEnvironmentLoginSdks.Restore(LoginSdkBefore);
            LoginSdkBefore = null;
            if (_fullDownload != null) _fullDownload.OfferEnabled = _fullDownloadOffer;
            _fullDownload = null;
            if (_hooksConfigured)
            {
                _hooksConfigured = false;
                TestEnvironmentHooks.RestoreAll();
            }
            if (_runInBackground.HasValue) Application.runInBackground = _runInBackground.Value;
            _runInBackground = null;
            if (_language != null) GameText.SetLanguage(_language, false);
            _language = null;
        }
    }
}
