using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using Islewatch.App.Motion;
using Islewatch.App.Services;
using Islewatch.App.Windows;
using Islewatch.Core.Ai;
using Islewatch.Core.Contracts;
using Islewatch.Core.Events;
using Islewatch.Core.Notes;
using Islewatch.Core.Shelf;
using Islewatch.Core.State;
using Islewatch.Core.Theme;
using Islewatch.Core.Watch;
using Islewatch.Features.Media;
using Islewatch.Features.Messages;
using Islewatch.Features.SmartCopy;
using Islewatch.Features.Tasks;
using Islewatch.Features.Watch;
using Islewatch.Windows.Interop;
using Islewatch.Windows.Media;
using Islewatch.Windows.Shell;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.System;
using Windows.System.Power;
using Windows.UI;
using Windows.UI.ViewManagement;
using WinUIEx;
using WinUIEx.Messaging;

namespace Islewatch.App;

/// <summary>
/// Approach A WinUI 3 Overlay Shell (PRD §4, §5, §9.2):
/// - Fixed 760x500 transparent topmost canvas (zero HWND resize flicker)
/// - Two-phase SetWindowRgn click-through + native OLE DragOver/Drop
/// - GPU Composition spring morphing with mid-flight velocity interruption (MOT-1, MOT-2)
/// - Hosts all 6 states + full keyboard/Narrator accessibility + system tray
/// </summary>
public sealed partial class IslandWindow : Window
{
    private readonly AppServices _services;
    private readonly OverlayWindowInterop _interop;
    private readonly WindowMessageMonitor _msgMonitor;
    private readonly GlobalHotkeyManager _hotkeys;
    private readonly ClipboardPrivacyReader _clipboardReader;
    private readonly IslandSpringAnimator _animator;
    private readonly AccessibilitySettings _a11ySettings = new();

    private readonly DispatcherQueueTimer _hoverTimer;
    private readonly DispatcherQueueTimer _leaveTimer;
    private readonly DispatcherQueueTimer _alertTimer;
    private readonly DispatcherQueueTimer _dragLeaveTimer;
    private readonly DispatcherQueueTimer _clockTimer;
    private readonly DispatcherQueueTimer _fullScreenTimer;
    private readonly DispatcherQueueTimer _tasksRefreshTimer;
    private readonly DispatcherQueueTimer _peekSeekTimer;

    private readonly Dictionary<string, PinnedNoteWindow> _pinnedNoteWindows = [];
    private MonitorSelectionMode _monitorMode = MonitorSelectionMode.Primary;
    private string? _fixedMonitorName;
    private bool _hideInFullScreen = true;
    private bool _pinnedNotesVisible = true;
    private double _panelOpacity = 0.88;
    private bool _useDynamicAccent = true;
    private nint _lastAttachedFgHwnd;
    private readonly HashSet<string> _attachedAutoShownNoteIds = [];
    private double _currentDpiScale = 1.0;
    private IslandMetrics _lastRenderedMetrics = IslandMetrics.ForState(IslandState.Resting);
    private nint _foregroundWhenUnfocusedPanelOpened;
    private UIElement? _activeView;
    private string _activePanelTab = "Now";

    private System.Drawing.Icon? _trayIconHandle;
    private EventHandler<object>? _energySaverHandler;

    // Context for Command / AI
    private CapturedSelection? _capturedSelection;
    private string? _attachedFilePath;
    private string? _attachedCustomLabel;
    private string? _attachedCustomText;
    private byte[]? _attachedImageBytes;
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _aiCts;
    private CancellationTokenSource? _toolAiCts;
    private CancellationTokenSource? _notesSearchCts;
    private CancellationTokenSource? _seekDebounceCts;
    private bool _isInternalDragActive;
    private bool _suppressSeekChanged;
    private bool _isUserSeeking;
    private IReadOnlyList<SearchHit> _currentSearchHits = [];
    private string _lastAiQuery = string.Empty;
    private string _lastAiAction = "ask";
    private string _lastAiAnswer = string.Empty;
    private bool _lastAiUseWeb;

    // Notes & Media UI tracking
    private NoteRecord? _selectedNote;
    private NoteType? _noteFilterType;
    private bool _noteDirty;
    private bool _suppressNoteChangeEvents;
    private CancellationTokenSource? _noteAutosaveCts;
    private string? _lastDeletedNoteId;
    private List<PlanItem> _pendingBrainDumpTasks = [];
    private ScreenshotResult? _lastScreenshotResult;
    private int _pendingKillPid;
    private long _mediaArtGen;
    private string? _lastDecodedArtKey;

    public IslandWindow(AppServices services)
    {
        _services = services;
        InitializeComponent();

        var hwnd = this.GetWindowHandle();
        _services.SetOwnWindowHandle(hwnd);

        // Configure borderless, topmost, non-activating WinUI 3 presenter
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsAlwaysOnTop = true;
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
        }
        AppWindow.IsShownInSwitchers = false;

        _interop = new OverlayWindowInterop(hwnd);
        _interop.ConfigureAsOverlay();

        _msgMonitor = new WindowMessageMonitor(this);
        _msgMonitor.WindowMessageReceived += OnWindowMessage;

        _hotkeys = new GlobalHotkeyManager(hwnd);
        _hotkeys.HotkeyPressed += OnGlobalHotkeyPressed;

        _clipboardReader = new ClipboardPrivacyReader(hwnd);
        _services.SmartCopy.AttachClipboardReader(_clipboardReader);

