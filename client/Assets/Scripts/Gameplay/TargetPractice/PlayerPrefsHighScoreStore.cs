using UnityEngine;

namespace JunoFramework.Gameplay.TargetPractice
{
    /// <summary>
    /// 打靶最高分的默认存储（PlayerPrefs，key 和版本前缀见下）。
    /// key 是 `JunoFramework.TargetPractice.Best`，值带版本前缀（现在是 `v1:123`）；3a-3b 的样例数据，框架的玩家存档 key 在 docs/architecture.md 的“留在代码里的（约定）”里登记。
    /// - 没存过、损坏（不是整数、前缀不认识、超出 int 范围）、负数 -> 0，不挡开局。
    /// - 能解析且超过 MaxScore（一局的合理上限）-> 截到 MaxScore；写的时候也 clamp。
    /// - Save 后立刻 PlayerPrefs.Save：退出游戏/重启后能读回（Windows 上是注册表）。
    /// 读写失败（PlayerPrefs 本身抛异常）由调用方兜底，这里不吞异常。
    /// </summary>
    public sealed class PlayerPrefsHighScoreStore : IHighScoreStore
    {
        /// <summary>默认 key（玩家存档 key 的约定，docs/architecture.md）。</summary>
        public const string DefaultKey = "JunoFramework.TargetPractice.Best";

        /// <summary>一局分数的合理上限：超过它按它算（样例玩法一局 60 秒，分数不可能到这么多）。</summary>
        public const int MaxScore = 999999;

        // 值的版本前缀（格式版本 1）：只留这一个真相来源；以后换格式时改成 `v2:`，旧值当作不认识、回退 0。
        const string Prefix = "v1:";

        readonly string _key;

        /// <summary>用指定的 key 建（测试用；游戏里用默认 key）。</summary>
        public PlayerPrefsHighScoreStore(string key = DefaultKey) => _key = key;

        public int Load()
        {
            if (!PlayerPrefs.HasKey(_key)) return 0;
            string raw = PlayerPrefs.GetString(_key, "");
            if (!raw.StartsWith(Prefix, System.StringComparison.Ordinal)) return 0;
            if (!int.TryParse(raw.Substring(Prefix.Length), out int score)) return 0;
            if (score < 0) return 0;
            return score > MaxScore ? MaxScore : score;
        }

        public int Save(int score)
        {
            if (score < 0) score = 0;
            if (score > MaxScore) score = MaxScore;
            PlayerPrefs.SetString(_key, Prefix + score);
            PlayerPrefs.Save();
            return score;
        }
    }
}
