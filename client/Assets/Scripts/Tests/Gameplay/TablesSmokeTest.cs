using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Cysharp.Threading.Tasks;
using JunoFramework.Game;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Tables;
using JunoFramework.Generated.Example;
using JunoFramework.Gameplay.Growth.Service;
using UnityEngine;

namespace JunoFramework.Tests
{
    /// <summary>
    /// 冒烟测试的 Tables 组：测表格都读进来了、坏数据只让那一张表空着、找不到 key 时只报一次。
    /// 在哪个场景跑都行（表格在第一次进场景时就读好了）：
    /// - 读进来了：每张表都有数据、没有错误，成长的数值和 Tables/Datas/Growth.xlsx 一致（满级 = 等级表里最高的等级）；PendingKeys 空了；Describe 列出每张表。
    /// - 用包里的数据另建几套表（GameTables.Build，不改 Current）：好的数据和 Current 一样；某张表没有数据 → 只有它空着、不算错；
    ///   标记不对、结构 hash 不对、少了字节、多了字节 → 只有那张表空着、错误说明原因；单例表坏了 → 各个值是默认值。
    /// - Get 找不到 key：返回 null、打一次 [Table] 错误，同一个 key 再找不再打；GetOrDefault 不打；索引器和 Get 一样。
    ///   清"已经报过"走的是实际注册的 Reset 阶段（TableLog 上带 [GameInit(GameInitStage.Reset)] 的方法），不调 DevResetReported；Reset 之后再找同一个 key 会重新报。
    /// - 文件头的读写。
    /// - 示例表（Tables/Datas/Example.xlsx，第 16 项补充）读出来和表里填的一样：枚举（项名、别名、数值三种填法，按位组合）、结构体（分列填、一个格子、一组），
    ///   #ref 生成的 xxx_Ref 字段指向那一行。这一段也是读枚举、结构体的代码示例。
    /// 预期的额外日志：3 条 [Table] 错误（两个找不到的 key 各一次，Reset 之后再找 999 又报一次）。所有平台都是 27 项 PASS。结果看 Console 里的 [TablesSmokeTest] 日志。
    /// </summary>
    public class TablesSmokeTest : MonoBehaviour
    {
        const string Tag = "[TablesSmokeTest]";

        async void Start()
        {
            DontDestroyOnLoad(gameObject);
            try
            {
                Loaded();
                var bytes = await LoadBytesAsync();
                BuildGood(bytes);
                BuildBroken(bytes);
                MissingKeys();
                Header();
                Examples();
                Debug.Log($"{Tag} DONE");
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL: unexpected exception {e}");
            }
            finally
            {
                Destroy(gameObject);
            }
        }

        static void Loaded()
        {
            Debug.Log($"{Tag} -- Loaded");
            var t = GameTables.Current;
            Check(GameTables.IsLoaded && GameTables.LastErrors.Count == 0 && GameTables.PendingKeys.Count == 0,
                $"the tables are loaded at the first scene without errors ({GameTables.LastErrors.Count} error(s), {GameTables.PendingKeys.Count} pending key(s))");
            Check(GameTables.Schemas.Count >= 4 && GameTables.Schemas.All(s => s.CountRows(t) > 0),
                "every table has rows: " + string.Join(", ", GameTables.Schemas.Select(s => $"{s.FullName} {s.CountRows(t)}")));
            bool noServerField = typeof(Generated.Growth.GrowthGlobal).GetProperty("MaxScorePerRound") == null
                                 && typeof(Generated.Growth.GrowthGlobal).GetField("MaxScorePerRound") == null;
            Check(t.TbGrowthGlobal.StartLevel == 1 && noServerField,
                $"the growth singleton table: start level {t.TbGrowthGlobal.StartLevel}; the per-round score limit (group s) is not in the client's code");
            Check(t.TbLevelExp.DataList.Count == 20 && t.TbLevelExp.Get(1).ExpToNext == 100 && t.TbLevelExp.Get(19).ExpToNext == 1900
                  && t.TbLevelExp.Get(20).ExpToNext == 0 && GrowthRules.MaxLevel == 20,
                $"the level table: {t.TbLevelExp.DataList.Count} levels, max level {GrowthRules.MaxLevel} (the highest level in the table)");
            var small = t.TbExpPack.GetOrDefault(GrowthRules.SmallPackId);
            var large = t.TbExpPack.GetOrDefault(GrowthRules.LargePackId);
            bool noRewardTable = GameTables.Schemas.All(s => s.FullName != "Growth.TbGameplayReward");
            Check(small != null && small.Price == 10 && small.Exp == 10 && large != null && large.Price == 90 && large.Exp == 100 && noRewardTable,
                "the exp packs match Growth.xlsx; the gameplay reward table (group s, server only) is not in the client's tables");
            string describe = GameTables.Describe();
            Check(describe.StartsWith("Loaded") && GameTables.Schemas.All(s => describe.Contains(s.FullName)), "Describe lists every table");
        }

