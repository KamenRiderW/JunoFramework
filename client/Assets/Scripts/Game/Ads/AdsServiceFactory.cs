using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Game;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Native;

namespace JunoFramework.Game.Ads
{
    /// <summary>
    /// 广告模块启动时注册 AdsProvider 的工厂：有原生 SDK 就先初始化再用 NativeAdService，否则用 NoAdService。
    /// 热更程序集，所以用 [GameInit]（不用 [RuntimeInitializeOnLoadMethod]）。
    /// 初始化失败只打错误日志、开发者模式弹详情，照样返回服务：之后的广告调用会失败，不卡在启动上（和原来 GameEntry 里的处理一样）。
    /// </summary>
    public static class AdsServiceFactory
    {
        [GameInit(GameInitStage.Install)]
        static void Install() => AdsProvider.SetFactory(CreateAsync);

        static async UniTask<IAdService> CreateAsync(CancellationToken ct)
        {
            var native = NativeSdk.Ads;
            if (!native.IsAvailable) return NoAdService.Instance;
            string error = await native.InitAsync(ct);
            if (error != null)
            {
                GameLog.Error($"[Ads] {native.Name} failed to initialize ({error}); ads will fail.");
                await DevHooks.AskAsync($"{native.Name} failed to initialize", $"{error}\n\nads will fail.",
                    DevHooks.CloseButtons, 0, ct);
            }
            return new NativeAdService(native);
        }
    }
}
