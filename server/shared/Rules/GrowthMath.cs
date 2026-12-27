using System;

namespace JunoFramework.Shared
{
    /// <summary>
    /// 成长的升级算法：加经验，够了就升级，多出的带到下一级。
    /// 客户端、服务器是同一份源码，是这个游戏的样板（规则；挪到共用的规则里）。
    /// 数值从调用方传进来（客户端读 GameTables，服务器读服务器的表），这里不碰表格。
    /// </summary>
    public static class GrowthMath
    {
        /// <summary>
        /// 加经验：够了就升级，多出的经验带到下一级（加得多可以连升几级）；升到满级时多出的经验作废（满级的经验是 0）。返回升了几级。
        /// expToNext(等级) 给出从这一级升到下一级要的经验（满级时 0；表里没有的等级返回 0 或负数时当作升不上去，停在这一级）。
        /// </summary>
        public static int AddExp(ref int level, ref int exp, int amount, int maxLevel, Func<int, int> expToNext)
        {
            if (amount < 0) throw new ArgumentOutOfRangeException(nameof(amount));
            if (expToNext == null) throw new ArgumentNullException(nameof(expToNext));
            if (level >= maxLevel)
            {
                level = maxLevel;
                exp = 0;
                return 0;
            }
            int levels = 0;
            long total = (long)exp + amount;
            while (level < maxLevel)
            {
                int need = expToNext(level);
                if (need <= 0 || total < need) break;
                total -= need;
                level++;
                levels++;
            }
            exp = level >= maxLevel ? 0 : (int)Math.Min(total, int.MaxValue);
            return levels;
        }
    }
}
