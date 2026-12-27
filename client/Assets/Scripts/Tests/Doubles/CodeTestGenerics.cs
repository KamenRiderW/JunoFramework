using System;
using System.Collections.Generic;
using System.Linq;
using Cysharp.Threading.Tasks;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试 Code 组和测量工具 Code Benchmark 用的热更代码：热更代码里的泛型，和量速度的两段代码。
    /// 两部分：
    /// - AOT 泛型：用热更程序集里定义的值类型做参数的泛型（随包代码里没实例化过），IL2CPP 上靠补充元数据；
    /// - 量速度的两段代码，和随包的 JunoFramework.Dev.CodeBenchmarkAot 里的一字不差。
    /// </summary>
    public static class CodeTestGenerics
    {
        /// <summary>每一样单独试：(名字, 结果的说明)，抛异常的算没过。</summary>
        public static readonly (string Name, Func<string> Run)[] Cases =
        {
            ("List<CodePoint> + Sort(Comparison)", () =>
            {
                var list = new List<CodePoint>();
                for (int i = 0; i < 100; i++) list.Add(new CodePoint(i * 37 % 100, i));
                list.Sort((a, b) => a.X.CompareTo(b.X));
                return list.Count == 100 && list[0].X == 0 && list[99].X == 99 ? "ok" : $"wrong order ({list[0].X}..{list[99].X})";
            }),
            ("Dictionary<CodeKey, int>", () =>
            {
                var dict = new Dictionary<CodeKey, int>();
                for (int i = 0; i < 50; i++) dict[new CodeKey(i % 25, "k")] = i;
                return dict.Count == 25 && dict[new CodeKey(3, "k")] == 28 ? "ok" : $"wrong ({dict.Count})";
            }),
            ("HashSet<CodeKey>", () =>
            {
                var set = new HashSet<CodeKey>();
                for (int i = 0; i < 30; i++) set.Add(new CodeKey(i % 10, "s"));
                return set.Count == 10 ? "ok" : $"wrong ({set.Count})";
            }),
            ("LINQ over CodePoint", () =>
            {
                var points = Enumerable.Range(0, 100).Select(i => new CodePoint(i, i * 2)).ToList();
                int sum = points.Where(p => p.X % 2 == 0).Select(p => p.Y).Sum();
                string top = string.Join(",", points.OrderByDescending(p => p.Y).Take(3).Select(p => p.X));
                return sum == 4900 && top == "99,98,97" ? "ok" : $"wrong (sum {sum}, top {top})";
            }),
            ("Array.Sort<CodePoint> (IComparable)", () =>
            {
                var arr = new CodePoint[20];
                for (int i = 0; i < arr.Length; i++) arr[i] = new CodePoint(20 - i, i);
                Array.Sort(arr);
                return arr[0].X == 1 && arr[19].X == 20 ? "ok" : $"wrong ({arr[0].X}..{arr[19].X})";
            }),
            ("List<(CodePoint, int)>", () =>
            {
                var tuples = new List<(CodePoint Point, int N)>();
                for (int i = 0; i < 10; i++) tuples.Add((new CodePoint(i, i), i * i));
                return tuples.Sum(t => t.N) == 285 ? "ok" : "wrong sum";
            }),
        };

        /// <summary>UniTask&lt;热更的结构体&gt;（UniTask.dll 里的泛型状态机）。</summary>
        public static async UniTask<string> RunAsyncCase()
        {
            var point = await MakePointAsync(7);
            var many = await UniTask.WhenAll(new[] { MakePointAsync(1), MakePointAsync(2) });
            return point.Y == 70 && many.Length == 2 && many[1].Y == 20 ? "ok" : $"wrong ({point.Y}, {many.Length})";
        }

        static async UniTask<CodePoint> MakePointAsync(int x)
        {
            await UniTask.Yield();
            return new CodePoint(x, x * 10);
        }

        // ---- 量速度：和 JunoFramework.Dev.CodeBenchmarkAot 里随包的那两段一字不差 ----

        /// <summary>纯计算：整数运算 + 数组。</summary>
        public static long Arithmetic(int n)
        {
            long acc = 17;
            var buf = new int[256];
            for (int i = 0; i < n; i++)
            {
                int j = i & 255;
                buf[j] = buf[j] * 31 + i;
                acc += buf[j] ^ (acc >> 3);
            }
            return acc;
        }

        /// <summary>像业务代码：小对象、列表、字典、虚调用。</summary>
        public static long Objects(int n)
        {
            var list = new List<Item>(64);
            var map = new Dictionary<int, Item>(64);
            long acc = 0;
            for (int i = 0; i < n; i++)
            {
                var item = new Item(i, i * 7 % 101);
                list.Add(item);
                map[i & 63] = item;
                if (list.Count == 64)
                {
                    foreach (var x in list) acc += x.Score();
                    list.Clear();
                }
                if (map.TryGetValue((i * 13) & 63, out var found)) acc ^= found.Id;
            }
            return acc;
        }

        class Item
        {
            public readonly int Id;
            readonly int _value;

            public Item(int id, int value)
            {
                Id = id;
                _value = value;
            }

            public virtual int Score() => Id * 3 + _value;
        }
    }

    public readonly struct CodePoint : IComparable<CodePoint>
    {
        public readonly int X;
        public readonly int Y;

        public CodePoint(int x, int y)
        {
            X = x;
            Y = y;
        }

        public int CompareTo(CodePoint other) => X.CompareTo(other.X);
    }

    public readonly struct CodeKey : IEquatable<CodeKey>
    {
        public readonly int Id;
        public readonly string Tag;

        public CodeKey(int id, string tag)
        {
            Id = id;
            Tag = tag;
        }

        public bool Equals(CodeKey other) => Id == other.Id && Tag == other.Tag;
        public override bool Equals(object obj) => obj is CodeKey other && Equals(other);
        public override int GetHashCode() => Id * 397 ^ (Tag?.GetHashCode() ?? 0);
    }
}
