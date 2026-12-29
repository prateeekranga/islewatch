using Microsoft.Data.Sqlite;

namespace Islewatch.Storage;

/// <summary>
/// Manages SQLite connections, WAL durability, foreign_keys enforcement, numbered schema migrations,
/// and daily rolling 7-copy backups (PRD §10.1).
/// </summary>
public sealed class IslandDatabase : IDisposable
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public string DatabasePath { get; }
    public string DataDirectory { get; }
    public string BackupsDirectory { get; }
    public string SavedCopiesDirectory { get; }
    public string AttachmentsDirectory { get; }
    public string TempExportsDirectory { get; }

    public IslandDatabase(string dataDirectory)
    {
        DataDirectory = dataDirectory;
        Directory.CreateDirectory(DataDirectory);
        BackupsDirectory = Path.Combine(DataDirectory, "backups");
        SavedCopiesDirectory = Path.Combine(DataDirectory, "saved-copies");
        AttachmentsDirectory = Path.Combine(DataDirectory, "attachments");
        TempExportsDirectory = Path.Combine(DataDirectory, "temp-exports");
        Directory.CreateDirectory(BackupsDirectory);
        Directory.CreateDirectory(SavedCopiesDirectory);
        Directory.CreateDirectory(AttachmentsDirectory);
        Directory.CreateDirectory(TempExportsDirectory);

        DatabasePath = Path.Combine(DataDirectory, "island.db");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        }.ToString();
    }

    public SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    public async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct = default)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
        await pragma.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return conn;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);

            await using (var wal = conn.CreateCommand())
            {
                wal.CommandText = "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL;";
                await wal.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await ApplyMigrationsAsync(conn, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task RunWriteAsync(Func<SqliteConnection, SqliteTransaction, Task> action, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await action(conn, tx).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<T> RunWriteAsync<T>(Func<SqliteConnection, SqliteTransaction, Task<T>> action, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            var result = await action(conn, tx).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return result;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Daily online SQLite backup keeping the last 7 copies (PRD §10.1).
    /// </summary>
    public async Task EnsureDailyBackupAsync(DateTimeOffset? nowUtc = null, int maxCopies = 7, CancellationToken ct = default)
    {
        var today = (nowUtc ?? DateTimeOffset.UtcNow).ToString("yyyy-MM-dd");
        var backupPath = Path.Combine(BackupsDirectory, $"island-{today}.db");

        if (!File.Exists(backupPath))
        {
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!File.Exists(backupPath))
                {
                    var tempPath = backupPath + ".tmp";
                    await using var src = await OpenConnectionAsync(ct).ConfigureAwait(false);
                    await using (var dst = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = tempPath, Pooling = false }.ToString()))
                    {
                        await dst.OpenAsync(ct).ConfigureAwait(false);
                        src.BackupDatabase(dst);
                    }
                    File.Move(tempPath, backupPath, overwrite: true);
                }
            }
            finally
            {
                _writeLock.Release();
            }
        }

        // Prune older backups beyond 7 copies
        var backups = Directory.GetFiles(BackupsDirectory, "island-*.db")
            .OrderByDescending(static f => f, StringComparer.OrdinalIgnoreCase)
            .Skip(maxCopies);

        foreach (var old in backups)
        {
            try { File.Delete(old); } catch { /* ignore locked old backup */ }
        }
    }

    public void CleanTempExports()
    {
        if (!Directory.Exists(TempExportsDirectory)) return;
        foreach (var file in Directory.EnumerateFiles(TempExportsDirectory))
        {
            try { File.Delete(file); } catch { /* ignore in-use export */ }
        }
        foreach (var sub in Directory.EnumerateDirectories(TempExportsDirectory))
        {
            try { Directory.Delete(sub, recursive: true); } catch { /* ignore in-use export */ }
        }
    }

    public void ClosePools()
    {
        SqliteConnection.ClearAllPools();
    }

    private static async Task ApplyMigrationsAsync(SqliteConnection conn, CancellationToken ct)
    {
        await using (var createMig = conn.CreateCommand())
        {
            createMig.CommandText = """
                CREATE TABLE IF NOT EXISTS schema_migration (
                    version INTEGER PRIMARY KEY,
                    applied_utc TEXT NOT NULL
                );
                """;
            await createMig.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        int currentVersion = 0;
        await using (var getVer = conn.CreateCommand())
        {
            getVer.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_migration;";
            var raw = await getVer.ExecuteScalarAsync(ct).ConfigureAwait(false);
            currentVersion = Convert.ToInt32(raw);
        }

        foreach (var (version, sql) in Migrations)
        {
            if (version <= currentVersion) continue;

            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = sql;
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var mark = conn.CreateCommand())
            {
                mark.Transaction = tx;
                mark.CommandText = "INSERT INTO schema_migration(version, applied_utc) VALUES ($v, $ts);";
                mark.Parameters.AddWithValue("$v", version);
                mark.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToString("O"));
                await mark.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
    }

    private static readonly (int Version, string Sql)[] Migrations =
    [
        (1, """
            CREATE TABLE IF NOT EXISTS timer (
              id TEXT PRIMARY KEY,
              label TEXT NOT NULL,
              ends_at_utc TEXT NOT NULL,
              state TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS task (
              id TEXT PRIMARY KEY,
              title TEXT NOT NULL,
              due_utc TEXT,
              due_guessed INTEGER NOT NULL DEFAULT 0,
              priority TEXT NOT NULL DEFAULT 'normal',
              estimate_min INTEGER,
              done_utc TEXT,
              created_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS launch_stat (
              target TEXT PRIMARY KEY,
              uses INTEGER NOT NULL,
              last_used_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS app_rule (
              app_id TEXT PRIMARY KEY,
              messages TEXT NOT NULL DEFAULT 'show',
              clipboard_ignored INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS note (
              id TEXT PRIMARY KEY,
              type TEXT NOT NULL,
              title TEXT NOT NULL DEFAULT '',
              body TEXT NOT NULL DEFAULT '',
              language TEXT,
              source_title TEXT,
              source_url TEXT,
              source_saved_utc TEXT,
              thoughts TEXT,
              style_json TEXT NOT NULL DEFAULT '{}',
              attach_app TEXT,
              attach_title_contains TEXT,
              remind_utc TEXT,
              is_template INTEGER NOT NULL DEFAULT 0,
              created_utc TEXT NOT NULL,
              updated_utc TEXT NOT NULL,
              deleted_utc TEXT
            );

            CREATE TABLE IF NOT EXISTS note_tag (
              note_id TEXT NOT NULL REFERENCES note(id) ON DELETE CASCADE,
              tag TEXT NOT NULL,
              PRIMARY KEY (note_id, tag)
            );

            CREATE TABLE IF NOT EXISTS note_pin (
              note_id TEXT PRIMARY KEY REFERENCES note(id) ON DELETE CASCADE,
              monitor TEXT NOT NULL,
              x REAL NOT NULL,
              y REAL NOT NULL,
              w REAL NOT NULL,
              h REAL NOT NULL,
              on_top INTEGER NOT NULL DEFAULT 0,
              collapsed INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS attachment (
              id TEXT PRIMARY KEY,
              note_id TEXT NOT NULL REFERENCES note(id) ON DELETE CASCADE,
              path TEXT NOT NULL,
              is_saved_copy INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS shelf_item (
              id TEXT PRIMARY KEY,
              kind TEXT NOT NULL,
              path TEXT,
              content TEXT,
              is_saved_copy INTEGER NOT NULL DEFAULT 0,
              pinned INTEGER NOT NULL DEFAULT 0,
              position INTEGER NOT NULL,
              added_utc TEXT NOT NULL
            );

            CREATE VIRTUAL TABLE IF NOT EXISTS note_search USING fts5(
              title, body, thoughts, source_title, note_id UNINDEXED
            );

            CREATE TABLE IF NOT EXISTS setting (
              key TEXT PRIMARY KEY,
              value TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_note_updated ON note(deleted_utc, is_template, updated_utc DESC);
            CREATE INDEX IF NOT EXISTS idx_note_remind ON note(remind_utc) WHERE deleted_utc IS NULL AND remind_utc IS NOT NULL;
            CREATE INDEX IF NOT EXISTS idx_note_tag_tag ON note_tag(tag);
            CREATE INDEX IF NOT EXISTS idx_shelf_pos ON shelf_item(pinned DESC, position ASC);
            CREATE INDEX IF NOT EXISTS idx_task_due ON task(done_utc, due_utc);
            """)
    ];

    public void Dispose()
    {
        _writeLock.Dispose();
    }
}
