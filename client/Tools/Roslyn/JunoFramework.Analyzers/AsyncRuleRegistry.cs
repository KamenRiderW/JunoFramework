using System;

namespace JunoFramework.Analyzers
{
    /// <summary>
    /// PQ1002 的例外文件表（web 单线程规则）。
    ///
    /// 条目格式：<c>(Assets/Scripts 下的相对路径, 原因)</c>。原因必填，写清楚为什么这个文件必须用
    /// <c>async void</c>/<c>Task.Result</c>/<c>Task.Run</c> 这类写法、以及平台守卫在哪；
    /// <c>python -I Tools/Roslyn/build.py verify</c> 会断言原因非空、路径不重复。
    ///
    /// 规则不是禁止所有异步，而是要求业务代码统一用 UniTask + await；要新增例外就在本文件加一条并重编分析器
    /// （见 Tools/Roslyn/README.md）。路径按 D-01 归一化后用 <c>Assets/Scripts</c> 之后的相对路径匹配。
    /// </summary>
    internal static class AsyncRuleRegistry
    {
        /// <summary>一条登记：相对路径 + 原因。</summary>
        internal sealed class Entry
        {
            internal Entry(string relativePath, string reason)
            {
                RelativePath = relativePath;
                Reason = reason;
            }

            public string RelativePath { get; }

            public string Reason { get; }
        }

        /// <summary>允许使用 WebGL 不支持写法的文件。</summary>
        internal static readonly Entry[] Entries =
        {
            new Entry(
                "Game/Net/Transport/DotNetWebSocket.cs",
                "非 WebGL 的 .NET WebSocket 实现：用 Task.Run 在后台线程起收发循环、用 Task.Delay 做关闭超时；整个文件在 #if !UNITY_WEBGL || UNITY_EDITOR 里，WebGL 包不编译它，其余平台的连接依赖后台线程。"),
        };

        /// <summary>文件（任意分隔符/绝对路径）是否命中例外表。</summary>
        internal static bool IsAllowed(string filePath)
        {
            var relativePath = GeneratedCodeRegistry.GetScriptsRelativePath(filePath);
            if (relativePath == null)
            {
                return false;
            }

            foreach (var entry in Entries)
            {
                if (string.Equals(relativePath, entry.RelativePath, GeneratedCodeRegistry.PathComparison))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