        _animator = new IslandSpringAnimator(PillClipHost, PillRimOverlayHost);
        _animator.AnimationSettled += OnSpringAnimationSettled;

        // Setup Tray icon bitmap from Assets/AppIcon.ico
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(iconPath))
        {
            _trayIconHandle = new System.Drawing.Icon(iconPath);
            TrayIcon.Icon = _trayIconHandle;
        }

        // Setup timers (strictly stopped when idle to keep CPU <0.1%, PERF-4)
        _hoverTimer = CreateTimer(IslandStateMachine.HoverToPeekDelay, (s, _) =>
        {
            s.Stop();
            _services.StateMachine.OnHoverDwellElapsed();
        });

        _leaveTimer = CreateTimer(IslandStateMachine.LeaveToRestDelay, (s, _) =>
        {
            s.Stop();
            _services.StateMachine.OnLeaveDwellElapsed();
        });

        _alertTimer = CreateTimer(IslandStateMachine.DefaultAlertDuration, (s, _) =>
        {
            s.Stop();
            if (_services.StateMachine.OnAlertTimerElapsed())
            {
                PromoteNextQueuedEvent(wasIgnored: true);
            }
        });

        // 80ms debounce prevents DragLeave bubbling from child DropTarget borders causing flicker (Fix #3)
        _dragLeaveTimer = CreateTimer(TimeSpan.FromMilliseconds(80), (s, _) =>
        {
            s.Stop();
            _services.StateMachine.OnDragLeftOrCancelled();
        });

        _clockTimer = CreateTimer(TimeSpan.FromSeconds(30), (_, _) => UpdateRestingClockAndDots());
        _fullScreenTimer = CreateTimer(TimeSpan.FromSeconds(2), (_, _) => CheckFullScreenAndMonitors());
        _tasksRefreshTimer = CreateTimer(TimeSpan.FromSeconds(2), (_, _) => _ = RefreshTasksResourceRowsAsync());
        _peekSeekTimer = CreateTimer(TimeSpan.FromSeconds(1), (_, _) => ExtrapolatePeekSeekBar());

        WireEvents();
        ApplyHighContrastIfNeeded();
        _activeView = RestingView;
    }

    public GlobalHotkeyManager Hotkeys => _hotkeys;
    public IReadOnlyList<HotkeyRegistrationResult> LastHotkeyResults { get; private set; } = [];

    public void ShowOverlayWithoutActivating()
    {
        // Prevent startup white/black canvas flash: reveal HWND only after XAML visual tree is ready
        if (RootCanvas.IsLoaded)
        {
            RevealReadyOverlay();
        }
        else
        {
            void OnLoaded(object s, RoutedEventArgs e)
            {
                RootCanvas.Loaded -= OnLoaded;
                if (RootCanvas.XamlRoot is not null)
                {
                    RootCanvas.XamlRoot.Changed += (_, _) =>
                    {
                        var nextScale = RootCanvas.XamlRoot?.RasterizationScale ?? _currentDpiScale;
                        if (Math.Abs(nextScale - _currentDpiScale) > 0.001)
                        {
                            PositionOnTargetMonitor();
                        }
                    };
                }
                RevealReadyOverlay();
            }
            RootCanvas.Loaded += OnLoaded;
            // Ensure HWND initializes its XAML tree off-screen/clipped before showing
            PositionOnTargetMonitor();
            _interop.UpdatePillHitRegion(IslandSpringAnimator.CanvasWidthDip, 0, 0, 0, _currentDpiScale);
            _interop.ShowNoActivate();
        }

        _ = LoadPreferencesAndRegisterHotkeysAsync();
        UpdateRestingClockAndDots();
        _clockTimer.Start();
        _fullScreenTimer.Start();
    }

    private void RevealReadyOverlay()
    {
        PositionOnTargetMonitor();
        var rest = IslandMetrics.ForState(IslandState.Resting);
        _lastRenderedMetrics = rest;
        _interop.UpdatePillHitRegion(IslandSpringAnimator.CanvasWidthDip, rest.Width, rest.Height, rest.CornerRadius, _currentDpiScale);
        _interop.ShowNoActivate();
    }

    public void PrepareForShutdown()
    {
        _hoverTimer.Stop();
        _leaveTimer.Stop();
        _alertTimer.Stop();
        _dragLeaveTimer.Stop();
        _clockTimer.Stop();
        _fullScreenTimer.Stop();
        _tasksRefreshTimer.Stop();
        _peekSeekTimer.Stop();
        _animator.StopSoundWave();

        _searchCts?.Cancel();
        _aiCts?.Cancel();
        _toolAiCts?.Cancel();
        _notesSearchCts?.Cancel();
        _noteAutosaveCts?.Cancel();
        _seekDebounceCts?.Cancel();

        if (_energySaverHandler is not null)
        {
            try { PowerManager.EnergySaverStatusChanged -= _energySaverHandler; } catch { }
        }

        foreach (var w in _pinnedNoteWindows.Values.ToList())
        {
            try { w.Close(); } catch { }
        }
        _pinnedNoteWindows.Clear();

        _hotkeys.Dispose();
        _clipboardReader.Dispose();
        _msgMonitor.Dispose();
        TrayIcon.Dispose(); // Critical per Advisor: prevents ghost tray icon
        _trayIconHandle?.Dispose();
    }

    public void ApplyDisplayPreferences(string monitorMode, string? fixedMonitor, bool hideFullScreen)
    {
        _monitorMode = monitorMode switch
        {
            "FollowMouse" => MonitorSelectionMode.FollowMouse,
            "Fixed" => MonitorSelectionMode.Fixed,
            _ => MonitorSelectionMode.Primary
        };
        if (fixedMonitor is not null) _fixedMonitorName = fixedMonitor;
        _hideInFullScreen = hideFullScreen;
        PositionOnTargetMonitor();
    }

    public void ApplyLookPreferences(double panelOpacity, bool useDynamicAccent, bool forceReducedMotion)
    {
        _panelOpacity = Math.Clamp(panelOpacity, 0.55, 1.0);
        _useDynamicAccent = useDynamicAccent;
        _animator.ForceReducedMotion = forceReducedMotion;
        if (_services.StateMachine.CurrentState == IslandState.Panel && !IsHighContrastEnabled())
        {
            PillSurfaceBackdrop.Background = new SolidColorBrush(Color.FromArgb((byte)Math.Round(_panelOpacity * 255), 0x0B, 0x0B, 0x0D));
        }
        UpdateSoundWaveRunningState();
    }

    public ClipboardPrivacyReader ClipboardReader => _clipboardReader;

    public void UpdateHotkeyResult(HotkeyRegistrationResult reg)
    {
        var updated = LastHotkeyResults.ToList();
        int idx = updated.FindIndex(r => string.Equals(r.Binding.ActionName, reg.Binding.ActionName, StringComparison.Ordinal));
        if (idx >= 0) updated[idx] = reg;
        else updated.Add(reg);
        LastHotkeyResults = updated;

        if (reg.Succeeded && string.Equals(reg.Binding.ActionName, "OpenCommand", StringComparison.Ordinal))
        {
            TrayIcon.ToolTipText = $"Islewatch — {reg.Binding.DisplayText}";
            TrayOpenCommandItem.Text = $"Open Command ({reg.Binding.DisplayText})";
        }
    }

    public void ResetTransientUiAfterErase()
    {
        foreach (var w in _pinnedNoteWindows.Values.ToList())
        {
            try { w.CloseWithoutSaving(); } catch { }
        }
        _pinnedNoteWindows.Clear();
        _selectedNote = null;
        _noteDirty = false;
        _lastDeletedNoteId = null;
    }

    private void WireEvents()
    {
        _services.StateMachine.Transitioned += t => DispatcherQueue.TryEnqueue(() => ApplyStateTransition(t));
        _services.EventQueue.ActiveEventChanged += ev => DispatcherQueue.TryEnqueue(() => PresentEvent(ev));
        _services.Media.SnapshotChanged += snap => DispatcherQueue.TryEnqueue(() => UpdateMediaUi(snap));
        _services.Messages.MessagesUpdated += () => DispatcherQueue.TryEnqueue(UpdateMessagesUi);
        _services.Tasks.StateUpdated += () => DispatcherQueue.TryEnqueue(UpdateTasksAndTimersUi);
        _services.Watch.WatchesUpdated += () => DispatcherQueue.TryEnqueue(UpdateWatchesUi);
        _services.SmartCopy.CollectModeChanged += (active, count) => DispatcherQueue.TryEnqueue(() => UpdateCollectModeUi(active, count));
        _services.Notes.NotesChanged += () => DispatcherQueue.TryEnqueue(() => _ = RefreshNotesListAsync());
        _services.Shelf.ShelfChanged += () => DispatcherQueue.TryEnqueue(() => _ = RefreshShelfListAsync());
        // WinUI 3 Desktop has no CoreWindow, so AccessibilitySettings.HighContrastChanged throws 0x80070490.
        // Use ActualThemeChanged + WM_THEMECHANGED/WM_SETTINGCHANGE instead!
        RootCanvas.ActualThemeChanged += (_, _) => ApplyHighContrastIfNeeded();
        _energySaverHandler = (_, _) => DispatcherQueue.TryEnqueue(UpdateSoundWaveRunningState);
        try { PowerManager.EnergySaverStatusChanged += _energySaverHandler; } catch { }
    }

    private async Task LoadPreferencesAndRegisterHotkeysAsync()
    {
        var monModeStr = await _services.Settings.GetAsync("general.monitor_mode");
        _monitorMode = monModeStr switch
        {
            "FollowMouse" => MonitorSelectionMode.FollowMouse,
            "Fixed" => MonitorSelectionMode.Fixed,
            _ => MonitorSelectionMode.Primary
        };
        _fixedMonitorName = await _services.Settings.GetAsync("general.fixed_monitor");
        _hideInFullScreen = await _services.Settings.GetBoolAsync("general.hide_fullscreen", true);
        var opacityStr = await _services.Settings.GetAsync("look.panel_opacity");
        if (double.TryParse(opacityStr, CultureInfo.InvariantCulture, out var op)) _panelOpacity = Math.Clamp(op, 0.55, 1.0);
        _useDynamicAccent = await _services.Settings.GetBoolAsync("look.dynamic_accent", true);
        _animator.ForceReducedMotion = await _services.Settings.GetBoolAsync("look.reduce_motion", false);

        bool preferCtrlAlt = GlobalHotkeyManager.HasMultipleKeyboardLayouts();
        var defaults = GlobalHotkeyManager.CreateDefaultBindings(preferCtrlAlt);
        var resolved = new List<(HotkeyBinding Binding, bool IsCustom)>();

        foreach (var def in defaults)
        {
            var custom = await _services.Settings.GetAsync($"shortcut.{def.ActionName}");
            if (!string.IsNullOrWhiteSpace(custom) &&
                GlobalHotkeyManager.TryParseShortcut(custom, def.Id, def.ActionName, out var parsed) &&
                parsed is not null)
            {
                resolved.Add((parsed, true));
            }
            else
            {
                resolved.Add((def, false));
            }
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            var results = new List<HotkeyRegistrationResult>(resolved.Count);
            foreach (var (binding, isCustom) in resolved)
            {
                var fallbacks = isCustom ? [] : GlobalHotkeyManager.CreateFallbackCandidates(binding);
                var r = _hotkeys.RegisterWithFallbacks(binding, fallbacks);
                results.Add(r);
                if (!r.Succeeded)
                {
                    _services.Logger.Warn("Hotkeys", $"conflict:{r.Binding.ActionName}:{r.Binding.DisplayText}");
                }
                else if (!string.IsNullOrEmpty(r.ConflictMessage))
                {
                    _services.Logger.Info("Hotkeys", $"fallback:{r.Binding.ActionName}:{r.Binding.DisplayText}");
                }
            }
            LastHotkeyResults = results;
            var mainBinding = results.FirstOrDefault(x => x.Binding.ActionName == "OpenCommand")?.Binding.DisplayText;
            if (!string.IsNullOrEmpty(mainBinding))
            {
                TrayIcon.ToolTipText = $"Islewatch — {mainBinding}";
                TrayOpenCommandItem.Text = $"Open Command ({mainBinding})";
            }
            PositionOnTargetMonitor();
        });

        // Restore any previously pinned desktop sticky notes (NOTE-4)
        var pins = await _services.Notes.ListPinsAsync();
        foreach (var pin in pins)
        {
            var note = await _services.Notes.GetByIdAsync(pin.NoteId);
            if (note is not null && note.DeletedUtc is null)
            {
                DispatcherQueue.TryEnqueue(() => OpenPinnedNoteWindow(note, pin));
            }
        }
    }

    public void PositionOnTargetMonitor()
    {
        var monitor = MonitorService.ResolveTargetMonitor(_monitorMode, _fixedMonitorName);
        _currentDpiScale = RootCanvas.XamlRoot?.RasterizationScale ?? monitor.DpiScale;
        var (x, y, w, h) = MonitorService.ComputeCanvasRectPx(
            monitor,
            IslandSpringAnimator.CanvasWidthDip,
            IslandSpringAnimator.CanvasHeightDip,
            IslandMetrics.TopMarginPx);
        _interop.MoveAndSize(x, y, w, h);

        var m = _services.StateMachine.CurrentMetrics;
        _interop.UpdatePillHitRegion(IslandSpringAnimator.CanvasWidthDip, m.Width, m.Height, m.CornerRadius, _currentDpiScale);
    }

    private void OnWindowMessage(object? sender, WindowMessageEventArgs e)
    {
        switch (e.Message.MessageId)
        {
            case OverlayWindowInterop.WmMouseActivate:
                // Fix #4: Clicking anywhere inside Panel activates immediately on the VERY FIRST click!
                if (_services.StateMachine.CurrentState == IslandState.Panel)
                {
                    _services.StateMachine.OnPanelBodyClicked();
                    _interop.AllowPanelFocus();
                    e.Result = OverlayWindowInterop.MaActivate;
                }
                else
                {
                    e.Result = _interop.HandleMouseActivate();
                }
                e.Handled = true;
                break;

            case OverlayWindowInterop.WmActivate:
                // Fix #4: Instant (<5ms) dismissal on focus loss without 1s polling and without popup self-dismissal!
                if ((e.Message.WParam & 0xFFFF) == 0) // WA_INACTIVE
                {
                    var nextActiveHwnd = (nint)e.Message.LParam;
                    if (!OverlayWindowInterop.IsOwnProcessWindow(nextActiveHwnd))
                    {
                        var st = _services.StateMachine.CurrentState;
                        if (st is IslandState.Command or IslandState.Panel)
                        {
                            DispatcherQueue.TryEnqueue(() => _services.StateMachine.OnClickedOutside());
                        }
                    }
                }
                break;

            case OverlayWindowInterop.WmHotKey:
                _hotkeys.TryHandleWmHotKey((nint)e.Message.WParam);
                e.Handled = true;
                break;

            case OverlayWindowInterop.WmClipboardUpdate:
                _services.SmartCopy.OnClipboardUpdated();
                break;

            case OverlayWindowInterop.WmDisplayChange:
            case OverlayWindowInterop.WmDpiChanged:
                DispatcherQueue.TryEnqueue(PositionOnTargetMonitor);
                break;

            case 0x031A: // WM_THEMECHANGED
            case 0x001A: // WM_SETTINGCHANGE
                DispatcherQueue.TryEnqueue(ApplyHighContrastIfNeeded);
                break;
        }
    }

    private void OnGlobalHotkeyPressed(HotkeyBinding binding)
    {
        // Execute synchronous activation handlers directly inside WM_HOTKEY on the UI thread so Windows
        // grants SetForegroundWindow permission reliably without foreground-lock rejection.
        switch (binding.ActionName)
        {
            case "OpenCommand":
                OpenCommandPalette();
                break;
            case "WatchThis":
                LaunchWatchThisSelection();
                break;
            case "ScreenshotTool":
                LaunchScreenshotSelection();
                break;
            case "TogglePinnedNotes":
                ToggleAllPinnedNotesVisibility();
                break;
            case "ActOnSelection":
                _ = OpenCommandWithSelectionAsync();
                break;
            case "NewStickyNote":
                _ = OpenNewStickyNoteAsync();
                break;
            case "SaveSelectionAsNote":
                _ = SaveCurrentSelectionAsSourceNoteAsync();
                break;
        }
    }

    private void ApplyStateTransition(StateTransition transition)
    {
        _hoverTimer.Stop();
        _leaveTimer.Stop();

        if (transition.To == IslandState.Hidden)
        {
            _interop.HideOverlay();
            _tasksRefreshTimer.Stop();
            _peekSeekTimer.Stop();
            _lastRenderedMetrics = transition.TargetMetrics;
            UpdateSoundWaveRunningState();
            return;
        }

        if (transition.From == IslandState.Hidden)
        {
            _interop.ShowNoActivate();
        }

        bool stateChanged = transition.From != transition.To;

        // Fix #1 + Nit #17: Compare against _lastRenderedMetrics and expand SetWindowRgn to union bounds
        // when one axis grows while the other shrinks (e.g. Panel 720x420 -> Command 680x460).
        var prevMetrics = _lastRenderedMetrics;
        bool expanding = transition.TargetMetrics.Width > prevMetrics.Width ||
                         transition.TargetMetrics.Height > prevMetrics.Height;
        _lastRenderedMetrics = transition.TargetMetrics;

        if (expanding)
        {
            _interop.UpdatePillHitRegion(
                IslandSpringAnimator.CanvasWidthDip,
                Math.Max(prevMetrics.Width, transition.TargetMetrics.Width),
                Math.Max(prevMetrics.Height, transition.TargetMetrics.Height),
                transition.TargetMetrics.CornerRadius,
                _currentDpiScale,
                extraOvershootPx: 16);
        }

        // Fix #1: Gate focus acquisition, SelectAll(), backdrop swap, and CrossFade strictly on actual state change!
        // Blocker #2: Do NOT restore focus to external window when transitioning Command -> Panel (e.g. opening a Note).
        if (stateChanged)
        {
            if (transition.To == IslandState.Command)
            {
                _interop.ActivateAndCapturePreviousFocus();
                Activate();
            }
            else if (transition.From == IslandState.Command && transition.To != IslandState.Panel)
            {
                _interop.RestorePreviousFocus(restoreForeground: true);
            }
            else if (transition.From == IslandState.Panel)
            {
                _interop.RestorePreviousFocus(restoreForeground: false);
            }

            if (transition.To == IslandState.Panel)
            {
                _foregroundWhenUnfocusedPanelOpened = OverlayWindowInterop.GetForegroundWindowHandle();
            }

            if (!IsHighContrastEnabled())
            {
                PillSurfaceBackdrop.Background = transition.To == IslandState.Panel
                    ? new SolidColorBrush(Color.FromArgb((byte)Math.Round(_panelOpacity * 255), 0x0B, 0x0B, 0x0D))
                    : (Brush)Application.Current.Resources["SurfaceRestBrush"];
            }

            var nextView = ViewForState(transition.To);
            if (!ReferenceEquals(_activeView, nextView))
            {
                _animator.CrossFadeContent(_activeView, nextView);
                _activeView = nextView;
            }
        }

        _animator.AnimateTo(transition.TargetMetrics, transition.UsePlayfulSpring);

        if (stateChanged)
        {
            if (transition.To == IslandState.Command)
            {
                CommandInputBox.Focus(FocusState.Programmatic);
                CommandInputBox.SelectAll();
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (_services.StateMachine.CurrentState == IslandState.Command)
                    {
                        CommandInputBox.Focus(FocusState.Programmatic);
                    }
                });
            }
            else if (transition.To == IslandState.Panel)
            {
                RefreshActivePanelTab();
            }
            else if (transition.To == IslandState.Resting && transition.From is IslandState.Command or IslandState.Panel)
            {
                // High #6: if an alert arrived while Command/Panel was open, surface it now instead of jamming EventQueue!
                var waiting = _services.EventQueue.ActiveEvent;
                if (waiting is not null)
                {
                    DispatcherQueue.TryEnqueue(() => PresentEvent(waiting));
                }
            }
        }

        if (transition.To == IslandState.Panel && _activePanelTab == "Tasks")
            _tasksRefreshTimer.Start();
        else
            _tasksRefreshTimer.Stop();

        if (transition.To == IslandState.Peek && _services.Media.Current is { IsPlaying: true, IsLiveStream: false })
            _peekSeekTimer.Start();
        else
            _peekSeekTimer.Stop();

        UpdateSoundWaveRunningState();
    }

    private void OnSpringAnimationSettled(IslandMetrics settled)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            // Two-phase SetWindowRgn tighten after shrink settles
            var current = _services.StateMachine.CurrentMetrics;
            _interop.UpdatePillHitRegion(
                IslandSpringAnimator.CanvasWidthDip,
                current.Width,
                current.Height,
                current.CornerRadius,
                _currentDpiScale,
                extraOvershootPx: 0);
        });
    }

    private UIElement ViewForState(IslandState state) => state switch
    {
        IslandState.Alert => AlertView,
        IslandState.Peek => PeekView,
        IslandState.Command => CommandView,
        IslandState.Panel => PanelView,
        IslandState.Drop => DropView,
        _ => RestingView
    };

    // ==================== POINTER & FOCUS INTERACTION ====================

    private void PillClipHost_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _services.StateMachine.OnPointerEntered();
        _leaveTimer.Stop();

        var state = _services.StateMachine.CurrentState;
        if (state == IslandState.Resting)
        {
            _hoverTimer.Start(); // 120ms -> Peek (PRD §4.2)
        }
        else if (state == IslandState.Alert)
        {
            _alertTimer.Stop(); // Alert stays open while hovered (PRD §4.2)
        }
    }

    private void PillClipHost_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _services.StateMachine.OnPointerExited();
        _hoverTimer.Stop();

        var state = _services.StateMachine.CurrentState;
        if (state == IslandState.Peek)
        {
            _leaveTimer.Start(); // 300ms -> Resting (PRD §4.2)
        }
        else if (state == IslandState.Alert)
        {
            _alertTimer.Start(); // Restart alert timer on leave
        }
    }

    private void PillClipHost_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var state = _services.StateMachine.CurrentState;
        if (state is IslandState.Peek or IslandState.Resting)
        {
            _services.StateMachine.OnPillClicked();
        }
        else if (state == IslandState.Panel)
        {
            _services.StateMachine.OnPanelBodyClicked();
            _interop.AllowPanelFocus(); // SHL-4: Panel takes focus only after click
        }
    }

    private void PillClipHost_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            if (_aiCts is not null && !_aiCts.IsCancellationRequested)
            {
                _aiCts.Cancel(); // AI-9: Escape stops streaming at once
                e.Handled = true;
                return;
            }

            var wasAlert = _services.StateMachine.CurrentState == IslandState.Alert;
            var action = _services.StateMachine.OnEscapePressed(!string.IsNullOrEmpty(CommandInputBox.Text));
            if (action == EscapeAction.ClearCommandText)
            {
                CommandInputBox.Text = string.Empty;
                ClearCommandResults();
            }
            else if (wasAlert && action == EscapeAction.ClosedToResting)
            {
                // High #6 / CPY-3: release Alert & TransientText from EventQueue on Escape
                _alertTimer.Stop();
                PromoteNextQueuedEvent(wasIgnored: false);
            }
            e.Handled = true;
        }
    }

    // ==================== ALERT PRESENTATION ====================

    private void BindAlertView(IslandEvent ev)
    {
        AlertActionsPanel.Children.Clear();
        AlertTitleText.Text = ev.Source;
        AlertBodyText.Text = string.Empty;
        AlertIcon.Glyph = "\uE7E7";

        switch (ev.Payload)
        {
            case SmartCopyAlertPayload sc:
                AlertIcon.Glyph = "\uE8C8";
                AlertTitleText.Text = sc.Match.Headline;
                AlertBodyText.Text = sc.Match.Detail;
                foreach (var act in sc.Match.Actions.Take(3))
                {
                    var btn = new Button { Content = act.Label, Style = (Style)Application.Current.Resources["PillActionButtonStyle"] };
                    var capturedAction = act;
                    var capturedText = sc.TransientText;
                    var capturedType = sc.Match.Type;
                    btn.Click += (_, _) =>
                    {
                        _services.SmartCopy.Engine.RecordAccepted(capturedType);
                        ExecuteSmartCopyAction(capturedAction, capturedText);
                    };
                    AlertActionsPanel.Children.Add(btn);
                }
                break;

            case MessageAlertPayload msg:
                AlertIcon.Glyph = "\uE8BD";
                AlertTitleText.Text = msg.Title;
                AlertBodyText.Text = msg.Body;
                // MSG-3: Clicking Open launches/activates the sending app
                var openAppBtn = new Button { Content = "Open", Style = (Style)Application.Current.Resources["PillActionButtonStyle"] };
                openAppBtn.Click += (_, _) =>
                {
                    if (!string.IsNullOrWhiteSpace(msg.AppId))
                    {
                        WindowsShellHelper.LaunchAppByAumidOrPath(msg.AppId);
                    }
                    DismissCurrentAlert(wasIgnored: false);
                };
                var dismissBtn = new Button { Content = "Dismiss", Style = (Style)Application.Current.Resources["PillActionButtonStyle"] };
                dismissBtn.Click += (_, _) =>
                {
                    _services.Messages.DismissMessage(msg.NotificationId);
                    DismissCurrentAlert(wasIgnored: false);
                };
                AlertActionsPanel.Children.Add(openAppBtn);
                AlertActionsPanel.Children.Add(dismissBtn);
                break;

            case CoalescedMessagePayload coal:
                AlertIcon.Glyph = "\uE8BD";
                AlertTitleText.Text = coal.SummaryText;
                AlertBodyText.Text = "Click Panel > Messages to view all";
                break;

            case SongChangeAlertPayload song:
                AlertIcon.Glyph = "\uE8D6";
                AlertTitleText.Text = song.Title;
                AlertBodyText.Text = string.IsNullOrWhiteSpace(song.Artist) ? song.AppName : song.Artist;
                break;

            case WatchAlertPayload watch:
                AlertIcon.Glyph = watch.State == WatchState.Finished ? "\uE73E" : "\uE7BA";
                AlertTitleText.Text = watch.Headline;
                AlertBodyText.Text = watch.State == WatchState.Finished ? "Watch finished" : "Needs attention";
                var openWinBtn = new Button { Content = "Open", Style = (Style)Application.Current.Resources["PillActionButtonStyle"] };
                openWinBtn.Click += (_, _) =>
                {
                    WindowListService.ActivateWindow(watch.TargetHwnd);
                    DismissCurrentAlert(wasIgnored: false);
                };
                AlertActionsPanel.Children.Add(openWinBtn);
                break;

            case TimerFinishedPayload timer:
                AlertIcon.Glyph = "\uE916";
                AlertTitleText.Text = timer.Label;
                AlertBodyText.Text = "Timer finished";
                break;

            case ReminderDuePayload rem:
                AlertIcon.Glyph = "\uEA8F";
                AlertTitleText.Text = rem.Title;
                AlertBodyText.Text = rem.Kind;
                break;

            case string textPayload:
                AlertIcon.Glyph = "\uE73E";
                AlertTitleText.Text = ev.Source;
                AlertBodyText.Text = textPayload;
                if (ev.Id.StartsWith("note_deleted:", StringComparison.Ordinal) && _lastDeletedNoteId is not null)
                {
                    var undoBtn = new Button { Content = "Undo", Style = (Style)Application.Current.Resources["PillActionButtonStyle"] };
                    undoBtn.Click += async (_, _) =>
                    {
                        await _services.Notes.RestoreAsync(_lastDeletedNoteId);
                        DismissCurrentAlert(wasIgnored: false);
                    };
                    AlertActionsPanel.Children.Add(undoBtn);
                }
                break;
        }
    }

    private void PresentEvent(IslandEvent ev)
    {
        if (ev.Payload is SmartCopyAlertPayload { DotOnly: true })
        {
            SecondaryActivityDot.Visibility = Visibility.Visible;
            _services.EventQueue.CompleteActive();
            return;
        }

        BindAlertView(ev);

        if (_services.StateMachine.OnEventArrived(ev, ev.Priority == EventPriority.WatchOrTimerFinished))
        {
            if (ev.Payload is WatchAlertPayload { PlaySound: true } or TimerFinishedPayload)
            {
                OverlayWindowInterop.PlayNotificationChime();
            }
            _alertTimer.Interval = ev.ShowFor > TimeSpan.Zero ? ev.ShowFor : IslandStateMachine.DefaultAlertDuration;
            _alertTimer.Stop();
            if (!_services.StateMachine.IsPointerOver)
            {
                _alertTimer.Start();
            }
        }
    }

    private void DismissCurrentAlert(bool wasIgnored = false)
    {
        _alertTimer.Stop();
        _services.StateMachine.DismissAlert();
        PromoteNextQueuedEvent(wasIgnored);
    }

    private void PromoteNextQueuedEvent(bool wasIgnored)
    {
        // High #6 / CPY-4: only count as ignored when alert timed out unclicked (never when user clicked an action!)
        if (wasIgnored && _services.EventQueue.ActiveEvent?.Payload is SmartCopyAlertPayload sc)
        {
            _services.SmartCopy.Engine.RecordIgnored(sc.Match.Type);
        }
        _services.EventQueue.CompleteActive();
    }

    // ==================== RESTING / CLOCK / FULLSCREEN / HIGH CONTRAST ====================

    private void UpdateRestingClockAndDots()
    {
        var media = _services.Media.Current;
        var watches = _services.Watch.ListActiveWatches();

        WatchActiveDot.Visibility = watches.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SecondaryActivityDot.Visibility = (_services.SmartCopy.IsCollectModeActive || _services.Messages.QuietUnreadCount > 0)
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (_services.SmartCopy.IsCollectModeActive)
        {
            RestingArtBorder.Visibility = Visibility.Collapsed;
            RestingLabel.Text = $"Collect · {_services.SmartCopy.CollectedCount}";
        }
        else if (watches is [{ ProgressPercent: { } watchPct } firstWatch, ..])
        {
            RestingArtBorder.Visibility = Visibility.Collapsed;
            RestingLabel.Text = $"{firstWatch.AppName} {watchPct:0}%";
        }
        else if (media is { IsPlaying: true })
        {
            RestingArtBorder.Visibility = media.ThumbnailBytes is not null ? Visibility.Visible : Visibility.Collapsed;
            RestingLabel.Text = media.Title;
        }
        else
        {
            RestingArtBorder.Visibility = Visibility.Collapsed;
            RestingLabel.Text = DateTime.Now.ToString("HH:mm", CultureInfo.CurrentCulture);
        }

        UpdateSoundWaveRunningState();
    }

    private void UpdateSoundWaveRunningState()
    {
        // MOT-4 & MOT-5: GPU Composition sound wave runs ONLY while playing, visible, and NOT on battery saver
        bool shouldAnimate =
            _services.Media.Current is { IsPlaying: true } &&
            _services.StateMachine.CurrentState == IslandState.Resting &&
            PowerManager.EnergySaverStatus != EnergySaverStatus.On &&
            !_animator.IsReducedMotion;

        RestingWavePanel.Visibility = shouldAnimate ? Visibility.Visible : Visibility.Collapsed;
        if (shouldAnimate)
        {
            _animator.StartSoundWave(WaveBar1, WaveBar2, WaveBar3);
        }
        else
        {
            _animator.StopSoundWave();
        }
    }

    private void ExtrapolatePeekSeekBar()
    {
        if (_isUserSeeking) return;
        var snap = _services.Media.Current;
        if (snap is null || !snap.IsPlaying || snap.IsLiveStream || snap.Duration <= TimeSpan.Zero)
        {
            _peekSeekTimer.Stop();
            return;
        }

        var extrapolated = snap.Position + (DateTimeOffset.UtcNow - snap.PositionUpdatedUtc);
        _suppressSeekChanged = true;
        PeekSeekBar.Maximum = snap.Duration.TotalSeconds;
        PeekSeekBar.Value = Math.Clamp(extrapolated.TotalSeconds, 0, snap.Duration.TotalSeconds);
        _suppressSeekChanged = false;
    }

    private void CheckFullScreenAndMonitors()
    {
        // Fix #4: If unfocused Panel is open and user switches to another window, dismiss Panel cleanly
        var state = _services.StateMachine.CurrentState;
        if (state == IslandState.Panel && !_services.StateMachine.PanelFocusedByClick)
        {
            var fg = OverlayWindowInterop.GetForegroundWindowHandle();
            if (fg != 0 && fg != _interop.Handle && fg != _foregroundWhenUnfocusedPanelOpened && !OverlayWindowInterop.IsOwnProcessWindow(fg))
            {
                _services.StateMachine.OnClickedOutside();
            }
        }

        if (_monitorMode == MonitorSelectionMode.FollowMouse && state == IslandState.Resting)
        {
            PositionOnTargetMonitor();
        }

        // DEV-2: Update attached notes visibility when foreground window changes (zero extra timer overhead)
        var currentFg = OverlayWindowInterop.GetForegroundWindowHandle();
        if (currentFg != 0 && currentFg != _lastAttachedFgHwnd && !OverlayWindowInterop.IsOwnProcessWindow(currentFg))
        {
            _lastAttachedFgHwnd = currentFg;
            _ = SyncAttachedNotesForForegroundAsync(currentFg);
        }

        if (!_hideInFullScreen) return;
        // Never yank an explicitly-invoked Command or focused Panel away mid-interaction (SHL-6)
        if (state == IslandState.Command || (state == IslandState.Panel && _services.StateMachine.PanelFocusedByClick))
        {
            return;
        }

        var monitor = MonitorService.ResolveTargetMonitor(_monitorMode, _fixedMonitorName);
        bool fullScreen = FullScreenDetector.ShouldHideForFullScreen(_interop.Handle, monitor);
        _services.StateMachine.SetFullScreenHidden(fullScreen);
    }

    private async Task SyncAttachedNotesForForegroundAsync(nint fgHwnd)
    {
        try
        {
            var winInfo = await Task.Run(() =>
                WindowListService.ListOpenWindows(_interop.Handle).FirstOrDefault(w => w.Handle == fgHwnd)).ConfigureAwait(false);
            var proc = winInfo?.ProcessName ?? string.Empty;
            var title = winInfo?.Title ?? string.Empty;

            var matching = await _services.Notes.GetAttachedNotesAsync(proc, title).ConfigureAwait(false);
            var matchIds = matching.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);

            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_pinnedNotesVisible) return;

                // Hide previously auto-shown attached notes whose window is no longer active
                foreach (var id in _attachedAutoShownNoteIds.ToList())
                {
                    if (!matchIds.Contains(id))
                    {
                        if (_pinnedNoteWindows.TryGetValue(id, out var win))
                        {
                            win.SetVisibilityForScreenShare(false);
                        }
                        _attachedAutoShownNoteIds.Remove(id);
                    }
                }

                // Show matching attached notes alongside the active project/app window
                var mon = MonitorService.ResolveTargetMonitor(_monitorMode, _fixedMonitorName);
                int offset = 0;
                foreach (var note in matching)
                {
                    if (_pinnedNoteWindows.TryGetValue(note.Id, out var existing))
                    {
                        existing.SetVisibilityForScreenShare(true);
                    }
                    else
                    {
                        int wPx = (int)Math.Round(290 * mon.DpiScale);
                        int hPx = (int)Math.Round(220 * mon.DpiScale);
                        var pin = new NotePinRecord(
                            note.Id,
                            mon.DeviceName,
                            mon.WorkLeftPx + mon.WorkWidthPx - wPx - 24,
                            mon.WorkTopPx + 72 + (offset * 40),
                            wPx,
                            hPx,
                            true,
                            false);
                        OpenPinnedNoteWindow(note, pin, persistPin: false);
                        offset++;
                    }
                    _attachedAutoShownNoteIds.Add(note.Id);
                }
            });
        }
        catch { /* isolate background window lookup */ }
    }

    private bool IsHighContrastEnabled()
    {
        try { return _a11ySettings.HighContrast; }
        catch { return false; }
    }

    private void ApplyHighContrastIfNeeded()
    {
        if (IsHighContrastEnabled())
        {
            PillSurfaceBackdrop.Background = (Brush)Application.Current.Resources["SystemControlBackgroundChromeBlackHighBrush"];
            _animator.SetRimColor(Colors.White, 1.5f);
        }
        else
        {
            _animator.SetRimColor(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF), 1.0f);
        }
    }

    private DispatcherQueueTimer CreateTimer(TimeSpan interval, global::Windows.Foundation.TypedEventHandler<DispatcherQueueTimer, object> handler)
    {
        var t = DispatcherQueue.CreateTimer();
        t.Interval = interval;
        t.Tick += handler;
        return t;
    }

    private static async Task<BitmapImage?> DecodeImageAsync(byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0) return null;
        try
        {
            using var ms = new InMemoryRandomAccessStream();
            await ms.WriteAsync(bytes.AsBuffer());
            ms.Seek(0);
            // Fix #5: Cap decoded GPU texture to 96px wide (saves ~15 MB per high-res album cover!)
            var img = new BitmapImage { DecodePixelWidth = 96 };
            await img.SetSourceAsync(ms);
            return img;
        }
        catch
        {
            return null;
        }
    }
}
