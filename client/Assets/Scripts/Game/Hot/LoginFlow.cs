using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Localization;
using JunoFramework.Game.Login;
using JunoFramework.Game.UI;

namespace JunoFramework.Game.Hot
{
    /// <summary>
    /// 登录生命周期（3a-2 从 GameFlow 拆出来，行为不变）：退出登录、回登录场景、回登录两次失败后的兜底、结束这一次登录。
    /// 要用 PlayerSession、GameServices.Net / LoginSdk，所以留在热更的 Game.Hot；场景路由用随包的 SceneFlow。
    /// 回登录场景走 SceneFlow 的测试缝 `SceneLoader`（默认真的加载，测试换成失败 / 挂起）。
    /// 日志标签沿用 [GameFlow]（冒烟预期和文档按它计数）。
    /// </summary>
    public static class LoginFlow
    {
        static bool _loggingOut;
        static UniTaskCompletionSource<bool> _returningToLogin;

        // 回登录失败的最终兜底（G3 确认的最小面板）：标题、说明、重试、退出都用文本表里已有的 key。
        static readonly TextKey LoginFailureTitle = new TextKey("Login.Failed");
        static readonly TextKey LoginFailureMessage = new TextKey("Boot.NetworkError");
        static readonly TextKey LoginFailureRetry = new TextKey("Boot.Retry");
        static readonly TextKey LoginFailureExit = new TextKey("Common.Quit");

        [GameInit(GameInitStage.Reset)]
        static void ResetOnLoad()
        {
            _loggingOut = false;
            var returning = _returningToLogin;
            _returningToLogin = null;
            returning?.TrySetResult(false);
        }

        /// <summary>
        /// 退出登录（主界面的"退出登录"、SDK 退出框里的"切换账号"）：这次是 SDK 登录的让 SDK 登出（清掉它存着的凭证，
        /// 下次启动不再自动登录），然后马上回登录场景（ReturnToLoginAsync：先结束会话、断开连接）。SDK 登出不等它回话、在后台做
        /// （它要通知 SDK 服务器，网络差时要等好几秒，这段时间界面还能点）：原生 SDK 在调用的那一刻就清掉了本地的凭证，登录场景回来以后
        /// 也不会再自动登录，所以顺序没有问题；SDK 出错只打日志。正在退出登录时再调用：忽略，返回 false。成功返回 true。
        /// </summary>
        public static async UniTask<bool> LogoutAsync()
        {
            if (_loggingOut)
            {
                GameLog.Info("[GameFlow] Logout ignored: already logging out.");
                return false;
            }
            _loggingOut = true;
            try
            {
                bool viaSdk = PlayerSession.ViaSdk && GameServices.HasLoginSdk;
                GameLog.Info($"[GameFlow] Logout{(viaSdk ? " (the login SDK logs out in the background)" : "")}.");
                if (viaSdk) SdkLogoutAsync(GameServices.LoginSdk).Forget();
                bool returned = await ReturnToLoginAsync();
                if (!returned)
                {
                    GameLog.Error("[GameFlow] Logout failed: returning to the login scene failed twice.");
                    ShowLoginFailureAsync().Forget();
                }
                return returned;
            }
            finally
            {
                _loggingOut = false;
            }
        }

        static async UniTaskVoid SdkLogoutAsync(ILoginSdk sdk)
        {
            try
            {
                await sdk.LogoutAsync(CancellationToken.None);
            }
            catch (Exception e)
            {
                GameLog.Error($"[GameFlow] The login SDK failed to log out: {e}");
            }
        }

