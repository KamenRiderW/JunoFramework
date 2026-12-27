using System;
using System.Collections.Generic;
using JunoFramework.Gameplay.TargetPractice;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 最高分的内存假存储（3a-3b 测试用）：读写只走内存，记录读的次数和每次写进去的值。
    /// 用法见 <see cref="HighScoreIsolation"/>；不碰玩家真实的 PlayerPrefs。
    /// </summary>
    sealed class MemoryHighScoreStore : IHighScoreStore
    {
        public int Value;
        public int Reads { get; private set; }
        public readonly List<int> Writes = new List<int>();

        public MemoryHighScoreStore(int value = 0) => Value = value;

        public int Load()
        {
            Reads++;
            return Value;
        }

        public int Save(int score)
        {
            Writes.Add(score);
            Value = score;
            return score;
        }
    }

    /// <summary>
    /// 测试隔离（3a-3b）：会进打靶结算、但不测最高分的套件，用它在开始时注入内存假 store。
    /// - 构造时记下原来注入的 store 和真实 PlayerPrefs key（存在性 + 原值），再把假 store 换上；
    /// - <see cref="EnsureInjected"/> 在每次进打靶场景前再确认一次（[GameInit(Reset)] 可能把它清回 null）；
    /// - Dispose 恢复原来的注入。调用方在套件结束时断言 <see cref="RealKeyUnchanged"/>，
    ///   证明真实 key 的存在性和值在跑前跑后一致；同值写入检测不到，0 写由假 store 的写计数另行断言。
    /// 注意 Editor 和 Windows 包是两个独立的根：Editor 是 `HKCU\Software\Unity\UnityEditor\DefaultCompany\JunoFramework`，
    /// Windows 包是 `HKCU\Software\DefaultCompany\JunoFramework`；这个检查保护的是当前进程所在的那个根。
    /// </summary>
    sealed class HighScoreIsolation : IDisposable
    {
        readonly IHighScoreStore _previous;
        readonly bool _hadRealKey;
        readonly string _realValue;

        /// <summary>注入的假 store（测试断言读了多少次、写了什么）。</summary>
        public MemoryHighScoreStore Store { get; }

        /// <summary>真实 key 和构造时完全一致（存在性 + 原值）；不一致说明有代码绕过了假 store。</summary>
        public bool RealKeyUnchanged =>
            PlayerPrefs.HasKey(PlayerPrefsHighScoreStore.DefaultKey) == _hadRealKey
            && PlayerPrefs.GetString(PlayerPrefsHighScoreStore.DefaultKey, "") == _realValue;

        /// <summary>记下真实 key、换上内存假 store；默认从 0 开始。</summary>
        public HighScoreIsolation(int initialBest = 0)
        {
            _previous = TargetPracticeEntry.HighScoreStore;
            _hadRealKey = PlayerPrefs.HasKey(PlayerPrefsHighScoreStore.DefaultKey);
            _realValue = PlayerPrefs.GetString(PlayerPrefsHighScoreStore.DefaultKey, "");
            Store = new MemoryHighScoreStore(initialBest);
            TargetPracticeEntry.HighScoreStore = Store;
        }

        /// <summary>再确认一次注入的是假 store（进打靶场景前调）。</summary>
        public void EnsureInjected() => TargetPracticeEntry.HighScoreStore = Store;

        /// <summary>恢复构造前的注入（通常是 null，即默认的 PlayerPrefs 实现）。</summary>
        public void Dispose() => TargetPracticeEntry.HighScoreStore = _previous;
    }
}
