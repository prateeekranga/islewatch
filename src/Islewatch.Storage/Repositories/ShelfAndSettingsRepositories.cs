using System.Globalization;
using Islewatch.Core.Contracts;
using Islewatch.Core.Search;
using Islewatch.Core.Shelf;
using Microsoft.Data.Sqlite;

namespace Islewatch.Storage.Repositories;

/// <summary>
/// File Shelf repository implementing PRD §6.12 &amp; §10.1.
/// Removing an item NEVER deletes original user files on disk (FILE-5).
/// </summary>
public sealed class ShelfRepository(IslandDatabase db)
{
    public Task AddAsync(ShelfItemRecord item, CancellationToken ct = default)
    {
        return db.RunWriteAsync(async (conn, tx) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR REPLACE INTO shelf_item(id, kind, path, content, is_saved_copy, pinned, position, added_utc)
                VALUES ($id, $kind, $path, $content, $saved, $pinned, $pos, $added);
                """;
            cmd.Parameters.AddWithValue("$id", item.Id);
            cmd.Parameters.AddWithValue("$kind", item.Kind.ToString().ToLowerInvariant());
            cmd.Parameters.AddWithValue("$path", (object?)item.Path ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$content", (object?)item.Content ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$saved", item.IsSavedCopy ? 1 : 0);
            cmd.Parameters.AddWithValue("$pinned", item.Pinned ? 1 : 0);
            cmd.Parameters.AddWithValue("$pos", item.Position);
            cmd.Parameters.AddWithValue("$added", item.AddedUtc.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, ct);
    }

    public async Task<IReadOnlyList<ShelfItemRecord>> ListAsync(CancellationToken ct = default)
    {
        await using var conn = await db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, kind, path, content, is_saved_copy, pinned, position, added_utc FROM shelf_item ORDER BY pinned DESC, position ASC, added_utc DESC;";
        var list = new List<ShelfItemRecord>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var kind = r.GetString(1) switch
            {
                "folder" => ShelfItemKind.Folder,
                "image" => ShelfItemKind.Image,
                "link" => ShelfItemKind.Link,
                "text" => ShelfItemKind.Text,
                _ => ShelfItemKind.File
            };
            list.Add(new ShelfItemRecord(
                Id: r.GetString(0),
                Kind: kind,
                Path: r.IsDBNull(2) ? null : r.GetString(2),
                Content: r.IsDBNull(3) ? null : r.GetString(3),
                IsSavedCopy: r.GetInt32(4) != 0,
                Pinned: r.GetInt32(5) != 0,
                Position: r.GetInt32(6),
                AddedUtc: DateTimeOffset.Parse(r.GetString(7), CultureInfo.InvariantCulture)));
        }
        return list;
    }

    /// <summary>
    /// Removes the pointer from SQLite only. NEVER deletes user files on disk (FILE-5).
    /// </summary>
    public Task RemoveAsync(string id, CancellationToken ct = default)
    {
        return db.RunWriteAsync(async (conn, tx) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM shelf_item WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, ct);
    }

    public Task SetPinnedAsync(string id, bool pinned, CancellationToken ct = default)
    {
        return db.RunWriteAsync(async (conn, tx) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE shelf_item SET pinned = $p WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$p", pinned ? 1 : 0);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, ct);
    }

    public async Task<int> PurgeExpiredAsync(TimeSpan? retentionWindow, DateTimeOffset? nowUtc = null, CancellationToken ct = default)
    {
        if (retentionWindow is null || retentionWindow <= TimeSpan.Zero)
        {
            return 0;
        }

        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var items = await ListAsync(ct).ConfigureAwait(false);
        int removed = 0;

        foreach (var item in items)
        {
            if (ShelfRules.IsExpired(item, now, retentionWindow))
            {
                await RemoveAsync(item.Id, ct).ConfigureAwait(false);
                if (ShelfRules.CanDeleteBackingFileOnPurge(item, db.SavedCopiesDirectory) &&
                    item.Path is not null && File.Exists(item.Path))
                {
                    try { File.Delete(item.Path); } catch { /* ignore */ }
                }
                removed++;
            }
        }

        return removed;
    }
}

public sealed record TimerRecord(string Id, string Label, DateTimeOffset EndsAtUtc, string State);

public sealed record TaskRecord(
    string Id,
    string Title,
    DateTimeOffset? DueUtc,
    bool DueGuessed,
    string Priority,
    int? EstimateMin,
    DateTimeOffset? DoneUtc,
    DateTimeOffset CreatedUtc);

public sealed class TaskAndTimerRepository(IslandDatabase db)
{
    public Task UpsertTimerAsync(TimerRecord timer, CancellationToken ct = default)
    {
        return db.RunWriteAsync(async (conn, tx) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR REPLACE INTO timer(id, label, ends_at_utc, state)
                VALUES ($id, $label, $ends, $state);
                """;
            cmd.Parameters.AddWithValue("$id", timer.Id);
            cmd.Parameters.AddWithValue("$label", timer.Label);
            cmd.Parameters.AddWithValue("$ends", timer.EndsAtUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$state", timer.State);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, ct);
    }

    public async Task<IReadOnlyList<TimerRecord>> ListActiveTimersAsync(CancellationToken ct = default)
    {
        await using var conn = await db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, label, ends_at_utc, state FROM timer WHERE state IN ('running', 'paused') ORDER BY ends_at_utc ASC;";
        var list = new List<TimerRecord>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new TimerRecord(
                r.GetString(0),
                r.GetString(1),
                DateTimeOffset.Parse(r.GetString(2), CultureInfo.InvariantCulture),
                r.GetString(3)));
        }
        return list;
    }

