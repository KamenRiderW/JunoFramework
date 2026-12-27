using Google.Protobuf;
using Microsoft.Data.Sqlite;
using JunoFramework.Server.Hosting;
using JunoFramework.Server.Logic.Growth;
using JunoFramework.Server.Logic.Players;

namespace JunoFramework.Server.Tests;

/// <summary>
/// 玩家数据的 SQLite 存储（宿主的 SqlitePlayerStore，临时文件）：新库是版本 2、各模块一行；保存只写列出的模块、
/// 中途出错什么都不变；删账号连带模块；重新打开还在；版本 1 的库先备份、再把成长搬进模块表，升级中途出错整个回滚、马上重试时备份不重名；不认识的版本不启动。
/// </summary>
public class SqlitePlayerStoreTests
{
    static PlayerRecord NewRecord(string account, params (string module, byte[] data)[] modules)
    {
        var record = new PlayerRecord { Account = account, Name = account, CreatedAtMs = 1, LastLoginAtMs = 2, DedupReplies = new byte[] { 9 } };
        foreach (var (module, data) in modules) record.Modules[module] = data;
        return record;
    }

    [Fact]
    public void ANewFileIsVersion2AndKeepsEachModuleInItsOwnRow()
    {
        using var file = new TempSqliteFile();
        long id;
        using (var store = new SqlitePlayerStore(file.Path, new ListLog()))
        {
            id = store.Create(NewRecord("alice", ("a", new byte[] { 1 }), ("b", new byte[] { 2, 2 }))).Id;
            Assert.Equal(1001, id);
            var loaded = store.Load(id)!;
            Assert.Equal("alice", loaded.Account);
            Assert.Equal(new byte[] { 9 }, loaded.DedupReplies);
            Assert.Equal(new byte[] { 1 }, loaded.Modules["a"]);
            Assert.Equal(new byte[] { 2, 2 }, loaded.Modules["b"]);
            Assert.Equal(id, store.FindByAccount("alice")!.Id);
            Assert.Null(store.FindByAccount("nobody"));
            Assert.Throws<InvalidOperationException>(() => store.Create(NewRecord("alice")));
        }
        Assert.Equal(2L, file.Scalar("PRAGMA user_version;"));
        Assert.Equal(2L, file.Scalar("SELECT COUNT(*) FROM player_modules;"));
        using (var reopened = new SqlitePlayerStore(file.Path, new ListLog()))
        {
            Assert.Equal(new byte[] { 2, 2 }, reopened.Load(id)!.Modules["b"]); // 重新打开还在
            Assert.Equal(id + 1, reopened.Create(NewRecord("bob")).Id);
        }
    }

    [Fact]
    public void SaveWritesTheListedModulesOnly()
    {
        using var file = new TempSqliteFile();
        using var store = new SqlitePlayerStore(file.Path, new ListLog());
        var record = store.Create(NewRecord("alice", ("a", new byte[] { 1 }), ("b", new byte[] { 2 })));
        record.LoginCount = 5;
        record.Modules["a"] = new byte[] { 10 };
        record.Modules["b"] = new byte[] { 20 }; // 改了但没列出来
        record.Modules["c"] = new byte[] { 30 };
        store.Save(record, new[] { "a", "c" });
        var loaded = store.Load(record.Id)!;
        Assert.Equal(5, loaded.LoginCount);
        Assert.Equal(new byte[] { 10 }, loaded.Modules["a"]);
        Assert.Equal(new byte[] { 2 }, loaded.Modules["b"]);
        Assert.Equal(new byte[] { 30 }, loaded.Modules["c"]);
        Assert.Throws<InvalidOperationException>(() => store.Save(record, new[] { "missing" }));
    }

