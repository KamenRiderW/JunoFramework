namespace JunoFramework.Gameplay.Growth.Service
{
    /// <summary>
    /// 玩家成长数值的一份快照：等级、经验、升到下一级要的经验和金币。
    /// 只读。
    /// 当前玩家的最新值在成长服务上（GameplayServices.Growth.Growth，可观察的数据）；每次变化 GrowthChangedEvent 也带着新的一份。
    /// </summary>
    public sealed class GrowthState
    {
        public GrowthState(int level, int exp, long gold)
        {
            Level = level;
            Exp = exp;
            Gold = gold;
        }

        public int Level { get; }

        /// <summary>这一级已有的经验（满级时为 0）。</summary>
        public int Exp { get; }

        /// <summary>升到下一级要的经验（满级时为 0）。</summary>
        public int ExpToNext => GrowthRules.ExpToNext(Level);

        public long Gold { get; }

        public bool IsMaxLevel => Level >= GrowthRules.MaxLevel;

        /// <summary>这一级的经验进度（0–1；满级时为 1）。</summary>
        public float ExpProgress => IsMaxLevel ? 1f : ExpToNext > 0 ? (float)Exp / ExpToNext : 0f;

        public override string ToString() => $"Lv.{Level} {(IsMaxLevel ? "MAX" : $"{Exp}/{ExpToNext} exp")}, {Gold} gold";
    }
}
