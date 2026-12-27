using System;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Core.Events;
using JunoFramework.Game.Contracts;
using JunoFramework.Game.Hot;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Localization;
using JunoFramework.Game.Login;
using JunoFramework.Generated;
using static JunoFramework.Game.Async.Delay;

namespace JunoFramework.Game.Net
{
    /// <summary>
    /// 连接出问题时给玩家的反应：断线时挡住操作，重连不上让玩家选重试或回到登录，被踢时回到登录。
    /// 从游戏层挪进框架，只拷框架时断线也有提示、被踢也回登录。
    /// 启动时自动装上，整个应用期间订阅连接的全局事件；只在登录了（PlayerSession.IsActive）时管，
    /// 登录之前的连接问题由登录界面自己报（登录失败的原因）。
    /// 它弹的界面都放在系统栈（OpenSystemAsync / SystemConfirmAsync），游戏界面的开关、切场景不影响它们，返回键先给它们。
    /// - 断线、正在重连超过 SystemSettings.ReconnectOverlayDelaySeconds（默认 1 秒）还没连上：打开"正在重新连接…"（UI/ReconnectOverlay，挡住操作）；
    ///   连上或连接结束时关掉。
    /// - 重连一直不成功、放弃了（ConnectionEndedEvent GaveUp）：确认框"连接中断"：重试（接着连，会话和没回来的请求都还在）/ 回到登录（GameFlow.ReturnToLoginAsync）。
    ///   返回键、确认框被关掉都当"回到登录"。
    /// - 被踢、会话过期：确认框说明原因（只有一个"回到登录"按钮），然后回到登录场景。服务器还没更新到这个客户端的协议版本时也按"被踢、原因维护"来。
    /// - 要更新（协议版本比服务器旧）：AppUpdateProvider.Current.ShowNeedUpdateAsync（弹框去更新，协议不走热更），然后回到登录场景。
    /// - 自己关的（ClosedByClient）不管。日志打 [Net]。
    /// </summary>
    public static class ConnectionWatcher
    {
        static int _overlayVersion;
        static bool _asking;

        /// <summary>到现在为止打开过几次重连提示、弹过几次确认框（测试用）。</summary>
        public static int OverlayShownCount { get; private set; }

        public static int DialogShownCount { get; private set; }

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            var bus = EventBus.Global;
            bus.Subscribe<ConnectionStateChangedEvent>(OnStateChanged);
            bus.Subscribe<ConnectionEndedEvent>(OnEnded);
        }

        [GameInit(GameInitStage.Reset)]
        static void ResetOnLoad()
        {
            _overlayVersion = 0;
            _asking = false;
            OverlayShownCount = 0;
            DialogShownCount = 0;
        }

        /// <summary>重连提示现在开着没有。</summary>
        public static bool IsOverlayOpen => Services.IsReady && Services.Ui.IsOpen(AssetKeys.UI_ReconnectOverlay);

        static void OnStateChanged(ConnectionStateChangedEvent e)
        {
            if (e.State == ConnectionState.Reconnecting)
            {
                if (PlayerSession.IsActive) ShowOverlayLaterAsync(++_overlayVersion).Forget();
                return;
            }
            _overlayVersion++;
            CloseOverlay();
        }

        static async UniTaskVoid ShowOverlayLaterAsync(int version)
        {
            await DelayOrNextFrame(SystemSettings.Current.ReconnectOverlayDelaySeconds);
            if (!await WaitForSceneSwitchAsync()) return;
            if (version != _overlayVersion || !Services.IsReady || !(GameServices.Net is GameConnection connection) ||
                connection.State != ConnectionState.Reconnecting || !PlayerSession.IsActive) return;
            GameLog.Info("[Net] Still reconnecting; showing the reconnect overlay.");
            OverlayShownCount++;
            await Services.Ui.OpenSystemAsync(AssetKeys.UI_ReconnectOverlay);
            if (version != _overlayVersion) CloseOverlay(); // 打开的过程中已经连上了
        }

