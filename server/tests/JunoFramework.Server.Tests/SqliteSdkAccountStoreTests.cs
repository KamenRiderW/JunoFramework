using Microsoft.Data.Sqlite;
using JunoFramework.Server.Hosting;
using JunoFramework.Server.Logic;
using JunoFramework.Server.Logic.Login.Sdk;

namespace JunoFramework.Server.Tests;

/// <summary>
/// SDK 账号的 SQLite 存储（宿主的 SqliteSdkAccountStore，临时文件）：建账号和同名、发令牌和换令牌一步完成（失败什么都不变）、票据只能取一次、
/// 清过期的、删账号连带令牌和票据、重新打开还在、旧版本（1）的库自动升级、不认识的版本不启动、WAL 开着。
/// </summary>
public class SqliteSdkAccountStoreTests
{
    static SdkTokenRecord Token(string hash, long account, long expires = long.MaxValue) => new() { TokenHash = hash, AccountId = account, ExpiresAtMs = expires };

    static SdkTicketRecord Ticket(string hash, long account, long expires = long.MaxValue) => new() { TicketHash = hash, AccountId = account, ExpiresAtMs = expires };

    static SdkAccountRecord NewAccount(ISdkAccountStore store, string name) =>
        store.Create(new SdkAccountRecord { Account = name, PasswordHash = "hash", CreatedAtMs = 1 });

    [Fact]
    public void CreatesAccountsFrom10001AndRefusesATakenName()
    {
        using var file = new TempSqliteFile();
        var store = new SqliteSdkAccountStore(file.Path, new ListLog());
        var alice = NewAccount(store, "alice");
        Assert.Equal(10001, alice.Id);
        Assert.Equal(10002, NewAccount(store, "bob").Id);
        Assert.Equal("alice", store.Load(10001)!.Account);
        Assert.Equal(10001, store.FindByAccount("alice")!.Id);
        Assert.Null(store.FindByAccount("nobody"));
        Assert.Throws<SdkAccountNameTakenException>(() => NewAccount(store, "alice"));
    }

    [Fact]
    public void IssuesAndReplacesTokensInOneStep()
    {
        using var file = new TempSqliteFile();
        var store = new SqliteSdkAccountStore(file.Path, new ListLog());
        long id = NewAccount(store, "alice").Id;
        Assert.True(store.IssueTokens(null, Token("t1", id), Ticket("k1", id)));
        Assert.Equal(id, store.FindToken("t1")!.AccountId);

        Assert.True(store.IssueTokens("t1", Token("t2", id), Ticket("k2", id))); // 刷新：旧的删掉、新的写上
        Assert.Null(store.FindToken("t1"));
        Assert.NotNull(store.FindToken("t2"));

        Assert.False(store.IssueTokens("t1", Token("t3", id), Ticket("k3", id))); // 旧令牌已经不在了：什么都不写
        Assert.Null(store.FindToken("t3"));
        Assert.Null(store.TakeTicket("k3"));
        Assert.NotNull(store.TakeTicket("k1"));
        Assert.NotNull(store.TakeTicket("k2"));
    }

    [Fact]
    public void AFailedIssueChangesNothing()
    {
        using var file = new TempSqliteFile();
        var store = new SqliteSdkAccountStore(file.Path, new ListLog());
        long id = NewAccount(store, "alice").Id;
        Assert.True(store.IssueTokens(null, Token("old", id), Ticket("k1", id)));
        file.Execute("CREATE TRIGGER fail_tickets BEFORE INSERT ON tickets BEGIN SELECT RAISE(ABORT, 'test failure'); END;"); // 写票据那一步出错

        Assert.Throws<SqliteException>(() => store.IssueTokens("old", Token("new", id), Ticket("k2", id)));
        Assert.NotNull(store.FindToken("old")); // 旧令牌还在：客户端留着它，下次照样能自动登录
        Assert.Null(store.FindToken("new"));
    }

    [Fact]
    public async Task ATicketCanBeTakenOnlyOnce()
    {
        using var file = new TempSqliteFile();
        var store = new SqliteSdkAccountStore(file.Path, new ListLog());
        long id = NewAccount(store, "alice").Id;
        Assert.True(store.IssueTokens(null, Token("t1", id), Ticket("k1", id, expires: 1234)));
        var taken = store.TakeTicket("k1");
        Assert.NotNull(taken);
        Assert.Equal(id, taken.AccountId);
        Assert.Equal(1234, taken.ExpiresAtMs);
        Assert.Null(store.TakeTicket("k1"));

        Assert.True(store.IssueTokens(null, Token("t2", id), Ticket("k2", id)));
        using var start = new Barrier(2);
        var takes = new[]
        {
            Task.Run(() => { start.SignalAndWait(); return store.TakeTicket("k2"); }),
            Task.Run(() => { start.SignalAndWait(); return store.TakeTicket("k2"); }),
        };
        var results = await Task.WhenAll(takes).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Single(results, r => r != null); // 同时取：只有一个取到
    }

    [Fact]
    public void DeleteExpiredRemovesExpiredTokensAndTickets()
    {
        using var file = new TempSqliteFile();
        var store = new SqliteSdkAccountStore(file.Path, new ListLog());
        long id = NewAccount(store, "alice").Id;
        Assert.True(store.IssueTokens(null, Token("t1", id, 100), Ticket("k1", id, 100)));
        Assert.True(store.IssueTokens(null, Token("t2", id, 200), Ticket("k2", id, 200)));
        Assert.Equal(2, store.DeleteExpired(100)); // 正好到期的也算
        Assert.Null(store.FindToken("t1"));
        Assert.Null(store.TakeTicket("k1"));
        Assert.NotNull(store.FindToken("t2"));
        Assert.NotNull(store.TakeTicket("k2"));
    }

