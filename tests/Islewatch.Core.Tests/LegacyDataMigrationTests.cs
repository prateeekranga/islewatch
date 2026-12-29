using Islewatch.Core.Contracts;
using Islewatch.Core.Notes;
using Islewatch.Core.Shelf;
using Islewatch.Storage;
using Islewatch.Storage.Repositories;
using Xunit;

namespace Islewatch.Core.Tests;

public sealed class LegacyDataMigrationTests : IDisposable
{
    private readonly string _localAppData = Path.Combine(Path.GetTempPath(), $"islewatch-test-{Guid.NewGuid():N}");
    private string Legacy => Path.Combine(_localAppData, "IslandApp");
    private string Current => Path.Combine(_localAppData, "Islewatch");

    public LegacyDataMigrationTests() => Directory.CreateDirectory(_localAppData);

    [Fact]
    public async Task OldFolder_MovesWithNotesShelfAndSavedCopies()
    {
        var ownFile = Path.Combine(_localAppData, "my-report.pdf");
        await File.WriteAllTextAsync(ownFile, "original");
        await SeedLegacyDataAsync(ownFile);

        Assert.Equal(Current, LegacyDataMigration.ResolveDataDirectory(_localAppData));
        Assert.False(Directory.Exists(Legacy));

        using var db = new IslandDatabase(Current);
        await db.InitializeAsync();
        await LegacyDataMigration.RebaseSavedCopyPathsAsync(db);
        await LegacyDataMigration.RebaseSavedCopyPathsAsync(db); // running again changes nothing

        var notes = new NoteRepository(db);
        Assert.Equal("kept", (await notes.GetByIdAsync("n1"))!.Body);

        var shelf = (await new ShelfRepository(db).ListAsync()).ToDictionary(i => i.Id);
        Assert.Equal(ownFile, shelf["own"].Path);
        Assert.Equal(Path.Combine(db.SavedCopiesDirectory, "drop.png"), shelf["copy"].Path);
        Assert.False(shelf["copy"].IsMissingOnDisk);

        var attachment = Assert.Single(await notes.ListAttachmentsAsync("n1"));
        Assert.True(File.Exists(attachment.Path));
        db.ClosePools();
    }

    [Fact]
    public async Task OldFolderInUse_IsUsedAsIs_ThenMovedNextTime()
    {
        if (!OperatingSystem.IsWindows()) return; // other systems let you move a folder that is in use

        await SeedLegacyDataAsync(ownFile: "unused");
        using (File.Open(Path.Combine(Legacy, "island.db"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            Assert.Equal(Legacy, LegacyDataMigration.ResolveDataDirectory(_localAppData));
            Assert.True(File.Exists(Path.Combine(Legacy, "saved-copies", "drop.png")));
        }

        Assert.Equal(Current, LegacyDataMigration.ResolveDataDirectory(_localAppData));
        Assert.True(File.Exists(Path.Combine(Current, "saved-copies", "drop.png")));
    }

    [Fact]
    public async Task ExistingNewData_IsNeverReplaced()
    {
        await SeedLegacyDataAsync(ownFile: "unused");
        Directory.CreateDirectory(Current);
        await File.WriteAllTextAsync(Path.Combine(Current, "island.db"), "newer data");

        Assert.Equal(Current, LegacyDataMigration.ResolveDataDirectory(_localAppData));
        Assert.Equal("newer data", await File.ReadAllTextAsync(Path.Combine(Current, "island.db")));
        Assert.True(File.Exists(Path.Combine(Legacy, "island.db")));
    }

    [Fact]
    public async Task NonEmptyNewFolderWithoutDatabase_IsNotDeleted()
    {
        await SeedLegacyDataAsync(ownFile: "unused");
        Directory.CreateDirectory(Current);
        var stray = Path.Combine(Current, "keep.txt");
        await File.WriteAllTextAsync(stray, "keep");

        Assert.Equal(Legacy, LegacyDataMigration.ResolveDataDirectory(_localAppData));
        Assert.True(File.Exists(stray));
    }

    [Fact]
    public void FreshInstall_UsesNewFolder()
    {
        Assert.Equal(Current, LegacyDataMigration.ResolveDataDirectory(_localAppData));
    }

    [Fact]
    public async Task DeleteEverything_AlsoRemovesLeftoverOldFolder()
    {
        await SeedLegacyDataAsync(ownFile: "unused");
        using var db = new IslandDatabase(Current);
        await db.InitializeAsync();

        new DataEraser(db, new NoSecrets()).DeleteEverything();

        Assert.False(File.Exists(db.DatabasePath));
        Assert.False(Directory.Exists(Legacy));
    }

    private sealed class NoSecrets : ISecretStore
    {
        public string? GetSecret(string key) => null;
        public void SetSecret(string key, string value) { }
        public void DeleteSecret(string key) { }
        public void DeleteAllSecrets() { }
    }

    private async Task SeedLegacyDataAsync(string ownFile)
    {
        using var db = new IslandDatabase(Legacy);
        await db.InitializeAsync();
        var now = DateTimeOffset.UtcNow;

        var savedCopy = Path.Combine(db.SavedCopiesDirectory, "drop.png");
        var picture = Path.Combine(db.AttachmentsDirectory, "picture.png");
        await File.WriteAllBytesAsync(savedCopy, [1]);
        await File.WriteAllBytesAsync(picture, [2]);

        var notes = new NoteRepository(db);
        await notes.UpsertAsync(new NoteRecord(
            "n1", NoteType.Text, "Title", "kept", null, null, null, null, null,
            new NoteStyle(), null, null, null, false, now, now, null, []));
        await notes.AddAttachmentAsync(new NoteAttachmentRecord("a1", "n1", picture, true));

        var shelf = new ShelfRepository(db);
        await shelf.AddAsync(new ShelfItemRecord("own", ShelfItemKind.File, ownFile, null, false, false, 0, now));
        await shelf.AddAsync(new ShelfItemRecord("copy", ShelfItemKind.Image, savedCopy, null, true, false, 1, now));
        db.ClosePools();
    }

    public void Dispose()
    {
        try { Directory.Delete(_localAppData, recursive: true); } catch { /* best effort */ }
    }
}
