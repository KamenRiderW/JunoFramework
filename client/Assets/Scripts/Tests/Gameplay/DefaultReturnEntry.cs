using JunoFramework.Gameplay.PlayScene;

namespace JunoFramework.Tests
{
    /// <summary>同一个测试里的对照：不覆盖 ReturnAsync，验证基类默认走 SceneFlow.ReturnToMainAsync。</summary>
    public sealed class DefaultReturnEntry : GameplayEntry
    {
        protected override void OnGameplayStart()
        {
        }
    }
}