        /// <summary>包里每张表的数据（带文件头），按数据文件名。</summary>
        static async UniTask<Dictionary<string, byte[]>> LoadBytesAsync()
        {
            var result = new Dictionary<string, byte[]>();
            using var scope = Services.Assets.CreateScope("TablesSmokeTest");
            foreach (var schema in GameTables.Schemas)
            {
                var asset = await scope.LoadAsync<TextAsset>(schema.Key, scope.Token);
                result[schema.File] = asset.bytes;
            }
            return result;
        }

        static void BuildGood(Dictionary<string, byte[]> bytes)
        {
            Debug.Log($"{Tag} -- BuildGood");
            var errors = new List<string>();
            var t = GameTables.Build(file => bytes[file], errors);
            Check(errors.Count == 0 && GameTables.Schemas.All(s => s.CountRows(t) == s.CountRows(GameTables.Current)) && t.TbLevelExp.Get(5).ExpToNext == 500,
                $"a set built from the packaged data equals Current ({errors.Count} error(s))");
            Check(!ReferenceEquals(t, GameTables.Current), "Build does not replace Current");

            errors.Clear();
            var missing = GameTables.Build(file => file == "growth_tbexppack" ? null : bytes[file], errors);
            Check(errors.Count == 0 && missing.TbExpPack.DataList.Count == 0 && missing.TbLevelExp.DataList.Count == GameTables.Current.TbLevelExp.DataList.Count,
                "a table without data is empty and is not an error; the others are fine");
        }

        static void BuildBroken(Dictionary<string, byte[]> bytes)
        {
            Debug.Log($"{Tag} -- BuildBroken");
            const string target = "growth_tblevelexp";
            Broken(bytes, target, b => { b[0] = (byte)'X'; return b; }, "not table data", "a wrong header marker");
            Broken(bytes, target, b => { b[4] ^= 0xff; return b; }, "structure hash", "a structure hash that does not match the code");
            Broken(bytes, target, b => b.Take(b.Length - 1).ToArray(), "", "data that ends early");
            Broken(bytes, target, b => b.Concat(new byte[] { 0 }).ToArray(), "left after reading", "extra bytes after the table");

            var errors = new List<string>();
            var t = GameTables.Build(file => file == "growth_tbgrowthglobal" ? Change(bytes[file], b => { b[4] ^= 0xff; return b; }) : bytes[file], errors);
            Check(errors.Count == 1 && t.TbGrowthGlobal.Data == null && t.TbGrowthGlobal.StartLevel == 0,
                "a broken singleton table gives default values (Data is null)");
        }

        static void Broken(Dictionary<string, byte[]> bytes, string target, Func<byte[], byte[]> change, string reason, string what)
        {
            var errors = new List<string>();
            var t = GameTables.Build(file => file == target ? Change(bytes[file], change) : bytes[file], errors);
            Check(errors.Count == 1 && errors[0].Contains("Growth.TbLevelExp") && errors[0].Contains(reason) && t.TbLevelExp.DataList.Count == 0
                  && t.TbExpPack.DataList.Count == GameTables.Current.TbExpPack.DataList.Count && t.TbGrowthGlobal.StartLevel == 1,
                $"{what}: only that table is empty, the others are fine ({(errors.Count > 0 ? errors[0] : "no error")})");
        }

        static byte[] Change(byte[] original, Func<byte[], byte[]> change) => change((byte[])original.Clone());

        static void MissingKeys()
        {
            Debug.Log($"{Tag} -- MissingKeys");
            // 走实际注册的 Reset 阶段，不调 DevResetReported：这个阶段在每次进 Play / 重新加载热更代码时由 CodeLoader 调。
            ResetReported();
            // 采集这一段的 [Table] 错误；LogScope 的 handler 只存行，回显要等它 Dispose（using 结束）以后。
            using var logs = new SmokeTest.LogScope();
            var levels = GameTables.Current.TbLevelExp;
            var first = levels.Get(999);
            int afterFirst = logs.Count(LogType.Error, "[Table]");
            var second = levels.Get(999);
            int afterSecond = logs.Count(LogType.Error, "[Table]");
            var silent = levels.GetOrDefault(997);
            int afterSilent = logs.Count(LogType.Error, "[Table]");
            var indexed = levels[998];
            int afterIndexed = logs.Count(LogType.Error, "[Table]");
            Check(first == null && second == null && afterFirst == 1 && afterSecond == 1, "Get with a missing key returns null and logs one [Table] error, only once per key");
            Check(silent == null && afterSilent == 1, "GetOrDefault with a missing key returns null without logging");
            Check(indexed == null && afterIndexed == 2 && levels[19] != null && levels[19].ExpToNext == 1900, "the indexer works like Get");
            // 再一次 Reset 阶段（相当于下一次进 Play）：同一个 key 又会报一次。
            ResetReported();
            var afterReset = levels.Get(999);
            Check(afterReset == null && logs.Count(LogType.Error, "[Table]") == afterIndexed + 1,
                "the [GameInit(GameInitStage.Reset)] stage clears what was reported: the same key is reported again");
        }