    public Task DeleteTimerAsync(string id, CancellationToken ct = default)
    {
        return db.RunWriteAsync(async (conn, tx) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM timer WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, ct);
    }

    public Task UpsertTaskAsync(TaskRecord task, CancellationToken ct = default)
    {
        return db.RunWriteAsync(async (conn, tx) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR REPLACE INTO task(id, title, due_utc, due_guessed, priority, estimate_min, done_utc, created_utc)
                VALUES ($id, $title, $due, $guessed, $prio, $est, $done, $created);
                """;
            cmd.Parameters.AddWithValue("$id", task.Id);
            cmd.Parameters.AddWithValue("$title", task.Title);
            cmd.Parameters.AddWithValue("$due", (object?)task.DueUtc?.ToString("O") ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$guessed", task.DueGuessed ? 1 : 0);
            cmd.Parameters.AddWithValue("$prio", task.Priority);
            cmd.Parameters.AddWithValue("$est", (object?)task.EstimateMin ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$done", (object?)task.DoneUtc?.ToString("O") ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$created", task.CreatedUtc.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, ct);
    }

    public async Task<IReadOnlyList<TaskRecord>> ListTasksAsync(bool includeCompleted = false, CancellationToken ct = default)
    {
        await using var conn = await db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = includeCompleted
            ? "SELECT id, title, due_utc, due_guessed, priority, estimate_min, done_utc, created_utc FROM task ORDER BY done_utc IS NOT NULL, due_utc ASC, created_utc DESC;"
            : "SELECT id, title, due_utc, due_guessed, priority, estimate_min, done_utc, created_utc FROM task WHERE done_utc IS NULL ORDER BY due_utc IS NULL, due_utc ASC, created_utc DESC;";
        var list = new List<TaskRecord>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new TaskRecord(
                r.GetString(0),
                r.GetString(1),
                r.IsDBNull(2) ? null : DateTimeOffset.Parse(r.GetString(2), CultureInfo.InvariantCulture),
                r.GetInt32(3) != 0,
                r.GetString(4),
                r.IsDBNull(5) ? null : r.GetInt32(5),
                r.IsDBNull(6) ? null : DateTimeOffset.Parse(r.GetString(6), CultureInfo.InvariantCulture),
                DateTimeOffset.Parse(r.GetString(7), CultureInfo.InvariantCulture)));
        }
        return list;
    }
}

public sealed record AppRuleRecord(string AppId, string MessagesMode, bool ClipboardIgnored);

public sealed class SettingsRepository(IslandDatabase db)
{
    public async Task<string?> GetAsync(string key, CancellationToken ct = default)
    {
        await using var conn = await db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM setting WHERE key = $k;";
        cmd.Parameters.AddWithValue("$k", key);
        var val = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return val is DBNull or null ? null : Convert.ToString(val, CultureInfo.InvariantCulture);
    }

    public async Task<bool> GetBoolAsync(string key, bool defaultValue, CancellationToken ct = default)
    {
        var raw = await GetAsync(key, ct).ConfigureAwait(false);
        return bool.TryParse(raw, out var b) ? b : defaultValue;
    }

    public async Task<int> GetIntAsync(string key, int defaultValue, CancellationToken ct = default)
    {
        var raw = await GetAsync(key, ct).ConfigureAwait(false);
        return int.TryParse(raw, CultureInfo.InvariantCulture, out var i) ? i : defaultValue;
    }

    public Task SetAsync(string key, string value, CancellationToken ct = default)
    {
        return db.RunWriteAsync(async (conn, tx) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT OR REPLACE INTO setting(key, value) VALUES ($k, $v);";
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$v", value);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, ct);
    }

    public Task RecordLaunchAsync(string target, DateTimeOffset? nowUtc = null, CancellationToken ct = default)
    {
        return db.RunWriteAsync(async (conn, tx) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO launch_stat(target, uses, last_used_utc) VALUES ($t, 1, $ts)
                ON CONFLICT(target) DO UPDATE SET uses = uses + 1, last_used_utc = excluded.last_used_utc;
                """;
            cmd.Parameters.AddWithValue("$t", target);
            cmd.Parameters.AddWithValue("$ts", (nowUtc ?? DateTimeOffset.UtcNow).ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, ct);
    }

    public async Task<IReadOnlyDictionary<string, LaunchStat>> LoadLaunchStatsAsync(CancellationToken ct = default)
    {
        await using var conn = await db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT target, uses, last_used_utc FROM launch_stat;";
        var map = new Dictionary<string, LaunchStat>(StringComparer.OrdinalIgnoreCase);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var target = r.GetString(0);
            map[target] = new LaunchStat(
                target,
                r.GetInt32(1),
                DateTimeOffset.Parse(r.GetString(2), CultureInfo.InvariantCulture));
        }
        return map;
    }

