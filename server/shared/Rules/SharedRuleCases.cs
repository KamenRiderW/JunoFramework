using System;
using System.Collections.Generic;

namespace JunoFramework.Shared
{
    /// <summary>
    /// 共用规则的测试数据：客户端的冒烟测试和服务器的单元测试各跑一遍，两边都要过。
    /// 定的"同一组测试数据两边核对"。客户端的冒烟测试（Mono / IL2CPP）
    /// 和服务器的单元测试（.NET）各跑一遍 Run()，两边都要没有失败。加规则时把用例加在这里。
    /// </summary>
    public static class SharedRuleCases
    {
        /// <summary>(a, b, 取整, 应得)</summary>
        static readonly (long a, long b, Rounding rounding, long expected)[] Divisions =
        {
            (7, 2, Rounding.Floor, 3), (-7, 2, Rounding.Floor, -4), (7, -2, Rounding.Floor, -4), (-7, -2, Rounding.Floor, 3),
            (7, 2, Rounding.Ceiling, 4), (-7, 2, Rounding.Ceiling, -3), (7, -2, Rounding.Ceiling, -3), (-7, -2, Rounding.Ceiling, 4),
            (7, 2, Rounding.TowardZero, 3), (-7, 2, Rounding.TowardZero, -3),
            (5, 2, Rounding.HalfAwayFromZero, 3), (-5, 2, Rounding.HalfAwayFromZero, -3), (4, 3, Rounding.HalfAwayFromZero, 1),
            (5, 3, Rounding.HalfAwayFromZero, 2), (-5, 3, Rounding.HalfAwayFromZero, -2), (1, 3, Rounding.HalfAwayFromZero, 0),
            (6, 3, Rounding.Floor, 2), (-6, 3, Rounding.Ceiling, -2), (0, 5, Rounding.Floor, 0),
            (long.MaxValue, 2, Rounding.HalfAwayFromZero, 4611686018427387904), (long.MinValue, 2, Rounding.Floor, -4611686018427387904),
            // 除数是 long.MinValue（它的绝对值放不进 long）
            (1, long.MinValue, Rounding.HalfAwayFromZero, 0), (-4611686018427387904, long.MinValue, Rounding.HalfAwayFromZero, 1),
            (long.MinValue + 1, long.MinValue, Rounding.HalfAwayFromZero, 1), (1, long.MinValue, Rounding.Floor, -1), (long.MinValue, long.MinValue, Rounding.Floor, 1),
        };

        /// <summary>(数值, 万分比, 取整, 应得)：价格打折、奖励加成。</summary>
        static readonly (long value, long basisPoints, Rounding rounding, long expected)[] BasisPoints =
        {
            (999, 9000, Rounding.Floor, 899), (999, 9000, Rounding.Ceiling, 900), (999, 9000, Rounding.HalfAwayFromZero, 899),
            (995, 5000, Rounding.HalfAwayFromZero, 498), (-995, 5000, Rounding.HalfAwayFromZero, -498), (-995, 5000, Rounding.Floor, -498),
            (100, 15000, Rounding.Floor, 150), (1, 1, Rounding.Ceiling, 1), (1, 1, Rounding.Floor, 0),
        };

        /// <summary>升级的经验表：从 1 级起每一级升到下一级要 100 × 等级，满级 5。</summary>
        static int ExpToNext(int level) => level >= 1 && level < 5 ? 100 * level : 0;

        /// <summary>(等级, 经验, 加多少, 应得等级, 应得经验, 升了几级)</summary>
        static readonly (int level, int exp, int amount, int expectedLevel, int expectedExp, int expectedLevels)[] Exp =
        {
            (1, 0, 50, 1, 50, 0), (1, 50, 50, 2, 0, 1), (1, 0, 500, 3, 200, 2), (3, 0, 300, 4, 0, 1),
            (4, 399, 1, 5, 0, 1), (4, 0, 100000, 5, 0, 1), (5, 0, 100, 5, 0, 0), (9, 30, 10, 5, 0, 0), (1, 99, 0, 1, 99, 0),
        };