        /// <summary>
        /// 回到登录场景（重连放弃后选"回到登录"、被踢、要更新、会话过期；退出登录、切换账号也用它）：
        /// 先结束这一次登录（EndLogin：结束 PlayerSession、断开和服务器的连接；没回来的请求、已经收到还排着的结果都作废），再切到登录场景。
        /// **单一 in-flight**：正在回登录时再调返回同一个任务，不会重复结束登录、重复切场景。场景正在载入时等它载完再切；
        /// 切失败等当前载入结束再重试一次，仍然失败返回 false（不抛异常；调用方复位自己的忙状态，最终兜底见 ShowLoginFailureAsync）。成功返回 true。
        /// </summary>
        public static UniTask<bool> ReturnToLoginAsync()
        {
            if (_returningToLogin != null) return _returningToLogin.Task;
            var completion = new UniTaskCompletionSource<bool>();
            _returningToLogin = completion;
            RunReturnToLoginAsync(completion).Forget();
            return completion.Task;
        }

        static async UniTaskVoid RunReturnToLoginAsync(UniTaskCompletionSource<bool> completion)
        {
            bool returned = false;
            try
            {
                returned = await ReturnToLoginCoreAsync();
            }
            catch (Exception e)
            {
                // 约定不抛：调用方等的是 bool，异常只打日志（不然 .Forget 的调用方会留下未观察异常）。
                GameLog.Error($"[GameFlow] Return to Login failed: {e}");
            }
            finally
            {
                if (_returningToLogin == completion) _returningToLogin = null;
                completion.TrySetResult(returned);
            }
        }

        static async UniTask<bool> ReturnToLoginCoreAsync()
        {
            EndLogin();
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                if (!Services.IsReady)
                {
                    GameLog.Error("[GameFlow] Return to Login failed: services are not ready (start from the Boot scene).");
                    return false;
                }
                if (Services.Scenes.IsLoading) await UniTask.WaitWhile(() => Services.Scenes.IsLoading);
                if (!Services.IsReady)
                {
                    GameLog.Error("[GameFlow] Return to Login failed: services went away while waiting for the scene switch.");
                    return false;
                }
                if (await SceneFlow.SceneLoader(SceneFlow.LoginSceneKey)) return true;
                if (attempt == 1) GameLog.Warn($"[GameFlow] Returning to Login ({SceneFlow.LoginSceneKey}) failed; retrying once.");
            }
            GameLog.Error($"[GameFlow] Return to Login ({SceneFlow.LoginSceneKey}) failed twice.");
            return false;
        }

        /// <summary>
        /// 回登录两次都失败的最终兜底（G3 确认的最小面板，复用现有确认框）：问玩家"重试 / 退出"。
        /// 重试会再走一次 ReturnToLoginAsync（失败就再问）；退出调 QuitAction（不能退出的平台 WebGL/iOS 只关掉框）。
        /// 只给回登录失败的调用方用；不抛异常（UniTaskVoid）。
        /// </summary>
        public static async UniTaskVoid ShowLoginFailureAsync()
        {
            while (Services.IsReady)
            {
                UiConfirmResult answer;
                try
                {
                    answer = await Services.Ui.ConfirmResultAsync(GameText.Get(LoginFailureTitle), GameText.Get(LoginFailureMessage),
                        GameText.Get(LoginFailureRetry), GameText.Get(LoginFailureExit));
                }
                catch (Exception e)
                {
                    GameLog.Error($"[GameFlow] The return-to-login failure dialog could not be shown: {e}");
                    return;
                }
                if (answer == UiConfirmResult.Dismissed) return; // 被连带关掉（切场景等）：不替玩家做决定
                if (answer == UiConfirmResult.Declined)
                {
                    if (QuitFlow.CanQuit) QuitFlow.QuitAction?.Invoke();
                    return;
                }
                if (await ReturnToLoginAsync()) return;
            }
        }

        /// <summary>
        /// 结束这一次登录（"回到登录界面，之前的操作都失效"）：结束 PlayerSession（游戏层的服务清掉玩家的数据，
        /// 没进到游戏也清）、断开和服务器的连接（会话结束：没回来的请求按失败收尾，已经收到、还排着的结果作废，见 GameConnection.SessionEpoch）。
        /// 回到登录界面（ReturnToLoginAsync）、登录场景里进主场景失败都经过它。
        /// </summary>
        public static void EndLogin()
        {
            PlayerSession.End();
            if (GameServices.HasNet) GameServices.Net.Close();
        }
    }
}
