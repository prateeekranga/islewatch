using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Islewatch.Core.Notes;
using Microsoft.Data.Sqlite;

namespace Islewatch.Storage.Repositories;

[JsonSerializable(typeof(NoteStyle))]
internal partial class StorageJsonContext : JsonSerializerContext;

/// <summary>
/// Full SQLite + FTS5 Sticky Notes repository (PRD §6.11, §10.1).
/// Keeps note_search updated in the exact same transaction as note so 5,000-note queries complete well under 50ms.
/// </summary>
public sealed class NoteRepository(IslandDatabase db)
{
    public async Task SeedBuiltInTemplatesAsync(CancellationToken ct = default)
    {
        await using var conn = await db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var check = conn.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM note WHERE is_template = 1;";
        var existing = Convert.ToInt32(await check.ExecuteScalarAsync(ct).ConfigureAwait(false));
        if (existing > 0) return;

        var now = DateTimeOffset.UtcNow;
        foreach (var (title, type, body, tags) in DefaultNoteTemplates.BuiltIn)
        {
            var note = new NoteRecord(
                Id: Guid.NewGuid().ToString("N"),
                Type: type,
                Title: title,
                Body: body,
                Language: null,
                SourceTitle: null,
                SourceUrl: null,
                SourceSavedUtc: null,
                Thoughts: null,
                Style: new NoteStyle(),
                AttachApp: null,
                AttachTitleContains: null,
                RemindUtc: null,
                IsTemplate: true,
                CreatedUtc: now,
                UpdatedUtc: now,
                DeletedUtc: null,
                Tags: tags);
            await UpsertAsync(note, ct).ConfigureAwait(false);
        }
    }

