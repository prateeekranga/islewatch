using System.Globalization;
using Islewatch.Core.Contracts;
using Islewatch.Core.Events;
using Islewatch.Core.Notes;
using Islewatch.Core.SmartCopy;
using Islewatch.Storage.Repositories;
using Islewatch.Windows.Interop;

namespace Islewatch.Features.SmartCopy;

public sealed record SmartCopyAlertPayload(
    SmartCopyMatch Match,
    string TransientText,
    string? SourceUrl,
    bool DotOnly);

/// <summary>
/// Smart Copy + Research Collect Mode feature (PRD §6.5 CPY-1..CPY-6, §6.11 RES-4, SEC-11).
/// - Strict privacy check via ClipboardPrivacyReader BEFORE inspecting text
/// - Never stores copied content; drops transient text when suggestion closes (CPY-3)
/// - Collect mode turns off automatically after 30 minutes without a copy (SEC-11)
/// </summary>
public sealed class SmartCopyFeature : IIslandFeature
{
    public static readonly TimeSpan CollectModeInactivityTimeout = TimeSpan.FromMinutes(30);

    private readonly SmartCopyEngine _engine;
    private readonly NoteRepository _notes;
    private readonly SettingsRepository _settings;
    private ClipboardPrivacyReader? _reader;
    private IEventSink? _sink;
    private readonly object _debounceGate = new();
    private CancellationTokenSource? _debounceCts;
    private bool _disposed;

    private bool _collectModeActive;
    private int _collectedCount;
    private DateTimeOffset _lastCollectActivityUtc;

    public string Name => "SmartCopy";
    public SmartCopyEngine Engine => _engine;
    public bool IsCollectModeActive => _collectModeActive;
    public int CollectedCount => _collectedCount;

    public event Action<bool, int>? CollectModeChanged;
    public event Action<NoteRecord>? CollectedNoteSaved;

    public SmartCopyFeature(NoteRepository notes, SettingsRepository settings, SmartCopyEngine? engine = null)
    {
        _notes = notes;
        _settings = settings;
        _engine = engine ?? new SmartCopyEngine();
    }

    public void AttachClipboardReader(ClipboardPrivacyReader reader)
    {
        _reader = reader;
        _reader.StartListening();
    }

    public void StartCollectMode()
    {
        _collectModeActive = true;
        _collectedCount = 0;
        _lastCollectActivityUtc = DateTimeOffset.UtcNow;
        CollectModeChanged?.Invoke(true, 0);
    }

    public void StopCollectMode()
    {
        if (!_collectModeActive) return;
        _collectModeActive = false;
        CollectModeChanged?.Invoke(false, _collectedCount);
    }

    public async Task StartAsync(IEventSink sink, CancellationToken ct)
    {
        _sink = sink;
        _engine.IsEnabled = await _settings.GetBoolAsync("smartcopy.enabled", true, ct).ConfigureAwait(false);

        var rules = await _settings.ListAppRulesAsync(ct).ConfigureAwait(false);
        if (_reader is not null)
        {
            foreach (var r in rules.Where(r => r.ClipboardIgnored))
            {
                _reader.SetIgnoredProcess(r.AppId, true);
            }
        }

        // Enforce SEC-11: Collect Mode auto-turns off after 30 minutes of inactivity
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            if (_collectModeActive && (DateTimeOffset.UtcNow - _lastCollectActivityUtc) >= CollectModeInactivityTimeout)
            {
                StopCollectMode();
            }
        }
    }

    /// <summary>
    /// Triggered by WM_CLIPBOARDUPDATE on the overlay HWND. Debounced 30ms to coalesce rapid writes.
    /// </summary>
    public void OnClipboardUpdated()
    {
        if (_reader is null || _reader.IsSuppressed || (!_engine.IsEnabled && !_collectModeActive))
        {
            return;
        }

        CancellationTokenSource cts;
        CancellationToken ct;
        lock (_debounceGate)
        {
            if (_disposed) return;
            try { _debounceCts?.Cancel(); } catch (ObjectDisposedException) { }
            cts = new CancellationTokenSource();
            _debounceCts = cts;
            ct = cts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(30, ct).ConfigureAwait(false);
                await ProcessClipboardChangeAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch { /* isolate feature errors */ }
            finally
            {
                lock (_debounceGate)
                {
                    if (ReferenceEquals(_debounceCts, cts)) _debounceCts = null;
                }
                cts.Dispose();
            }
        });
    }

    private async Task ProcessClipboardChangeAsync(CancellationToken ct)
    {
        if (_reader is null) return;

        var snapshot = await _reader.TryReadSnapshotAsync(requireNewSequence: true, ct).ConfigureAwait(false);
        if (snapshot is null || snapshot.BlockedAsPrivate || string.IsNullOrWhiteSpace(snapshot.Text))
        {
            // CPY-2 & SEC-11: silently skip password managers & private clipboard formats
            return;
        }

        // RES-4: Collect Mode saves every non-private copy as a Source note
        if (_collectModeActive)
        {
            _lastCollectActivityUtc = DateTimeOffset.UtcNow;
            var now = DateTimeOffset.UtcNow;
            var body = snapshot.Text.Length > 1_000_000 ? snapshot.Text[..1_000_000] : snapshot.Text;
            var firstLine = body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "Collected quote";
            var title = firstLine.Length > 60 ? firstLine[..60] + "…" : firstLine;

            var note = new NoteRecord(
                Id: Guid.NewGuid().ToString("N"),
                Type: NoteType.Source,
                Title: title,
                Body: body,
                Language: null,
                SourceTitle: snapshot.SourceProcessName,
                SourceUrl: snapshot.SourceUrl,
                SourceSavedUtc: now,
                Thoughts: null,
                Style: new NoteStyle(),
                AttachApp: null,
                AttachTitleContains: null,
                RemindUtc: null,
                IsTemplate: false,
                CreatedUtc: now,
                UpdatedUtc: now,
                DeletedUtc: null,
                Tags: ["collected"]);

            await _notes.UpsertAsync(note, ct).ConfigureAwait(false);
            _collectedCount++;
            CollectedNoteSaved?.Invoke(note);
            CollectModeChanged?.Invoke(true, _collectedCount);
            return;
        }

        if (!_engine.IsEnabled || _sink is null) return;

        var eval = _engine.Evaluate(snapshot.Text, CultureInfo.CurrentCulture);
        if (eval is null) return;

        _sink.Publish(new IslandEvent(
            Id: $"smartcopy:{Guid.NewGuid():N}",
            Source: "Smart Copy",
            Priority: EventPriority.SmartCopySuggestion,
            ShowFor: TimeSpan.FromSeconds(5),
            Payload: new SmartCopyAlertPayload(eval.Match, snapshot.Text, snapshot.SourceUrl, eval.DotOnly),
            At: DateTimeOffset.UtcNow));
    }

    public ValueTask DisposeAsync()
    {
        lock (_debounceGate)
        {
            _disposed = true;
            try { _debounceCts?.Cancel(); } catch (ObjectDisposedException) { }
        }
        return ValueTask.CompletedTask;
    }
}
