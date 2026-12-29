using Islewatch.Core.Contracts;
using Islewatch.Core.Events;
using Islewatch.Core.Hosting;
using Islewatch.Core.State;
using Islewatch.Core.Theme;
using Xunit;

namespace Islewatch.Core.Tests;

public sealed class StateMachineAndEventQueueTests
{
    [Fact]
    public void StateMetrics_MatchPrdSection41()
    {
        Assert.Equal((180, 36, 12, false), TupleOf(IslandMetrics.ForState(IslandState.Resting)));
        Assert.Equal((380, 84, 20, false), TupleOf(IslandMetrics.ForState(IslandState.Alert)));
        Assert.Equal((420, 132, 24, false), TupleOf(IslandMetrics.ForState(IslandState.Peek)));
        Assert.Equal((680, 64, 20, true), TupleOf(IslandMetrics.ForState(IslandState.Command)));
        Assert.Equal((680, 460, 20, true), TupleOf(IslandMetrics.ForState(IslandState.Command, 900)));
        Assert.Equal((720, 420, 28, false), TupleOf(IslandMetrics.ForState(IslandState.Panel)));
        Assert.Equal((520, 120, 24, false), TupleOf(IslandMetrics.ForState(IslandState.Drop)));
        Assert.True(IslandMetrics.ForState(IslandState.Panel).TakesFocusOnClickOnly);

        static (double, double, double, bool) TupleOf(IslandMetrics m) => (m.Width, m.Height, m.CornerRadius, m.TakesKeyboardFocus);
    }

    [Fact]
    public void Transitions_FollowPrdSection42()
    {
        var sm = new IslandStateMachine();
        Assert.Equal(IslandState.Resting, sm.CurrentState);

        // Hover -> Peek -> Leave -> Resting
        sm.OnPointerEntered();
        Assert.True(sm.OnHoverDwellElapsed());
        Assert.Equal(IslandState.Peek, sm.CurrentState);
        sm.OnPointerExited();
        Assert.True(sm.OnLeaveDwellElapsed());
        Assert.Equal(IslandState.Resting, sm.CurrentState);

        // Drag enter -> cancel restores previous state
        sm.OnPointerEntered();
        sm.OnHoverDwellElapsed();
        Assert.True(sm.OnDragEntered());
        Assert.Equal(IslandState.Drop, sm.CurrentState);
        Assert.True(sm.OnDragLeftOrCancelled());
        Assert.Equal(IslandState.Peek, sm.CurrentState);

        // Drag drop -> Alert -> timeout respects pointer hover
        Assert.True(sm.OnDragEntered());
        var dropEv = new IslandEvent("d1", "Shelf", EventPriority.UserRequestedResult, TimeSpan.FromSeconds(2), "Held", DateTimeOffset.UtcNow);
        Assert.True(sm.OnItemDropped(dropEv));
        Assert.Equal(IslandState.Alert, sm.CurrentState);
        sm.OnPointerEntered();
        Assert.False(sm.OnAlertTimerElapsed()); // stays open while hovered
        sm.OnPointerExited();
        Assert.True(sm.OnAlertTimerElapsed());
        Assert.Equal(IslandState.Resting, sm.CurrentState);

        // Command -> Escape clears text first, then closes to Resting
        Assert.True(sm.OnMainShortcutPressed());
        Assert.Equal(IslandState.Command, sm.CurrentState);
        Assert.Equal(EscapeAction.ClearCommandText, sm.OnEscapePressed(commandHasText: true));
        Assert.Equal(IslandState.Command, sm.CurrentState);
        Assert.Equal(EscapeAction.ClosedToResting, sm.OnEscapePressed(commandHasText: false));
        Assert.Equal(IslandState.Resting, sm.CurrentState);

        // Fullscreen hide & restore (SHL-6)
        Assert.True(sm.SetFullScreenHidden(true));
        Assert.Equal(IslandState.Hidden, sm.CurrentState);
        Assert.True(sm.SetFullScreenHidden(false));
        Assert.Equal(IslandState.Resting, sm.CurrentState);
    }

