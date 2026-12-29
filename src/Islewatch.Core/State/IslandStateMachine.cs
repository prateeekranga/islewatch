using Islewatch.Core.Events;

namespace Islewatch.Core.State;

public sealed record StateTransition(
    IslandState From,
    IslandState To,
    IslandMetrics TargetMetrics,
    string Reason,
    bool UsePlayfulSpring = false,
    IslandEvent? ActiveEvent = null);

/// <summary>
/// Deterministic state machine implementing every transition in PRD §4.2 and §4.3.
/// Thread-safe and free of UI/Windows dependencies so it can be unit-tested exhaustively.
/// </summary>
public sealed class IslandStateMachine
{
    public static readonly TimeSpan HoverToPeekDelay = TimeSpan.FromMilliseconds(120);
    public static readonly TimeSpan LeaveToRestDelay = TimeSpan.FromMilliseconds(300);
    public static readonly TimeSpan DefaultAlertDuration = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DropResultDuration = TimeSpan.FromSeconds(2);

    private readonly object _gate = new();
    private IslandState _state = IslandState.Resting;
    private IslandState _stateBeforeDrop = IslandState.Resting;
    private IslandState _stateBeforeHidden = IslandState.Resting;
    private double _commandHeight = IslandMetrics.CommandBaseHeight;
    private bool _isPointerOver;
    private bool _panelFocusedByClick;
    private IslandEvent? _currentAlert;

    public event Action<StateTransition>? Transitioned;

    public IslandState CurrentState
    {
        get { lock (_gate) return _state; }
    }

    public bool IsPointerOver
    {
        get { lock (_gate) return _isPointerOver; }
    }

    public bool PanelFocusedByClick
    {
        get { lock (_gate) return _panelFocusedByClick; }
    }

    public IslandEvent? CurrentAlert
    {
        get { lock (_gate) return _currentAlert; }
    }

    public IslandMetrics CurrentMetrics
    {
        get
        {
            lock (_gate)
            {
                return IslandMetrics.ForState(_state, _state == IslandState.Command ? _commandHeight : null);
            }
        }
    }

    public void OnPointerEntered()
    {
        lock (_gate)
        {
            _isPointerOver = true;
        }
    }

    public void OnPointerExited()
    {
        lock (_gate)
        {
            _isPointerOver = false;
        }
    }

    /// <summary>
    /// Fires after mouse stays over Resting notch for 120 ms (PRD §4.2).
    /// </summary>
    public bool OnHoverDwellElapsed()
    {
        return TryTransition(s => s == IslandState.Resting && _isPointerOver, IslandState.Peek, "hover_dwell");
    }

    /// <summary>
    /// Fires after mouse leaves Peek for 300 ms (PRD §4.2).
    /// </summary>
    public bool OnLeaveDwellElapsed()
    {
        return TryTransition(s => s == IslandState.Peek && !_isPointerOver, IslandState.Resting, "leave_dwell");
    }

    /// <summary>
    /// Click on Peek or Resting opens Panel (PRD §4.2).
    /// </summary>
    public bool OnPillClicked()
    {
        StateTransition? transition = null;
        lock (_gate)
        {
            if (_state is IslandState.Peek or IslandState.Resting or IslandState.Alert)
            {
                _panelFocusedByClick = false;
                transition = MoveToLocked(IslandState.Panel, "pill_click");
            }
            else if (_state == IslandState.Panel)
            {
                _panelFocusedByClick = true;
                return true;
            }
        }

        if (transition is not null)
        {
            Transitioned?.Invoke(transition);
            return true;
        }
        return false;
    }

    public void OnPanelBodyClicked()
    {
        lock (_gate)
        {
            if (_state == IslandState.Panel)
            {
                _panelFocusedByClick = true;
            }
        }
    }

