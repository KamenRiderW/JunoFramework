using System.Threading;
using Cysharp.Threading.Tasks;

namespace JunoFramework.Game.Ads
{
    public enum AdShowResult
    {
        /// <summary>激励广告看完了：可以发奖励（接真广告时奖励要服务器校验，见 docs/platforms.md）。</summary>
        Rewarded,

        /// <summary>广告关掉了（激励广告没看完；插屏广告看完关掉也是它）。</summary>
        Closed,

        /// <summary>广告还没加载好，过一会儿再试。</summary>
        NotReady,

        /// <summary>这个平台、这个包没有广告（现在都是这样：只预留了接口）。</summary>
        NotAvailable,

        Failed,
    }

    /// <summary>
    /// 广告服务的接口：看广告领奖励这类业务代码只认它，现在只预留了接口、没接真的广告。
    /// 契约放在 Contracts（随包），实现在可选模块 game-ads（JunoFramework.Game.Ads）：
    /// 有原生 SDK 的平台是 NativeAdService（经原生桥到广告 SDK，现在安卓那边是桩，一律 NotAvailable），
    /// 否则是 Contracts 里的 NoAdService。模块启动时注册 AdsProvider 工厂，游戏入口经它创建；业务代码通过 GameServices.Ads 取。
    /// 弹广告不限时；取消、失败都不抛异常（ct 取消时抛 OperationCanceledException）。仅限主线程。
    /// </summary>
    public interface IAdService
    {
        /// <summary>有没有广告能力（没有时界面可以不显示看广告的按钮）。有能力也可能暂时没广告（NotReady / NotAvailable）。</summary>
        bool IsAvailable { get; }

        string Name { get; }

        /// <summary>激励广告。placement 是广告位的名字（以后的广告配置里登记）。</summary>
        UniTask<AdShowResult> ShowRewardedAsync(string placement, CancellationToken ct);

        /// <summary>插屏广告。</summary>
        UniTask<AdShowResult> ShowInterstitialAsync(string placement, CancellationToken ct);
    }
}