    public Task UpsertAppRuleAsync(AppRuleRecord rule, CancellationToken ct = default)
    {
        return db.RunWriteAsync(async (conn, tx) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR REPLACE INTO app_rule(app_id, messages, clipboard_ignored)
                VALUES ($app, $msg, $clip);
                """;
            cmd.Parameters.AddWithValue("$app", rule.AppId);
            cmd.Parameters.AddWithValue("$msg", rule.MessagesMode);
            cmd.Parameters.AddWithValue("$clip", rule.ClipboardIgnored ? 1 : 0);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, ct);
    }

    public async Task<IReadOnlyList<AppRuleRecord>> ListAppRulesAsync(CancellationToken ct = default)
    {
        await using var conn = await db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT app_id, messages, clipboard_ignored FROM app_rule ORDER BY app_id;";
        var list = new List<AppRuleRecord>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new AppRuleRecord(r.GetString(0), r.GetString(1), r.GetInt32(2) != 0));
        }
        return list;
    }
}

/// <summary>
/// Implements SEC-8: "Delete everything" removes DB, notes, backups, saved copies, logs, and keys.
/// Never touches original user files on disk.
/// </summary>
public sealed class DataEraser(IslandDatabase db, ISecretStore secretStore)
{
    public void DeleteEverything(string? logsDirectory = null)
    {
        secretStore.DeleteAllSecrets();
        db.ClosePools();

        TryDeleteFile(db.DatabasePath);
        TryDeleteFile(db.DatabasePath + "-wal");
        TryDeleteFile(db.DatabasePath + "-shm");

        TryDeleteDirectoryContents(db.BackupsDirectory);
        TryDeleteDirectoryContents(db.SavedCopiesDirectory);
        TryDeleteDirectoryContents(db.AttachmentsDirectory);
        TryDeleteDirectoryContents(db.TempExportsDirectory);
        LegacyDataMigration.DeleteLeftovers(db.DataDirectory);

        if (!string.IsNullOrWhiteSpace(logsDirectory))
        {
            TryDeleteDirectoryContents(logsDirectory);
        }
    }

    private static void TryDeleteFile(string path)
    {
        if (File.Exists(path))
        {
            try { File.Delete(path); } catch { /* ignore */ }
        }
    }

    private static void TryDeleteDirectoryContents(string dir)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            TryDeleteFile(file);
        }
        foreach (var sub in Directory.EnumerateDirectories(dir))
        {
            try { Directory.Delete(sub, recursive: true); } catch { /* ignore */ }
        }
    }
}
