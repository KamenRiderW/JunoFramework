using UnityEditor;
using UnityEditor.SceneManagement;

namespace JunoFramework.EditorTools
{
    /// <summary>
    /// Play 时从 Boot 场景开始：开着时不管打开的是哪个场景，按 Play 都从 Boot 场景启动。
    /// 这样 Services 一定先就绪。
    /// 菜单 JunoFramework/测包/Play 时从 Boot 场景开始（JunoFrameworkTools.MenuPlayFromBoot）切换，默认开启。菜单在这里定义（要显示勾选），
    /// 工具面板里的开关也调 Toggle。
    /// </summary>
    public static class PlayFromBoot
    {
        const string MenuPath = JunoFrameworkTools.MenuPlayFromBoot;
        const string PrefKey = "JunoFramework.PlayFromBoot";
        const string BootScenePath = AssetConventions.BootScenePath;

        public static bool Enabled => EditorPrefs.GetBool(PrefKey, true);

        [InitializeOnLoadMethod]
        static void Apply()
        {
            var bootScene = Enabled ? AssetDatabase.LoadAssetAtPath<SceneAsset>(BootScenePath) : null;
            EditorSceneManager.playModeStartScene = bootScene;
        }

        [MenuItem(MenuPath, false, 320)]
        public static void Toggle()
        {
            EditorPrefs.SetBool(PrefKey, !Enabled);
            Apply();
        }

        [MenuItem(MenuPath, true, 320)]
        static bool ToggleValidate()
        {
            Menu.SetChecked(MenuPath, Enabled);
            return true;
        }
    }
}
