namespace Islewatch.Core.Events;

/// <summary>
/// Priority event queue implementing PRD §4.3:
/// - One active event at a time.
/// - Higher priority (smaller integer) replaces lower priority immediately.
/// - Equal or lower priority waits in a bounded queue of up to 5 items.
/// - More than 3 messages from one app (GroupKey) within 10 seconds coalesce into one summary event.
/// </summary>
public sealed class EventQueue
{
    public const int MaxPendingCount = 5;
    public const int CoalesceThreshold = 3;
    public static readonly TimeSpan CoalesceWindow = TimeSpan.FromSeconds(10);

    private readonly object _gate = new();
    private readonly List<IslandEvent> _pending = [];
    private readonly Dictionary<string, GroupWindow> _groupWindows = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _time;

    private IslandEvent? _active;

    public EventQueue(TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
    }

    public event Action<IslandEvent>? ActiveEventChanged;
    public event Action? ActiveEventCleared;

    public IslandEvent? ActiveEvent
    {
        get { lock (_gate) return _active; }
    }

    public int PendingCount
    {
        get { lock (_gate) return _pending.Count; }
    }

    /// <summary>
    /// Enqueues an event, returning true if it immediately became the active event.
    /// </summary>
    public bool Enqueue(IslandEvent incoming)
    {
        ArgumentNullException.ThrowIfNull(incoming);

        IslandEvent? promoted = null;

        lock (_gate)
        {
            var effective = ApplyCoalescing(incoming);

            if (_active is null)
            {
                _active = effective;
                promoted = effective;
            }
            else if (effective.Priority < _active.Priority)
            {
                // Higher priority replaces lower (PRD §4.3).
                // Preserve preempted event if queue has room and it was higher than queued tail.
                if (_pending.Count < MaxPendingCount)
                {
                    InsertOrdered(_active);
                }
                _active = effective;
                promoted = effective;
            }
            else if (effective.GroupKey is not null &&
                     string.Equals(effective.GroupKey, _active.GroupKey, StringComparison.OrdinalIgnoreCase) &&
                     effective.Payload is CoalescedMessagePayload)
            {
                // Update active coalesced burst summary in place.
                _active = effective;
                promoted = effective;
            }
            else
            {
                // Replace an existing coalesced item for the same GroupKey if present.
                if (effective.GroupKey is not null && effective.Payload is CoalescedMessagePayload)
                {
                    var existingIdx = _pending.FindIndex(e =>
                        string.Equals(e.GroupKey, effective.GroupKey, StringComparison.OrdinalIgnoreCase));
                    if (existingIdx >= 0)
                    {
                        _pending[existingIdx] = effective;
                        SortPending();
                        return false;
                    }
                }

                InsertOrdered(effective);
                while (_pending.Count > MaxPendingCount)
                {
                    // Drop the lowest-priority (largest Priority value), oldest entry at the tail.
                    _pending.RemoveAt(_pending.Count - 1);
                }
            }
        }

        if (promoted is not null)
        {
            ActiveEventChanged?.Invoke(promoted);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Completes or dismisses the current active event and promotes the highest-priority waiting event, if any.
    /// </summary>
    public IslandEvent? CompleteActive()
    {
        IslandEvent? next = null;
        bool cleared = false;

        lock (_gate)
        {
            if (_pending.Count > 0)
            {
                next = _pending[0];
                _pending.RemoveAt(0);
                _active = next;
            }
            else if (_active is not null)
            {
                _active = null;
                cleared = true;
            }
        }

        if (next is not null)
        {
            ActiveEventChanged?.Invoke(next);
        }
        else if (cleared)
        {
            ActiveEventCleared?.Invoke();
        }

        return next;
    }

    public void ClearAll()
    {
        bool hadActive;
        lock (_gate)
        {
            hadActive = _active is not null;
            _active = null;
            _pending.Clear();
            _groupWindows.Clear();
        }

        if (hadActive)
        {
            ActiveEventCleared?.Invoke();
        }
    }

    private IslandEvent ApplyCoalescing(IslandEvent incoming)
    {
        if (string.IsNullOrWhiteSpace(incoming.GroupKey) || incoming.Priority != EventPriority.AppMessage)
        {
            return incoming;
        }

        var now = incoming.At == default ? _time.GetUtcNow() : incoming.At;

        // Prune expired burst windows (>10s old) so dictionary stays bounded over 24h runs (PERF-6)
        if (_groupWindows.Count > 16)
        {
            foreach (var staleKey in _groupWindows.Where(kv => (now - kv.Value.WindowStart) > CoalesceWindow).Select(kv => kv.Key).ToList())
            {
                _groupWindows.Remove(staleKey);
            }
        }

        if (!_groupWindows.TryGetValue(incoming.GroupKey, out var window) ||
            (now - window.WindowStart) > CoalesceWindow)
        {
            window = new GroupWindow(now, 1);
            _groupWindows[incoming.GroupKey] = window;
            return incoming;
        }

        window.Count++;
        if (window.Count > CoalesceThreshold)
        {
            // Remove individual unshown messages for this GroupKey from pending queue.
            _pending.RemoveAll(e =>
                e.Priority == EventPriority.AppMessage &&
                string.Equals(e.GroupKey, incoming.GroupKey, StringComparison.OrdinalIgnoreCase));

            var summary = $"{window.Count} messages from {incoming.Source}";
            return incoming with
            {
                Id = $"coalesced:{incoming.GroupKey}:{window.WindowStart.ToUnixTimeSeconds()}",
                Payload = new CoalescedMessagePayload(incoming.Source, incoming.GroupKey, window.Count, summary)
            };
        }

        return incoming;
    }

    private void InsertOrdered(IslandEvent item)
    {
        _pending.Add(item);
        SortPending();
    }

    private void SortPending()
    {
        _pending.Sort(static (a, b) =>
        {
            var cmp = a.Priority.CompareTo(b.Priority);
            return cmp != 0 ? cmp : a.At.CompareTo(b.At);
        });
    }

    private sealed class GroupWindow(DateTimeOffset windowStart, int count)
    {
        public DateTimeOffset WindowStart { get; } = windowStart;
        public int Count { get; set; } = count;
    }
}
