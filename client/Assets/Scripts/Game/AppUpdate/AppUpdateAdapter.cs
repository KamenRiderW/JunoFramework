using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;
using JunoFramework.Game.Contracts;
using UnityEngine;

namespace JunoFramework.Game
{
    /// <summary>
    /// 把强更模块接到契约上：消费者通过 AppUpdateProvider.Current 用 IAppUpdate，实现还是下面的静态 AppUpdate。
    /// 模块在启动时（BeforeSceneLoad）注册；SubsystemRegistration 时 AppUpdateProvider 自己回到 NullAppUpdate。
    /// </summary>
    sealed class AppUpdateAdapter : IAppUpdate
    {
        public static readonly AppUpdateAdapter Instance = new AppUpdateAdapter();

        AppUpdateAdapter()
        {
        }

        public AppUpdateStatus Status => AppUpdate.Status;

        public string RequiredMessage => AppUpdate.RequiredMessage;

        public UniTask<AppUpdateStatus> CheckAsync(IAssetManager assets, CancellationToken ct) => AppUpdate.CheckAsync(assets, ct);

        public AppUpdateStatus CheckVerified(byte[] utf8, string source) => AppUpdate.CheckVerified(utf8, source);

        public void MarkUnavailable(string reason) => AppUpdate.MarkUnavailable(reason);

        public UniTask PromptAsync(IAppUpdatePrompt prompt, CancellationToken ct) => AppUpdate.PromptAsync(prompt, ct);

        public UniTask<bool> ShowNeedUpdateAsync(CancellationToken ct = default) => AppUpdate.ShowNeedUpdateAsync(ct);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Register() => AppUpdateProvider.Set(Instance);
    }
}
