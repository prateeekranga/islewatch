using Islewatch.Core.Notes;
using Islewatch.Core.Shelf;
using Islewatch.Storage;
using Islewatch.Storage.Repositories;

namespace Islewatch.Features.Workspace;

/// <summary>
/// High-level Notes service (NOTE-1..NOTE-11, DEV-1..DEV-5, RES-1..RES-3):
/// autosave &lt;1s, auto Code note detection, secret detection warning, templates, 30-day bin, Markdown export.
/// </summary>
public sealed class NotesService(NoteRepository repo)
{
    public const int MaxInlinePasteBytes = 1_000_000; // 1 MB edge case (PRD §6.11)

    public event Action? NotesChanged;

    public void NotifyExternalChange() => NotesChanged?.Invoke();

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await repo.SeedBuiltInTemplatesAsync(ct).ConfigureAwait(false);
        await repo.PurgeExpiredBinAsync(ct: ct).ConfigureAwait(false);
    }

    public async Task<NoteRecord> CreateNoteAsync(
        NoteType type = NoteType.Text,
        string title = "",
        string body = "",
        string? language = null,
        string? sourceTitle = null,
        string? sourceUrl = null,
        IReadOnlyList<string>? tags = null,
        CancellationToken ct = default)
    {
        // DEV-1: Paste code -> auto-convert to Code note with guessed language
        if (type == NoteType.Text && !string.IsNullOrWhiteSpace(body))
        {
            var (isCode, detectedLang) = CodeLanguageDetector.Detect(body);
            if (isCode)
            {
                type = NoteType.Code;
                language ??= detectedLang;
            }
        }

        var now = DateTimeOffset.UtcNow;
        var note = new NoteRecord(
            Id: Guid.NewGuid().ToString("N"),
            Type: type,
            Title: title,
            Body: body,
            Language: language,
            SourceTitle: sourceTitle,
            SourceUrl: sourceUrl,
            SourceSavedUtc: type == NoteType.Source ? now : null,
            Thoughts: null,
            Style: new NoteStyle(),
            AttachApp: null,
            AttachTitleContains: null,
            RemindUtc: null,
            IsTemplate: false,
            CreatedUtc: now,
            UpdatedUtc: now,
            DeletedUtc: null,
            Tags: tags ?? []);

        await repo.UpsertAsync(note, ct).ConfigureAwait(false);
        NotesChanged?.Invoke();
        return note;
    }

    public async Task<NoteRecord> CreateFromTemplateAsync(NoteRecord template, CancellationToken ct = default)
    {
        return await CreateNoteAsync(
            type: template.Type,
            title: template.Title,
            body: template.Body,
            language: template.Language,
            tags: template.Tags.Where(t => !string.Equals(t, "template", StringComparison.OrdinalIgnoreCase)).ToList(),
            ct: ct).ConfigureAwait(false);
    }

    public async Task SaveAsTemplateAsync(NoteRecord note, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var copy = note with
        {
            Id = Guid.NewGuid().ToString("N"),
            IsTemplate = true,
            CreatedUtc = now,
            UpdatedUtc = now,
            DeletedUtc = null
        };
        await repo.UpsertAsync(copy, ct).ConfigureAwait(false);
        NotesChanged?.Invoke();
    }

    public async Task<(NoteRecord Saved, SecretDetector.SecretWarning? Warning)> SaveNoteAsync(NoteRecord note, CancellationToken ct = default)
    {
        var updated = note with { UpdatedUtc = DateTimeOffset.UtcNow };
        await repo.UpsertAsync(updated, ct).ConfigureAwait(false);
        NotesChanged?.Invoke();
        return (updated, SecretDetector.Inspect(updated.Body));
    }

    public async Task SoftDeleteAsync(string noteId, CancellationToken ct = default)
    {
        await repo.SoftDeleteAsync(noteId, ct: ct).ConfigureAwait(false);
        NotesChanged?.Invoke();
    }

    public async Task RestoreAsync(string noteId, CancellationToken ct = default)
    {
        await repo.RestoreFromBinAsync(noteId, ct).ConfigureAwait(false);
        NotesChanged?.Invoke();
    }

    public Task<IReadOnlyList<NoteRecord>> SearchAsync(string query, NoteType? type = null, string? tag = null, CancellationToken ct = default) =>
        repo.SearchAsync(query, type, tag, ct: ct);

    public Task<IReadOnlyList<NoteRecord>> ListActiveAsync(NoteType? type = null, string? tag = null, CancellationToken ct = default) =>
        repo.ListActiveAsync(type, tag, templatesOnly: false, ct: ct);

    public Task<IReadOnlyList<NoteRecord>> ListTemplatesAsync(CancellationToken ct = default) =>
        repo.ListActiveAsync(templatesOnly: true, ct: ct);

    public Task<IReadOnlyList<NoteRecord>> ListBinAsync(CancellationToken ct = default) =>
        repo.ListBinAsync(ct);

    public Task<NoteRecord?> GetByIdAsync(string id, CancellationToken ct = default) =>
        repo.GetByIdAsync(id, ct);

    public Task SavePinAsync(NotePinRecord pin, CancellationToken ct = default) => repo.SavePinAsync(pin, ct);
    public Task RemovePinAsync(string noteId, CancellationToken ct = default) => repo.RemovePinAsync(noteId, ct);
    public Task<IReadOnlyList<NotePinRecord>> ListPinsAsync(CancellationToken ct = default) => repo.ListPinsAsync(ct);
    public Task<IReadOnlyList<NoteRecord>> GetAttachedNotesAsync(string proc, string title, CancellationToken ct = default) =>
        repo.GetAttachedNotesAsync(proc, title, ct);

    public async Task<string> ExportNoteAsync(NoteRecord note, string outputDir, CancellationToken ct = default)
    {
        var attachments = await repo.ListAttachmentsAsync(note.Id, ct).ConfigureAwait(false);
        return await MarkdownNoteExporter.ExportNoteToDirectoryAsync(note, outputDir, attachments, ct).ConfigureAwait(false);
    }

    public async Task<int> ExportAllNotesAsync(string outputDir, CancellationToken ct = default)
    {
        var notes = await repo.ListActiveAsync(limit: 10_000, ct: ct).ConfigureAwait(false);
        foreach (var note in notes)
        {
            await ExportNoteAsync(note, outputDir, ct).ConfigureAwait(false);
        }
        return notes.Count;
    }
}

