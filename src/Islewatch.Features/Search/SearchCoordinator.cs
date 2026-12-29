using System.Diagnostics;
using System.Runtime.CompilerServices;
using Islewatch.Core.Contracts;
using Islewatch.Core.Search;
using Islewatch.Core.Tasks;
using Islewatch.Storage.Repositories;
using Islewatch.Windows.Interop;

namespace Islewatch.Features.Search;

/// <summary>
/// Concurrent, cancellable search coordinator implementing PRD §6.4 (SRC-1..SRC-7).
/// Cancels older searches immediately on every keystroke and ranks results using SearchRanker + SQLite frecency.
/// </summary>
public sealed class SearchCoordinator
{
    private readonly List<ISearchSource> _sources = [];
    private readonly SettingsRepository _settings;
    private IReadOnlyDictionary<string, LaunchStat> _cachedStats = new Dictionary<string, LaunchStat>();

    public SearchCoordinator(SettingsRepository settings, IEnumerable<ISearchSource> sources)
    {
        _settings = settings;
        _sources.AddRange(sources);
    }

    public async Task RefreshLaunchStatsAsync(CancellationToken ct = default)
    {
        _cachedStats = await _settings.LoadLaunchStatsAsync(ct).ConfigureAwait(false);
    }

    public async Task RecordLaunchAsync(string target, CancellationToken ct = default)
    {
        await _settings.RecordLaunchAsync(target, ct: ct).ConfigureAwait(false);
        await RefreshLaunchStatsAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SearchHit>> SearchAsync(string query, int maxResults = 15, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var trimmed = query.Trim();
        var bag = new List<SearchHit>(32);
        var gate = new object();

        var tasks = _sources.Select(source => Task.Run(async () =>
        {
            try
            {
                await foreach (var hit in source.SearchAsync(trimmed, ct).ConfigureAwait(false))
                {
                    ct.ThrowIfCancellationRequested();
                    lock (gate) bag.Add(hit);
                }
            }
            catch (OperationCanceledException) { }
            catch { /* isolate failing search source */ }
        }, ct)).ToArray();

        await Task.WhenAll(tasks).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var ranked = SearchRanker.Rank(trimmed, bag, _cachedStats);
        return ranked.Take(maxResults).ToList();
    }
}

public sealed class CalculatorSearchSource : ISearchSource
{
    public string Name => "Calculator";

    public async IAsyncEnumerable<SearchHit> SearchAsync(string query, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = OfflineCalculator.TryEvaluate(query);
        if (result is not null)
        {
            yield return new SearchHit(
                Id: "calc:" + result.Expression,
                Title: result.FormattedValue,
                Subtitle: $"= {result.Expression} (Enter to copy)",
                Kind: SearchHitKind.Calculation,
                Target: result.FormattedValue,
                BaseScore: 100,
                IconGlyph: "\uE8EF",
                Actions: [new SearchAction("copy", "Copy result", "Enter")]);
        }
        await Task.CompletedTask;
    }
}

public sealed class TimerCommandSearchSource : ISearchSource
{
    public string Name => "Timers";

    public async IAsyncEnumerable<SearchHit> SearchAsync(string query, [EnumeratorCancellation] CancellationToken ct)
    {
        var parsed = TimerParser.TryParse(query);
        if (parsed is not null)
        {
            yield return new SearchHit(
                Id: "timer:" + query,
                Title: $"Start timer: {parsed.Label}",
                Subtitle: $"Duration: {parsed.Duration:g}",
                Kind: SearchHitKind.TimerCommand,
                Target: $"{(long)parsed.Duration.TotalSeconds}|{parsed.Label}",
                BaseScore: 95,
                IconGlyph: "\uE916",
                Actions: [new SearchAction("start_timer", "Start timer", "Enter")]);
        }
        await Task.CompletedTask;
    }
}

public sealed class InstalledAppsSearchSource : ISearchSource, IDisposable
{
    private readonly List<(string Name, string Path)> _apps = [];
    private bool _indexed;
    private readonly SemaphoreSlim _indexLock = new(1, 1);

    public string Name => "Apps";

    public void Dispose() => _indexLock.Dispose();

