using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;

namespace JunoFramework.Game.Ads
{
    /// <summary>
    /// 没有广告模块 / 没有广告 SDK 时的广告服务：要广告一律回不可用。不可用就是 NotAvailable。
    /// 它是 <see cref="AdsProvider"/> 的默认值（game-ads 模块关闭、或模块里原生 SDK 不可用时都用它），
    /// 现在 Editor、Windows、WebGL 和广告 SDK 还没做的 iOS 走这里。
    /// </summary>
    public sealed class NoAdService : IAdService
    {
        public static readonly NoAdService Instance = new NoAdService();

        NoAdService()
        {
        }

        public bool IsAvailable => false;
        public string Name => "No ads";

        public UniTask<AdShowResult> ShowRewardedAsync(string placement, CancellationToken ct) => NotAvailable("rewarded", placement);

        public UniTask<AdShowResult> ShowInterstitialAsync(string placement, CancellationToken ct) => NotAvailable("interstitial", placement);

        static UniTask<AdShowResult> NotAvailable(string kind, string placement)
        {
            GameLog.Info($"[Ads] No ads on this platform ({kind} ad '{placement}').");
            return UniTask.FromResult(AdShowResult.NotAvailable);
        }
    }
}
