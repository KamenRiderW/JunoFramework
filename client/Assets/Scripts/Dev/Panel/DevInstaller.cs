using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using JunoFramework.Game;
using UnityEngine;

namespace JunoFramework.Dev
{
    /// <summary>
    /// 启动时把开发者功能挂到口子 DevHooks 上：业务代码只经它调开发者功能，开发者模式开关的变化也经它转过去。
    /// 每次进入 Play / 启动 App 时把实现挂到 DevHooks 上（业务代码只认 DevHooks），
    /// 开发者模式的变化转给业务代码。开发者界面本身仍由 Bootstrap 最先创建（DevHooks.EnsureUi），时机和以前一样。
    /// 也把面板对话框装到 Contracts 的 DevActionRegistry 上，模块的动作不用引用这个程序集就能弹面板对话框。
    /// 整个程序集只在 Editor 和开发包里编译，正式包里没有这些。
    /// </summary>
    static class DevInstaller
    {
        static readonly IDevActionDialog Dialog = new OverlayDialog();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Install()
        {
            DevActionRegistry.InstallDialog(Dialog);
            DevHooks.Install(DevOverlay.ShowDialogAsync, () => DevMode.Enabled, () => DevOverlay.IsCoveringScreen, () => DevOverlay.EnsureCreated());
            DevMode.Changed += DevHooks.RaiseEnabledChanged;
        }

        /// <summary>把 Contracts 的 IDevActionDialog 转给 DevOverlay.ShowPanelDialogAsync（行为完全一样）。</summary>
        sealed class OverlayDialog : IDevActionDialog
        {
            public UniTask<int> ShowPanelDialogAsync(string title, string details, IReadOnlyList<string> buttons,
                CancellationToken ct = default) =>
                DevOverlay.ShowPanelDialogAsync(title, details, buttons, ct);
        }
    }
}
