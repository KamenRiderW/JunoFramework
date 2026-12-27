using JunoFramework.Core.Diagnostics;
using JunoFramework.Core.Events;
using JunoFramework.Game.HotUpdate;

namespace JunoFramework.Game.Hot
{
    /// <summary>
    /// 全局提示处理：所有飘字都经它显示在屏幕正中，盖在 Loading 上面。
    /// 通用部分从游戏层挪进框架。飘字放在 UI 系统的提示层。
    /// - 启动时自动装上（第一个场景加载前），整个应用期间订阅 NoticeEvent（任何代码、任何线程请求的提示）→ 原样显示，不依赖哪个窗口开着。
    /// - 业务自己的提示也调 Show：界面的即时反馈（例如点灰色按钮的 "Not enough gold."），游戏层订阅自己的事件再调它
    ///   （成长的升级、买经验包被拒在 JunoFramework.Gameplay.Growth.GrowthNotices）。界面、业务代码不要直接调 Services.Ui.ShowToast。
    /// - 多条同时到达时的显示规则在 Toast（叠放、最多 3 条、同样的文字只留一条在最新位置）。
    /// 每条打一条 [Notice] 普通日志。UI 系统还没就绪（Boot 完成之前）时只打日志、不显示。仅限主线程（别的线程发 NoticeEvent）。
    /// </summary>
    public static class NoticeCenter
    {
        /// <summary>到现在为止显示过几条（测试用）。</summary>
        public static int ShownCount { get; private set; }

        /// <summary>最近一条的文字（测试用）。</summary>
        public static string LastText { get; private set; }

        [GameInit(GameInitStage.Install)]
        static void Install()
        {
            // EventBus.Global 在 SubsystemRegistration 时换新（比这里早），这里订阅的是这一次运行的；订阅一直有效，不用注销。
            EventBus.Global.Subscribe<NoticeEvent>(OnNotice);
        }

        [GameInit(GameInitStage.Reset)]
        static void ResetOnLoad()
        {
            ShownCount = 0;
            LastText = null;
        }

        /// <summary>显示一条提示（屏幕正中，seconds 秒后淡出；0 用默认时长）。空文字不显示。</summary>
        public static void Show(string text, float seconds = 0f)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (!Services.IsReady)
            {
                GameLog.Info($"[Notice] Not shown (the UI system is not ready yet): {text}");
                return;
            }
            ShownCount++;
            LastText = text;
            GameLog.Info($"[Notice] {text}");
            Services.Ui.ShowToast(text, seconds);
        }

        static void OnNotice(NoticeEvent e) => Show(e.Text, e.Seconds);
    }
}
