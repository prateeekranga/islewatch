using System.Collections.Concurrent;
using Islewatch.Core.Contracts;
using Islewatch.Core.Events;
using Islewatch.Core.Watch;
using Islewatch.Windows.Interop;

namespace Islewatch.Features.Watch;

public sealed record ActiveWatchInfo(
    string Id,
    string AppName,
    WatchMode Mode,
    WatchState State,
    double? ProgressPercent,
    string StatusLine,
    TimeSpan? EstimatedTimeLeft,
    nint TargetHwnd);

public sealed record WatchAlertPayload(
    string WatchId,
    string AppName,
    WatchState State,
    string Headline,
    nint TargetHwnd,
    bool PlaySound,
    bool BringWindowToFront);

/// <summary>
/// Watch This feature implementing PRD §6.6 (WAT-1..WAT-8):
/// - Up to 3 concurrent watches (WAT-3)
/// - Captures covered/occluded windows (WAT-1), in-memory only (WAT-5)
/// - Adaptive 2 Hz -> 0.5 Hz polling after 10 min no change (WAT-4)
/// - Immediate Lost-Sight alert when minimized/closed, auto-resumes when restored (WAT-2)
/// </summary>
public sealed class WatchFeature : IIslandFeature
{
    public const int MaxConcurrentWatches = 3;

    private readonly ScreenCaptureAndOcrService _capture = new();
    private readonly ConcurrentDictionary<string, WatchRunner> _runners = new();
    private IEventSink? _sink;

    public string Name => "WatchThis";
    public bool HasActiveWatch => !_runners.IsEmpty;

    public event Action? WatchesUpdated;

    public IReadOnlyList<ActiveWatchInfo> ListActiveWatches() =>
        _runners.Values.Select(r => r.Snapshot).ToList();

    public async Task StartAsync(IEventSink sink, CancellationToken ct)
    {
        _sink = sink;
        try
        {
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            CancelAll();
        }
    }

    public (bool Started, string Message, string? WatchId) StartWatch(
        RegionAttachment attachment,
        WatchMode mode = WatchMode.Progress,
        string? targetText = null,
        TimeSpan? stuckThreshold = null,
        bool playSoundOnFinish = true,
        bool bringToFrontOnFinish = false)
    {
        if (_runners.Count >= MaxConcurrentWatches)
        {
            return (false, $"You can run up to {MaxConcurrentWatches} watches at once.", null);
        }

        var id = Guid.NewGuid().ToString("N");
        var config = new WatchConfig(
            Id: id,
            TargetAppName: attachment.AppName,
            Mode: mode,
            TargetText: targetText,
            StuckThreshold: stuckThreshold ?? WatchSessionEvaluator.DefaultStuckThreshold,
            PlaySoundOnFinish: playSoundOnFinish,
            BringWindowToFrontOnFinish: bringToFrontOnFinish);

        var runner = new WatchRunner(config, attachment, _capture, OnReading);
        _runners[id] = runner;
        runner.Start();
        WatchesUpdated?.Invoke();

        var initialLabel = mode switch
        {
            WatchMode.Progress => $"Watching {attachment.AppName} for 100%",
            WatchMode.TextAppears => $"Watching for \"{targetText}\"",
            WatchMode.AnyChange => $"Watching {attachment.AppName} for change",
            _ => $"Watching {attachment.AppName}"
        };
        return (true, initialLabel, id);
    }

    public void StopWatch(string id)
    {
        if (_runners.TryRemove(id, out var runner))
        {
            runner.Dispose();
            WatchesUpdated?.Invoke();
        }
    }

    public void CancelAll()
    {
        foreach (var id in _runners.Keys.ToList())
        {
            StopWatch(id);
        }
    }