    public async Task WarmupAsync(CancellationToken ct = default)
    {
        if (_indexed) return;
        await _indexLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_indexed) return;
            await Task.Run(BuildIndex, ct).ConfigureAwait(false);
            _indexed = true;
        }
        finally
        {
            _indexLock.Release();
        }
    }

    public async IAsyncEnumerable<SearchHit> SearchAsync(string query, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!_indexed)
        {
            await WarmupAsync(ct).ConfigureAwait(false);
        }

        foreach (var (name, path) in _apps)
        {
            ct.ThrowIfCancellationRequested();
            if (SearchRanker.Score(query, name, SearchHitKind.Application) > 0)
            {
                yield return new SearchHit(
                    Id: "app:" + path,
                    Title: name,
                    Subtitle: "Application",
                    Kind: SearchHitKind.Application,
                    Target: path,
                    IconGlyph: "\uE71D",
                    Actions: [new SearchAction("open", "Open", "Enter")]);
            }
        }
    }

    private void BuildIndex()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string[] roots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
        ];

        foreach (var root in roots.Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r)))
        {
            try
            {
                foreach (var lnk in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                {
                    var name = Path.GetFileNameWithoutExtension(lnk);
                    if (name.Contains("Uninstall", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Help", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (seen.Add(name))
                    {
                        _apps.Add((name, lnk));
                    }
                }
            }
            catch { /* ignore restricted folders */ }
        }

        // Include core built-in Windows tools reliably
        (string Name, string Target)[] builtIns =
        [
            ("Notepad", "notepad.exe"),
            ("Windows Terminal", "wt.exe"),
            ("PowerShell", "powershell.exe"),
            ("Command Prompt", "cmd.exe"),
            ("Calculator", "calc.exe"),
            ("File Explorer", "explorer.exe"),
            ("Task Manager", "taskmgr.exe"),
            ("Snipping Tool", "ms-screenclip:"),
            ("Paint", "mspaint.exe"),
            ("Settings", "ms-settings:")
        ];

        foreach (var (name, target) in builtIns)
        {
            if (seen.Add(name)) _apps.Add((name, target));
        }
    }
}

public sealed class WindowsSettingsSearchSource : ISearchSource
{
    public string Name => "Settings";

    private static readonly (string Title, string Subtitle, string Uri)[] Pages =
    [
        ("Wi-Fi", "Network & internet settings", "ms-settings:network-wifi"),
        ("Bluetooth & devices", "Pair or manage devices", "ms-settings:bluetooth"),
        ("Display", "Resolution, scaling & monitors", "ms-settings:display"),
        ("Sound", "Output, input & volume mixer", "ms-settings:sound"),
        ("Notifications", "Manage app banners & Do Not Disturb", "ms-settings:notifications"),
        ("Notification privacy", "Grant notification access", "ms-settings:privacy-notifications"),
        ("Focus", "Do Not Disturb & focus sessions", "ms-settings:quiethours"),
        ("Startup Apps", "Apps that launch at sign-in", "ms-settings:startupapps"),
        ("Installed Apps", "Manage or uninstall apps", "ms-settings:appsfeatures"),
        ("Power & battery", "Battery saver & sleep", "ms-settings:powersleep"),
        ("Storage", "Disk cleanup & storage sense", "ms-settings:storagesense"),
        ("Windows Update", "Check for updates", "ms-settings:windowsupdate"),
        ("Personalization", "Themes, colours & taskbar", "ms-settings:personalization"),
        ("Accessibility", "Contrast, text size & Narrator", "ms-settings:easeofaccess"),
        ("Time & language", "Date, timezone & keyboard layouts", "ms-settings:dateandtime"),
        ("Privacy & security", "Permissions & Windows Security", "ms-settings:privacy"),
        ("Default apps", "Choose default browser & handlers", "ms-settings:defaultapps")
    ];

    public async IAsyncEnumerable<SearchHit> SearchAsync(string query, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var (title, sub, uri) in Pages)
        {
            ct.ThrowIfCancellationRequested();
            if (SearchRanker.Score(query, title, SearchHitKind.WindowsSetting) > 0 ||
                sub.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                yield return new SearchHit(
                    Id: "setting:" + uri,
                    Title: title,
                    Subtitle: $"Windows Setting · {sub}",
                    Kind: SearchHitKind.WindowsSetting,
                    Target: uri,
                    IconGlyph: "\uE713",
                    Actions: [new SearchAction("open", "Open setting", "Enter")]);
            }
        }
        await Task.CompletedTask;
    }
}

public sealed class OpenWindowsSearchSource(Func<nint> ownHwndProvider) : ISearchSource
{
    public string Name => "OpenWindows";

