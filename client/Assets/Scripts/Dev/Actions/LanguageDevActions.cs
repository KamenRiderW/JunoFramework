using System.Linq;
using Cysharp.Threading.Tasks;
using JunoFramework.Game;
using JunoFramework.Game.Localization;
using UnityEngine;

namespace JunoFramework.Dev
{
    /// <summary>
    /// 开发者面板 Status 组里语言的按钮：看当前语言和文字从哪来，每种语言一个按钮，点了马上切过去、不存。
    /// "Language" 显示 GameText.Describe()（当前语言、存档里玩家选的、文字的来源和条数、找不到的 key），
    /// 下面每种上线的语言一个按钮，点了切过去（不存档：开发者设置不持久化；玩家选的语言以后在设置界面里改，会存档）。
    /// </summary>
    public static class LanguageDevActions
    {
        public const string LanguageAction = "Language";

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Install() => DevOverlay.RegisterAction(DevGroups.Status, LanguageAction, "Current language; switch language (not saved).", () => ShowAsync().Forget());

        static async UniTaskVoid ShowAsync()
        {
            var languages = GameText.Languages.ToArray();
            var buttons = languages.Concat(DevHooks.CloseButtons).ToArray();
            int choice = await DevOverlay.ShowPanelDialogAsync(LanguageAction, GameText.Describe(), buttons);
            if (choice >= 0 && choice < languages.Length) GameText.SetLanguage(languages[choice], false);
        }
    }
}
