using Cysharp.Threading.Tasks;
using JunoFramework.Game;
using JunoFramework.Game.UI;
using UnityEngine;

namespace JunoFramework.Dev
{
    /// <summary>
    /// 开发者面板 Status 组里界面系统的按钮：看开着哪些窗口、谁在最上面、按返回键会关哪个。
    ///
    /// - "UI"：显示 UiManager.Describe()（窗口栈、系统栈从下到上，不进栈的层，正在打开的，过渡挡板，返回键会落到哪）。
    /// </summary>
    public static class UiDevActions
    {
        public const string UiAction = "UI";

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Install() => DevOverlay.RegisterAction(DevGroups.Status, UiAction, "Window and system stacks, layers, what Back closes.", Show);

        static void Show()
        {
            string text = UiManager.Instance != null ? UiManager.Instance.Describe() : "The UI system is not created yet.";
            DevOverlay.ShowPanelDialogAsync(UiAction, text, DevHooks.CloseButtons).Forget();
        }
    }
}
