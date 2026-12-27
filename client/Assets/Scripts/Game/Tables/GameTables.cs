using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using Luban;
using JunoFramework.Core.Assets;
using JunoFramework.Core.Diagnostics;
using JunoFramework.Game.HotUpdate;
using JunoFramework.Game.Localization;
using JunoFramework.Generated;
using UnityEngine;

namespace JunoFramework.Game.Tables
{
    /// <summary>
    /// 表格的统一入口：第一次进场景前把所有表读进来，之后业务代码都从这里读表。
    /// 细节见 docs/modules/tables-text-and-localization.md。例：GameTables.Current.TbLevelExp.Get(3)、GameTables.Current.TbGrowthGlobal.StartLevel。
    /// 表格是 Tables/ 下的 xlsx 用 Luban 转出来的（docs/modules/tables-text-and-localization.md），数据在 Config 分组（常驻层），读表代码是生成的 ConfigTables。
    /// - 加载：第一次进场景时由 SceneLoader 调 EnsureLoadedAsync（热更入口用 SceneLoader.AddGlobalContent 挂上的；下载阶段已经带上了 Config 分组），
    ///  全部读出来、常驻；原始数据读完就释放。读完把文本表交给 GameText（GameText 随包，引用不到读表代码）。
    /// - 出错（本地配置类失败，只打日志跳过）：某张表加载失败、不是表格数据、结构 hash 和代码对不上、读完字节没用完 → 打 [Table] 错误、这张表当空表，
    ///   其余照常；开发者模式下弹详情和 Retry / Continue。Get 找不到 key 打一次错误、返回 null（GetOrDefault 不打）。
    /// - 加载之前用 Current：打一次错误、给空表。
    /// 仅限主线程。开发者面板的 "Tables" 显示 Describe()。
    /// </summary>
    public static class GameTables
    {
        static ConfigTables _current;
        static ConfigTables _empty;
        static bool _reportedEarlyUse;
        static readonly List<string> Errors = new List<string>();
        static readonly Dictionary<string, int> Sizes = new Dictionary<string, int>();
        static double _loadMilliseconds;
        static Dictionary<string, TableSchema> _byFile;

        /// <summary>表已经读过了（有错的表是空表，也算读过）。</summary>
        public static bool IsLoaded => _current != null;

        /// <summary>所有表。加载之前用会打一次 [Table] 错误、给空表。</summary>
        public static ConfigTables Current
        {
            get
            {
                if (_current != null) return _current;
                if (!_reportedEarlyUse)
                {
                    _reportedEarlyUse = true;
                    GameLog.Error("[Table] GameTables.Current was used before the tables were loaded; using empty tables.");
                }
                return _empty ??= new ConfigTables(_ => null, null);
            }
        }

        /// <summary>
        /// 表格数据的版本（单例表 Version.TbVersion）：发新版本时改，客户端和服务器的表格一起发；
        /// 登录时和服务器的比，对不上两边各打一条警告。还没读表、表里没有时是空字符串。
        /// </summary>
        public static string DataVersion => _current?.TbVersion.Version ?? "";

        /// <summary>每张表的约定（生成的 TableSchemas）。</summary>
        public static IReadOnlyList<TableSchema> Schemas => TableSchemas.All;

        /// <summary>还没读表时，第一次进场景的下载阶段要带上的 key（读过以后是空的）。</summary>
        public static IReadOnlyList<string> PendingKeys => _current != null ? Array.Empty<string>() : TableSchemas.All.Select(s => s.Key).ToArray();

        /// <summary>上一次加载的错误（没有错时为空）。</summary>
        public static IReadOnlyList<string> LastErrors => Errors;

        /// <summary>
        /// 第一次进场景前由 SceneLoader 调：读出所有表、常驻。已经读过时什么都不做。
        /// 有错时打 [Table] 错误，开发者模式下问 Retry / Continue（普通模式直接继续，有错的表是空表）。
        /// </summary>
        internal static async UniTask EnsureLoadedAsync(IAssetManager assets, CancellationToken ct)
        {
            if (_current != null || assets == null) return;
            while (true)
            {
                var watch = Stopwatch.StartNew();
                var errors = new List<string>();
                var bytes = await LoadBytesAsync(assets, errors, ct);
                var tables = Build(file => bytes.TryGetValue(file, out var b) ? b : null, errors);
                watch.Stop();

                if (errors.Count > 0)
                {
                    string details = string.Join("\n", errors);
                    GameLog.Error($"[Table] {errors.Count} table problem(s); those tables are empty:\n{details}");
                    int choice = await DevHooks.AskAsync("Tables failed to load", details, DevHooks.RetryContinueButtons, 1, ct);
                    if (choice == 0) continue;
                }

                _current = tables;
                GameText.SetTable(new TextTableSource(tables.TbText));
                Errors.Clear();
                Errors.AddRange(errors);
                Sizes.Clear();
                foreach (var pair in bytes) Sizes[pair.Key] = pair.Value.Length;
                _loadMilliseconds = watch.Elapsed.TotalMilliseconds;
                GameLog.Info("[Table] " + Describe());
                return;
            }
        }

