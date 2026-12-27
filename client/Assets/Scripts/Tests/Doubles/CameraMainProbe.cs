using JunoFramework.Game;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.UI;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试 Loading 组用的探针：记下 Loading 画面还盖着时，场景里的脚本拿到的 Camera.main 是不是本场景的主相机。
    /// PreloadFlowTest 场景里放一个，记录 Start 和 Loading 显示期间的 Update 里 Camera.main 是不是本场景的主相机。
    /// 场景加载完、Loading 还在显示时，场景里的脚本已经在跑 Start / Update，常见写法 Camera.main 在这时也要能用。
    /// 记在静态字段里（场景销毁后实例就没了），LoadingSmokeTest 在切场景前 Reset、切完读。
    /// </summary>
    public class CameraMainProbe : MonoBehaviour
    {
        public static int Starts;
        public static int StartsWithSceneCamera;
        public static int LoadingUpdates;
        public static int LoadingUpdatesWithSceneCamera;

        // 不叫 Reset：那是 Unity 给 MonoBehaviour 的消息名（Inspector 里加组件、点 Reset 时调）。
        [GameInit(GameInitStage.Reset)]
        public static void ResetCounts()
        {
            Starts = StartsWithSceneCamera = LoadingUpdates = LoadingUpdatesWithSceneCamera = 0;
        }

        public static string Describe() =>
            $"Start {StartsWithSceneCamera}/{Starts}, Update while loading {LoadingUpdatesWithSceneCamera}/{LoadingUpdates}";

        void Start()
        {
            Starts++;
            if (SeesSceneCamera()) StartsWithSceneCamera++;
        }

        void Update()
        {
            var screen = LoadingScreen.Instance;
            if (screen == null || !screen.IsVisible) return;
            LoadingUpdates++;
            if (SeesSceneCamera()) LoadingUpdatesWithSceneCamera++;
        }

        bool SeesSceneCamera()
        {
            var main = Camera.main;
            return main != null && main == UiManager.FindMainCamera(gameObject.scene);
        }
    }
}