        static void CloseOverlay()
        {
            if (!Services.IsReady) return;
            var panel = Services.Ui.Find(AssetKeys.UI_ReconnectOverlay);
            if (panel != null) Services.Ui.Close(panel);
        }

        static void OnEnded(ConnectionEndedEvent e)
        {
            _overlayVersion++;
            CloseOverlay();
            if (!PlayerSession.IsActive || !Services.IsReady || _asking) return;
            switch (e.Reason)
            {
                case ConnectionEndReason.GaveUp:
                    AskRetryAsync().Forget();
                    break;
                case ConnectionEndReason.Kicked:
                    TellAndReturnAsync(GameText.Get(e.KickReason == ConnectionKickReason.LoggedInElsewhere ? NetTexts.LoggedInElsewhere
                        : e.KickReason == ConnectionKickReason.ServerMaintenance ? NetTexts.Maintenance : NetTexts.Kicked), e).Forget();
                    break;
                case ConnectionEndReason.NeedUpdate:
                    NeedUpdateAndReturnAsync(e).Forget();
                    break;
                case ConnectionEndReason.SessionExpired:
                    TellAndReturnAsync(GameText.Get(NetTexts.SessionExpired), e).Forget();
                    break;
            }
        }

        /// <summary>
        /// 切场景途中先等切完：系统栈不随切场景关，但 Loading 盖着时系统栈看不见、点不到，玩家要在切完以后才看得到提示。
        /// 切的是回登录（会话已经结束）就不用再管了，返回 false。
        /// </summary>
        static async UniTask<bool> WaitForSceneSwitchAsync()
        {
            if (Services.IsReady && Services.Scenes.IsLoading) await UniTask.WaitWhile(() => Services.Scenes.IsLoading);
            return Services.IsReady && PlayerSession.IsActive;
        }

        static async UniTaskVoid AskRetryAsync()
        {
            _asking = true;
            bool retry;
            try
            {
                if (!await WaitForSceneSwitchAsync()) return;
                DialogShownCount++;
                retry = await Services.Ui.SystemConfirmAsync(GameText.Get(NetTexts.LostTitle), GameText.Get(NetTexts.LostMessage),
                    GameText.Get(NetTexts.Retry), GameText.Get(NetTexts.BackToLogin));
            }
            finally
            {
                _asking = false;
            }
            if (retry && GameServices.Net is GameConnection connection && connection.HasSession)
            {
                GameLog.Info("[Net] The player chose to retry connecting.");
                connection.Connect();
                return;
            }
            GameLog.Info("[Net] Returning to the login scene after the connection was lost.");
            await ReturnToLoginAsync("after the connection was lost");
        }

        static async UniTaskVoid NeedUpdateAndReturnAsync(ConnectionEndedEvent e)
        {
            _asking = true;
            try
            {
                if (!await WaitForSceneSwitchAsync()) return;
                DialogShownCount++;
                await AppUpdateProvider.Current.ShowNeedUpdateAsync();
            }
            finally
            {
                _asking = false;
            }
            GameLog.Info($"[Net] Returning to the login scene ({e}).");
            await ReturnToLoginAsync("after the update notice");
        }

        static async UniTaskVoid TellAndReturnAsync(string message, ConnectionEndedEvent e)
        {
            _asking = true;
            try
            {
                if (!await WaitForSceneSwitchAsync()) return;
                DialogShownCount++;
                await Services.Ui.SystemConfirmAsync(GameText.Get(NetTexts.EndedTitle), message, GameText.Get(NetTexts.BackToLogin), "");
            }
            finally
            {
                _asking = false;
            }
            GameLog.Info($"[Net] Returning to the login scene ({e}).");
            await ReturnToLoginAsync($"({e})");
        }

        /// <summary>回登录并看结果；失败两次时显示重试/退出的兜底（不再 .Forget 掉结果）。</summary>
        static async UniTask ReturnToLoginAsync(string what)
        {
            if (await GameFlow.ReturnToLoginAsync()) return;
            GameLog.Error($"[Net] Returning to the login scene {what} failed twice.");
            GameFlow.ShowLoginFailureAsync().Forget();
        }
    }
}
