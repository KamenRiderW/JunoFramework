#if UNITY_EDITOR || DEVELOPMENT_BUILD
// 只给开发包的开发者面板用：正式包里没有这个接口。
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;

namespace JunoFramework.Dev
{
    /// <summary>开发者面板对话框的接口；由 JunoFramework.Dev 安装，模块经它弹面板对话框。</summary>
    public interface IDevActionDialog
    {
        /// <summary>显示面板对话框并返回被点击按钮的序号；行为与 DevOverlay.ShowPanelDialogAsync 相同。</summary>
        UniTask<int> ShowPanelDialogAsync(string title, string details, IReadOnlyList<string> buttons,
            CancellationToken ct = default);
    }
}
#endif