        static async UniTask<Dictionary<string, byte[]>> LoadBytesAsync(IAssetManager assets, List<string> errors, CancellationToken ct)
        {
            var result = new Dictionary<string, byte[]>();
            // 作用域只在读的时候用：数据复制出来就释放，原始的包不留在内存里。
            using var scope = assets.CreateScope("Tables");
            var schemas = TableSchemas.All;
            var loads = new UniTask<TextAsset>[schemas.Count];
            for (int i = 0; i < schemas.Count; i++) loads[i] = LoadOneAsync(scope, schemas[i], errors, ct);
            var assetsLoaded = await UniTask.WhenAll(loads);
            for (int i = 0; i < schemas.Count; i++)
                if (assetsLoaded[i] != null) result[schemas[i].File] = assetsLoaded[i].bytes;
            return result;
        }

        static async UniTask<TextAsset> LoadOneAsync(AssetScope scope, TableSchema schema, List<string> errors, CancellationToken ct)
        {
            try
            {
                return await scope.LoadAsync<TextAsset>(schema.Key, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                errors.Add($"{schema.FullName} ({schema.Key}): could not load the data ({e.Message})");
                return null;
            }
        }

        /// <summary>
        /// 用给定的数据建一套表（纯函数，不打日志、不改 Current；测试也用它）。source 按数据文件名给带文件头的数据，null = 没有数据（这张表空着，不算错）。
        /// 不是表格数据、结构 hash 不对、读表出错、字节没用完的表是空表，原因加进 errors。
        /// </summary>
        public static ConfigTables Build(Func<string, byte[]> source, ICollection<string> errors)
        {
            _byFile ??= TableSchemas.All.ToDictionary(s => s.File);
            return new ConfigTables(file =>
            {
                var bytes = source(file);
                if (bytes == null) return null;
                if (!TableData.TryReadHash(bytes, out uint hash))
                    throw new InvalidDataException("not table data (no PWTB header; convert the tables again)");
                if (!_byFile.TryGetValue(file, out var schema))
                    throw new InvalidDataException("the code does not know this table");
                if (hash != schema.Hash)
                    throw new InvalidDataException($"the structure hash {hash:x8} does not match the code ({schema.Hash:x8}): the data was converted from a different table structure");
                return new ByteBuf(bytes, TableData.HeaderSize, bytes.Length);
            }, (file, e) => errors?.Add($"{(_byFile.TryGetValue(file, out var s) ? $"{s.FullName} ({s.Key})" : file)}: {e.Message}"));
        }

        // 每次启动最先回到没读过的状态（也兼容关闭 Domain Reload 时静态数据跨 Play 保留）。
        [GameInit(GameInitStage.Reset)]
        static void ResetOnLoad()
        {
            _current = null;
            _reportedEarlyUse = false;
            Errors.Clear();
            Sizes.Clear();
            _loadMilliseconds = 0;
        }

        /// <summary>文本表交给 GameText 的样子。</summary>
        sealed class TextTableSource : ITextTable
        {
            readonly JunoFramework.Generated.Text.TbText _table;

            public TextTableSource(JunoFramework.Generated.Text.TbText table) => _table = table;

            public string Name => "Text.TbText";
            public int RowCount => _table.DataList.Count;
            public IReadOnlyList<string> Languages => TextColumns.Languages;
            public Dictionary<string, string> Build(string language) => TextColumns.Build(_table, language);
        }

        /// <summary>开发者面板显示的说明：读过没有、每张表的行数和大小、错误。</summary>
        public static string Describe()
        {
            var sb = new StringBuilder();
            if (_current == null)
            {
                sb.AppendLine($"Not loaded yet ({TableSchemas.All.Count} table(s) in the code).");
                return sb.ToString().TrimEnd();
            }
            sb.AppendLine($"Loaded {TableSchemas.All.Count} table(s), {Sizes.Values.Sum()} bytes, in {_loadMilliseconds:F1} ms. Data version: {(DataVersion.Length > 0 ? DataVersion : "(none)")}.");
            foreach (var schema in TableSchemas.All)
            {
                string size = Sizes.TryGetValue(schema.File, out int b) ? $"{b} B" : "no data";
                sb.AppendLine($"{schema.FullName} ({schema.Mode}): {schema.CountRows(_current)} row(s), {size}, hash {schema.Hash:x8}");
            }
            if (Errors.Count > 0) sb.AppendLine("Errors:\n" + string.Join("\n", Errors));
            return sb.ToString().TrimEnd();
        }
    }
}
