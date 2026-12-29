using Islewatch.Core.Contracts;
using Islewatch.Core.Events;
using Islewatch.Storage.Repositories;
using Islewatch.Windows.Interop;

namespace Islewatch.Features.Tasks;

public sealed record TimerFinishedPayload(string TimerId, string Label);
public sealed record ReminderDuePayload(string Id, string Title, string Kind);

/// <summary>
/// Running tasks feature (PRD §6.3 RUN-1..RUN-5):
/// - Persistent timers (up to 5 active, surviving app and PC restart)
/// - Due Brain-Dump tasks and Note reminders (NOTE-10)
/// - Open Alt+Tab windows list and on-demand top 3 CPU/Memory sampling
/// </summary>
public sealed class RunningTasksFeature : IIslandFeature
{
    public const int MaxActiveTimers = 5;

    private readonly TaskAndTimerRepository _repo;
    private readonly NoteRepository _notes;
    private readonly WindowListService _windowService = new();
    private readonly HashSet<string> _notifiedDueIds = [];
    private readonly object _timerCacheGate = new();
    private List<TimerRecord> _cachedActiveTimers = [];
    private IEventSink? _sink;

    public string Name => "Tasks";
    public event Action? StateUpdated;

    public RunningTasksFeature(TaskAndTimerRepository repo, NoteRepository notes)
    {
        _repo = repo;
        _notes = notes;
    }

    public async Task StartAsync(IEventSink sink, CancellationToken ct)
    {
        _sink = sink;
        var initial = await _repo.ListActiveTimersAsync(ct).ConfigureAwait(false);
        lock (_timerCacheGate) _cachedActiveTimers = [.. initial];

        // Zero SQLite polling at rest when no timers are active (PERF-4 <0.1% idle CPU)
        int secondsTick = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));

        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            var now = DateTimeOffset.UtcNow;
            secondsTick++;

            // 1. Check in-memory cached timers (only hits SQLite when a timer actually finishes!)
            List<TimerRecord>? dueTimers = null;
            lock (_timerCacheGate)
            {
                if (_cachedActiveTimers.Count > 0)
                {
                    foreach (var t in _cachedActiveTimers)
                    {
                        if (t.State == "running" && t.EndsAtUtc <= now)
                        {
                            dueTimers ??= [];
                            dueTimers.Add(t);
                        }
                    }
                    if (dueTimers is not null)
                    {
                        foreach (var done in dueTimers) _cachedActiveTimers.Remove(done);
                    }
                }
            }

            if (dueTimers is not null)
            {
                foreach (var t in dueTimers)
                {
                    await _repo.UpsertTimerAsync(t with { State = "done" }, ct).ConfigureAwait(false);
                    _sink.Publish(new IslandEvent(
                        Id: $"timer:{t.Id}",
                        Source: "Timer",
                        Priority: EventPriority.WatchOrTimerFinished,
                        ShowFor: TimeSpan.FromSeconds(6),
                        Payload: new TimerFinishedPayload(t.Id, $"{t.Label} finished"),
                        At: now));
                }
                StateUpdated?.Invoke();
            }

            // 2. Check due Brain-Dump tasks & Note reminders every 30s (saves idle CPU <0.1%)
            if (secondsTick % 30 == 0)
            {
                var tasks = await _repo.ListTasksAsync(includeCompleted: false, ct).ConfigureAwait(false);
                foreach (var task in tasks)
                {
                    if (task.DueUtc.HasValue && task.DueUtc.Value <= now && _notifiedDueIds.Add("task:" + task.Id))
                    {
                        _sink.Publish(new IslandEvent(
                            Id: $"taskdue:{task.Id}",
                            Source: "Task",
                            Priority: EventPriority.WatchOrTimerFinished,
                            ShowFor: TimeSpan.FromSeconds(6),
                            Payload: new ReminderDuePayload(task.Id, task.Title, "Task due"),
                            At: now));
                    }
                }

                var dueNotes = await _notes.GetDueRemindersAsync(now, ct).ConfigureAwait(false);
                foreach (var note in dueNotes)
                {
                    if (_notifiedDueIds.Add("note:" + note.Id))
                    {
                        _sink.Publish(new IslandEvent(
                            Id: $"noteremind:{note.Id}",
                            Source: "Note reminder",
                            Priority: EventPriority.WatchOrTimerFinished,
                            ShowFor: TimeSpan.FromSeconds(6),
                            Payload: new ReminderDuePayload(note.Id, string.IsNullOrWhiteSpace(note.Title) ? "Note reminder" : note.Title, "Note reminder"),
                            At: now));
                    }
                }
            }
        }
    }

    public async Task<(bool Ok, string Message, TimerRecord? Timer)> CreateTimerAsync(TimeSpan duration, string label, CancellationToken ct = default)
    {
        var active = await _repo.ListActiveTimersAsync(ct).ConfigureAwait(false);
        if (active.Count >= MaxActiveTimers)
        {
            return (false, $"You can run up to {MaxActiveTimers} timers at once.", null);
        }

        var record = new TimerRecord(
            Id: Guid.NewGuid().ToString("N"),
            Label: string.IsNullOrWhiteSpace(label) ? "Timer" : label.Trim(),
            EndsAtUtc: DateTimeOffset.UtcNow.Add(duration),
            State: "running");

        await _repo.UpsertTimerAsync(record, ct).ConfigureAwait(false);
        lock (_timerCacheGate) _cachedActiveTimers.Add(record);
        StateUpdated?.Invoke();
        return (true, $"Timer started: {record.Label}", record);
    }

    public Task<IReadOnlyList<TimerRecord>> ListActiveTimersAsync(CancellationToken ct = default) =>
        _repo.ListActiveTimersAsync(ct);

    public async Task CancelTimerAsync(string id, CancellationToken ct = default)
    {
        await _repo.DeleteTimerAsync(id, ct).ConfigureAwait(false);
        lock (_timerCacheGate) _cachedActiveTimers.RemoveAll(t => t.Id == id);
        StateUpdated?.Invoke();
    }

    public Task<IReadOnlyList<TaskRecord>> ListTasksAsync(bool includeCompleted = false, CancellationToken ct = default) =>
        _repo.ListTasksAsync(includeCompleted, ct);

    public async Task SaveTaskAsync(TaskRecord task, CancellationToken ct = default)
    {
        await _repo.UpsertTaskAsync(task, ct).ConfigureAwait(false);
        StateUpdated?.Invoke();
    }

    public IReadOnlyList<OpenWindowInfo> ListOpenWindows(nint excludeHwnd) =>
        WindowListService.ListOpenWindows(excludeHwnd);

    public (IReadOnlyList<ProcessResourceUsage> TopCpu, IReadOnlyList<ProcessResourceUsage> TopMemory) SampleTopProcesses() =>
        _windowService.SampleTopProcesses(3);

    public void SwitchToWindow(nint hwnd) => WindowListService.ActivateWindow(hwnd);
    public void CloseWindow(nint hwnd) => WindowListService.RequestCloseWindow(hwnd);
    public bool EndApp(int processId) => WindowListService.TryEndProcess(processId);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