    [Fact]
    public void ASaveThatFailsHalfWayChangesNothing()
    {
        using var file = new TempSqliteFile();
        using var store = new SqlitePlayerStore(file.Path, new ListLog());
        var record = store.Create(NewRecord("alice", ("a", new byte[] { 1 })));
        // 写新模块的那一步出错（测试自己在库上加的触发器；正式代码里没有测试口子）
        file.Execute("CREATE TRIGGER fail_new_module BEFORE INSERT ON player_modules WHEN NEW.module = 'boom' BEGIN SELECT RAISE(ABORT, 'test: simulated failure'); END;");
        record.LoginCount = 7;
        record.DedupLastRequestId = 42;
        record.Modules["a"] = new byte[] { 11 };
        record.Modules["boom"] = new byte[] { 99 };
        Assert.Throws<SqliteException>(() => store.Save(record, new[] { "a", "boom" }));
        var loaded = store.Load(record.Id)!;
        Assert.Equal(0, loaded.LoginCount); // players 那一行没写上
        Assert.Equal(0u, loaded.DedupLastRequestId);
        Assert.Equal(new byte[] { 1 }, loaded.Modules["a"]); // 先写的模块也回滚了
        Assert.False(loaded.Modules.ContainsKey("boom"));

        record.Modules.Remove("boom");
        store.Save(record, new[] { "a" }); // 之后照常能存
        Assert.Equal(7, store.Load(record.Id)!.LoginCount);
    }

    [Fact]
    public void DeletingAnAccountDeletesItsModules()
    {
        using var file = new TempSqliteFile();
        using var store = new SqlitePlayerStore(file.Path, new ListLog());
        store.Create(NewRecord("alice", ("a", new byte[] { 1 }), ("b", new byte[] { 2 })));
        var bob = store.Create(NewRecord("bob", ("a", new byte[] { 3 })));
        Assert.True(store.Delete("alice"));
        Assert.False(store.Delete("alice"));
        Assert.Null(store.FindByAccount("alice"));
        Assert.Equal(1L, file.Scalar("SELECT COUNT(*) FROM player_modules;"));
        Assert.Equal(new byte[] { 3 }, store.Load(bob.Id)!.Modules["a"]);
    }

    /// <summary>之前的表结构：成长是 players 的三列。两个玩家：old_one（7 级、30 经验、1234 金币）、old_two。</summary>
    static void CreateVersion1(TempSqliteFile file)
    {
        file.Execute(@"CREATE TABLE players (
                id INTEGER PRIMARY KEY AUTOINCREMENT, account TEXT NOT NULL UNIQUE, password_hash TEXT, name TEXT NOT NULL,
                level INTEGER NOT NULL, exp INTEGER NOT NULL, gold INTEGER NOT NULL, login_count INTEGER NOT NULL,
                created_at INTEGER NOT NULL, last_login_at INTEGER NOT NULL, dedup_session TEXT, dedup_last_request INTEGER NOT NULL, dedup_replies BLOB);
            INSERT INTO sqlite_sequence (name, seq) VALUES ('players', 1000);
            INSERT INTO players (account, password_hash, name, level, exp, gold, login_count, created_at, last_login_at, dedup_session, dedup_last_request, dedup_replies)
                VALUES ('old_one', 'hash', 'Old One', 7, 30, 1234, 3, 1, 2, 'session', 5, NULL);
            INSERT INTO players (account, password_hash, name, level, exp, gold, login_count, created_at, last_login_at, dedup_session, dedup_last_request, dedup_replies)
                VALUES ('old_two', NULL, 'Old Two', 1, 0, 0, 1, 1, 2, NULL, 0, NULL);
            PRAGMA user_version = 1;");
    }

    static string BackupPattern(TempSqliteFile file) => Path.GetFileNameWithoutExtension(file.Path) + ".v1-*.bak";

    static string[] Backups(TempSqliteFile file) => Directory.GetFiles(Path.GetDirectoryName(file.Path)!, BackupPattern(file));

    static void DeleteBackups(TempSqliteFile file)
    {
        SqliteConnection.ClearAllPools();
        foreach (string backup in Backups(file))
        {
            try
            {
                File.Delete(backup);
            }
            catch (IOException)
            {
                // 删不掉就留在临时目录里
            }
        }
    }

