using System;

namespace JunoFramework.Game.HotUpdate
{
    /// <summary>[GameInit] 的两个时刻，按这个顺序：所有热更程序集的 Reset 都调完，再调所有的 Install。</summary>
    public enum GameInitStage
    {
        /// <summary>最先：清静态状态（相当于原来的 RuntimeInitializeLoadType.SubsystemRegistration）。</summary>
        Reset,

        /// <summary>然后：挂事件、登记开发者按钮、看命令行参数（相当于原来的 BeforeSceneLoad）。这时 Services 已经就绪，GameServices 还没有。</summary>
        Install,
    }

    /// <summary>
    /// [GameInit] 标记：标在热更代码的静态方法上，热更代码加载好、调入口之前框架先调它们，做启动初始化。
    /// 它在热更程序集里代替 [RuntimeInitializeOnLoadMethod]（见 docs/modules/assets-and-hot-update.md）：标在无参数的静态方法上，
    /// 由 CodeLoader 在加载完热更代码、调热更入口（IGameEntry）之前调，所有平台（Editor、Windows、IL2CPP）都在同一个时刻。
    /// 热更代码里不能用 [RuntimeInitializeOnLoadMethod]（真机上从资源里加载的程序集 Unity 不会去调它；代码规矩第 8 条拦），随包代码照旧用它、不用这个。
    /// 调用顺序：程序集按依赖（被引用的先），同一个程序集里按类型全名、方法名；抛出的异常打日志、接着调下一个。
    /// </summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class GameInitAttribute : Attribute
    {
        public GameInitAttribute(GameInitStage stage = GameInitStage.Install) => Stage = stage;

        public GameInitStage Stage { get; }
    }
}
