#if UNITY_EDITOR || DEVELOPMENT_BUILD
// Editor 里所有模块都在（没有产品构建的模块宏）；game-ads 关闭的 Player 产品（例如 offline-windows development）
// 不编译这个文件：它在广告模块自己的程序集里。
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Dev;
using JunoFramework.Game;
using JunoFramework.Game.Hot;
using JunoFramework.Game.HotUpdate;

namespace JunoFramework.Game.Ads
{
    /// <summary>
    /// 开发者面板 Login &amp; SDK 组里广告的按钮：要一次激励广告、看结果；现在广告接口是桩，结果都是没有广告。
    /// （广告只预留了接口）。C-lite：动作登记在 Contracts 的 DevActionRegistry 上，
    /// 对话框由 Dev 安装的 IDevActionDialog 提供（不引用 JunoFramework.Dev 程序集）。"Ads: Show rewarded (stub)" 经
    /// GameServices.Ads 要一次激励广告，结果打日志、弹对话框。安卓上走原生桥到 Java 的桩（回 NotAvailable），别的平台是"没有广告"。
    /// 模块是热更程序集，所以用 [GameInit] 登记（不用 [RuntimeInitializeOnLoadMethod]）。
    /// </summary>
    public static class AdsDevActions
    {
        public const string RewardedAction = "Ads: Show rewarded (stub)";
        public const string Placement = "dev_test";

        [GameInit(GameInitStage.Install)]
        static void Install() =>
            DevActionRegistry.RegisterAction(DevGroups.LoginAndSdk, RewardedAction,
                "Request a rewarded ad (the stub has none).", onClick: null, dialog: ShowAsync);

        static async UniTask ShowAsync(IDevActionDialog dialog)
        {
            if (!GameServices.HasAds)
            {
                GameLog.Info("[Ads] Cannot show an ad: this run has no ads service.");
                return;
            }
            var ads = GameServices.Ads;
            var result = await ads.ShowRewardedAsync(Placement, CancellationToken.None);
            string text = $"{ads.Name} (available: {ads.IsAvailable})\nrewarded ad '{Placement}' → {result}";
            GameLog.Info($"[Ads] {text}");
            await dialog.ShowPanelDialogAsync(RewardedAction, text, DevHooks.CloseButtons);
        }
    }
}
#endif
