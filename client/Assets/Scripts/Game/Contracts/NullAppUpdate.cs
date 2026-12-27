using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Core.Assets;

namespace JunoFramework.Game.Contracts
{
    /// <summary>
    /// 没有强更模块时的实现：不检查、不提示、不弹框，Bootstrap 和登录/断线流程照常往下走。
    /// 它是 <see cref="AppUpdateProvider"/> 的默认值。
    /// </summary>
    public sealed class NullAppUpdate : IAppUpdate
    {
        public static readonly NullAppUpdate Instance = new NullAppUpdate();

        NullAppUpdate()
        {
        }

        public AppUpdateStatus Status => AppUpdateStatus.NotChecked;

        public string RequiredMessage => "";

        public UniTask<AppUpdateStatus> CheckAsync(IAssetManager assets, CancellationToken ct) =>
            UniTask.FromResult(AppUpdateStatus.NotChecked);

        public AppUpdateStatus CheckVerified(byte[] utf8, string source) => AppUpdateStatus.NotChecked;

        public void MarkUnavailable(string reason)
        {
        }

        public UniTask PromptAsync(IAppUpdatePrompt prompt, CancellationToken ct) => UniTask.CompletedTask;

        public UniTask<bool> ShowNeedUpdateAsync(CancellationToken ct = default) => UniTask.FromResult(false);
    }
}
