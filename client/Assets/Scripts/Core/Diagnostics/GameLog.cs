using System;
using System.Diagnostics;
using UnityEngine;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace JunoFramework.Core.Diagnostics
{
    /// <summary>
    /// 打日志的统一入口：运行时代码都经它打日志，正式包里去掉普通日志、只留警告和错误。
    /// 它是运行时代码打日志的唯一入口。业务代码不直接写 Debug.Log*（出包前的代码规矩检查会拦；开发者功能、测试、编辑器工具除外）。
    /// 消息格式照旧：开头写 [标签]，比如 "[Remote] Catalog is up to date."。底下走 Unity 的日志，所以控制台、logcat、冒烟测试的日志统计、
    /// 开发者面板的日志页（订阅 Unity 的日志事件）都照常看得到。
    /// 级别：Info 只在 Editor 和开发包里有——标了 [Conditional]，正式包里编译时连同参数的计算一起去掉，所以参数里不要有副作用；
    /// Warn / Error / Exception 正式包里保留（线上出问题时的线索，以后做日志上报也从这里接）。
    /// </summary>
    public static class GameLog
    {
        [HideInCallstack, Conditional("UNITY_EDITOR"), Conditional("DEVELOPMENT_BUILD")]
        public static void Info(string message) => Debug.Log(message);

        [HideInCallstack, Conditional("UNITY_EDITOR"), Conditional("DEVELOPMENT_BUILD")]
        public static void Info(string message, Object context) => Debug.Log(message, context);

        [HideInCallstack]
        public static void Warn(string message) => Debug.LogWarning(message);

        [HideInCallstack]
        public static void Warn(string message, Object context) => Debug.LogWarning(message, context);

        [HideInCallstack]
        public static void Error(string message) => Debug.LogError(message);

        [HideInCallstack]
        public static void Error(string message, Object context) => Debug.LogError(message, context);

        [HideInCallstack]
        public static void Exception(Exception exception) => Debug.LogException(exception);

        [HideInCallstack]
        public static void Exception(Exception exception, Object context) => Debug.LogException(exception, context);
    }
}