    private void OnReading(WatchRunner runner, WatchReading reading)
    {
        WatchesUpdated?.Invoke();

        if (reading.TriggerAlert && _sink is not null)
        {
            _sink.Publish(new IslandEvent(
                Id: $"watch:{runner.Config.Id}:{reading.State}",
                Source: runner.Config.TargetAppName,
                Priority: EventPriority.WatchOrTimerFinished,
                ShowFor: TimeSpan.FromSeconds(6),
                Payload: new WatchAlertPayload(
                    runner.Config.Id,
                    runner.Config.TargetAppName,
                    reading.State,
                    reading.StatusLine,
                    runner.Attachment.WindowHwnd,
                    runner.Config.PlaySoundOnFinish,
                    runner.Config.BringWindowToFrontOnFinish),
                At: DateTimeOffset.UtcNow));

            if (reading.State == WatchState.Finished && runner.Config.BringWindowToFrontOnFinish)
            {
                WindowListService.ActivateWindow(runner.Attachment.WindowHwnd);
            }
        }

        if (reading.State == WatchState.Finished)
        {
            _runners.TryRemove(runner.Config.Id, out _);
            runner.Dispose();
            WatchesUpdated?.Invoke();
        }
    }

    public ValueTask DisposeAsync()
    {
        CancelAll();
        return ValueTask.CompletedTask;
    }

    private sealed class WatchRunner : IDisposable
    {
        private readonly ScreenCaptureAndOcrService _capture;
        private readonly WatchSessionEvaluator _evaluator;
        private readonly Action<WatchRunner, WatchReading> _onReading;
        private readonly CancellationTokenSource _cts = new();
        private int _disposed;

        public WatchConfig Config { get; }
        public RegionAttachment Attachment { get; }
        public ActiveWatchInfo Snapshot { get; private set; }

        public WatchRunner(
            WatchConfig config,
            RegionAttachment attachment,
            ScreenCaptureAndOcrService capture,
            Action<WatchRunner, WatchReading> onReading)
        {
            Config = config;
            Attachment = attachment;
            _capture = capture;
            _onReading = onReading;
            _evaluator = new WatchSessionEvaluator(config, DateTimeOffset.UtcNow);
            Snapshot = new ActiveWatchInfo(config.Id, config.TargetAppName, config.Mode, WatchState.Watching, null, $"Watching {config.TargetAppName}", null, attachment.WindowHwnd);
        }

        private async Task LoopAsync(CancellationToken ct)
        {
            var interval = WatchSessionEvaluator.FastInterval;
            GrayscaleFrame? lastOcrFrame = null;
            string? lastOcrText = null;

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    WatchReading reading;
                    var captured = ScreenCaptureAndOcrService.CaptureAttachedRegionBgra(Attachment);
                    if (captured is null)
                    {
                        reading = _evaluator.ReportWindowUnavailable();
                    }
                    else
                    {
                        var (bgra, w, h) = captured.Value;
                        var gray = ScreenCaptureAndOcrService.DownsampleToGrayscale(bgra, w, h);

                        // Invoke OCR only when mode needs text AND frame changed, reusing lastOcrText when unchanged (Blocker #1)
                        bool needsOcr = Config.Mode is WatchMode.Progress or WatchMode.TextAppears or WatchMode.TextDisappears;
                        if (needsOcr && (lastOcrFrame is null || WatchSessionEvaluator.ComputeMeanAbsoluteDifference(lastOcrFrame, gray) >= 3.0))
                        {
                            lastOcrText = await _capture.RecognizeTextAsync(bgra, w, h).ConfigureAwait(false);
                            lastOcrFrame = gray;
                        }

                        reading = _evaluator.EvaluateFrame(gray, needsOcr ? lastOcrText : null);
                    }

                    interval = reading.RecommendedNextInterval;
                    Snapshot = new ActiveWatchInfo(
                        Config.Id,
                        Config.TargetAppName,
                        Config.Mode,
                        reading.State,
                        reading.ProgressPercent,
                        reading.StatusLine,
                        reading.EstimatedTimeLeft,
                        Attachment.WindowHwnd);

                    _onReading(this, reading);
                    if (reading.State == WatchState.Finished) break;

                    await Task.Delay(interval, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    try { await Task.Delay(WatchSessionEvaluator.SlowInterval, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }

        public void Start()
        {
            var ct = _cts.Token;
            _ = Task.Run(async () =>
            {
                try { await LoopAsync(ct).ConfigureAwait(false); }
                finally { _cts.Dispose(); }
            });
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }
    }
}
