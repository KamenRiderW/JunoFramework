using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Localization;
using JunoFramework.Game.Login;
using JunoFramework.Game.UI;
using UnityEngine;

namespace JunoFramework.Game.Hot
{
    /// <summary>
    /// 退出游戏的确认流程（3a-2 从 GameFlow 拆出来，行为不变）。
    /// 根场景（主场景、登录场景）的返回键调 RequestQuit，确认后退出；WebGL、iOS 上不处理。登录 SDK 有自己的退出框时（安卓的真 SDK）弹 SDK 的
    /// （退出 / 切换账号 / 取消），代替游戏自己的确认框。
    /// 要用登录 SDK 和 PlayerSession（切换账号），所以留在热更的 Game.Hot；离线入口不引用它，只用 SceneFlow + Application.Quit。
    /// 日志标签沿用 [GameFlow]（冒烟预期和文档按它计数）。
    /// </summary>
    public static class QuitFlow
    {
        // 退出确认的文字（文本表的 Common sheet）。
        public static string QuitTitle => GameText.Get(CommonTexts.QuitTitle);
        public static string QuitMessage => GameText.Get(CommonTexts.QuitMessage);
        public static string QuitButton => GameText.Get(CommonTexts.Quit);
        public static string QuitCancelButton => GameText.Get(CommonTexts.Cancel);

        static bool _confirmingQuit;

        /// <summary>
        /// 游戏能不能自己退出：安卓、桌面平台能；WebGL（网页不能自己关）、iOS（系统不允许）不能。Editor 里跟着当前的目标平台。
        /// </summary>
        public static bool CanQuit =>
#if UNITY_WEBGL || UNITY_IOS
            false;
#else
            true;
#endif

        /// <summary>退出动作，默认 Application.Quit（Editor 里它不起作用，只打日志）。测试替换成记录调用。</summary>
        public static Action QuitAction { get; set; } = DefaultQuit;

        /// <summary>
        /// 根场景（主场景、登录场景）的返回键：弹"退出游戏？"确认框（UI 系统的确认弹窗），确定就退出（QuitAction）。
        /// 确认框开着时再按返回键 = 取消（弹窗本来的行为）。不能退出的平台（CanQuit 为 false）什么也不做、返回 false。
        /// 登录 SDK 有自己的退出框时弹 SDK 的：退出 → QuitAction；切换账号（登录了才有）→ LogoutAsync；取消 → 什么都不做。
        /// </summary>
        public static bool RequestQuit()
        {
            if (!CanQuit || !Services.IsReady) return false;
            if (_confirmingQuit) return true;
            var sdk = GameServices.HasLoginSdk ? GameServices.LoginSdk : null;
            if (sdk != null && sdk.HasExitUi) SdkExitAsync(sdk).Forget();
            else ConfirmQuitAsync().Forget();
            return true;
        }

        static async UniTaskVoid SdkExitAsync(ILoginSdk sdk)
        {
            _confirmingQuit = true;
            SdkExitChoice choice;
            try
            {
                choice = await sdk.ShowExitAsync(PlayerSession.IsActive, CancellationToken.None);
            }
            catch (Exception e)
            {
                // ILoginSdk 约定不抛异常；真抛了也不能让返回键从此没反应
                GameLog.Error($"[GameFlow] The login SDK's exit dialog threw: {e}");
                choice = SdkExitChoice.Cancel;
            }
            finally
            {
                _confirmingQuit = false;
            }
            GameLog.Info($"[GameFlow] SDK exit dialog: {choice}.");
            if (choice == SdkExitChoice.Exit) QuitAction?.Invoke();
            else if (choice == SdkExitChoice.SwitchAccount && PlayerSession.IsActive) await LoginFlow.LogoutAsync();
        }

        static async UniTaskVoid ConfirmQuitAsync()
        {
            _confirmingQuit = true;
            try
            {
                bool quit = await Services.Ui.ConfirmAsync(QuitTitle, QuitMessage, QuitButton, QuitCancelButton);
                if (!quit) return;
                GameLog.Info("[GameFlow] Quit confirmed.");
                QuitAction?.Invoke();
            }
            finally
            {
                _confirmingQuit = false;
            }
        }

        static void DefaultQuit()
        {
#if UNITY_EDITOR
            GameLog.Info("[GameFlow] Application.Quit is ignored in the Editor.");
#endif
            Application.Quit();
        }

        [GameInit(GameInitStage.Reset)]
        static void ResetOnLoad()
        {
            QuitAction = DefaultQuit;
            _confirmingQuit = false;
        }
    }
}
