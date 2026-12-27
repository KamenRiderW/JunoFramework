using UnityEngine;

namespace JunoFramework.Game.Contracts
{
    /// <summary>
    /// 强更检查的唯一入口：强更模块在启动时（BeforeSceneLoad）注册实现，消费者只读 <see cref="Current"/>。
    /// 没有模块时是 <see cref="NullAppUpdate"/>；每次进 Play 在 SubsystemRegistration 重置。
    /// </summary>
    public static class AppUpdateProvider
    {
        public static IAppUpdate Current { get; private set; } = NullAppUpdate.Instance;

        /// <summary>强更模块注册自己；传 null 时回到 <see cref="NullAppUpdate"/>（测试用）。</summary>
        public static void Set(IAppUpdate update) => Current = update ?? NullAppUpdate.Instance;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetOnLoad() => Current = NullAppUpdate.Instance;
    }
}