    [Fact]
    public void EventQueue_PreemptsLowerPriority_AndCoalescesBurstMessages()
    {
        var queue = new EventQueue();
        var now = DateTimeOffset.UtcNow;

        // Priority 5 song change active -> Priority 1 timer preempts immediately
        var song = new IslandEvent("s1", "Spotify", EventPriority.SongChange, TimeSpan.FromSeconds(2.5), "Song", now);
        var timer = new IslandEvent("t1", "Timer", EventPriority.WatchOrTimerFinished, TimeSpan.FromSeconds(5), "Done", now.AddMilliseconds(50));
        Assert.True(queue.Enqueue(song));
        Assert.True(queue.Enqueue(timer));
        Assert.Equal("t1", queue.ActiveEvent?.Id);

        queue.ClearAll();

        // >3 messages from Teams within 10s coalesce into "4 messages from Teams" (PRD §4.3)
        for (int i = 1; i <= 4; i++)
        {
            queue.Enqueue(new IslandEvent($"m{i}", "Teams", EventPriority.AppMessage, TimeSpan.FromSeconds(5), $"Hello {i}", now.AddSeconds(i), GroupKey: "com.teams"));
        }

        var payload = Assert.IsType<CoalescedMessagePayload>(queue.ActiveEvent?.Payload);
        Assert.Equal(4, payload.Count);
        Assert.Equal("4 messages from Teams", payload.SummaryText);
    }

    [Fact]
    public void EventQueue_CapsPendingAtFive()
    {
        var queue = new EventQueue();
        var now = DateTimeOffset.UtcNow;
        for (int i = 0; i < 12; i++)
        {
            queue.Enqueue(new IslandEvent($"e{i}", "App", EventPriority.SongChange, TimeSpan.FromSeconds(2), i, now.AddMilliseconds(i)));
        }

        Assert.Equal(EventQueue.MaxPendingCount, queue.PendingCount);
    }

    [Fact]
    public void DesignTokens_AccentContrastMeets45To1OrFallsBack()
    {
        var darkBlue = new RgbColor(15, 20, 40);
        Assert.Equal(DesignTokens.AccentDefault, DesignTokens.EnsureAccentContrast(darkBlue));

        var brightCyan = new RgbColor(120, 220, 255);
        Assert.Equal(brightCyan, DesignTokens.EnsureAccentContrast(brightCyan));
        Assert.True(DesignTokens.ContrastRatio(brightCyan, DesignTokens.SurfacePanelBase) >= 4.5);
    }

    [Fact]
    public async Task FeatureHost_IsolatesFaultsAndRestartsMaxThreeTimes()
    {
        var sink = new DummySink();
        var logger = new DummyLogger();
        await using var host = new FeatureHost(sink, logger);
        var failing = new AlwaysFailingFeature();
        host.Register(failing);
        host.StartAll();

        // Wait for the outcome, not a fixed time: the pauses between restarts alone take 1.5 s.
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (host.GetStatuses()[0].State != FeatureRunState.Faulted && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        Assert.Equal(FeatureRunState.Faulted, host.GetStatuses()[0].State);
        Assert.Equal(FeatureHost.MaxRestartsPerFeature + 1, failing.StartCalls);
    }

    private sealed class DummySink : IEventSink { public void Publish(IslandEvent e) { } }
    private sealed class DummyLogger : IIslandLogger
    {
        public void Info(string component, string eventCode) { }
        public void Warn(string component, string eventCode) { }
        public void Error(string component, string eventCode, Exception? ex = null) { }
    }

    private sealed class AlwaysFailingFeature : IIslandFeature
    {
        public int StartCalls;
        public string Name => "Faulty";
        public Task StartAsync(IEventSink sink, CancellationToken ct)
        {
            Interlocked.Increment(ref StartCalls);
            throw new InvalidOperationException("Boom");
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