    [Fact]
    public void DeletingAnAccountRemovesItsTokensAndTickets()
    {
        using var file = new TempSqliteFile();
        var store = new SqliteSdkAccountStore(file.Path, new ListLog());
        long alice = NewAccount(store, "alice").Id;
        long bob = NewAccount(store, "bob").Id;
        Assert.True(store.IssueTokens(null, Token("ta", alice), Ticket("ka", alice)));
        Assert.True(store.IssueTokens(null, Token("tb", bob), Ticket("kb", bob)));
        Assert.True(store.Delete(alice));
        Assert.False(store.Delete(alice));
        Assert.Null(store.Load(alice));
        Assert.Null(store.FindToken("ta"));
        Assert.Null(store.TakeTicket("ka"));
        Assert.NotNull(store.FindToken("tb"));
        Assert.True(store.DeleteToken("tb"));
        Assert.False(store.DeleteToken("tb"));
    }

    [Fact]
    public void DataSurvivesReopening()
    {
        using var file = new TempSqliteFile();
        var first = new SqliteSdkAccountStore(file.Path, new ListLog());
        long id = NewAccount(first, "alice").Id;
        Assert.True(first.IssueTokens(null, Token("t1", id), Ticket("k1", id)));

        var log = new ListLog();
        var reopened = new SqliteSdkAccountStore(file.Path, log);
        Assert.Equal(id, reopened.FindByAccount("alice")!.Id);
        Assert.NotNull(reopened.FindToken("t1"));
        Assert.NotNull(reopened.TakeTicket("k1"));
        Assert.Equal(id + 1, NewAccount(reopened, "bob").Id);
        Assert.Empty(log.Lines); // 已经是新版本：不升级、WAL 开着，不打日志
        Assert.Equal("wal", file.Scalar("PRAGMA journal_mode;"));
    }

    [Fact]
    public void UpgradesAVersion1Database()
    {
        using var file = new TempSqliteFile();
        // 较早的表结构（没有 tickets）
        file.Execute(@"CREATE TABLE accounts (id INTEGER PRIMARY KEY AUTOINCREMENT, account TEXT NOT NULL UNIQUE, password_hash TEXT NOT NULL, created_at INTEGER NOT NULL);
            CREATE TABLE tokens (token_hash TEXT PRIMARY KEY, account_id INTEGER NOT NULL, expires_at INTEGER NOT NULL);
            CREATE INDEX tokens_by_account ON tokens (account_id);
            INSERT INTO sqlite_sequence (name, seq) VALUES ('accounts', 10000);
            INSERT INTO accounts (account, password_hash, created_at) VALUES ('old_user', 'hash', 1);
            INSERT INTO tokens (token_hash, account_id, expires_at) VALUES ('old_token', 10001, 9999999999999);
            PRAGMA user_version = 1;");

        var log = new ListLog();
        var store = new SqliteSdkAccountStore(file.Path, log);
        Assert.Contains(log.Lines, l => l.StartsWith("INFO [Sdk]") && l.Contains("from version 1 to 2"));
        Assert.Equal(2L, file.Scalar("PRAGMA user_version;"));
        Assert.Equal(10001, store.FindByAccount("old_user")!.Id); // 原来的数据都在
        Assert.True(store.IssueTokens("old_token", Token("new_token", 10001), Ticket("k1", 10001)));
        Assert.NotNull(store.TakeTicket("k1"));
        Assert.Equal(10002, NewAccount(store, "new_user").Id);
    }

    [Fact]
    public void RefusesAnUnknownSchemaVersion()
    {
        using var file = new TempSqliteFile();
        file.Execute("CREATE TABLE something (x INTEGER); PRAGMA user_version = 99;");
        var e = Assert.Throws<InvalidOperationException>(() => new SqliteSdkAccountStore(file.Path, new ListLog()));
        Assert.Contains("schema version 99", e.Message);
        Assert.Contains("players.db", e.Message); // 提示要和玩家库一起删
        Assert.Contains("10001", e.Message);
    }
}

/// <summary>临时的 SQLite 文件（用完删掉，连带 -wal、-shm）。</summary>
sealed class TempSqliteFile : IDisposable
{
    public TempSqliteFile()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"junoframework-test-{Guid.NewGuid():N}.db");
    }

    public string Path { get; }

    public void Execute(string sql)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public object? Scalar(string sql)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path }.ToString());
        connection.Open();
        return connection;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools(); // 连接池里还开着的连接会占着文件
        foreach (string suffix in new[] { "", "-wal", "-shm" })
        {
            try
            {
                File.Delete(Path + suffix);
            }
            catch (IOException)
            {
                // 删不掉就留在临时目录里，不影响测试结果
            }
        }
    }
}

/// <summary>记下日志的 ILogicLog（"INFO …"、"WARN …"、"ERROR …"，线程安全）。</summary>
sealed class ListLog : ILogicLog
{
    readonly List<string> _lines = new();

    public IReadOnlyList<string> Lines
    {
        get
        {
            lock (_lines) return _lines.ToList();
        }
    }

    public void Info(string message) => Add("INFO " + message);
    public void Warn(string message) => Add("WARN " + message);
    public void Error(string message) => Add("ERROR " + message);

    void Add(string line)
    {
        lock (_lines) _lines.Add(line);
    }
}