    public Task UpsertAsync(NoteRecord note, CancellationToken ct = default)
    {
        return db.RunWriteAsync(async (conn, tx) =>
        {
            var styleJson = JsonSerializer.Serialize(note.Style, StorageJsonContext.Default.NoteStyle);

            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO note (
                        id, type, title, body, language, source_title, source_url, source_saved_utc,
                        thoughts, style_json, attach_app, attach_title_contains, remind_utc,
                        is_template, created_utc, updated_utc, deleted_utc
                    ) VALUES (
                        $id, $type, $title, $body, $lang, $stitle, $surl, $ssaved,
                        $thoughts, $style, $aapp, $atitle, $remind,
                        $tmpl, $created, $updated, $deleted
                    )
                    ON CONFLICT(id) DO UPDATE SET
                        type = excluded.type,
                        title = excluded.title,
                        body = excluded.body,
                        language = excluded.language,
                        source_title = excluded.source_title,
                        source_url = excluded.source_url,
                        source_saved_utc = excluded.source_saved_utc,
                        thoughts = excluded.thoughts,
                        style_json = excluded.style_json,
                        attach_app = excluded.attach_app,
                        attach_title_contains = excluded.attach_title_contains,
                        remind_utc = excluded.remind_utc,
                        is_template = excluded.is_template,
                        updated_utc = excluded.updated_utc,
                        deleted_utc = excluded.deleted_utc;
                    """;

                cmd.Parameters.AddWithValue("$id", note.Id);
                cmd.Parameters.AddWithValue("$type", note.Type.ToString().ToLowerInvariant());
                cmd.Parameters.AddWithValue("$title", note.Title);
                cmd.Parameters.AddWithValue("$body", note.Body);
                cmd.Parameters.AddWithValue("$lang", (object?)note.Language ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$stitle", (object?)note.SourceTitle ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$surl", (object?)note.SourceUrl ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$ssaved", (object?)note.SourceSavedUtc?.ToString("O") ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$thoughts", (object?)note.Thoughts ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$style", styleJson);
                cmd.Parameters.AddWithValue("$aapp", (object?)note.AttachApp ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$atitle", (object?)note.AttachTitleContains ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$remind", (object?)note.RemindUtc?.ToString("O") ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$tmpl", note.IsTemplate ? 1 : 0);
                cmd.Parameters.AddWithValue("$created", note.CreatedUtc.ToString("O"));
                cmd.Parameters.AddWithValue("$updated", note.UpdatedUtc.ToString("O"));
                cmd.Parameters.AddWithValue("$deleted", (object?)note.DeletedUtc?.ToString("O") ?? DBNull.Value);

                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // Update tags
            await using (var delTags = conn.CreateCommand())
            {
                delTags.Transaction = tx;
                delTags.CommandText = "DELETE FROM note_tag WHERE note_id = $id;";
                delTags.Parameters.AddWithValue("$id", note.Id);
                await delTags.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            foreach (var rawTag in note.Tags.Select(NormalizeTag).Where(static t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                await using var insTag = conn.CreateCommand();
                insTag.Transaction = tx;
                insTag.CommandText = "INSERT OR IGNORE INTO note_tag(note_id, tag) VALUES ($id, $tag);";
                insTag.Parameters.AddWithValue("$id", note.Id);
                insTag.Parameters.AddWithValue("$tag", rawTag);
                await insTag.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // Update FTS5 index atomically inside the same transaction (PRD §10.1)
            await using (var delFts = conn.CreateCommand())
            {
                delFts.Transaction = tx;
                delFts.CommandText = "DELETE FROM note_search WHERE note_id = $id;";
                delFts.Parameters.AddWithValue("$id", note.Id);
                await delFts.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (note.DeletedUtc is null)
            {
                await using var insFts = conn.CreateCommand();
                insFts.Transaction = tx;
                insFts.CommandText = """
                    INSERT INTO note_search(title, body, thoughts, source_title, note_id)
                    VALUES ($title, $body, $thoughts, $stitle, $id);
                    """;
                insFts.Parameters.AddWithValue("$title", note.Title);
                insFts.Parameters.AddWithValue("$body", note.Body);
                insFts.Parameters.AddWithValue("$thoughts", note.Thoughts ?? string.Empty);
                insFts.Parameters.AddWithValue("$stitle", note.SourceTitle ?? string.Empty);
                insFts.Parameters.AddWithValue("$id", note.Id);
                await insFts.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }, ct);
    }

    public async Task<NoteRecord?> GetByIdAsync(string id, CancellationToken ct = default)
    {
        await using var conn = await db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM note WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        var tags = await LoadTagsForNoteAsync(conn, id, ct).ConfigureAwait(false);
        return ReadNote(reader, tags);
    }

    public async Task<IReadOnlyList<NoteRecord>> ListActiveAsync(
        NoteType? filterType = null,
        string? filterTag = null,
        bool templatesOnly = false,
        int limit = 200,
        CancellationToken ct = default)
    {
        await using var conn = await db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();

        var clauses = new List<string>
        {
            "n.deleted_utc IS NULL",
            templatesOnly ? "n.is_template = 1" : "n.is_template = 0"
        };

        string join = string.Empty;
        if (!string.IsNullOrWhiteSpace(filterTag))
        {
            join = "INNER JOIN note_tag t ON t.note_id = n.id";
            clauses.Add("LOWER(t.tag) = LOWER($tag)");
            cmd.Parameters.AddWithValue("$tag", NormalizeTag(filterTag));
        }

        if (filterType.HasValue)
        {
            clauses.Add("n.type = $type");
            cmd.Parameters.AddWithValue("$type", filterType.Value.ToString().ToLowerInvariant());
        }

        cmd.CommandText = $"""
            SELECT n.* FROM note n
            {join}
            WHERE {string.Join(" AND ", clauses)}
            ORDER BY n.updated_utc DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);

        return await ReadNotesWithTagsAsync(conn, cmd, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Full-text FTS5 search with optional type &amp; tag filters (&lt;50ms even with 5,000+ notes, PRD §6.11).
    /// </summary>
    public async Task<IReadOnlyList<NoteRecord>> SearchAsync(
        string query,
        NoteType? filterType = null,
        string? filterTag = null,
        int limit = 50,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return await ListActiveAsync(filterType, filterTag, templatesOnly: false, limit: limit, ct: ct).ConfigureAwait(false);
        }

        var ftsQuery = BuildSafeFtsQuery(query);
        if (string.IsNullOrEmpty(ftsQuery))
        {
            return [];
        }

        await using var conn = await db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();

        var clauses = new List<string> { "n.deleted_utc IS NULL", "n.is_template = 0" };
        string joinTag = string.Empty;

        if (!string.IsNullOrWhiteSpace(filterTag))
        {
            joinTag = "INNER JOIN note_tag t ON t.note_id = n.id";
            clauses.Add("LOWER(t.tag) = LOWER($tag)");
            cmd.Parameters.AddWithValue("$tag", NormalizeTag(filterTag));
        }

        if (filterType.HasValue)
        {
            clauses.Add("n.type = $type");
            cmd.Parameters.AddWithValue("$type", filterType.Value.ToString().ToLowerInvariant());
        }

        cmd.CommandText = $"""
            SELECT n.* FROM note_search ns
            INNER JOIN note n ON n.id = ns.note_id
            {joinTag}
            WHERE note_search MATCH $q AND {string.Join(" AND ", clauses)}
            ORDER BY bm25(note_search), n.updated_utc DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$q", ftsQuery);
        cmd.Parameters.AddWithValue("$limit", limit);

        return await ReadNotesWithTagsAsync(conn, cmd, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Soft-deletes a note into the 30-day bin (NOTE-7).
    /// </summary>
    public Task SoftDeleteAsync(string id, DateTimeOffset? deletedAtUtc = null, CancellationToken ct = default)
    {
        return db.RunWriteAsync(async (conn, tx) =>
        {
            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE note SET deleted_utc = $ts WHERE id = $id;";
                cmd.Parameters.AddWithValue("$id", id);
                cmd.Parameters.AddWithValue("$ts", (deletedAtUtc ?? DateTimeOffset.UtcNow).ToString("O"));
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var delFts = conn.CreateCommand())
            {
                delFts.Transaction = tx;
                delFts.CommandText = "DELETE FROM note_search WHERE note_id = $id;";
                delFts.Parameters.AddWithValue("$id", id);
                await delFts.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }, ct);
    }

    public async Task RestoreFromBinAsync(string id, CancellationToken ct = default)
    {
        var existing = await GetByIdAsync(id, ct).ConfigureAwait(false);
        if (existing is null) return;
        await UpsertAsync(existing with { DeletedUtc = null, UpdatedUtc = DateTimeOffset.UtcNow }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<NoteRecord>> ListBinAsync(CancellationToken ct = default)
    {
        await using var conn = await db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM note WHERE deleted_utc IS NOT NULL ORDER BY deleted_utc DESC;";
        return await ReadNotesWithTagsAsync(conn, cmd, ct).ConfigureAwait(false);
    }

    public Task<int> PurgeExpiredBinAsync(DateTimeOffset? nowUtc = null, CancellationToken ct = default)
    {
        var cutoff = (nowUtc ?? DateTimeOffset.UtcNow).AddDays(-30).ToString("O");
        return db.RunWriteAsync(async (conn, tx) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM note WHERE deleted_utc IS NOT NULL AND deleted_utc <= $cutoff;";
            cmd.Parameters.AddWithValue("$cutoff", cutoff);
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, ct);
    }

    public Task SavePinAsync(NotePinRecord pin, CancellationToken ct = default)
    {
        return db.RunWriteAsync(async (conn, tx) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO note_pin(note_id, monitor, x, y, w, h, on_top, collapsed)
                VALUES ($id, $mon, $x, $y, $w, $h, $top, $col)
                ON CONFLICT(note_id) DO UPDATE SET
                    monitor = excluded.monitor, x = excluded.x, y = excluded.y,
                    w = excluded.w, h = excluded.h, on_top = excluded.on_top, collapsed = excluded.collapsed;
                """;
            cmd.Parameters.AddWithValue("$id", pin.NoteId);
            cmd.Parameters.AddWithValue("$mon", pin.Monitor);
            cmd.Parameters.AddWithValue("$x", pin.X);
            cmd.Parameters.AddWithValue("$y", pin.Y);
            cmd.Parameters.AddWithValue("$w", pin.Width);
            cmd.Parameters.AddWithValue("$h", pin.Height);
            cmd.Parameters.AddWithValue("$top", pin.OnTop ? 1 : 0);
            cmd.Parameters.AddWithValue("$col", pin.Collapsed ? 1 : 0);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, ct);
    }

    public Task RemovePinAsync(string noteId, CancellationToken ct = default)
    {
        return db.RunWriteAsync(async (conn, tx) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM note_pin WHERE note_id = $id;";
            cmd.Parameters.AddWithValue("$id", noteId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, ct);
    }

    public async Task<IReadOnlyList<NotePinRecord>> ListPinsAsync(CancellationToken ct = default)
    {
        await using var conn = await db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT p.note_id, p.monitor, p.x, p.y, p.w, p.h, p.on_top, p.collapsed
            FROM note_pin p
            INNER JOIN note n ON n.id = p.note_id
            WHERE n.deleted_utc IS NULL;
            """;

        var list = new List<NotePinRecord>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new NotePinRecord(
                r.GetString(0), r.GetString(1), r.GetDouble(2), r.GetDouble(3),
                r.GetDouble(4), r.GetDouble(5), r.GetInt32(6) != 0, r.GetInt32(7) != 0));
        }
        return list;
    }

    public async Task<IReadOnlyList<NoteRecord>> GetAttachedNotesAsync(string processName, string windowTitle, CancellationToken ct = default)
    {
        await using var conn = await db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT * FROM note
            WHERE deleted_utc IS NULL
              AND (attach_app IS NOT NULL OR attach_title_contains IS NOT NULL);
            """;

        var all = await ReadNotesWithTagsAsync(conn, cmd, ct).ConfigureAwait(false);
        return all.Where(n =>
            (string.IsNullOrWhiteSpace(n.AttachApp) ||
             string.Equals(n.AttachApp, processName, StringComparison.OrdinalIgnoreCase)) &&
            (string.IsNullOrWhiteSpace(n.AttachTitleContains) ||
             windowTitle.Contains(n.AttachTitleContains, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    public async Task<IReadOnlyList<NoteRecord>> GetDueRemindersAsync(DateTimeOffset nowUtc, CancellationToken ct = default)
    {
        await using var conn = await db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT * FROM note
            WHERE deleted_utc IS NULL AND remind_utc IS NOT NULL AND remind_utc <= $now;
            """;
        cmd.Parameters.AddWithValue("$now", nowUtc.ToString("O"));
        return await ReadNotesWithTagsAsync(conn, cmd, ct).ConfigureAwait(false);
    }

    public Task AddAttachmentAsync(NoteAttachmentRecord attachment, CancellationToken ct = default)
    {
        return db.RunWriteAsync(async (conn, tx) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR REPLACE INTO attachment(id, note_id, path, is_saved_copy)
                VALUES ($id, $nid, $path, $saved);
                """;
            cmd.Parameters.AddWithValue("$id", attachment.Id);
            cmd.Parameters.AddWithValue("$nid", attachment.NoteId);
            cmd.Parameters.AddWithValue("$path", attachment.Path);
            cmd.Parameters.AddWithValue("$saved", attachment.IsSavedCopy ? 1 : 0);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, ct);
    }

    public async Task<IReadOnlyList<NoteAttachmentRecord>> ListAttachmentsAsync(string noteId, CancellationToken ct = default)
    {
        await using var conn = await db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, note_id, path, is_saved_copy FROM attachment WHERE note_id = $nid;";
        cmd.Parameters.AddWithValue("$nid", noteId);
        var list = new List<NoteAttachmentRecord>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new NoteAttachmentRecord(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3) != 0));
        }
        return list;
    }

    private static async Task<IReadOnlyList<NoteRecord>> ReadNotesWithTagsAsync(
        SqliteConnection conn, SqliteCommand cmd, CancellationToken ct)
    {
        var rawNotes = new List<NoteRecord>();
        await using (var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                rawNotes.Add(ReadNote(reader, []));
            }
        }

        if (rawNotes.Count == 0) return rawNotes;

        // Batch-load tags for returned notes
        var tagMap = new Dictionary<string, List<string>>(rawNotes.Count);
        await using (var tagCmd = conn.CreateCommand())
        {
            var paramNames = new List<string>(rawNotes.Count);
            for (int i = 0; i < rawNotes.Count; i++)
            {
                var p = $"$n{i}";
                paramNames.Add(p);
                tagCmd.Parameters.AddWithValue(p, rawNotes[i].Id);
            }

            tagCmd.CommandText = $"SELECT note_id, tag FROM note_tag WHERE note_id IN ({string.Join(',', paramNames)});";
            await using var tr = await tagCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await tr.ReadAsync(ct).ConfigureAwait(false))
            {
                var nid = tr.GetString(0);
                if (!tagMap.TryGetValue(nid, out var list))
                {
                    list = [];
                    tagMap[nid] = list;
                }
                list.Add(tr.GetString(1));
            }
        }

        return rawNotes.Select(n => tagMap.TryGetValue(n.Id, out var t) ? n with { Tags = t } : n).ToList();
    }

