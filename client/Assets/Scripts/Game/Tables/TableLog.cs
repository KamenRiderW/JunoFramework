using System.Collections.Generic;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Game.HotUpdate;

namespace JunoFramework.Game.Tables
{
    /// <summary>
    /// 读表时找不到 key 的错误日志：同一张表的同一个 key 只打一次。
    ///
    /// </summary>
    public static class TableLog
    {
        static readonly HashSet<string> Reported = new HashSet<string>();

        // 每次进入 Play/重新加载热更代码时清掉：关掉 Domain Reload 时静态数据会跨 Play 保留，不然第二次 Play 缺 key 就不报了。
        [GameInit(GameInitStage.Reset)]
        static void ResetOnLoad() => Reported.Clear();

        public static void MissingKey(string table, object key)
        {
            string id = $"{table}\n{key}";
            if (!Reported.Add(id)) return;
            GameLog.Error($"[Table] {table} has no row '{key}'.");
        }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        /// <summary>测试用：忘掉"已经报过的 key"，让同一个 key 的错误再打一次。</summary>
        public static void DevResetReported() => Reported.Clear();
#endif
    }
}
