using System.Globalization;
using System.Text;
using Islewatch.Ai;
using Islewatch.Core.Ai;
using Islewatch.Core.Contracts;
using Islewatch.Core.Events;
using Islewatch.Core.Hosting;
using Islewatch.Core.State;
using Islewatch.Features.Media;
using Islewatch.Features.Messages;
using Islewatch.Features.Search;
using Islewatch.Features.SmartCopy;
using Islewatch.Features.Tasks;
using Islewatch.Features.Watch;
using Islewatch.Features.Workspace;
using Islewatch.Storage;
using Islewatch.Storage.Repositories;
using Islewatch.Windows.Security;

namespace Islewatch.App.Services;

/// <summary>
/// Composition root wiring all Core, Storage, Windows, Ai, and Feature services cleanly off the UI thread.
/// </summary>
public sealed class AppServices : IEventSink, IAsyncDisposable
{
    public const string ApiKeySecretName = "anthropic_api_key";

    public string DataDirectory { get; }
    public string LogsDirectory { get; }
    public PrivacySafeLogger Logger { get; }
    public IslandDatabase Database { get; }
    public NoteRepository NoteRepository { get; }
    public ShelfRepository ShelfRepository { get; }
    public TaskAndTimerRepository TaskTimerRepository { get; }
    public SettingsRepository Settings { get; }
    public ISecretStore SecretStore { get; }
    public DataEraser DataEraser { get; }

    public IslandStateMachine StateMachine { get; }
    public EventQueue EventQueue { get; }
    public FeatureHost FeatureHost { get; }

    public MediaFeature Media { get; }
    public MessagesFeature Messages { get; }
    public RunningTasksFeature Tasks { get; }
    public SmartCopyFeature SmartCopy { get; }
    public WatchFeature Watch { get; }
    public NotesService Notes { get; }
    public ShelfService Shelf { get; }
    public InstalledAppsSearchSource InstalledApps { get; }
    public SearchCoordinator Search { get; private set; } = null!;
    public AiService Ai { get; }

    public bool IsPaused { get; private set; }
    public DateTimeOffset? PausedUntilUtc { get; private set; }

    public event Action<IslandEvent>? EventPublished;
    public event Action? PauseStateChanged;

    private nint _ownHwnd;
    private bool _cachedHasApiKey;

    public AppServices()
    {
        DataDirectory = LegacyDataMigration.ResolveDataDirectory(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        LogsDirectory = Path.Combine(DataDirectory, "logs");
        Directory.CreateDirectory(LogsDirectory);

        Logger = new PrivacySafeLogger(LogsDirectory);
        Database = new IslandDatabase(DataDirectory);
        NoteRepository = new NoteRepository(Database);
        ShelfRepository = new ShelfRepository(Database);
        TaskTimerRepository = new TaskAndTimerRepository(Database);
        Settings = new SettingsRepository(Database);
        SecretStore = new PasswordVaultSecretStore();
        DataEraser = new DataEraser(Database, SecretStore);

        StateMachine = new IslandStateMachine();
        EventQueue = new EventQueue();
        FeatureHost = new FeatureHost(this, Logger);

        Media = new MediaFeature();
        Messages = new MessagesFeature(Settings);
        Tasks = new RunningTasksFeature(TaskTimerRepository, NoteRepository);
        SmartCopy = new SmartCopyFeature(NoteRepository, Settings);
        Watch = new WatchFeature();
        Notes = new NotesService(NoteRepository);
        SmartCopy.CollectedNoteSaved += _ => Notes.NotifyExternalChange();
        Shelf = new ShelfService(ShelfRepository, Database);
        InstalledApps = new InstalledAppsSearchSource();

        var claude = new ClaudeProvider(
            () => SecretStore.GetSecret(ApiKeySecretName),
            RecordAiUsage);
        Ai = new AiService(claude);

        RebuildSearchCoordinator();

        FeatureHost.Register(Media);
        FeatureHost.Register(Messages);
        FeatureHost.Register(Tasks);
        FeatureHost.Register(SmartCopy);
        FeatureHost.Register(Watch);
    }

    public void SetOwnWindowHandle(nint hwnd) => _ownHwnd = hwnd;

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await Database.InitializeAsync(ct).ConfigureAwait(false);
        await LegacyDataMigration.RebaseSavedCopyPathsAsync(Database, ct).ConfigureAwait(false);
        Database.CleanTempExports();
        await Database.EnsureDailyBackupAsync(ct: ct).ConfigureAwait(false);
        await Notes.InitializeAsync(ct).ConfigureAwait(false);

        int clearDays = await Settings.GetIntAsync("shelf.clear_days", 7, ct).ConfigureAwait(false);
        await Shelf.InitializeAsync(clearDays, ct).ConfigureAwait(false);
        await Search.RefreshLaunchStatsAsync(ct).ConfigureAwait(false);

        Media.ShowSongChangeAlerts = await Settings.GetBoolAsync("media.song_alerts", true, ct).ConfigureAwait(false);

        foreach (var type in SmartCopy.Engine.RuleTypes)
        {
            bool enabled = await Settings.GetBoolAsync($"smartcopy.type.{type}", true, ct).ConfigureAwait(false);
            SmartCopy.Engine.SetTypeEnabled(type, enabled);
        }

        _cachedHasApiKey = !string.IsNullOrWhiteSpace(SecretStore.GetSecret(ApiKeySecretName));

        // Warm installed app index in background without touching UI thread
        _ = Task.Run(() => InstalledApps.WarmupAsync(ct), ct);

        FeatureHost.StartAll();
        Logger.Info("AppServices", "initialized");
    }

