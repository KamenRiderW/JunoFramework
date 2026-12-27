using System.Collections.Generic;

namespace JunoFramework.Dev
{
    /// <summary>
    /// 测量工具 Code Benchmark 随包的那份代码：和热更的那份一字不差，用来量同一段代码放热更比放随包慢多少。
    /// Code Benchmark 的随包那一份：和测试程序集（热更）里 CodeTestGenerics 的两段代码一字不差，
    /// 放在随包的开发者程序集里，IL2CPP 平台上是编译成机器码的，用来和解释执行的热更代码比速度。
    /// </summary>
    public static class CodeBenchmarkAot
    {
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
}