    [Fact]
    public void AVersion1FileIsBackedUpThenTheGrowthColumnsMoveIntoModules()
    {
        using var file = new TempSqliteFile();
        CreateVersion1(file);
        var log = new ListLog();
        try
        {
            using (var store = new SqlitePlayerStore(file.Path, log))
            {
                var one = store.FindByAccount("old_one")!;
                Assert.Equal(1001, one.Id);
                Assert.Equal(3, one.LoginCount);
                Assert.Equal("session", one.DedupSessionId);
                Assert.Equal(5u, one.DedupLastRequestId);
                var growth = GrowthSave.Parser.ParseFrom(one.Modules["growth"]);
                Assert.Equal((7, 30, 1234L), (growth.Level, growth.Exp, growth.Gold));
                Assert.Equal(1, GrowthSave.Parser.ParseFrom(store.FindByAccount("old_two")!.Modules["growth"]).Level);
                Assert.Equal(1003, store.Create(NewRecord("new_one")).Id); // 编号接着往下
            }
            Assert.Equal(2L, file.Scalar("PRAGMA user_version;"));
            Assert.Equal(0L, file.Scalar("SELECT COUNT(*) FROM pragma_table_info('players') WHERE name IN ('level', 'exp', 'gold');"));
            Assert.Contains(log.Lines, l => l.StartsWith("INFO [Store]") && l.Contains("from version 1 to 2") && l.Contains("2 player(s)"));

            // 备份是版本 1 的原样
            string backup = Assert.Single(Backups(file));
            Assert.Contains(log.Lines, l => l.Contains(backup));
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backup }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT (SELECT user_version FROM pragma_user_version), (SELECT gold FROM players WHERE account = 'old_one');";
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal((1L, 1234L), (reader.GetInt64(0), reader.GetInt64(1)));
        }
        finally
        {
            DeleteBackups(file);
        }
    }

    [Fact]
    public void AVersion1UpgradeThatFailsHalfWayIsRolledBackAndCanBeRetriedAtOnce()
    {
        using var file = new TempSqliteFile();
        CreateVersion1(file);
        file.Execute("CREATE INDEX players_level ON players (level);"); // 被索引的列去不掉：升级在搬完成长以后、去掉三列时出错
        var log = new ListLog();
        try
        {
            var e = Assert.Throws<InvalidOperationException>(() => new SqlitePlayerStore(file.Path, log));
            Assert.Contains("failed and was rolled back", e.Message);
            Assert.Equal(1L, file.Scalar("PRAGMA user_version;"));
            Assert.Equal(0L, file.Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name = 'player_modules';"));
            Assert.Equal(3L, file.Scalar("SELECT COUNT(*) FROM pragma_table_info('players') WHERE name IN ('level', 'exp', 'gold');"));
            Assert.Equal(1234L, file.Scalar("SELECT gold FROM players WHERE account = 'old_one';"));
            Assert.DoesNotContain(log.Lines, l => l.Contains("upgraded"));

            // 查清以后马上重启（备份文件名原来只到秒，同一秒里重试时 VACUUM INTO 报"文件已存在"）
            file.Execute("DROP INDEX players_level;");
            using (var store = new SqlitePlayerStore(file.Path, log))
                Assert.Equal(1234L, GrowthSave.Parser.ParseFrom(store.FindByAccount("old_one")!.Modules["growth"]).Gold);
            Assert.Equal(2L, file.Scalar("PRAGMA user_version;"));
            Assert.Equal(2, Backups(file).Length);
        }
        finally
        {
            DeleteBackups(file);
        }
    }

    [Fact]
    public void RefusesAnUnknownSchemaVersion()
    {
        using var file = new TempSqliteFile();
        file.Execute("CREATE TABLE something (x INTEGER); PRAGMA user_version = 3;");
        var e = Assert.Throws<InvalidOperationException>(() => new SqlitePlayerStore(file.Path, new ListLog()));
        Assert.Contains("schema version 3", e.Message);
    }
}
