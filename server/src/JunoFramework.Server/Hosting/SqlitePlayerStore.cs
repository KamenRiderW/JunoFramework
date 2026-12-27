using System.Diagnostics;
using Google.Protobuf;
using Microsoft.Data.Sqlite;
using JunoFramework.Server.Logic;
using JunoFramework.Server.Logic.Growth;
using JunoFramework.Server.Logic.Players;

namespace JunoFramework.Server.Hosting;

/// <summary>
/// 玩家数据存在 SQLite（开发用的本机服务器；正式环境的数据库正式部署时再选，换的时候只换这个类）。一个文件，在 GameServer:DataFolder 下（不进 git）。
/// 表 players 一个玩家一行（框架的字段和去重记录），表 player_modules 一个玩家的一个业务模块一行（模块名 → 模块的存档消息编好的字节）；一次保存（players 那一行和变了的模块）在一个事务里。只在逻辑线程上用，一条连接一直开着；开着事务时每条命令都设上它。
/// 表结构的版本在 PRAGMA user_version：0 = 新文件（直接建现在的），1 = 成长的等级、经验、金币是 players 的三列（之前），
/// 2 = 现在的。打开 1 的库时先自动备份（VACUUM INTO 同目录的 players.v1-时间.bak，时间到毫秒，同名的已经有了再加序号），再在一个事务里把成长搬进
/// player_modules、去掉那三列；中途出错整个回滚、抛异常（服务器不启动，异常里写着是备份还是升级出的错），文件不变。比 2 新的抛异常。
/// 找卡顿：一次操作做了 slowWarnMs 毫秒以上时打 [Store] 警告（在逻辑线程上，这期间所有会话都在等）；≤ 0 或没给日志时不查。
/// </summary>
public sealed class SqlitePlayerStore : IPlayerStore, IDisposable
{
    const int SchemaVersion = 2;
    const string Columns = "id, account, password_hash, name, login_count, created_at, last_login_at, dedup_session, dedup_last_request, dedup_replies";

