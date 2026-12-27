using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Game;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Localization;
using JunoFramework.Gameplay.DailyReward.Service;
using JunoFramework.Gameplay.Service;
using JunoFramework.Generated;

namespace JunoFramework.Gameplay.DailyReward
{
    /// <summary>
    /// 登录后第一次进主界面、今天还能领时，自动弹一次签到窗口。
    /// 设计文档 ★。主场景入口（MainEntry）在"全部下载"的询问之后调 TryAutoOpen。
    /// 这次登录第一次进主界面、今天还能领、没开着别的窗口、也没有正在打开的才弹；"要不要弹"调一次就用掉（当时开着别的窗口，这一次就不弹了；
    /// 从玩法回主界面不再弹）。冒烟测试运行器跑测试时把 AutoOpenEnabled 关掉（进主界面就弹一个窗口会挡住测试，比如 Sdk 组在主界面按返回键），跑完还原。
    /// 现在只有签到一个"进主界面后要弹的窗口"，等第二个出现再做成通用的排队。仅限主线程。
    /// </summary>
    public static class DailyRewardPopup
    {
        /// <summary>自动弹开着（默认）；关着时"要不要弹"照样用掉，只是不弹。</summary>
        public static bool AutoOpenEnabled { get; set; } = true;

        /// <summary>该弹就弹（不等它打开完）；弹了返回 true。service：问哪个签到服务要不要弹（null = GameplayServices.DailyReward；测试传自己建的）。</summary>
        public static bool TryAutoOpen(CancellationToken ct, IDailyRewardService service = null)
        {
            if (ct.IsCancellationRequested || !Services.IsReady || !GameplayServices.IsReady) return false;
            if (!(service ?? GameplayServices.DailyReward).TakeAutoOffer()) return false;
            if (!AutoOpenEnabled)
            {
                GameLog.Info("[DailyReward] Today's reward can be claimed, but opening the window after login is turned off (smoke tests).");
                return false;
            }
            var ui = Services.Ui;
            if (ui.WindowCount > 0 || ui.IsOpeningWindow)
            {
                GameLog.Info("[DailyReward] Today's reward can be claimed, but another window is open; not opening the daily reward window this time.");
                return false;
            }
            GameLog.Info("[DailyReward] Opening the daily reward window after login (today's reward can be claimed).");
            ui.OpenAsync(AssetKeys.UI_DailyRewardWindow, default(TextKey), ct).Forget(); // 空的 key：窗口显示默认标题
            return true;
        }

        [GameInit(GameInitStage.Reset)]
        static void ResetOnLoad() => AutoOpenEnabled = true;
    }
}
