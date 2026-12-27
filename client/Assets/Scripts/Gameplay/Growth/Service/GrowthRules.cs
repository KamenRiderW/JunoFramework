using System;
using System.Collections.Generic;
using JunoFramework.Game.Tables;
using JunoFramework.Generated;
using JunoFramework.Generated.Growth;
using JunoFramework.Shared;

namespace JunoFramework.Gameplay.Growth.Service
{
    /// <summary>
    /// 成长的规则：从表格取起始等级、满级、每一级的升级经验和经验包。
    /// 数值在表格 Tables/Datas/Growth.xlsx 里（挪过去的，改数值能热更）：
    /// 全局数值 Growth.TbGrowthGlobal（起始等级）、每一级的升级经验 Growth.TbLevelExp（满级 = 表里最高的等级）、经验包 Growth.TbExpPack。
    /// 玩法奖励 Growth.TbGameplayReward 和单局分数上限只导给服务器（表格的 s 分组），客户端的包里没有。
    /// 这里只留约定（玩法 id、两个经验包的 id）和读表的小工具。
    /// 计算（扣金币、加经验、升级、发奖励）由游戏服务器做（升级算法是两边共用的 GrowthMath）；
    /// 客户端只用经验包的列表和价格来显示按钮、用每一级的升级经验显示进度。
    /// 表格读不了时数值是 0、找不到的行是 null（GameTables 打错误日志），这里不再另外报错。
    /// </summary>
    public static class GrowthRules
    {
        /// <summary>玩法 id：演示玩法"点击打靶"（GameplayEntry 上报成绩时用；服务器按它在 Growth.TbGameplayReward 里找奖励）。</summary>
        public const string TargetPracticeId = "TargetPractice";

        /// <summary>成长窗口两个按钮对应的经验包 id（价格和经验在 Growth.TbExpPack 里）。</summary>
        public const string SmallPackId = "exp_small";

        /// <summary>大包（买之前要确认）。</summary>
        public const string LargePackId = "exp_large";

        static ConfigTables Tables => GameTables.Current;

        static ConfigTables _maxLevelOf;
        static int _maxLevel;

        /// <summary>新角色的等级。</summary>
        public static int StartLevel => Tables.TbGrowthGlobal.StartLevel;

        /// <summary>满级（等级表里最高的等级）。升到满级那一次多出来的经验作废；满级后不能再买经验。</summary>
        public static int MaxLevel
        {
            get
            {
                var tables = Tables;
                if (!ReferenceEquals(tables, _maxLevelOf))
                {
                    _maxLevelOf = tables;
                    _maxLevel = StartLevel;
                    foreach (var row in tables.TbLevelExp.DataList) _maxLevel = Math.Max(_maxLevel, row.Level);
                }
                return _maxLevel;
            }
        }

        public static IReadOnlyList<ExpPack> ExpPacks => Tables.TbExpPack.DataList;

        /// <summary>小包；表里没有时为 null（打一次错误）。</summary>
        public static ExpPack SmallPack => Tables.TbExpPack.Get(SmallPackId);

        /// <summary>大包；表里没有时为 null（打一次错误）。</summary>
        public static ExpPack LargePack => Tables.TbExpPack.Get(LargePackId);

        /// <summary>按 id 找经验包（请求里带来的 id，找不到是请求不对，不打日志）。</summary>
        public static ExpPack FindPack(string id) => id != null ? Tables.TbExpPack.GetOrDefault(id) : null;

        /// <summary>从 level 级升到下一级要多少经验；满级时为 0。</summary>
        public static int ExpToNext(int level)
        {
            if (level >= MaxLevel) return 0;
            var row = Tables.TbLevelExp.Get(Math.Max(level, StartLevel));
            return row != null ? row.ExpToNext : 0;
        }

        /// <summary>
        /// 加经验：够了就升级，多出的经验带到下一级（加得多可以连升几级）；升到满级时多出的经验作废（满级的经验是 0）。
        /// 返回升了几级。算法是和服务器共用的 GrowthMath，数值从这边的表格取。
        /// </summary>
        public static int AddExp(ref int level, ref int exp, int amount) => GrowthMath.AddExp(ref level, ref exp, amount, MaxLevel, ExpToNext);
    }
}