    private static async Task<IReadOnlyList<string>> LoadTagsForNoteAsync(SqliteConnection conn, string noteId, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT tag FROM note_tag WHERE note_id = $id;";
        cmd.Parameters.AddWithValue("$id", noteId);
        var list = new List<string>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(r.GetString(0));
        }
        return list;
    }

    private static NoteRecord ReadNote(SqliteDataReader r, IReadOnlyList<string> tags)
    {
        var typeStr = r.GetString(r.GetOrdinal("type"));
        var noteType = typeStr switch
        {
            "checklist" => NoteType.Checklist,
            "code" => NoteType.Code,
            "source" => NoteType.Source,
            _ => NoteType.Text
        };

        var styleJson = r.GetString(r.GetOrdinal("style_json"));
        NoteStyle style;
        try
        {
            style = JsonSerializer.Deserialize(styleJson, StorageJsonContext.Default.NoteStyle) ?? new NoteStyle();
        }
        catch
        {
            style = new NoteStyle();
        }

        return new NoteRecord(
            Id: r.GetString(r.GetOrdinal("id")),
            Type: noteType,
            Title: r.GetString(r.GetOrdinal("title")),
            Body: r.GetString(r.GetOrdinal("body")),
            Language: GetNullableString(r, "language"),
            SourceTitle: GetNullableString(r, "source_title"),
            SourceUrl: GetNullableString(r, "source_url"),
            SourceSavedUtc: GetNullableDate(r, "source_saved_utc"),
            Thoughts: GetNullableString(r, "thoughts"),
            Style: style,
            AttachApp: GetNullableString(r, "attach_app"),
            AttachTitleContains: GetNullableString(r, "attach_title_contains"),
            RemindUtc: GetNullableDate(r, "remind_utc"),
            IsTemplate: r.GetInt32(r.GetOrdinal("is_template")) != 0,
            CreatedUtc: DateTimeOffset.Parse(r.GetString(r.GetOrdinal("created_utc")), CultureInfo.InvariantCulture),
            UpdatedUtc: DateTimeOffset.Parse(r.GetString(r.GetOrdinal("updated_utc")), CultureInfo.InvariantCulture),
            DeletedUtc: GetNullableDate(r, "deleted_utc"),
            Tags: tags);
    }

    private static string? GetNullableString(SqliteDataReader r, string col)
    {
        var ord = r.GetOrdinal(col);
        return r.IsDBNull(ord) ? null : r.GetString(ord);
    }

    private static DateTimeOffset? GetNullableDate(SqliteDataReader r, string col)
    {
        var s = GetNullableString(r, col);
        return string.IsNullOrWhiteSpace(s) ? null : DateTimeOffset.Parse(s, CultureInfo.InvariantCulture);
    }

    private static string NormalizeTag(string tag) => tag.Trim().TrimStart('#');

    private static string BuildSafeFtsQuery(string query)
    {
        // Sanitize user input into safe FTS5 prefix tokens so special chars like '-', '"', '*' never throw SQL errors
        var tokens = query.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(static tok => new string(tok.Where(c => char.IsLetterOrDigit(c) || c == '_').ToArray()))
            .Where(static tok => tok.Length > 0)
            .Select(static tok => $"\"{tok}\"*")
            .ToList();
        return string.Join(" AND ", tokens);
    }
}
