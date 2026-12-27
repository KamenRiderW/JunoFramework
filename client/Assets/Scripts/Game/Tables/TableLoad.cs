using System;
using System.IO;
using Luban;

namespace JunoFramework.Game.Tables
{
    /// <summary>
    /// 生成的读表代码读一张表时调它：每张表单独读，读不了的当空表，别的表照常。
    /// 读表代码由 Tables/Templates/ 里改过的模板生成；找不到 key 时的错误日志在 TableLog。
    /// 业务代码不直接用它们，用 GameTables。
    /// </summary>
    public static class TableLoad
    {
        /// <summary>
        /// 读一张表：loader 给数据（读不了时抛异常；返回 null = 没有数据、不算错），create 建表。数据读完要正好用完（多了少了都算结构对不上）。
        /// 出错时调 onError（数据文件名、异常），用空数据建这张表（0 行；单例表的各个值是默认值）。
        /// </summary>
        public static T Build<T>(string file, Func<string, ByteBuf> loader, Func<ByteBuf, T> create, Action<string, Exception> onError)
        {
            try
            {
                var buf = loader(file);
                if (buf != null)
                {
                    var table = create(buf);
                    if (buf.Remaining != 0)
                        throw new InvalidDataException($"{buf.Remaining} byte(s) left after reading the table: the data does not match the code");
                    return table;
                }
            }
            catch (Exception e)
            {
                onError?.Invoke(file, e);
            }
            return create(Empty());
        }

        /// <summary>0 行的数据。</summary>
        public static ByteBuf Empty() => new ByteBuf(new byte[] { 0 });
    }
}
