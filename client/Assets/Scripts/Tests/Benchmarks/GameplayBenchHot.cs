namespace JunoFramework.Tests
{
    /// <summary>
    /// 玩法代码测量的热更那一份：和随包那份一字不差，集中驱动时一帧推进所有敌人。
    /// 测量工具是 Gameplay Code Benchmark，和随包的开发者程序集里 GameplayBenchAot.cs、GameplayBenchEnemyAot.cs 的代码除了类名一字不差，
    /// 在测试程序集（热更）里，IL2CPP 平台上是 HybridCLR 解释执行的。说明见那边。改了一边要改另一边。
    /// </summary>
    public static class GameplayBenchHot
    {
        /// <summary>集中驱动：一帧调一次，按顺序推进前 count 个敌人。</summary>
        public static void TickAll(GameplayBenchEnemyHot[] enemies, int count)
        {
            for (int i = 0; i < count; i++) enemies[i].Step();
        }
    }
}
