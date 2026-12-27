using Microsoft.Data.Sqlite;
using JunoFramework.Server.Logic;
using JunoFramework.Server.Logic.Login.Sdk;

namespace JunoFramework.Server.Hosting;

/// <summary>
/// SDK 账号存在 SQLite：独立的文件 sdk_accounts.db（在 GameServer:DataFolder 下，不进 git），以后 SDK 服务拆出去不用迁数据。
/// 表 accounts（编号从 10001 开始，就是给游戏的 userId）、tokens（长期令牌，只存 SHA-256）、tickets（给游戏登录的一次性票据，只存 SHA-256）；
/// 表结构的版本在 PRAGMA user_version：1 = 没有 tickets（较早的表结构），2 = 现在的。打开 1 的库时自动加上 tickets（只加不改，数据不动）。
/// **线程安全**：SDK 的 HTTP 请求在请求线程上并发调，游戏登录的验证在逻辑线程上调，所以每次操作开一个连接（Microsoft.Data.Sqlite 自带连接池），
/// 不像玩家数据那样一条连接一直开着。WAL 模式下读写可以同时进行，写和写由 SQLite 排队（开库时核对 WAL 真的开了，没开打警告）。
/// 要一起成的几步（发令牌、删账号、清过期的）放在一个事务里。
/// </summary>
public sealed class SqliteSdkAccountStore : ISdkAccountStore
{
    const int SchemaVersion = 2;
    const int SqliteConstraintUnique = 2067; // SQLITE_CONSTRAINT_UNIQUE（扩展错误码）