    /// <summary>
    /// Incoming event from EventQueue transitions Resting or Peek to Alert (PRD §4.2).
    /// Also updates Alert in place if a higher-priority event preempts an existing Alert.
    /// </summary>
    public bool OnEventArrived(IslandEvent islandEvent, bool playfulSpring = false)
    {
        ArgumentNullException.ThrowIfNull(islandEvent);

        StateTransition? transition = null;
        lock (_gate)
        {
            if (_state is IslandState.Resting or IslandState.Peek or IslandState.Alert)
            {
                _currentAlert = islandEvent;
                transition = MoveToLocked(
                    IslandState.Alert,
                    "event_arrived",
                    playfulSpring || islandEvent.Priority == EventPriority.WatchOrTimerFinished,
                    islandEvent);
            }
        }

        if (transition is not null)
        {
            Transitioned?.Invoke(transition);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Alert timeout expired (5s default, 2s for drop result). Stays open if mouse is hovered (PRD §4.2).
    /// </summary>
    public bool OnAlertTimerElapsed()
    {
        StateTransition? transition = null;
        lock (_gate)
        {
            if (_state == IslandState.Alert && !_isPointerOver)
            {
                _currentAlert = null;
                transition = MoveToLocked(IslandState.Resting, "alert_timeout");
            }
        }

        if (transition is not null)
        {
            Transitioned?.Invoke(transition);
            return true;
        }
        return false;
    }

    public bool DismissAlert()
    {
        StateTransition? transition = null;
        lock (_gate)
        {
            if (_state == IslandState.Alert)
            {
                _currentAlert = null;
                transition = MoveToLocked(IslandState.Resting, "alert_dismissed");
            }
        }

        if (transition is not null)
        {
            Transitioned?.Invoke(transition);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Any visible state -> Drop when something is dragged onto the notch (PRD §4.2).
    /// </summary>
    public bool OnDragEntered()
    {
        StateTransition? transition = null;
        lock (_gate)
        {
            if (_state != IslandState.Hidden && _state != IslandState.Drop)
            {
                _stateBeforeDrop = _state;
                transition = MoveToLocked(IslandState.Drop, "drag_entered");
            }
        }

        if (transition is not null)
        {
            Transitioned?.Invoke(transition);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Drop -> Alert with result for 2 seconds (PRD §4.2).
    /// </summary>
    public bool OnItemDropped(IslandEvent resultEvent)
    {
        ArgumentNullException.ThrowIfNull(resultEvent);

        StateTransition? transition = null;
        lock (_gate)
        {
            if (_state == IslandState.Drop)
            {
                var bounded = resultEvent.ShowFor <= TimeSpan.Zero
                    ? resultEvent with { ShowFor = DropResultDuration }
                    : resultEvent;
                _currentAlert = bounded;
                transition = MoveToLocked(IslandState.Alert, "item_dropped", activeEvent: bounded);
            }
        }

        if (transition is not null)
        {
            Transitioned?.Invoke(transition);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Drop -> Previous state when drag leaves or is cancelled (PRD §4.2).
    /// </summary>
    public bool OnDragLeftOrCancelled()
    {
        StateTransition? transition = null;
        lock (_gate)
        {
            if (_state == IslandState.Drop)
            {
                var target = _stateBeforeDrop == IslandState.Hidden ? IslandState.Resting : _stateBeforeDrop;
                transition = MoveToLocked(target, "drag_cancelled");
            }
        }

        if (transition is not null)
        {
            Transitioned?.Invoke(transition);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Main shortcut opens Command from any visible state (PRD §4.2), or toggles back if already open and empty.
    /// </summary>
    public bool OnMainShortcutPressed(bool allowFromHidden = false)
    {
        StateTransition? transition = null;
        lock (_gate)
        {
            if (_state == IslandState.Hidden && !allowFromHidden)
            {
                return false;
            }

            if (_state != IslandState.Command)
            {
                _commandHeight = IslandMetrics.CommandBaseHeight;
                transition = MoveToLocked(IslandState.Command, "main_shortcut");
            }
        }

        if (transition is not null)
        {
            Transitioned?.Invoke(transition);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Updates dynamic height of Command box as search/AI results arrive (64..460 px, PRD §4.1).
    /// </summary>
    public bool SetCommandContentHeight(double desiredHeight)
    {
        StateTransition? transition = null;
        lock (_gate)
        {
            if (_state != IslandState.Command)
            {
                return false;
            }

            var clamped = Math.Clamp(desiredHeight, IslandMetrics.CommandBaseHeight, IslandMetrics.CommandMaxHeight);
            if (Math.Abs(clamped - _commandHeight) < 1.0)
            {
                return false;
            }

            _commandHeight = clamped;
            transition = new StateTransition(
                IslandState.Command,
                IslandState.Command,
                IslandMetrics.ForState(IslandState.Command, _commandHeight),
                "command_resize");
        }

        Transitioned?.Invoke(transition);
        return true;
    }

    /// <summary>
    /// Escape behaviour (PRD §4.2):
    /// - Command with text -> returns ClearText without leaving Command.
    /// - Command with empty box -> Resting.
    /// - Panel or Alert -> Resting.
    /// </summary>
    public EscapeAction OnEscapePressed(bool commandHasText)
    {
        StateTransition? transition = null;
        EscapeAction action = EscapeAction.None;

        lock (_gate)
        {
            if (_state == IslandState.Command)
            {
                if (commandHasText)
                {
                    return EscapeAction.ClearCommandText;
                }
                transition = MoveToLocked(IslandState.Resting, "escape");
                action = EscapeAction.ClosedToResting;
            }
            else if (_state is IslandState.Panel or IslandState.Alert or IslandState.Peek)
            {
                _currentAlert = null;
                _panelFocusedByClick = false;
                transition = MoveToLocked(IslandState.Resting, "escape");
                action = EscapeAction.ClosedToResting;
            }
        }

        if (transition is not null)
        {
            Transitioned?.Invoke(transition);
        }

        return action;
    }

    /// <summary>
    /// Clicking outside Command or Panel returns to Resting (PRD §4.2).
    /// </summary>
    public bool OnClickedOutside()
    {
        StateTransition? transition = null;
        lock (_gate)
        {
            if (_state is IslandState.Command or IslandState.Panel)
            {
                _panelFocusedByClick = false;
                transition = MoveToLocked(IslandState.Resting, "click_outside");
            }
        }

        if (transition is not null)
        {
            Transitioned?.Invoke(transition);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Full-screen or presentation mode transition (PRD §4.2, SHL-6).
    /// </summary>
    public bool SetFullScreenHidden(bool isFullScreen)
    {
        StateTransition? transition = null;
        lock (_gate)
        {
            if (isFullScreen && _state != IslandState.Hidden)
            {
                _stateBeforeHidden = _state;
                _panelFocusedByClick = false;
                transition = MoveToLocked(IslandState.Hidden, "fullscreen_entered");
            }
            else if (!isFullScreen && _state == IslandState.Hidden)
            {
                transition = MoveToLocked(IslandState.Resting, "fullscreen_exited");
            }
        }

        if (transition is not null)
        {
            Transitioned?.Invoke(transition);
            return true;
        }
        return false;
    }

    public bool OpenPanel(bool allowFromHidden = false)
    {
        StateTransition? transition = null;
        lock (_gate)
        {
            if (_state != IslandState.Hidden || allowFromHidden)
            {
                transition = MoveToLocked(IslandState.Panel, "open_panel");
            }
        }

        if (transition is not null)
        {
            Transitioned?.Invoke(transition);
            return true;
        }
        return false;
    }

    private bool TryTransition(Func<IslandState, bool> guard, IslandState target, string reason)
    {
        StateTransition? transition = null;
        lock (_gate)
        {
            if (guard(_state))
            {
                transition = MoveToLocked(target, reason);
            }
        }

        if (transition is not null)
        {
            Transitioned?.Invoke(transition);
            return true;
        }
        return false;
    }

    private StateTransition MoveToLocked(
        IslandState target,
        string reason,
        bool playfulSpring = false,
        IslandEvent? activeEvent = null)
    {
        var from = _state;
        _state = target;
        if (target != IslandState.Panel)
        {
            _panelFocusedByClick = false;
        }
        if (target != IslandState.Alert)
        {
            _currentAlert = null;
        }

        var metrics = IslandMetrics.ForState(target, target == IslandState.Command ? _commandHeight : null);
        return new StateTransition(from, target, metrics, reason, playfulSpring, activeEvent);
    }
}

public enum EscapeAction
{
    None,
    ClearCommandText,
    ClosedToResting
}
