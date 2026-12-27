using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Game.Native;

namespace JunoFramework.Game.Ads
{
    /// <summary>原生广告 SDK 可用时的广告服务：经原生桥调广告 SDK，把结果翻译成业务认的几种。由 game-ads 模块的 AdsServiceFactory 创建。</summary>
    public sealed class NativeAdService : IAdService
    {
        readonly INativeAds _native;

        public NativeAdService(INativeAds native)
        {
            _native = native;
        }

        public bool IsAvailable => _native.IsAvailable;
        public string Name => _native.Name;

        public async UniTask<AdShowResult> ShowRewardedAsync(string placement, CancellationToken ct) =>
            Log("rewarded", placement, Map(await _native.ShowRewardedAsync(placement, ct)));

        public async UniTask<AdShowResult> ShowInterstitialAsync(string placement, CancellationToken ct) =>
            Log("interstitial", placement, Map(await _native.ShowInterstitialAsync(placement, ct)));

        AdShowResult Log(string kind, string placement, AdShowResult result)
        {
            GameLog.Info($"[Ads] {Name}: {kind} ad '{placement}' → {result}.");
            return result;
        }

        static AdShowResult Map(NativeAdResult result)
        {
            switch (result)
            {
                case NativeAdResult.Rewarded: return AdShowResult.Rewarded;
                case NativeAdResult.Closed: return AdShowResult.Closed;
                case NativeAdResult.NotReady: return AdShowResult.NotReady;
                case NativeAdResult.NotAvailable: return AdShowResult.NotAvailable;
                default: return AdShowResult.Failed;
            }
        }
    }
}