        /// <summary>
        /// 调 TableLog 上带 [GameInit(GameInitStage.Reset)] 的静态方法（就是 CodeLoader 在 Reset 阶段调的那个）。
        /// CodeLoader.Invoke 是私有的，测试里按属性找方法直接调。
        /// </summary>
        static void ResetReported()
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var method = typeof(TableLog).GetMethods(flags)
                .FirstOrDefault(m => m.GetCustomAttribute<GameInitAttribute>()?.Stage == GameInitStage.Reset);
            if (method == null) throw new InvalidOperationException("TableLog has no [GameInit(GameInitStage.Reset)] method.");
            method.Invoke(null, null);
        }

        /// <summary>示例表（Example.xlsx 的"说明"sheet 写着每一列是怎么填的）。</summary>
        static void Examples()
        {
            Debug.Log($"{Tag} -- Examples");
            var items = GameTables.Current.TbItem;
            var potion = items.Get(1001);
            var sword = items.Get(1002);
            var crown = items.Get(1003);
            var gem = items.Get(1004);
            Check(potion != null && sword != null && crown != null && gem != null
                  && potion.Quality == Quality.White && sword.Quality == Quality.Blue && crown.Quality == Quality.Gold && gem.Quality == Quality.Purple,
                "enum: an alias (白), a name (Blue) and a value (5) all fill an enum field");
            Check(potion != null && potion.Flags == (ItemFlags.Tradable | ItemFlags.Stackable) && potion.Flags.HasFlag(ItemFlags.Stackable)
                  && crown != null && crown.Flags == ItemFlags.Bound && gem != null && gem.Flags == (ItemFlags.Tradable | ItemFlags.Stackable),
                "flags enum: 可交易|可堆叠 combines two flags (by alias or by name)");

            var shops = GameTables.Current.TbShop;
            var first = shops.Get(1);
            var second = shops.Get(2);
            var third = shops.Get(3);
            Check(first != null && first.Price.Currency == Currency.Gold && first.Price.Amount == 50
                  && second != null && second.Price.Currency == Currency.Diamond && second.Price.Amount == 30 && third != null && third.Price.Amount == 1000,
                "a struct filled across columns (price: currency + amount, with an enum inside)");
            Check(second != null && second.FirstBuyGift.ItemId == 1001 && second.FirstBuyGift.Count == 5,
                "a struct filled in one cell (first_buy_gift: 1001,5)");
            Check(first != null && first.Bundle.Count == 0 && third != null && third.Bundle.Count == 2
                  && third.Bundle[0].ItemId == 1001 && third.Bundle[0].Count == 10 && third.Bundle[1].ItemId == 1004 && third.Bundle[1].Count == 2,
                "a list of structs in one cell (bundle: 1001,10;1004,2; empty = empty list)");
            Check(third != null && third.ItemId_Ref == gem && gem != null && third.ItemId_Ref.MaxStack == 999 && third.Bundle[1].ItemId_Ref == gem
                  && shops.DataList.All(s => s.ItemId_Ref != null && s.FirstBuyGift.ItemId_Ref != null),
                "#ref generates an xxx_Ref field that points at the row (also inside structs)");
        }

        static void Header()
        {
            Debug.Log($"{Tag} -- Header");
            var data = TableData.WithHeader(0x12345678u, new byte[] { 1, 2, 3 });
            Check(data.Length == TableData.HeaderSize + 3 && TableData.TryReadHash(data, out uint hash) && hash == 0x12345678u && data[TableData.HeaderSize] == 1,
                "the header round-trips (marker + structure hash, little-endian, 8 bytes)");
            Check(!TableData.TryReadHash(new byte[] { 1, 2, 3 }, out _) && !TableData.TryReadHash(null, out _), "short or missing data has no header");
            Check(GameTables.Schemas.All(s => s.Key.StartsWith("Config/Table/") && s.Key.EndsWith(s.FullName.Replace('.', '/'))),
                "every table's key is Config/Table/ + its full name");
        }

        static void Check(bool ok, string message) => SmokeTest.Check(Tag, ok, message);
    }
}
