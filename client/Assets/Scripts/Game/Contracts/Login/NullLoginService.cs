namespace JunoFramework.Game.Login
{
    /// <summary>
    /// 没有 Login 模块 / 模块关闭时的登录服务：登录一律回 false（不发起）。
    /// 它是 <see cref="LoginProvider"/> 的默认值（game-login 模块关闭的产品都用它），和广告的 NoAdService 对称。
    /// </summary>
    public sealed class NullLoginService : ILoginService
    {
        public static readonly NullLoginService Instance = new NullLoginService();

        NullLoginService()
        {
        }

        public bool IsLoggingIn => false;

        public bool Login(string account, string password) => false;

        public bool LoginWithSdk(SdkCredential credential) => false;
    }
}
