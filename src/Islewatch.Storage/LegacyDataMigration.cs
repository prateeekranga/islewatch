namespace Islewatch.Storage;

/// <summary>
/// Carries data over from the app's former name, IslandApp, so notes and shelf items survive the rename.
/// </summary>
public static class LegacyDataMigration
{
    private const string CurrentFolder = "Islewatch";
    private const string LegacyFolder = "IslandApp";

    /// <summary>
    /// Returns the data folder to use, moving the old one into place first when that is safe.
    /// If it cannot be moved, for example because another program has one of its files open, the old folder
    /// is used for this run so nothing looks lost, and the next start tries again.
    /// </summary>
    public static string ResolveDataDirectory(string localAppData)
    {
        var current = Path.Combine(localAppData, CurrentFolder);
        var legacy = Path.Combine(localAppData, LegacyFolder);

        if (HasDatabase(current) || !HasDatabase(legacy))
        {
            return current;
        }

        try
        {
            if (Directory.Exists(current))
            {
                Directory.Delete(current); // throws unless empty, so it can never remove data
            }
            Directory.Move(legacy, current);
            return current;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return legacy;
        }
    }

    /// <summary>
    /// Saved copies live inside the data folder but are stored as absolute paths, so they have to follow
    /// the folder when it moves. Safe to run on every start. Pointers to the user's own files never change.
    /// </summary>
    public static Task RebaseSavedCopyPathsAsync(IslandDatabase db, CancellationToken ct = default)
    {
        var from = Path.Combine(Path.GetDirectoryName(db.DataDirectory)!, LegacyFolder) + Path.DirectorySeparatorChar;
        var to = db.DataDirectory + Path.DirectorySeparatorChar;
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
        {
            return Task.CompletedTask; // still running from the old folder
        }

        return db.RunWriteAsync(async (conn, tx) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE shelf_item SET path = $to || substr(path, length($from) + 1)
                WHERE is_saved_copy = 1 AND lower(substr(path, 1, length($from))) = lower($from);

                UPDATE attachment SET path = $to || substr(path, length($from) + 1)
                WHERE is_saved_copy = 1 AND lower(substr(path, 1, length($from))) = lower($from);
                """;
            cmd.Parameters.AddWithValue("$from", from);
            cmd.Parameters.AddWithValue("$to", to);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, ct);
    }

    /// <summary>
    /// Part of "Delete everything" (SEC-8): removes data left behind if an old version ran again after the move.
    /// </summary>
    internal static void DeleteLeftovers(string dataDirectory)
    {
        var legacy = Path.Combine(Path.GetDirectoryName(dataDirectory)!, LegacyFolder);
        if (string.Equals(legacy, dataDirectory, StringComparison.OrdinalIgnoreCase) || !HasDatabase(legacy)) return;
        try { Directory.Delete(legacy, recursive: true); } catch { /* ignore locked files */ }
    }

    private static bool HasDatabase(string folder) => File.Exists(Path.Combine(folder, "island.db"));
}