/// <summary>
/// High-level File Shelf service (PRD §6.12 FILE-1..FILE-11).
/// Keeps disk file pointers without copying/moving user files; saves virtual drops into SavedCopiesDirectory.
/// </summary>
public sealed class ShelfService(ShelfRepository repo, IslandDatabase db)
{
    public event Action? ShelfChanged;

    public async Task InitializeAsync(int clearAfterDays = 7, CancellationToken ct = default)
    {
        if (clearAfterDays > 0)
        {
            await repo.PurgeExpiredAsync(TimeSpan.FromDays(clearAfterDays), ct: ct).ConfigureAwait(false);
        }
    }

    public Task<IReadOnlyList<ShelfItemRecord>> ListItemsAsync(CancellationToken ct = default) =>
        repo.ListAsync(ct);

    public async Task<ShelfItemRecord> HoldDiskPathAsync(string path, CancellationToken ct = default)
    {
        var existing = await repo.ListAsync(ct).ConfigureAwait(false);
        var kind = Directory.Exists(path)
            ? ShelfItemKind.Folder
            : IsImageExtension(Path.GetExtension(path)) ? ShelfItemKind.Image : ShelfItemKind.File;

        var item = new ShelfItemRecord(
            Id: Guid.NewGuid().ToString("N"),
            Kind: kind,
            Path: path,
            Content: null,
            IsSavedCopy: false, // FILE-3: pointer only!
            Pinned: false,
            Position: existing.Count,
            AddedUtc: DateTimeOffset.UtcNow);

        await repo.AddAsync(item, ct).ConfigureAwait(false);
        ShelfChanged?.Invoke();
        return item;
    }

    /// <summary>
    /// FILE-7: Materializes virtual items (e.g., dragged browser image or attachment bytes) into SavedCopiesDirectory.
    /// </summary>
    public async Task<ShelfItemRecord> HoldVirtualBytesAsync(string suggestedFileName, byte[] bytes, CancellationToken ct = default)
    {
        Directory.CreateDirectory(db.SavedCopiesDirectory);
        var safeName = MarkdownNoteExporter.SanitizeFileName(Path.GetFileNameWithoutExtension(suggestedFileName));
        var ext = Path.GetExtension(suggestedFileName);
        if (string.IsNullOrWhiteSpace(ext)) ext = ".bin";
        var destPath = Path.Combine(db.SavedCopiesDirectory, $"{safeName}-{Guid.NewGuid().ToString("N")[..6]}{ext}");
        await File.WriteAllBytesAsync(destPath, bytes, ct).ConfigureAwait(false);

        var existing = await repo.ListAsync(ct).ConfigureAwait(false);
        var item = new ShelfItemRecord(
            Id: Guid.NewGuid().ToString("N"),
            Kind: IsImageExtension(ext) ? ShelfItemKind.Image : ShelfItemKind.File,
            Path: destPath,
            Content: null,
            IsSavedCopy: true,
            Pinned: false,
            Position: existing.Count,
            AddedUtc: DateTimeOffset.UtcNow);

        await repo.AddAsync(item, ct).ConfigureAwait(false);
        ShelfChanged?.Invoke();
        return item;
    }

    public async Task<ShelfItemRecord> HoldLinkOrTextAsync(string text, CancellationToken ct = default)
    {
        var trimmed = text.Trim();
        bool isLink = Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

        var existing = await repo.ListAsync(ct).ConfigureAwait(false);
        var item = new ShelfItemRecord(
            Id: Guid.NewGuid().ToString("N"),
            Kind: isLink ? ShelfItemKind.Link : ShelfItemKind.Text,
            Path: null,
            Content: trimmed,
            IsSavedCopy: false,
            Pinned: false,
            Position: existing.Count,
            AddedUtc: DateTimeOffset.UtcNow);

        await repo.AddAsync(item, ct).ConfigureAwait(false);
        ShelfChanged?.Invoke();
        return item;
    }

    /// <summary>
    /// FILE-5: Removes shelf reference ONLY. Never touches user files on disk.
    /// </summary>
    public async Task RemoveItemAsync(string id, CancellationToken ct = default)
    {
        await repo.RemoveAsync(id, ct).ConfigureAwait(false);
        ShelfChanged?.Invoke();
    }

    public async Task SetPinnedAsync(string id, bool pinned, CancellationToken ct = default)
    {
        await repo.SetPinnedAsync(id, pinned, ct).ConfigureAwait(false);
        ShelfChanged?.Invoke();
    }

    private static bool IsImageExtension(string ext) => ext.ToLowerInvariant() is
        ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp" or ".svg" or ".ico";
}