    const string TicketsTable = @"CREATE TABLE tickets (
                ticket_hash TEXT PRIMARY KEY,
                account_id INTEGER NOT NULL,
                expires_at INTEGER NOT NULL);
              CREATE INDEX tickets_by_account ON tickets (account_id);";

    readonly string _connectionString;

    public SqliteSdkAccountStore(string path, ILogicLog log)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
        using var connection = Open();
        string mode = Convert.ToString(Scalar(connection, null, "PRAGMA journal_mode = WAL;")) ?? "";
        if (!string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
            log.Warn($"[Sdk] {path}: journal mode is '{mode}', not WAL (the file system may not support it): reads wait for writes, SDK requests and game logins may be slower");
        long version = (long)Scalar(connection, null, "PRAGMA user_version;")!;
        if (version == SchemaVersion) return;
        using var transaction = connection.BeginTransaction();
        if (version == 0)
        {
            Execute(connection, transaction, @"CREATE TABLE accounts (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                account TEXT NOT NULL UNIQUE,
                password_hash TEXT NOT NULL,
                created_at INTEGER NOT NULL);
              CREATE TABLE tokens (
                token_hash TEXT PRIMARY KEY,
                account_id INTEGER NOT NULL,
                expires_at INTEGER NOT NULL);
              CREATE INDEX tokens_by_account ON tokens (account_id);
              INSERT INTO sqlite_sequence (name, seq) VALUES ('accounts', 10000);" + TicketsTable);
        }
        else if (version == 1)
        {
            Execute(connection, transaction, TicketsTable);
            log.Info($"[Sdk] {path}: upgraded the schema from version 1 to {SchemaVersion} (added the tickets table)");
        }
        else
        {
            throw new InvalidOperationException(
                $"{path}: schema version {version}, this server knows up to {SchemaVersion} (a newer server wrote it?). It is development data: either use a newer server, " +
                "or stop the server and delete it together with players.db. Deleting only this file restarts SDK account numbers at 10001, " +
                "so newly registered SDK accounts would take over the old characters 'junoframework:<number>' in players.db.");
        }
        Execute(connection, transaction, $"PRAGMA user_version = {SchemaVersion};");
        transaction.Commit();
    }

    public SdkAccountRecord? FindByAccount(string account) => QueryAccount("SELECT id, account, password_hash, created_at FROM accounts WHERE account = $p", account);

    public SdkAccountRecord? Load(long id) => QueryAccount("SELECT id, account, password_hash, created_at FROM accounts WHERE id = $p", id);

    public SdkAccountRecord Create(SdkAccountRecord record)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO accounts (account, password_hash, created_at) VALUES ($account, $hash, $created) RETURNING id;";
        command.Parameters.AddWithValue("$account", record.Account);
        command.Parameters.AddWithValue("$hash", record.PasswordHash);
        command.Parameters.AddWithValue("$created", record.CreatedAtMs);
        try
        {
            record.Id = (long)command.ExecuteScalar()!;
        }
        catch (SqliteException e) when (e.SqliteExtendedErrorCode == SqliteConstraintUnique) // 账号名重复（accounts 只有 account 一个唯一约束）
        {
            throw new SdkAccountNameTakenException(record.Account, e);
        }
        return record;
    }

    public bool Delete(long id)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        Execute(connection, transaction, "DELETE FROM tokens WHERE account_id = $p;", id);
        Execute(connection, transaction, "DELETE FROM tickets WHERE account_id = $p;", id);
        bool deleted = Execute(connection, transaction, "DELETE FROM accounts WHERE id = $p;", id) > 0;
        transaction.Commit();
        return deleted;
    }

    public bool IssueTokens(string? replacedTokenHash, SdkTokenRecord token, SdkTicketRecord ticket)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(); // 出异常时 Dispose 回滚：要么全写上，要么什么都没变
        if (replacedTokenHash != null && Execute(connection, transaction, "DELETE FROM tokens WHERE token_hash = $p;", replacedTokenHash) == 0)
            return false; // 旧令牌已经被别的请求换掉了（Dispose 回滚，这里还什么都没写）
        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO tokens (token_hash, account_id, expires_at) VALUES ($hash, $account, $expires);";
            insert.Parameters.AddWithValue("$hash", token.TokenHash);
            insert.Parameters.AddWithValue("$account", token.AccountId);
            insert.Parameters.AddWithValue("$expires", token.ExpiresAtMs);
            insert.ExecuteNonQuery();
        }
        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO tickets (ticket_hash, account_id, expires_at) VALUES ($hash, $account, $expires);";
            insert.Parameters.AddWithValue("$hash", ticket.TicketHash);
            insert.Parameters.AddWithValue("$account", ticket.AccountId);
            insert.Parameters.AddWithValue("$expires", ticket.ExpiresAtMs);
            insert.ExecuteNonQuery();
        }
        transaction.Commit();
        return true;
    }

    public SdkTokenRecord? FindToken(string tokenHash)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT token_hash, account_id, expires_at FROM tokens WHERE token_hash = $p;";
        command.Parameters.AddWithValue("$p", tokenHash);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        return new SdkTokenRecord { TokenHash = reader.GetString(0), AccountId = reader.GetInt64(1), ExpiresAtMs = reader.GetInt64(2) };
    }

    public bool DeleteToken(string tokenHash)
    {
        using var connection = Open();
        return Execute(connection, null, "DELETE FROM tokens WHERE token_hash = $p;", tokenHash) > 0;
    }

    public SdkTicketRecord? TakeTicket(string ticketHash)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        // 删和读是同一条语句：两个请求同时拿同一张票据，只有一个能读到
        command.CommandText = "DELETE FROM tickets WHERE ticket_hash = $p RETURNING account_id, expires_at;";
        command.Parameters.AddWithValue("$p", ticketHash);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        return new SdkTicketRecord { TicketHash = ticketHash, AccountId = reader.GetInt64(0), ExpiresAtMs = reader.GetInt64(1) };
    }

    public int DeleteExpired(long nowMs)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        int count = Execute(connection, transaction, "DELETE FROM tokens WHERE expires_at <= $p;", nowMs)
                    + Execute(connection, transaction, "DELETE FROM tickets WHERE expires_at <= $p;", nowMs);
        transaction.Commit();
        return count;
    }

    SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    SdkAccountRecord? QueryAccount(string sql, object parameter)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$p", parameter);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        return new SdkAccountRecord { Id = reader.GetInt64(0), Account = reader.GetString(1), PasswordHash = reader.GetString(2), CreatedAtMs = reader.GetInt64(3) };
    }

    /// <summary>执行一条（parameter 不是 null 时绑到 $p），返回改了几行。</summary>
    static int Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql, object? parameter = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        if (parameter != null) command.Parameters.AddWithValue("$p", parameter);
        return command.ExecuteNonQuery();
    }

    static object? Scalar(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
