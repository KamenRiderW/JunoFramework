namespace JunoFramework.Dev
{
    /// <summary>
    /// 测量工具 Gameplay Code Benchmark 随包的那份代码：一帧推进一批"敌人"，和热更的那份比玩法代码的快慢。
    /// （玩法代码放热更还是随包，先量再定）。Gameplay Code Benchmark 的随包那一份（本文件和 GameplayBenchEnemyAot.cs）：和测试程序集（热更）里
    /// GameplayBenchHot.cs、GameplayBenchEnemyHot.cs 的代码除了类名一字不差（改了一边要改另一边），放在随包的开发者程序集里，IL2CPP 平台上是编译成机器码的，用来和解释执行的热更代码比速度。
    /// 工作量照 3D Game Kit 的敌人每帧做的事：状态机（待机、追、攻击、回家）、算离玩家多远、一次射线检测看不看得见、改位置和朝向、给 Animator 设两个参数。
    /// 两种驱动方式都量：集中一个循环（TickAll，这时敌人的组件是关着的），每个敌人自己的 Update（组件开着）。测量工具是测试程序集里的 GameplayCodeBenchmark。
    /// </summary>
    public static class GameplayBenchAot
    {
        /// <summary>集中驱动：一帧调一次，按顺序推进前 count 个敌人。</summary>
        public static void TickAll(GameplayBenchEnemyAot[] enemies, int count)
        {
            for (int i = 0; i < count; i++) enemies[i].Step();
        }
    }
}
