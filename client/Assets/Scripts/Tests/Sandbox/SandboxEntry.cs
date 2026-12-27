using Cysharp.Threading.Tasks;
using JunoFramework.Dev;
using JunoFramework.Dev.Hot;
using JunoFramework.Game;
using JunoFramework.Game.Hot;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Generated;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 试验场景的场景入口：一个灰盒 3D 场景，示例玩法开工前在这里验证、测量输入、相机、画质和 3D 声音。
    /// 试验场景 Test/Sandbox：灰盒 3D 场景（地面、几根柱子、灯、斜着往下看的主相机），玩法前的底层准备（输入、相机、画质、
    /// 3D 声音）在这里验证、测量；Gameplay Code Benchmark 在这里放"敌人"。不是示例玩法、不做美术。开发者面板 "Sandbox" 进入，返回键回主场景（没登录时回登录场景）。
    /// 只在 Editor 和开发包里有（Test 分组、测试程序集）。
    /// </summary>
    public sealed class SandboxEntry : SceneEntry
    {
        public const string ActionLabel = "Sandbox";

        [Tooltip("地面中心（场地是以它为中心的正方形）。")]
        [SerializeField] Transform _arenaCenter;

        [Tooltip("场地半边长（米）：测量工具在这个范围里摆敌人、让玩家绕圈。")]
        [SerializeField] float _arenaHalfSize = 25f;

        [Tooltip("挡视线的东西所在的层（柱子、墙）：敌人的视线检测只查这些层。")]
        [SerializeField] LayerMask _obstacleLayers = 1;

        public Vector3 ArenaCenter => _arenaCenter != null ? _arenaCenter.position : Vector3.zero;
        public float ArenaHalfSize => _arenaHalfSize;
        public int ObstacleLayers => _obstacleLayers;

        [GameInit(GameInitStage.Install)]
        static void Install() =>
            DevOverlay.RegisterAction(DevGroups.TestsAndScenes, ActionLabel, "Enter the test scene Test/Sandbox.", () => GameFlow.EnterGameplayAsync(AssetKeys.Test_Sandbox).Forget());

        /// <summary>试验场景要触屏控件（不是 GameplayEntry，所以自己打开；切场景时 UI 系统关掉）。</summary>
        protected override void OnEnter() => Services.Ui.OpenControlsAsync(AssetKeys.UI_TouchControls, destroyCancellationToken).Forget();

        /// <summary>
        /// 返回键（没开窗口时）：和开发者面板的 "Back to Main" 一样（GameplayDevActions.BackToMain）：登录了回主场景，没登录（在登录场景里点 Sandbox 进来的）回登录场景。
        /// 安卓包上默认没有返回键（编译开关），用面板上的按钮。
        /// </summary>
        protected override bool OnBack()
        {
            GameplayDevActions.BackToMain();
            return true;
        }
    }
}
