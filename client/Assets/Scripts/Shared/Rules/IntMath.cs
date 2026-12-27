using System;

namespace JunoFramework.Shared
{
    /// <summary>整数除法的取整方式（表格规矩：要两边算一致的数值，算式里有除法时写明用哪种，负数也按这里的定义）。</summary>
    public enum Rounding
    {
        /// <summary>向下（朝负无穷）：7/2 = 3，-7/2 = -4。</summary>
        Floor,

        /// <summary>向上（朝正无穷）：7/2 = 4，-7/2 = -3。</summary>
        Ceiling,

        /// <summary>去掉小数（朝 0，C# 的 / 就是这样）：7/2 = 3，-7/2 = -3。</summary>
        TowardZero,

        /// <summary>四舍五入，正好一半时远离 0：5/2 = 3，-5/2 = -3，4/3 = 1。</summary>
        HalfAwayFromZero,
    }

    /// <summary>
    /// 客户端和服务器要算得一模一样的整数运算：按指定方式取整的除法、先乘后除、按万分比算。
    /// 的表格规矩，起客户端、服务器共用这一份源码。做法：
    /// 小数用万分比、千分比这类整数表示；先乘后除；中间结果用 64 位，溢出时抛 OverflowException（不悄悄算错）；计算过程中不掺浮点数。
    /// </summary>
    public static class IntMath
    {
        /// <summary>a / b，按 rounding 取整。b 为 0 时抛 DivideByZeroException，long.MinValue / -1 抛 OverflowException。</summary>
        public static long Divide(long a, long b, Rounding rounding)
        {
            if (b == 0) throw new DivideByZeroException();
            if (a == long.MinValue && b == -1) throw new OverflowException();
            long quotient = a / b;
            long remainder = a % b;
            if (remainder == 0) return quotient;
            bool negative = (a < 0) != (b < 0);
            switch (rounding)
            {
                case Rounding.Floor:
                    return negative ? quotient - 1 : quotient;
                case Rounding.Ceiling:
                    return negative ? quotient : quotient + 1;
                case Rounding.TowardZero:
                    return quotient;
                case Rounding.HalfAwayFromZero:
                    // |余数| * 2 >= |除数| 时进一位（远离 0）；用减法比较避免 2 倍溢出。绝对值用 ulong：|long.MinValue| 放不进 long。
                    // （|余数| < |除数|，余数取反不会溢出。）
                    ulong r = (ulong)(remainder < 0 ? -remainder : remainder);
                    ulong d = b < 0 ? (ulong)(-(b + 1)) + 1 : (ulong)b;
                    return r >= d - r ? (negative ? quotient - 1 : quotient + 1) : quotient;
                default:
                    throw new ArgumentOutOfRangeException(nameof(rounding));
            }
        }

        /// <summary>value * numerator / denominator（先乘后除），按 rounding 取整。乘积超出 64 位时抛 OverflowException。</summary>
        public static long MulDiv(long value, long numerator, long denominator, Rounding rounding) =>
            Divide(checked(value * numerator), denominator, rounding);

        /// <summary>按万分比算：value * basisPoints / 10000（例如打九折 = 9000）。</summary>
        public static long ApplyBasisPoints(long value, long basisPoints, Rounding rounding) => MulDiv(value, basisPoints, 10000, rounding);
    }
}
