using JunoFramework.Game.Hot;
using JunoFramework.Game.Login;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 登录 SDK 的测试钩子实现：冒烟测试和性能巡检跑之前把真 SDK 换成假的，跑完换回来。
    /// 放在可选 Net 测试程序集里：只有 game-net + full profile 的 Editor/开发包编译它（3b-B）；
    /// 框架测试程序集因此不用认识 <see cref="ILoginSdk"/>/<see cref="FakeLoginSdk"/>。
    /// </summary>
    sealed class NetTestEnvironmentHook : ITestEnvironmentLoginSdk
    {
        public bool HasSdk => GameServices.HasLoginSdk;

        public bool IsFake => GameServices.HasLoginSdk && GameServices.LoginSdk is FakeLoginSdk;

        public string CurrentName => GameServices.HasLoginSdk ? GameServices.LoginSdk.Name : null;

        public object SwapToFake() =>
            GameServices.HasLoginSdk ? GameServices.DevReplaceLoginSdk(new FakeLoginSdk()) : null;

        public void Restore(object previous)
        {
            if (previous is ILoginSdk sdk && GameServices.HasLoginSdk) GameServices.DevReplaceLoginSdk(sdk);
        }
    }
}
