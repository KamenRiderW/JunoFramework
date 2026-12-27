#if UNITY_EDITOR || DEVELOPMENT_BUILD
using System;
#if UNITY_WEBGL && !UNITY_EDITOR
using UnityEngine;
#endif

namespace JunoFramework.Game
{
    /// <summary>
    /// 读开发用的启动参数：命令行里的 -名字=值，WebGL 上是网址参数 ?名字=值；只在 Unity 编辑器和开发包里编译。
    /// WebGL 没有命令行，所以用网址参数，值按网址编码解开。
    /// 例如连别的机器的服务器 -gameServer=、-sdkServer=。没有这个参数、读不了命令行时返回 null。区分大小写。
    /// </summary>
    public static class DevArguments
    {
        public static string Value(string name)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            string url = Application.absoluteURL ?? "";
            int start = url.IndexOf('?');
            if (start < 0) return null;
            int end = url.IndexOf('#', start);
            string query = end < 0 ? url.Substring(start + 1) : url.Substring(start + 1, end - start - 1);
            foreach (string part in query.Split('&'))
                if (part.StartsWith(name + "=", StringComparison.Ordinal)) return Uri.UnescapeDataString(part.Substring(name.Length + 1));
            return null;
#else
            try
            {
                string prefix = "-" + name + "=";
                foreach (string arg in Environment.GetCommandLineArgs())
                    if (arg.StartsWith(prefix, StringComparison.Ordinal)) return arg.Substring(prefix.Length);
            }
            catch (Exception)
            {
                // 读不了命令行：当作没有
            }
            return null;
#endif
        }
    }
}
#endif