    public async IAsyncEnumerable<SearchHit> SearchAsync(string query, [EnumeratorCancellation] CancellationToken ct)
    {
        var windows = WindowListService.ListOpenWindows(ownHwndProvider());
        foreach (var w in windows)
        {
            ct.ThrowIfCancellationRequested();
            if (SearchRanker.Score(query, w.Title, SearchHitKind.OpenWindow) > 0 ||
                w.ProcessName.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                yield return new SearchHit(
                    Id: $"win:{w.Handle}",
                    Title: w.Title,
                    Subtitle: $"Switch to {w.ProcessName}",
                    Kind: SearchHitKind.OpenWindow,
                    Target: w.Handle.ToString(),
                    IconGlyph: "\uE737",
                    Actions: [new SearchAction("switch", "Switch window", "Enter")]);
            }
        }
        await Task.CompletedTask;
    }
}

public sealed class NotesSearchSource(NoteRepository notesRepo) : ISearchSource
{
    public string Name => "Notes";

    public async IAsyncEnumerable<SearchHit> SearchAsync(string query, [EnumeratorCancellation] CancellationToken ct)
    {
        var hits = await notesRepo.SearchAsync(query, limit: 8, ct: ct).ConfigureAwait(false);
        foreach (var note in hits)
        {
            ct.ThrowIfCancellationRequested();
            var title = string.IsNullOrWhiteSpace(note.Title) ? "Untitled note" : note.Title;
            var preview = note.Body.Replace("\r", "").Replace("\n", " ");
            if (preview.Length > 72) preview = preview[..72] + "…";

            yield return new SearchHit(
                Id: "note:" + note.Id,
                Title: title,
                Subtitle: $"Note ({note.Type}) · {preview}",
                Kind: SearchHitKind.Note,
                Target: note.Id,
                IconGlyph: "\uE70B",
                Actions:
                [
                    new SearchAction("open_note", "Open note", "Enter"),
                    new SearchAction("ask_ai", "Ask AI about this")
                ]);
        }
    }
}

/// <summary>
/// Fast local file search across user folders (Desktop, Documents, Downloads, Pictures)
/// plus optional Everything ("es.exe") integration when available (SRC-5, SRC-7).
/// </summary>
public sealed class FileSearchSource : ISearchSource
{
    public string Name => "Files";

    private static readonly string[] IndexedFolders =
    [
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
    ];

    public async IAsyncEnumerable<SearchHit> SearchAsync(string query, [EnumeratorCancellation] CancellationToken ct)
    {
        if (query.Length < 2)
        {
            yield break;
        }

        // SRC-7: If Voidtools Everything CLI (es.exe) is on PATH and Everything is running, query it first
        var esHits = await TrySearchEverythingAsync(query, ct).ConfigureAwait(false);
        if (esHits.Count > 0)
        {
            foreach (var h in esHits) yield return h;
            yield break;
        }

        int yielded = 0;
        var opts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = true,
            MaxRecursionDepth = 3,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
        };

        foreach (var root in IndexedFolders.Where(Directory.Exists))
        {
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(root, "*", opts);
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(file);
                if (name.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    yield return MakeFileHit(file);
                    if (++yielded >= 12) yield break;
                }
            }
        }
    }

    private static async Task<List<SearchHit>> TrySearchEverythingAsync(string query, CancellationToken ct)
    {
        var results = new List<SearchHit>();
        try
        {
            // Dispose all returned Process handles cleanly (Medium #12)
            var procs = Process.GetProcessesByName("Everything");
            bool isRunning = procs.Length > 0;
            foreach (var p in procs) p.Dispose();
            if (!isRunning)
            {
                return results;
            }

            var psi = new ProcessStartInfo("es.exe")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            // Use ArgumentList to prevent CLI argument/flag injection (Medium #12)
            psi.ArgumentList.Add("-n");
            psi.ArgumentList.Add("10");
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add(query);

            using var proc = Process.Start(psi);
            if (proc is null) return results;

            using var killReg = ct.Register(() => { try { if (!proc.HasExited) proc.Kill(); } catch { } });

            while (results.Count < 10 && await proc.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                ct.ThrowIfCancellationRequested();
                if (!string.IsNullOrWhiteSpace(line) && File.Exists(line))
                {
                    results.Add(MakeFileHit(line));
                }
            }
        }
        catch { /* Everything CLI not installed; fall back seamlessly */ }

        return results;
    }

    private static SearchHit MakeFileHit(string filePath) =>
        new(
            Id: "file:" + filePath,
            Title: Path.GetFileName(filePath),
            Subtitle: Path.GetDirectoryName(filePath) ?? filePath,
            Kind: SearchHitKind.File,
            Target: filePath,
            IconGlyph: "\uE8A5",
            Actions:
            [
                new SearchAction("open_file", "Open", "Enter"),
                new SearchAction("show_folder", "Show in folder"),
                new SearchAction("copy_path", "Copy path"),
                new SearchAction("ask_ai", "Ask AI about this")
            ]);
}
