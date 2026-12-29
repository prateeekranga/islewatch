using System.Diagnostics;
using Islewatch.Core.Contracts;
using Islewatch.Core.Notes;
using Islewatch.Core.Shelf;
using Islewatch.Storage;
using Islewatch.Storage.Repositories;
using Xunit;

namespace Islewatch.Core.Tests;

public sealed class NotesAndShelfAcceptanceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"islewatch-test-{Guid.NewGuid():N}");

    public NotesAndShelfAcceptanceTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task Notes_100NotesAndPinsSurviveReopen_AndExactCodeSpacingPreserved()
    {
        using (var db = new IslandDatabase(_tempDir))
        {
            await db.InitializeAsync();
            var repo = new NoteRepository(db);
            var now = DateTimeOffset.UtcNow;

            for (int i = 0; i < 100; i++)
            {
                var codeBody = $"\tif (x == {i}) {{\n\t\treturn \"tabbed\\t{i}\";\n\t}}";
                var id = $"note-{i:D3}";
                await repo.UpsertAsync(new NoteRecord(
                    id, NoteType.Code, $"Snippet {i}", codeBody, "csharp",
                    null, null, null, null, new NoteStyle(), null, null, null,
                    false, now, now, null, ["dev", $"tag{i % 5}"]));
                await repo.SavePinAsync(new NotePinRecord(id, "MON1", 100 + i, 120, 300, 220, true, false));
            }
            db.ClosePools();
        }

        // Reopen fresh instance (simulates restart / forced shutdown recovery via WAL)
        using (var db2 = new IslandDatabase(_tempDir))
        {
            await db2.InitializeAsync();
            var repo2 = new NoteRepository(db2);
            var notes = await repo2.ListActiveAsync(limit: 200);
            var pins = await repo2.ListPinsAsync();

            Assert.Equal(100, notes.Count);
            Assert.Equal(100, pins.Count);
            var n42 = await repo2.GetByIdAsync("note-042");
            Assert.NotNull(n42);
            Assert.Equal("\tif (x == 42) {\n\t\treturn \"tabbed\\t42\";\n\t}", n42!.Body);
            db2.ClosePools();
        }
    }

    [Fact]
    public async Task Notes_5000NotesFts5Search_CompletesUnder50ms()
    {
        using var db = new IslandDatabase(_tempDir);
        await db.InitializeAsync();
        var repo = new NoteRepository(db);

        // Bulk insert 5,000 notes inside one transaction for fast test setup
        var nowStr = DateTimeOffset.UtcNow.ToString("O");
        await db.RunWriteAsync(async (conn, tx) =>
        {
            for (int i = 0; i < 5000; i++)
            {
                var id = $"bulk-{i}";
                var title = i == 4321 ? "Quantum Architecture Spec" : $"General Note {i}";
                var body = i == 4321 ? "Contains hyperspace calibration token zeta99" : $"Routine daily note body text entry number {i}";

                await using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = "INSERT INTO note(id,type,title,body,style_json,is_template,created_utc,updated_utc) VALUES($id,'text',$t,$b,'{}',0,$now,$now);";
                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.Parameters.AddWithValue("$t", title);
                    cmd.Parameters.AddWithValue("$b", body);
                    cmd.Parameters.AddWithValue("$now", nowStr);
                    await cmd.ExecuteNonQueryAsync();
                }

                await using (var fts = conn.CreateCommand())
                {
                    fts.Transaction = tx;
                    fts.CommandText = "INSERT INTO note_search(title,body,thoughts,source_title,note_id) VALUES($t,$b,'','',$id);";
                    fts.Parameters.AddWithValue("$t", title);
                    fts.Parameters.AddWithValue("$b", body);
                    fts.Parameters.AddWithValue("$id", id);
                    await fts.ExecuteNonQueryAsync();
                }
            }
        });

        // Warm SQLite page cache once, then measure PRD §6.11 target (<50ms at 5,000 notes)
        _ = await repo.SearchAsync("General");

        var sw = Stopwatch.StartNew();
        var hits = await repo.SearchAsync("hyperspace zeta99");
        sw.Stop();

        Assert.Single(hits);
        Assert.Equal("bulk-4321", hits[0].Id);
        Assert.True(sw.ElapsedMilliseconds < 50, $"FTS5 search took {sw.ElapsedMilliseconds}ms (target <50ms)");
        db.ClosePools();
    }

    [Fact]
    public void Notes_SecretDetectorAndCodeDetector_WorkAccurately()
    {
        Assert.NotNull(SecretDetector.Inspect("ANTHROPIC_API_KEY=sk-ant-api03-abcdefghijklmnopqrstuvwxyz123456"));
        Assert.NotNull(SecretDetector.Inspect("AKIAIOSFODNN7EXAMPLE"));
        Assert.NotNull(SecretDetector.Inspect("-----BEGIN RSA PRIVATE KEY-----\nMIIE..."));
        Assert.Null(SecretDetector.Inspect("Buy milk and eggs tomorrow morning."));

        var (isCs, langCs) = CodeLanguageDetector.Detect("public sealed class Foo { public void Bar() {} }");
        Assert.True(isCs);
        Assert.Equal("csharp", langCs);

        var (isPy, langPy) = CodeLanguageDetector.Detect("def compute_total(items):\n    return sum(items)");
        Assert.True(isPy);
        Assert.Equal("python", langPy);
    }

    [Fact]
    public async Task Shelf_200SafetyDragsAndRemovals_NeverAlterOrDeleteOriginals()
    {
        var userFilesDir = Path.Combine(_tempDir, "user-originals");
        Directory.CreateDirectory(userFilesDir);

        using var db = new IslandDatabase(Path.Combine(_tempDir, "appdata"));
        await db.InitializeAsync();
        var repo = new ShelfRepository(db);

        // Create 200 user files, hold them on shelf, test drag mode defaults, remove all from shelf, and erase app data
        var createdPaths = new List<string>(200);
        for (int i = 0; i < 200; i++)
        {
            var p = Path.Combine(userFilesDir, $"doc-{i}.txt");
            var content = $"original-content-{i}";
            await File.WriteAllTextAsync(p, content);
            createdPaths.Add(p);

            Assert.Equal(DragTransferMode.Copy, ShelfRules.ResolveDragTransferMode(isShiftHeld: false));
            Assert.Equal(DragTransferMode.Move, ShelfRules.ResolveDragTransferMode(isShiftHeld: true));

            var item = new ShelfItemRecord($"s-{i}", ShelfItemKind.File, p, null, IsSavedCopy: false, Pinned: false, Position: i, DateTimeOffset.UtcNow);
            await repo.AddAsync(item);
            await repo.RemoveAsync(item.Id);
        }

        // Also verify SEC-8 Delete Everything never touches user originals!
        var secretStore = new InMemorySecretStore();
        secretStore.SetSecret("anthropic_api_key", "sk-test");
        var eraser = new DataEraser(db, secretStore);
        eraser.DeleteEverything();

        Assert.Null(secretStore.GetSecret("anthropic_api_key"));
        for (int i = 0; i < 200; i++)
        {
            Assert.True(File.Exists(createdPaths[i]), $"Original user file {i} was deleted!");
            Assert.Equal($"original-content-{i}", await File.ReadAllTextAsync(createdPaths[i]));
        }
    }

    [Fact]
    public async Task Database_DailyBackupKeepsAtMostSevenCopies_AndExportCreatesMarkdown()
    {
        using var db = new IslandDatabase(_tempDir);
        await db.InitializeAsync();

        var baseDate = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        for (int d = 0; d < 10; d++)
        {
            await db.EnsureDailyBackupAsync(baseDate.AddDays(d), maxCopies: 7);
        }

        var backups = Directory.GetFiles(db.BackupsDirectory, "island-*.db");
        Assert.Equal(7, backups.Length);

        var note = new NoteRecord(
            "n1", NoteType.Source, "Research Quote", "Quoted sentence", null,
            "Example Page", "https://example.com", baseDate, "My thoughts here",
            new NoteStyle(), null, null, null, false, baseDate, baseDate, null, ["research"]);

        var outDir = Path.Combine(_tempDir, "exported");
        var mdPath = await MarkdownNoteExporter.ExportNoteToDirectoryAsync(note, outDir);
        Assert.True(File.Exists(mdPath));
        var md = await File.ReadAllTextAsync(mdPath);
        Assert.Contains("Research Quote", md);
        Assert.Contains("https://example.com", md);
        Assert.Contains("My thoughts here", md);

        // Duplicate title export should disambiguate filename instead of overwriting (Nit #17)
        var note2 = note with { Id = "n2abcdef" };
        var mdPath2 = await MarkdownNoteExporter.ExportNoteToDirectoryAsync(note2, outDir);
        Assert.NotEqual(mdPath, mdPath2);
        Assert.True(File.Exists(mdPath2));
        db.ClosePools();
    }

    [Fact]
    public async Task Notes_30DayBinSoftDeleteRestoreAndExpiryPurge_AndDocumentExtractorValidation()
    {
        using var db = new IslandDatabase(_tempDir);
        await db.InitializeAsync();
        var repo = new NoteRepository(db);
        var now = DateTimeOffset.UtcNow;

        var keep = new NoteRecord("keep1", NoteType.Text, "Keep me", "Body", null, null, null, null, null, new NoteStyle(), null, null, null, false, now, now, null, []);
        var oldDel = keep with { Id = "old1", Title = "Expired" };
        await repo.UpsertAsync(keep);
        await repo.UpsertAsync(oldDel);

        await repo.SoftDeleteAsync("keep1", now.AddDays(-2));
        await repo.SoftDeleteAsync("old1", now.AddDays(-35));

        Assert.Equal(2, (await repo.ListBinAsync()).Count);
        int purged = await repo.PurgeExpiredBinAsync(now);
        Assert.Equal(1, purged);
        Assert.Null(await repo.GetByIdAsync("old1"));

        await repo.RestoreFromBinAsync("keep1");
        var restored = await repo.GetByIdAsync("keep1");
        Assert.NotNull(restored);
        Assert.Null(restored!.DeletedUtc);

        // DocumentTextExtractor rejects spoofed PDF magic bytes (AI-2)
        var fakePdf = Path.Combine(_tempDir, "fake.pdf");
        await File.WriteAllTextAsync(fakePdf, "not a real pdf");
        await Assert.ThrowsAsync<InvalidDataException>(() => Islewatch.Ai.DocumentTextExtractor.ExtractAsync(fakePdf));

        // DocumentTextExtractor reads plain markdown cleanly
        var mdFile = Path.Combine(_tempDir, "sample.md");
        await File.WriteAllTextAsync(mdFile, "# Hello\nWorld");
        var extracted = await Islewatch.Ai.DocumentTextExtractor.ExtractAsync(mdFile);
        Assert.Contains("Hello", extracted.Text);
        Assert.False(extracted.WasTruncated);
        db.ClosePools();
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* ignore */ }
    }

    private sealed class InMemorySecretStore : ISecretStore
    {
        private readonly Dictionary<string, string> _map = [];
        public string? GetSecret(string key) => _map.TryGetValue(key, out var v) ? v : null;
        public void SetSecret(string key, string value) => _map[key] = value;
        public void DeleteSecret(string key) => _map.Remove(key);
        public void DeleteAllSecrets() => _map.Clear();
    }
}
