namespace Islewatch.Core.Shelf;

public enum ShelfItemKind
{
    File,
    Folder,
    Image,
    Link,
    Text
}

public enum DropTargetKind
{
    Hold,
    AskAi,
    Note,
    CopyPath
}

public sealed record ShelfItemRecord(
    string Id,
    ShelfItemKind Kind,
    string? Path,
    string? Content,
    bool IsSavedCopy,
    bool Pinned,
    int Position,
    DateTimeOffset AddedUtc)
{
    public string DisplayName => Kind switch
    {
        ShelfItemKind.File or ShelfItemKind.Folder or ShelfItemKind.Image when !string.IsNullOrWhiteSpace(Path)
            => System.IO.Path.GetFileName(Path.TrimEnd('\\', '/')) is { Length: > 0 } name ? name : Path,
        ShelfItemKind.Link => Content ?? "Link",
        ShelfItemKind.Text => Content is { Length: > 48 } s ? s[..48] + "…" : (Content ?? "Text snippet"),
        _ => "Item"
    };

    public bool IsMissingOnDisk =>
        Kind is ShelfItemKind.File or ShelfItemKind.Folder or ShelfItemKind.Image &&
        !string.IsNullOrWhiteSpace(Path) &&
        !System.IO.File.Exists(Path) &&
        !System.IO.Directory.Exists(Path);
}

/// <summary>
/// Pure safety & retention rules for the File Shelf (PRD §6.12, FILE-3..FILE-5, FILE-10).
/// </summary>
public static class ShelfRules
{
    public static readonly TimeSpan DefaultClearAfter = TimeSpan.FromDays(7);

    /// <summary>
    /// FILE-4: Dragging out copies by default; moving requires Shift.
    /// </summary>
    public static DragTransferMode ResolveDragTransferMode(bool isShiftHeld) =>
        isShiftHeld ? DragTransferMode.Move : DragTransferMode.Copy;

    /// <summary>
    /// FILE-5: Removing an item from the shelf NEVER deletes user files on disk.
    /// Only internal saved copies created by FILE-7 may optionally be cleaned up on explicit purge.
    /// </summary>
    public static bool CanDeleteBackingFileOnPurge(ShelfItemRecord item, string savedCopiesRootDir)
    {
        if (!item.IsSavedCopy || string.IsNullOrWhiteSpace(item.Path))
        {
            return false;
        }

        var fullItem = System.IO.Path.GetFullPath(item.Path);
        var fullRoot = System.IO.Path.GetFullPath(savedCopiesRootDir)
            .TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar;
        return fullItem.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsExpired(ShelfItemRecord item, DateTimeOffset nowUtc, TimeSpan? retentionWindow)
    {
        if (item.Pinned || retentionWindow is null || retentionWindow <= TimeSpan.Zero)
        {
            return false;
        }

        return (nowUtc - item.AddedUtc) >= retentionWindow.Value;
    }
}

public enum DragTransferMode
{
    Copy,
    Move
}
