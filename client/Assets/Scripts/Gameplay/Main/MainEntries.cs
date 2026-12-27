using System;
using System.Collections.Generic;
using JunoFramework.Core.Assets;
using JunoFramework.Game.Localization;
using UnityEngine;

namespace JunoFramework.Gameplay.Main
{
    /// <summary>
    /// 主界面入口的配置：主界面上有哪些按钮、点了打开什么，加减按钮不用改代码。
    /// 通用主场景的入口配置（key Config/MainEntries，在 Preload_Main 里）。加入口改这里，不用改主场景的代码。
    /// 成长入口用到的界面预制体也要放进 Preload_Main：进主场景时一起下载，打开界面时不会再临时下载。
    /// 玩法场景的资源由它自己场景文件上的 Preload_ label 管，进那个场景时下载。
    /// </summary>
    [CreateAssetMenu(fileName = "MainEntries", menuName = "JunoFramework/Main Entries")]
    public sealed class MainEntries : ScriptableObject
    {
        [Serializable]
        public sealed class GrowthEntry
        {
            [Tooltip("按钮文字（文本表的 key）；也是打开界面时的参数（界面的标题）")]
            public TextKey Title;

            [Tooltip("界面预制体的 key（UI/...）；预制体根节点上要有 UiPanel 组件（进窗口栈），打开时的参数是 Title（TextKey）。出包前查 key 存在、界面收 TextKey 的参数")]
            [AddressableKey(PanelArgs = typeof(TextKey))] public string PanelKey;
        }

        [Serializable]
        public sealed class GameplayEntry
        {
            [Tooltip("按钮文字（文本表的 key）")]
            public TextKey Title;

            [Tooltip("场景的 key（Addressables 里场景文件的 address，例如 Scene/Forest）。出包前查 key 存在")]
            [AddressableKey] public string SceneKey;

            [Tooltip("只在 Editor 和开发包里显示，例如用测试场景占位的入口")]
            public bool DevOnly;
        }

        [Tooltip("成长入口：点击后用 UI 系统打开界面")]
        public List<GrowthEntry> Growth = new List<GrowthEntry>();

        [Tooltip("玩法入口：点击后切到玩法场景")]
        public List<GameplayEntry> Gameplay = new List<GameplayEntry>();

        /// <summary>当前构建能用的玩法入口。includeDevOnly 传 DevBuild.Enabled：正式包里去掉 DevOnly 的。</summary>
        public List<GameplayEntry> GetGameplay(bool includeDevOnly) => Gameplay.FindAll(e => includeDevOnly || !e.DevOnly);
    }
}