    public void PauseFor(TimeSpan duration)
    {
        IsPaused = true;
        PausedUntilUtc = DateTimeOffset.UtcNow.Add(duration);
        PauseStateChanged?.Invoke();
    }

    public void ResumeFromPause()
    {
        IsPaused = false;
        PausedUntilUtc = null;
        PauseStateChanged?.Invoke();
    }

    public bool IsCurrentlyPaused()
    {
        if (!IsPaused) return false;
        if (PausedUntilUtc.HasValue && DateTimeOffset.UtcNow >= PausedUntilUtc.Value)
        {
            ResumeFromPause();
            return false;
        }
        return true;
    }

    public void Publish(IslandEvent e)
    {
        if (IsCurrentlyPaused() && e.Priority > EventPriority.WatchOrTimerFinished)
        {
            return;
        }

        EventQueue.Enqueue(e);
        EventPublished?.Invoke(e);
    }

    public bool HasApiKey => _cachedHasApiKey;

    public void SaveApiKey(string key)
    {
        SecretStore.SetSecret(ApiKeySecretName, key);
        _cachedHasApiKey = !string.IsNullOrWhiteSpace(key);
    }

    public void RemoveApiKey()
    {
        SecretStore.DeleteSecret(ApiKeySecretName);
        _cachedHasApiKey = false;
    }

    public void RefreshApiKeyPresence() =>
        _cachedHasApiKey = !string.IsNullOrWhiteSpace(SecretStore.GetSecret(ApiKeySecretName));

    public async Task<decimal> GetMonthlyEstimatedCostUsdAsync(CancellationToken ct = default)
    {
        var key = $"ai.cost.{DateTime.UtcNow:yyyy-MM}";
        var raw = await Settings.GetAsync(key, ct).ConfigureAwait(false);
        return decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0m;
    }

    private void RecordAiUsage(long inputTokens, long outputTokens, AiRoute route, int webSearches)
    {
        var delta = AiService.EstimateCostUsd(inputTokens, outputTokens, route, webSearches);
        _ = Task.Run(async () =>
        {
            try
            {
                var key = $"ai.cost.{DateTime.UtcNow:yyyy-MM}";
                var current = await GetMonthlyEstimatedCostUsdAsync().ConfigureAwait(false);
                await Settings.SetAsync(key, (current + delta).ToString("F6", CultureInfo.InvariantCulture)).ConfigureAwait(false);
            }
            catch { /* non-critical */ }
        });
    }

    private void RebuildSearchCoordinator()
    {
        Search = new SearchCoordinator(Settings,
        [
            new CalculatorSearchSource(),
            new TimerCommandSearchSource(),
            InstalledApps,
            new WindowsSettingsSearchSource(),
            new OpenWindowsSearchSource(() => _ownHwnd),
            new NotesSearchSource(NoteRepository),
            new FileSearchSource()
        ]);
    }

    public async ValueTask DisposeAsync()
    {
        await FeatureHost.DisposeAsync().ConfigureAwait(false);
        InstalledApps.Dispose();
        Database.Dispose();
    }
}

/// <summary>
/// Privacy-safe structured logger enforcing SEC-6:
/// Logs ONLY UTC timestamp, level, component, event code, and exception type name.
/// Rolls daily at UTC midnight. NEVER logs user text, window titles, file names, prompts, or API keys.
/// </summary>
public sealed class PrivacySafeLogger : IIslandLogger
{
    private readonly string _logsDirectory;
    private readonly object _gate = new();

    public string LogFilePath => Path.Combine(_logsDirectory, $"islewatch-{DateTime.UtcNow:yyyy-MM-dd}.log");

    public PrivacySafeLogger(string logsDirectory)
    {
        _logsDirectory = logsDirectory;
        Directory.CreateDirectory(_logsDirectory);
    }

    public void Info(string component, string eventCode) => Write("INFO", component, eventCode, null);
    public void Warn(string component, string eventCode) => Write("WARN", component, eventCode, null);
    public void Error(string component, string eventCode, Exception? ex = null) => Write("ERR ", component, eventCode, ex);

    private void Write(string level, string component, string eventCode, Exception? ex)
    {
        // SEC-6: deliberately log ONLY exception type & HRESULT, never ex.Message (which could contain paths/text)
        var exSummary = ex is null ? string.Empty : $" ex={ex.GetType().Name} hr=0x{ex.HResult:X8}";
        var line = $"{DateTime.UtcNow:O} [{level}] {component}:{eventCode}{exSummary}{Environment.NewLine}";
        lock (_gate)
        {
            try
            {
                File.AppendAllText(LogFilePath, line, Encoding.UTF8);
            }
            catch { /* never crash on log write */ }
        }
    }
}
