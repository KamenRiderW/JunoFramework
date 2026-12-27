using System;
using System.Text;

namespace JunoFramework.Game
{
    /// <summary>
    /// 安装包的版本号：解析 "1.2.0" 这样的版本号，强更检查按它比新旧。
    /// 就是 Player Settings 的 Version，运行时是 Application.version。格式：1–4 段非负整数、用点隔开。
    /// 强更检查按它比大小：逐段比，缺的段当 0（"1.2" 和 "1.2.0" 一样）。出包前检查 Version 是这个格式。
    /// </summary>
    public sealed class AppVersion : IComparable<AppVersion>, IEquatable<AppVersion>
    {
        public const int MaxParts = 4;

        /// <summary>格式说明（报错用）。</summary>
        public const string FormatDescription = "1–4 non-negative integers separated by dots, e.g. 1.2.0";

        readonly int[] _parts;

        AppVersion(int[] parts) => _parts = parts;

        /// <summary>按格式解析；不合格式（空、多于 4 段、段不是数字、有空格、前后有点）返回 false。</summary>
        public static bool TryParse(string text, out AppVersion version)
        {
            version = null;
            if (string.IsNullOrEmpty(text)) return false;
            var pieces = text.Split('.');
            if (pieces.Length > MaxParts) return false;
            var parts = new int[pieces.Length];
            for (int i = 0; i < pieces.Length; i++)
            {
                string piece = pieces[i];
                if (piece.Length == 0 || piece.Length > 9) return false;
                int value = 0;
                foreach (char c in piece)
                {
                    if (c < '0' || c > '9') return false;
                    value = value * 10 + (c - '0');
                }
                parts[i] = value;
            }
            version = new AppVersion(parts);
            return true;
        }

        public int CompareTo(AppVersion other)
        {
            if (ReferenceEquals(other, null)) return 1;
            int count = Math.Max(_parts.Length, other._parts.Length);
            for (int i = 0; i < count; i++)
            {
                int a = i < _parts.Length ? _parts[i] : 0;
                int b = i < other._parts.Length ? other._parts[i] : 0;
                if (a != b) return a < b ? -1 : 1;
            }
            return 0;
        }

        public bool Equals(AppVersion other) => !ReferenceEquals(other, null) && CompareTo(other) == 0;
        public override bool Equals(object obj) => obj is AppVersion other && Equals(other);

        public override int GetHashCode()
        {
            int last = _parts.Length - 1;
            while (last > 0 && _parts[last] == 0) last--; // 末尾的 0 不算（和 Equals 一致）
            int hash = 17;
            for (int i = 0; i <= last; i++) hash = hash * 31 + _parts[i];
            return hash;
        }

        // == / != 按版本比（"1.2" == "1.2.0"），和 < > 一致；null 只等于 null。
        public static bool operator ==(AppVersion a, AppVersion b) => Compare(a, b) == 0;
        public static bool operator !=(AppVersion a, AppVersion b) => Compare(a, b) != 0;
        public static bool operator <(AppVersion a, AppVersion b) => Compare(a, b) < 0;
        public static bool operator >(AppVersion a, AppVersion b) => Compare(a, b) > 0;
        public static bool operator <=(AppVersion a, AppVersion b) => Compare(a, b) <= 0;
        public static bool operator >=(AppVersion a, AppVersion b) => Compare(a, b) >= 0;

        static int Compare(AppVersion a, AppVersion b) => ReferenceEquals(a, null) ? (ReferenceEquals(b, null) ? 0 : -1) : a.CompareTo(b);

        public override string ToString()
        {
            var sb = new StringBuilder();
            for (int i = 0; i < _parts.Length; i++)
            {
                if (i > 0) sb.Append('.');
                sb.Append(_parts[i]);
            }
            return sb.ToString();
        }
    }
}
