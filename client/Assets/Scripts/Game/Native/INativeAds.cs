using System.Threading;
using Cysharp.Threading.Tasks;

namespace JunoFramework.Game.Native
{
    public enum NativeAdResult
    {
        /// <summary>激励广告看完了，可以发奖励（真广告的奖励要服务器校验）。</summary>
        Rewarded,

        /// <summary>广告关掉了（激励广告没看完；插屏广告正常关掉也是它）。</summary>
        Closed,

        /// <summary>还没加载好。</summary>
        NotReady,

        /// <summary>这个平台、这个包没有广告。</summary>
        NotAvailable,

        Failed,
    }

    /// <summary>
    /// 原生广告 SDK 的接口：只预留了接口，安卓 Java 那边是桩，一律回不可用。
    /// 不可用就是 NotAvailable。见 docs/platforms.md。
    /// 真项目里广告 SDK 和渠道 SDK 是两家，所以和登录分开一个接口，共用 NativeBridge。热更代码通过 NativeSdk.Ads 拿到它，再包成 IAdService。
    /// 弹广告的调用不限时（玩家在看广告）。仅限主线程。
    /// </summary>
    public interface INativeAds
    {
        bool IsAvailable { get; }

        string Name { get; }

        /// <summary>初始化。成功返回 null，失败返回原因（给开发者看）。</summary>
        UniTask<string> InitAsync(CancellationToken ct);

        /// <summary>激励广告。placement 是广告位（以后的配置里的名字）。</summary>
        UniTask<NativeAdResult> ShowRewardedAsync(string placement, CancellationToken ct);

        /// <summary>插屏广告。</summary>
        UniTask<NativeAdResult> ShowInterstitialAsync(string placement, CancellationToken ct);
    }
}