        /// <summary>(说明, 应抛的异常, 算式)</summary>
        static readonly (string name, Type expected, Func<long> action)[] Throwing =
        {
            ("MulDiv(long.MaxValue, 2, 3) overflow", typeof(OverflowException), () => IntMath.MulDiv(long.MaxValue, 2, 3, Rounding.Floor)),
            ("Divide(1, 0) by zero", typeof(DivideByZeroException), () => IntMath.Divide(1, 0, Rounding.Floor)),
            ("Divide(long.MinValue, -1) overflow", typeof(OverflowException), () => IntMath.Divide(long.MinValue, -1, Rounding.Floor)),
        };

        static readonly string[] ValidAccounts = { "a", "Player_01", "ABCxyz789", new string('x', AccountName.MaxLength) };
        static readonly string[] InvalidAccounts = { "", null, "a b", "玩家", "a:b", "a-b", new string('x', AccountName.MaxLength + 1) };

        /// <summary>跑所有用例，返回不对的（空 = 全对）。每条单独接异常：一条出错不影响别的，失败的说明写明是哪条、抛了什么。</summary>
        public static List<string> Run()
        {
            var failures = new List<string>();
            foreach (var (a, b, rounding, expected) in Divisions)
                Expect(failures, $"Divide({a}, {b}, {rounding})", expected, () => IntMath.Divide(a, b, rounding));
            foreach (var (value, bp, rounding, expected) in BasisPoints)
                Expect(failures, $"ApplyBasisPoints({value}, {bp}, {rounding})", expected, () => IntMath.ApplyBasisPoints(value, bp, rounding));
            foreach (var (name, expected, action) in Throwing)
            {
                try
                {
                    long got = action();
                    failures.Add($"{name}: returned {got}, expected {expected.Name}");
                }
                catch (Exception e) when (e.GetType() != expected)
                {
                    failures.Add($"{name}: threw {e.GetType().Name}, expected {expected.Name}");
                }
                catch (Exception)
                {
                    // 抛了应抛的
                }
            }
            foreach (var (level, exp, amount, expectedLevel, expectedExp, expectedLevels) in Exp)
            {
                string name = $"AddExp(Lv.{level} {exp} exp, +{amount})";
                try
                {
                    int l = level, e = exp;
                    int levels = GrowthMath.AddExp(ref l, ref e, amount, 5, ExpToNext);
                    if (l != expectedLevel || e != expectedExp || levels != expectedLevels)
                        failures.Add($"{name} = Lv.{l} {e} exp ({levels} level(s)), expected Lv.{expectedLevel} {expectedExp} exp ({expectedLevels})");
                }
                catch (Exception e)
                {
                    failures.Add($"{name}: threw {e.GetType().Name}: {e.Message}");
                }
            }
            foreach (string account in ValidAccounts) ExpectValid(failures, account, true);
            foreach (string account in InvalidAccounts) ExpectValid(failures, account, false);
            return failures;
        }

        /// <summary>用例总数（日志里报一下跑了多少）。</summary>
        public static int Count => Divisions.Length + BasisPoints.Length + Throwing.Length + Exp.Length + ValidAccounts.Length + InvalidAccounts.Length;

        static void Expect(List<string> failures, string name, long expected, Func<long> action)
        {
            try
            {
                long got = action();
                if (got != expected) failures.Add($"{name} = {got}, expected {expected}");
            }
            catch (Exception e)
            {
                failures.Add($"{name}: threw {e.GetType().Name}: {e.Message}");
            }
        }

        static void ExpectValid(List<string> failures, string account, bool expected)
        {
            string shown = account == null ? "null" : $"\"{account}\"";
            try
            {
                if (AccountName.IsValid(account) != expected) failures.Add($"AccountName.IsValid({shown}) should be {(expected ? "true" : "false")}");
            }
            catch (Exception e)
            {
                failures.Add($"AccountName.IsValid({shown}): threw {e.GetType().Name}: {e.Message}");
            }
        }
    }
}
