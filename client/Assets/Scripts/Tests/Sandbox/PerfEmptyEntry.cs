using JunoFramework.Dev.Hot;
using JunoFramework.Game;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 只有一台相机的空场景的场景入口：性能巡检在这里量框架一直在的那些东西本身占多少。
    /// 只有相机的测试场景（Assets/Scenes/Test/PerfEmpty.unity，key Test/PerfEmpty，Test 分组、只进开发包）：
    /// 性能巡检在这里量"框架常驻的东西本身占多少"（UI 系统、开发者界面、声音、输入、时间这些跨场景的，加上一台什么都不画的相机）。
    /// 什么都不做；返回键和开发者面板的 Back to Main 一样（登录了回主场景，没登录回登录场景）。
    /// </summary>
    public sealed class PerfEmptyEntry : SceneEntry
    {
        protected override bool OnBack()
        {
            GameplayDevActions.BackToMain();
            return true;
        }
    }
}
