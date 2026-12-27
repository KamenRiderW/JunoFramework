namespace JunoFramework.Tests
{
    /// <summary>
    /// 可选 Net 测试程序集的 provider：绑定 <see cref="NetSmokeTest"/> 的真实类型，并登记登录 SDK 的测试钩子。
    /// 钩子把真 SDK 换成假 SDK（3b-B）；这个程序集只在 game-net + full profile 的 Editor/开发包里编译，
    /// offline 等构建没有它，框架 provider 的占位项按能力 SKIP。
    /// </summary>
    [TestSuiteProvider]
    public static class NetTestSuites
    {
        public static void Register()
        {
            TestSuiteRegistry.AddOptionalSuiteTest("[NetSmokeTest]", typeof(NetSmokeTest));
            TestEnvironmentLoginSdks.Register(new NetTestEnvironmentHook());
        }
    }
}
