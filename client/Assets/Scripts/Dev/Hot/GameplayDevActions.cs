using Cysharp.Threading.Tasks;
using JunoFramework.Game;
using JunoFramework.Game.Hot;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Login;
using UnityEngine;

namespace JunoFramework.Dev.Hot
{
    /// <summary>
    /// 开发者面板 Tests &amp; Scenes 组的"回主场景"按钮：从玩法场景、试验场景回主场景，没登录时回登录场景。
    /// 安卓包上默认没有返回键，靠它回去。
    /// 没登录时（比如在登录场景里点了 Sandbox 进的试验场景）回登录场景：主场景要有当前玩家（修的，原来会不登录进主场景）；
    /// 已经在登录场景里就提示先登录。试验场景自己的返回也走 BackToMain。
    /// </summary>
    public static class GameplayDevActions
    {
        public const string BackToMainAction = "Back to Main";

        /// <summary>在登录场景里点 Back to Main 时弹的提示。</summary>
        public const string LogInFirstMessage = "Not logged in: log in first (the main scene needs a player).";

        static readonly string[] OkButton = { "OK" };

        [GameInit(GameInitStage.Install)]
        static void Install() =>
            DevOverlay.RegisterAction(DevGroups.TestsAndScenes, BackToMainAction, "Return to the main scene (login scene if not logged in).", BackToMain);

        /// <summary>登录了：回主场景（已经在主场景时什么都不做）；没登录：回登录场景，已经在登录场景里就弹面板对话框提示先登录。</summary>
        public static void BackToMain()
        {
            if (!Services.IsReady)
            {
                Debug.Log("[GameFlow] Back to Main: services are not ready (start from the Boot scene).");
                return;
            }
            if (PlayerSession.IsActive)
            {
                if (!GameFlow.IsInMain) GameFlow.ReturnToMainAsync().Forget();
                return;
            }
            if (Services.Scenes.CurrentSceneKey == GameFlow.LoginSceneKey)
            {
                DevOverlay.ShowPanelDialogAsync(BackToMainAction, LogInFirstMessage, OkButton).Forget();
                return;
            }
            Debug.Log("[GameFlow] Back to Main: not logged in, returning to the login scene.");
            ReturnToLoginAsync().Forget();
        }

        /// <summary>回登录场景并看结果：失败时报错、给玩家重试/退出的兜底。</summary>
        static async UniTaskVoid ReturnToLoginAsync()
        {
            if (await GameFlow.ReturnToLoginAsync()) return;
            Debug.LogError("[GameFlow] Back to Main: returning to the login scene failed twice.");
            GameFlow.ShowLoginFailureAsync().Forget();
        }
    }
}