    const string PlayersTable = @"CREATE TABLE players (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                account TEXT NOT NULL UNIQUE,
                password_hash TEXT,
                name TEXT NOT NULL,
                login_count INTEGER NOT NULL,
                created_at INTEGER NOT NULL,
                last_login_at INTEGER NOT NULL,
                dedup_session TEXT,
                dedup_last_request INTEGER NOT NULL,
                dedup_replies BLOB);";

    const string ModulesTable = @"CREATE TABLE player_modules (
                player_id INTEGER NOT NULL,
                module TEXT NOT NULL,
                data BLOB NOT NULL,
                PRIMARY KEY (player_id, module)) WITHOUT ROWID;";

    readonly SqliteConnection _connection;
    readonly ILogicLog? _log;
    readonly int _slowWarnMs;

    public SqlitePlayerStore(string path, ILogicLog? log = null, int slowWarnMs = 0)
    {
        _log = log;
        _slowWarnMs = slowWarnMs;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate }.ToString());
        _connection.Open();
        try
        {
            Execute(null, "PRAGMA journal_mode = WAL;");
            long version = (long)Scalar(null, "PRAGMA user_version;")!;
            if (version == 0) CreateSchema();
            else if (version == 1) MigrateFrom1(path);
            else if (version != SchemaVersion)
                throw new InvalidOperationException($"{path}: schema version {version}, this server knows up to {SchemaVersion} (a newer server wrote it?). " +
                                                    "It is development data: use a newer server, or stop the server and delete the file.");
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
    }

    void CreateSchema()
    {
        using var transaction = _connection.BeginTransaction();
        Execute(transaction, PlayersTable + ModulesTable + "INSERT INTO sqlite_sequence (name, seq) VALUES ('players', 1000);");
        Execute(transaction, $"PRAGMA user_version = {SchemaVersion};");
        transaction.Commit();
    }

    /// <summary>
    /// 1 → 2：先备份，再把成长的三列搬进 player_modules（模块名 growth，GrowthSave）、去掉这三列。
    /// 本项目历史上的一步，也是存储里唯一认识成长的地方；别的项目拷走框架时从版本 2 开始，可以删掉这一步。
    /// </summary>
    void MigrateFrom1(string path)
    {
        string backup = BackupPath(path);
        try
        {
            using var vacuum = _connection.CreateCommand();
            // 事务外做（VACUUM 不能在事务里）；WAL 模式下也是一致的副本
            vacuum.CommandText = "VACUUM INTO $p;";
            vacuum.Parameters.AddWithValue("$p", backup);
            vacuum.ExecuteNonQuery();
        }
        catch (SqliteException e)
        {
            throw new InvalidOperationException($"{Path.GetFileName(path)}: backing up the version 1 file to {backup} before upgrading failed; nothing was changed: {e.Message}", e);
        }
        int moved;
        try
        {
            moved = MoveGrowthColumns();
        }
        catch (SqliteException e)
        {
            throw new InvalidOperationException($"{Path.GetFileName(path)}: upgrading the schema from version 1 to {SchemaVersion} failed and was rolled back, the file is unchanged (backup: {backup}): {e.Message}", e);
        }
        _log?.Info($"[Store] {Path.GetFileName(path)}: upgraded the schema from version 1 to {SchemaVersion}: the growth of {moved} player(s) moved to player_modules (backup of version 1: {backup})");
    }

    /// <summary>备份文件名：同目录的 players.v1-年月日-时分秒-毫秒.bak；同名的已经有了（同一毫秒里重试）再加序号。</summary>
    static string BackupPath(string path)
    {
        string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        string stem = $"{Path.GetFileNameWithoutExtension(path)}.v1-{DateTime.Now:yyyyMMdd-HHmmss-fff}";
        string backup = Path.Combine(folder, stem + ".bak");
        for (int n = 2; File.Exists(backup); n++) backup = Path.Combine(folder, $"{stem}-{n}.bak");
        return backup;
    }

    /// <summary>一个事务里：建 player_modules、把成长的三列搬过去、去掉三列、版本改成 2。返回搬了几个玩家。出错时事务回滚。</summary>
    int MoveGrowthColumns()
    {
        int moved = 0;
        using var transaction = _connection.BeginTransaction();
        Execute(transaction, ModulesTable);
        var rows = new List<(long id, int level, int exp, long gold)>();
        using (var select = _connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = "SELECT id, level, exp, gold FROM players;";
            using var reader = select.ExecuteReader();
            while (reader.Read()) rows.Add((reader.GetInt64(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt64(3)));
        }
        foreach (var (id, level, exp, gold) in rows)
        {
            WriteModule(transaction, id, "growth", new GrowthSave { Level = level, Exp = exp, Gold = gold }.ToByteArray());
            moved++;
        }
        Execute(transaction, "ALTER TABLE players DROP COLUMN level; ALTER TABLE players DROP COLUMN exp; ALTER TABLE players DROP COLUMN gold;");
        Execute(transaction, $"PRAGMA user_version = {SchemaVersion};");
        transaction.Commit();
        return moved;
    }

    public PlayerRecord? FindByAccount(string account)
    {
        long start = Stopwatch.GetTimestamp();
        try
        {
            return QueryOne($"SELECT {Columns} FROM players WHERE account = $p", account);
        }
        finally
        {
            CheckSlow("FindByAccount", start);
        }
    }

    public PlayerRecord? Load(long playerId)
    {
        long start = Stopwatch.GetTimestamp();
        try
        {
            return QueryOne($"SELECT {Columns} FROM players WHERE id = $p", playerId);
        }
        finally
        {
            CheckSlow("Load", start);
        }
    }

    public PlayerRecord Create(PlayerRecord record)
    {
        long start = Stopwatch.GetTimestamp();
        try
        {
            using var transaction = _connection.BeginTransaction(); // 出异常时 Dispose 回滚
            using (var command = _connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = @"INSERT INTO players (account, password_hash, name, login_count, created_at, last_login_at, dedup_session, dedup_last_request, dedup_replies)
                                        VALUES ($account, $hash, $name, $logins, $created, $last, $session, $request, $replies) RETURNING id;";
                Bind(command, record);
                try
                {
                    record.Id = (long)command.ExecuteScalar()!;
                }
                catch (SqliteException e) when (e.SqliteErrorCode == 19) // SQLITE_CONSTRAINT：账号重复
                {
                    throw new InvalidOperationException($"account '{record.Account}' already exists", e);
                }
            }
            foreach (var pair in record.Modules) WriteModule(transaction, record.Id, pair.Key, pair.Value);
            transaction.Commit();
            return record;
        }
        finally
        {
            CheckSlow("Create", start);
        }
    }

    public void Save(PlayerRecord record, IReadOnlyCollection<string> changedModules)
    {
        long start = Stopwatch.GetTimestamp();
        try
        {
            using var transaction = _connection.BeginTransaction(); // 出异常时 Dispose 回滚：players 那一行和模块要么都写上，要么都没写
            using (var command = _connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = @"UPDATE players SET account = $account, password_hash = $hash, name = $name, login_count = $logins, created_at = $created,
                                        last_login_at = $last, dedup_session = $session, dedup_last_request = $request, dedup_replies = $replies WHERE id = $id;";
                Bind(command, record);
                command.Parameters.AddWithValue("$id", record.Id);
                if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException($"{record} does not exist");
            }
            foreach (string module in changedModules)
            {
                if (!record.Modules.TryGetValue(module, out var data)) throw new InvalidOperationException($"{record}: module '{module}' is listed as changed but has no data");
                WriteModule(transaction, record.Id, module, data);
            }
            transaction.Commit();
        }
        finally
        {
            CheckSlow("Save", start);
        }
    }

    public bool Delete(string account)
    {
        long start = Stopwatch.GetTimestamp();
        try
        {
            using var transaction = _connection.BeginTransaction();
            Execute(transaction, "DELETE FROM player_modules WHERE player_id IN (SELECT id FROM players WHERE account = $p);", account);
            bool deleted = Execute(transaction, "DELETE FROM players WHERE account = $p;", account) > 0;
            transaction.Commit();
            return deleted;
        }
        finally
        {
            CheckSlow("Delete", start);
        }
    }

    public int Count => (int)(long)Scalar(null, "SELECT COUNT(*) FROM players;")!;

    public void Dispose() => _connection.Dispose();

    void CheckSlow(string operation, long start)
    {
        if (_log == null || _slowWarnMs <= 0) return;
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (ms >= _slowWarnMs) _log.Warn($"[Store] players.db: {operation} took {Math.Round(ms)} ms");
    }

    void WriteModule(SqliteTransaction transaction, long playerId, string module, byte[] data)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = @"INSERT INTO player_modules (player_id, module, data) VALUES ($player, $module, $data)
                                ON CONFLICT (player_id, module) DO UPDATE SET data = excluded.data;";
        command.Parameters.AddWithValue("$player", playerId);
        command.Parameters.AddWithValue("$module", module);
        command.Parameters.AddWithValue("$data", data);
        command.ExecuteNonQuery();
    }

    static void Bind(SqliteCommand command, PlayerRecord record)
    {
        command.Parameters.AddWithValue("$account", record.Account);
        command.Parameters.AddWithValue("$hash", (object?)record.PasswordHash ?? DBNull.Value);
        command.Parameters.AddWithValue("$name", record.Name ?? "");
        command.Parameters.AddWithValue("$logins", record.LoginCount);
        command.Parameters.AddWithValue("$created", record.CreatedAtMs);
        command.Parameters.AddWithValue("$last", record.LastLoginAtMs);
        command.Parameters.AddWithValue("$session", (object?)record.DedupSessionId ?? DBNull.Value);
        command.Parameters.AddWithValue("$request", (long)record.DedupLastRequestId);
        command.Parameters.AddWithValue("$replies", (object?)record.DedupReplies ?? DBNull.Value);
    }

    PlayerRecord? QueryOne(string sql, object parameter)
    {
        PlayerRecord record;
        using (var command = _connection.CreateCommand())
        {
            command.CommandText = sql;
            command.Parameters.AddWithValue("$p", parameter);
            using var reader = command.ExecuteReader();
            if (!reader.Read()) return null;
            record = new PlayerRecord
            {
                Id = reader.GetInt64(0),
                Account = reader.GetString(1),
                PasswordHash = reader.IsDBNull(2) ? null : reader.GetString(2),
                Name = reader.GetString(3),
                LoginCount = reader.GetInt32(4),
                CreatedAtMs = reader.GetInt64(5),
                LastLoginAtMs = reader.GetInt64(6),
                DedupSessionId = reader.IsDBNull(7) ? null : reader.GetString(7),
                DedupLastRequestId = (uint)reader.GetInt64(8),
                DedupReplies = reader.IsDBNull(9) ? null : (byte[])reader[9],
            };
        }
        using (var modules = _connection.CreateCommand())
        {
            modules.CommandText = "SELECT module, data FROM player_modules WHERE player_id = $p;";
            modules.Parameters.AddWithValue("$p", record.Id);
            using var reader = modules.ExecuteReader();
            while (reader.Read()) record.Modules[reader.GetString(0)] = (byte[])reader[1];
        }
        return record;
    }

    /// <summary>执行一条（parameter 不是 null 时绑到 $p），返回改了几行。开着事务时要传它。</summary>
    int Execute(SqliteTransaction? transaction, string sql, object? parameter = null)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        if (parameter != null) command.Parameters.AddWithValue("$p", parameter);
        return command.ExecuteNonQuery();
    }

    object? Scalar(SqliteTransaction? transaction, string sql)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
