using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace JunoFramework.Dev
{
    /// <summary>
    /// 开发者面板日志页的数据：收下业务代码、引擎和 Addressables 打的日志，留最近 500 条，在游戏里就能看。
    /// 订阅 Unity 的日志事件，业务代码的 GameLog、引擎和 Addressables 自己的日志都会进来，
    /// 留最近 Capacity 条。标签取消息开头的 [标签]（GameLog 的约定），没有的算 "-"。日志可能来自其他线程，读写都加锁。
    /// 每次进入 Play / 启动 App 时清空。
    /// </summary>
    public static class DevLog
    {
        public const int Capacity = 500;
        public const string NoTag = "-";

        public enum Level
        {
            Info,
            Warning,
            Error,
        }

        public readonly struct Entry
        {
            public readonly DateTime Time;
            public readonly Level Level;
            public readonly string Tag;
            public readonly string Message;

            public Entry(DateTime time, Level level, string tag, string message)
            {
                Time = time;
                Level = level;
                Tag = tag;
                Message = message;
            }
        }

        static readonly object Gate = new object();
        static readonly Entry[] Buffer = new Entry[Capacity];
        static int _start;
        static int _count;

        public static int Count
        {
            get
            {
                lock (Gate) return _count;
            }
        }

        /// <summary>按时间顺序（旧的在前）取出级别不低于 minLevel、标签是 tag（null = 全部）的条目。</summary>
        public static List<Entry> Snapshot(Level minLevel = Level.Info, string tag = null)
        {
            var result = new List<Entry>();
            lock (Gate)
            {
                for (int i = 0; i < _count; i++)
                {
                    var e = Buffer[(_start + i) % Capacity];
                    if (e.Level >= minLevel && (tag == null || e.Tag == tag)) result.Add(e);
                }
            }
            return result;
        }

        /// <summary>现在缓冲区里出现过的标签（按字母排序）。</summary>
        public static List<string> Tags()
        {
            var set = new SortedSet<string>(StringComparer.Ordinal);
            lock (Gate)
            {
                for (int i = 0; i < _count; i++) set.Add(Buffer[(_start + i) % Capacity].Tag);
            }
            return new List<string>(set);
        }

        public static void Clear()
        {
            lock (Gate)
            {
                _start = 0;
                _count = 0;
            }
        }

        /// <summary>日志页显示的文字：新的在前（打开就看到最近的），每条 "时:分:秒 级别 消息"。</summary>
        public static string Format(IReadOnlyList<Entry> entries)
        {
            var sb = new StringBuilder();
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                var e = entries[i];
                sb.Append(e.Time.ToString("HH:mm:ss.fff")).Append(' ').Append(LevelLetter(e.Level)).Append(' ').Append(e.Message).Append('\n');
            }
            return sb.ToString();
        }

        /// <summary>消息开头的 [标签]；没有时是 NoTag。</summary>
        public static string TagOf(string message)
        {
            if (string.IsNullOrEmpty(message) || message[0] != '[') return NoTag;
            int end = message.IndexOf(']');
            return end > 1 && end <= 40 ? message.Substring(1, end - 1) : NoTag;
        }

        static string LevelLetter(Level level) => level == Level.Error ? "E" : level == Level.Warning ? "W" : "I";

        static Level LevelOf(LogType type) =>
            type == LogType.Log ? Level.Info : type == LogType.Warning ? Level.Warning : Level.Error;

        static void OnLog(string condition, string stackTrace, LogType type)
        {
            var entry = new Entry(DateTime.Now, LevelOf(type), TagOf(condition), condition ?? "");
            lock (Gate)
            {
                if (_count < Capacity)
                {
                    Buffer[(_start + _count) % Capacity] = entry;
                    _count++;
                }
                else
                {
                    Buffer[_start] = entry;
                    _start = (_start + 1) % Capacity;
                }
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Install()
        {
            Application.logMessageReceivedThreaded -= OnLog;
            Application.logMessageReceivedThreaded += OnLog;
            Clear();
        }
    }
}
